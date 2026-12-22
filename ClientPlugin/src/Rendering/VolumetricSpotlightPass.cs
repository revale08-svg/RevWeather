using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using VRageMath;

#if !WEATHER_NO_GAME
using RevRenderBus;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using VRage.Render.Scene;
using VRage.Render.Scene.Components;
using VRageRender;
using VRageRender.Messages;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
using Matrix = VRageMath.Matrix;
using Vector3 = VRageMath.Vector3;
#endif

namespace Revale.Weather
{
#if !WEATHER_NO_GAME
    /// <summary>
    /// Phase 5 Volumetric Ship Spotlights &amp; Point-Light Fog Scattering two-stage GPU pass:
    ///   - Pass A (BeforeLighting, Order 20, PassNeeds.NonMsaa):
    ///       Reads live SE culled lights from StageContext.Payload (MyCullResults) plus up to 16 live
    ///       spotlight depth shadow maps (MyManagers.Shadows.GetShadowMap), marches up to 32 spotlights
    ///       and analytically integrates up to 24 point-light fog halos into half-res W/2 x H/2 RGBA16F (t80).
    ///   - Pass B (AfterTransparent, Order 15, PassNeeds.NonMsaa | PassNeeds.WriteLBuffer):
    ///       3x3 depth-aware bilateral upsample from t80 guided by full-res depth t66 + soft HDR knee
    ///       clamp + additive HDR composite (One, One) onto LBuffer.
    /// Zero per-frame managed allocations; strict vacuum / zero-light 0.00 ms bypass;
    /// unbinds shared b11 (SlotSpotlightCb) and all SRVs/samplers/RTVs in finally.
    /// </summary>
    public sealed class VolumetricSpotlightPass : IDisposable
    {
        static readonly object ReflectLock = new object();
        static volatile bool _reflectDone;

        // Cached zero-allocation reflection invoke buffers for state restoration
        static readonly object[] NullBlendArgs = new object[] { null, null };
        static readonly object[] NullDepthStencilArgs = new object[] { null, 0 };
        static readonly object[] NullRasterizerArgs = new object[] { null };

        // Verified SE 1.211 VRage.Render11 reflection delegates (zero per-frame boxing/allocations)
        static Func<object, IList> _getCullSpotLights;
        static Func<object, IList> _getCullPointLights;
        static Func<object, Matrix> _createShadowMatrix;
        static Func<object, MatrixD> _getSpotlightViewProj;
        static Func<object, float> _getShadowRange;
        static Func<object, object, object> _getShadowMap;
        static Func<object, ShaderResourceView> _getRawSrv;
        static Func<Vector3D> _getRenderCamPos;

        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passBeforeLightingId;
        readonly string _passAfterTransparentId;
        readonly object _resLock = new object();

        internal struct TopShadowCandidate
        {
            public int CandidateIndex;
            public float Score;
            public float DistSq;
            public ShaderResourceView Srv;
            public Matrix ShadowMatrix;
            public float ShadowRange;
        }

        // Reusable zero-allocation extraction and packing scratch buffers
        readonly List<SpotLightCandidate> _spotCandidates = new List<SpotLightCandidate>(64);
        readonly List<PointLightCandidate> _pointCandidates = new List<PointLightCandidate>(64);
        readonly VolSpotLightGpu[] _packedSpots = new VolSpotLightGpu[VolumetricLightModel.MaxVolumetricSpotLights];
        readonly VolPointLightGpu[] _packedPoints = new VolPointLightGpu[VolumetricLightModel.MaxVolumetricPointLights];
        readonly ShaderResourceView[] _shadowSrvs = new ShaderResourceView[VolumetricLightModel.MaxSpotShadowMaps];
        readonly TopShadowCandidate[] _topShadowCandidates = new TopShadowCandidate[VolumetricLightModel.MaxSpotShadowMaps];

        bool _registered;
        bool _loggedReflectSummary;
        volatile bool _gpuReady;
        volatile bool _initFailed;
        volatile bool _faulted;
        volatile bool _disposed;
        volatile bool _hasVolLightFrame;
        string _initError;

        DxDevice _device;
        VertexShader _marchVs;
        PixelShader _marchPs;
        VertexShader _compVs;
        PixelShader _compPs;
        DxBuffer _spotlightCb;
        DxBuffer _spotLightBuf;
        ShaderResourceView _spotLightSrv;
        DxBuffer _pointLightBuf;
        ShaderResourceView _pointLightSrv;
        BlendState _additiveBlend;

        Texture2D _volLightTex;
        RenderTargetView _volLightRtv;
        ShaderResourceView _volLightSrv;
        int _rtFullW;
        int _rtFullH;
        int _halfW;
        int _halfH;

        float _blueNoisePhase;
        float _gpuThrottle;
        long _lastThrottleTicks;
        long _activeDraws;
        long _idleSkips;

        public bool IsHealthy
        {
            get
            {
                return _registered
                    && !_initFailed
                    && !_faulted
                    && !_disposed
                    && _shared != null
                    && !_shared.InitFailed
                    && !_shared.Timer.IsLayerTripped(GpuLayerId.Spotlights);
            }
        }

        public double AverageGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetLayerAverageMs(GpuLayerId.Spotlights) : 0.0; }
        }

        public double LastGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Spotlights).LastMs : 0.0; }
        }

        public double PeakGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Spotlights).PeakMs : 0.0; }
        }

        public bool SafetyTripped
        {
            get { return _shared != null && _shared.Timer.IsLayerTripped(GpuLayerId.Spotlights); }
        }

        public string SafetyReason
        {
            get
            {
                if (_shared == null || !_shared.Timer.CutoffEnabled) return null;
                var b = _shared.Timer.GetBudget(GpuLayerId.Spotlights);
                if (b.IsTripped) return b.TripReason;
                if (_shared.Timer.CombinedBudget.IsTripped) return _shared.Timer.CombinedBudget.TripReason;
                return null;
            }
        }

        public bool GpuReady { get { return _gpuReady && _shared != null && _shared.GpuReady; } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDraws { get { return Volatile.Read(ref _activeDraws); } }
        public long IdleSkips { get { return Volatile.Read(ref _idleSkips); } }

        public VolumetricSpotlightPass(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passBeforeLightingId = _owner + ".BeforeLighting.VolumetricSpotlights";
            _passAfterTransparentId = _owner + ".AfterTransparent.VolumetricSpotlightsComposite";
        }

        public bool InitBus()
        {
            if (_registered) return true;
            if (!RenderBus.Init(_owner, _log))
            {
                _initFailed = true;
                _initError = "RevRenderBus failed to initialize";
                Log(_initError);
                return false;
            }

            try
            {
                _shared.ReserveSharedSlots(_owner);
                _shared.RegisterRenderThreadTick(_owner);

                RenderBus.RegisterPass(
                    id: _passBeforeLightingId,
                    owner: _owner,
                    stage: RenderStage.BeforeLighting,
                    order: 20,
                    needs: PassNeeds.NonMsaa,
                    callback: DrawBeforeLighting,
                    maxFaults: 3);

                RenderBus.RegisterPass(
                    id: _passAfterTransparentId,
                    owner: _owner,
                    stage: RenderStage.AfterTransparent,
                    order: 15,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteLBuffer,
                    callback: DrawAfterTransparent,
                    maxFaults: 3);

                _registered = true;
                Log("VolumetricSpotlightPass registered on RevRenderBus (BeforeLighting order=20 hooked="
                    + RenderBus.IsStageHooked(RenderStage.BeforeLighting)
                    + ", AfterTransparent order=15 hooked="
                    + RenderBus.IsStageHooked(RenderStage.AfterTransparent) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "VolumetricSpotlightPass registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            _hasVolLightFrame = false;
            if (_shared != null)
                _shared.Timer.ResetLayer(GpuLayerId.Spotlights);
        }

        public static float ComputeAirDensityAtCamera(WeatherFrameSnapshot snap)
        {
            if (snap == null || !snap.HasPlanet)
                return 0f;

            double refR = snap.PlanetRefRadius;
            double atmoR = snap.PlanetAtmoRadius;
            if (double.IsNaN(refR) || double.IsInfinity(refR) || double.IsNaN(atmoR) || double.IsInfinity(atmoR))
                return 0f;

            double thickness = atmoR - refR;
            if (thickness <= 50.0)
                return 0f; // Airless moon (PlanetAtmoRadius == PlanetRefRadius)

            double camR = Vector3D.Distance(snap.CameraPos, snap.PlanetCenter);
            if (double.IsNaN(camR) || double.IsInfinity(camR) || camR <= 1.0)
                camR = refR + snap.CamAltRel;

            if (camR >= atmoR)
                return 0f; // Orbital vacuum above atmosphere

            double hFrac = (camR - refR) / thickness;
            if (hFrac <= 0.0)
                return 1.0f;
            if (hFrac >= 1.0)
                return 0.0f;

            return (float)Math.Pow(1.0 - hFrac, 1.5);
        }

        bool EnsureGpuResourcesLocked(DxDevice dev, int fullW, int fullH)
        {
            if (_initFailed || _disposed || dev == null)
                return false;

            if (!_gpuReady || !SharedGpuResources.SameDevice(dev, _device))
            {
                DisposeGpuResourcesLocked();
                _device = dev;

                try
                {
                    CompilePair(dev, "VolumetricSpotlights.hlsl", out _marchVs, out _marchPs);
                    CompilePair(dev, "VolumetricSpotlightsComposite.hlsl", out _compVs, out _compPs);

                    int cbBytes = ((Marshal.SizeOf(typeof(SpotlightVolCbData)) + 15) / 16) * 16;
                    _spotlightCb = new DxBuffer(dev, new BufferDescription
                    {
                        SizeInBytes = cbBytes,
                        Usage = ResourceUsage.Dynamic,
                        BindFlags = BindFlags.ConstantBuffer,
                        CpuAccessFlags = CpuAccessFlags.Write,
                    });

                    int spotStride = Marshal.SizeOf(typeof(VolSpotLightGpu));
                    _spotLightBuf = new DxBuffer(dev, new BufferDescription
                    {
                        SizeInBytes = VolumetricLightModel.MaxVolumetricSpotLights * spotStride,
                        Usage = ResourceUsage.Dynamic,
                        BindFlags = BindFlags.ShaderResource,
                        CpuAccessFlags = CpuAccessFlags.Write,
                        OptionFlags = ResourceOptionFlags.BufferStructured,
                        StructureByteStride = spotStride,
                    });
                    _spotLightSrv = new ShaderResourceView(dev, _spotLightBuf);

                    int pointStride = Marshal.SizeOf(typeof(VolPointLightGpu));
                    _pointLightBuf = new DxBuffer(dev, new BufferDescription
                    {
                        SizeInBytes = VolumetricLightModel.MaxVolumetricPointLights * pointStride,
                        Usage = ResourceUsage.Dynamic,
                        BindFlags = BindFlags.ShaderResource,
                        CpuAccessFlags = CpuAccessFlags.Write,
                        OptionFlags = ResourceOptionFlags.BufferStructured,
                        StructureByteStride = pointStride,
                    });
                    _pointLightSrv = new ShaderResourceView(dev, _pointLightBuf);

                    var blendDesc = new BlendStateDescription();
                    blendDesc.RenderTarget[0].IsBlendEnabled = true;
                    blendDesc.RenderTarget[0].RenderTargetWriteMask = ColorWriteMaskFlags.All;
                    blendDesc.RenderTarget[0].BlendOperation = BlendOperation.Add;
                    blendDesc.RenderTarget[0].AlphaBlendOperation = BlendOperation.Add;
                    blendDesc.RenderTarget[0].SourceBlend = BlendOption.One;
                    blendDesc.RenderTarget[0].DestinationBlend = BlendOption.One;
                    blendDesc.RenderTarget[0].SourceAlphaBlend = BlendOption.Zero;
                    blendDesc.RenderTarget[0].DestinationAlphaBlend = BlendOption.One;
                    _additiveBlend = new BlendState(dev, blendDesc);

                    _gpuReady = true;
                    _initError = null;
                    Log("VolumetricSpotlightPass GPU resources initialized (VolumetricSpotlights.hlsl, VolumetricSpotlightsComposite.hlsl, b11/t80..t98/s9)");
                }
                catch (Exception ex)
                {
                    _initFailed = true;
                    _initError = ex.Message;
                    Log("VolumetricSpotlightPass GPU init FAILED (layer disabled): " + ex);
                    DisposeGpuResourcesLocked();
                    return false;
                }
            }

            if (fullW > 0 && fullH > 0 && (_volLightTex == null || _rtFullW != fullW || _rtFullH != fullH))
            {
                try
                {
                    AllocateHalfResTargetLocked(dev, fullW, fullH);
                }
                catch (Exception ex)
                {
                    _initFailed = true;
                    _initError = "VolumetricSpotlightPass half-res RT allocation failed: " + ex.Message;
                    Log(_initError);
                    DisposeHalfResTargetLocked();
                    return false;
                }
            }

            return _gpuReady && _volLightRtv != null && _volLightSrv != null;
        }

        void CompilePair(DxDevice dev, string fileName, out VertexShader vs, out PixelShader ps)
        {
            string err;
            byte[] vsBytes = _shared.CompileShader(fileName, "__vertex_shader", "vs_5_0", out err);
            if (vsBytes == null)
                throw new Exception(fileName + " VS compile failed: " + err);

            byte[] psBytes = _shared.CompileShader(fileName, "__pixel_shader", "ps_5_0", out err);
            if (psBytes == null)
                throw new Exception(fileName + " PS compile failed: " + err);

            vs = new VertexShader(dev, vsBytes);
            ps = new PixelShader(dev, psBytes);
        }

        void AllocateHalfResTargetLocked(DxDevice dev, int fullW, int fullH)
        {
            DisposeHalfResTargetLocked();

            int halfW = Math.Max(1, fullW / 2);
            int halfH = Math.Max(1, fullH / 2);

            _volLightTex = new Texture2D(dev, new Texture2DDescription
            {
                Width = halfW,
                Height = halfH,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R16G16B16A16_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            });
            _volLightRtv = new RenderTargetView(dev, _volLightTex);
            _volLightSrv = new ShaderResourceView(dev, _volLightTex);
            _rtFullW = fullW;
            _rtFullH = fullH;
            _halfW = halfW;
            _halfH = halfH;
            Log("VolumetricSpotlightPass half-res RGBA16F target ready: full=" + fullW + "x" + fullH + " half=" + halfW + "x" + halfH);
        }

        void DrawBeforeLighting(StageContext sc)
        {
            // Always clear frame readiness at stage entry so Pass B never composites stale scatter
            _hasVolLightFrame = false;

            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;

            if (_disposed
                || !IsHealthy
                || cfg == null
                || !cfg.EnableSpotlights
                || snap == null
                || !snap.HasPlanet
                || snap.SkipWhenSubmerged
                || !_shared.GpuReady
                || !_shared.HasUploadedOnce
                || sc.Payload == null)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            float airDensity = ComputeAirDensityAtCamera(snap);
            float sunElev = Vector3.Dot(snap.PlanetUp, snap.SunDirection);
            VolumetricMediumParams medium = VolumetricLightModel.ComputeMediumParams(
                snap.HasPlanet,
                airDensity,
                snap.EffectiveArchetype,
                snap.SmoothedIntensity,
                snap.FogDensity,
                snap.FogColor,
                sunElev,
                cfg.SpotlightIntensityScale * snap.DryFade);

            if (!medium.IsActive)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            var ctx = sc.DeviceContext;
            var h = RenderBus.Handles;
            if (ctx == null || sc.RenderContext == null || h == null)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            EnsureRender11Reflection(h, sc.Payload);
            if (_getCullSpotLights == null && _getCullPointLights == null)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            // Update closed-loop GPU pressure governor before packing so dense spotlight hangars
            // smoothly scale down volumetric raymarch work well below the 1.5 ms safety cutoff.
            long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            float dtThrottle = _lastThrottleTicks > 0
                ? (float)((nowTicks - _lastThrottleTicks) / (double)System.Diagnostics.Stopwatch.Frequency)
                : 0f;
            _lastThrottleTicks = nowTicks;
            LayerGpuBudget spotBudget = _shared.Timer.GetBudget(GpuLayerId.Spotlights);
            if (spotBudget.Samples == 0)
            {
                _gpuThrottle = 0f;
            }
            else if (dtThrottle > 0f)
            {
                float avgMs = _shared.Timer.GetLayerAverageMs(GpuLayerId.Spotlights);
                float sampleMs = avgMs > 0f ? Math.Max(avgMs, spotBudget.LastMs) : 0f;
                _gpuThrottle = VolumetricLightModel.UpdateGpuThrottle(_gpuThrottle, sampleMs, dtThrottle);
            }

            int spotCount;
            int pointCount;
            VolumetricAdaptiveBudget adaptiveBudget;
            ExtractAndPackLights(h, sc.Payload, snap.CameraPos, cfg.Quality, medium, _gpuThrottle, out spotCount, out pointCount, out adaptiveBudget);
            if (spotCount == 0 && pointCount == 0)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            object gb = h.GetGBufferMain();
            object lbuffer = sc.LBuffer ?? h.GetLiveLBuffer(gb);
            object depthStencil = sc.DepthStencil ?? h.GetLiveDepth(gb);
            ShaderResourceView depthSrv = h.GetLiveDepthRawSrv(depthStencil);
            if (depthSrv == null)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            int fullW, fullH;
            if (!TryGetResourceSize(h, lbuffer, depthStencil, out fullW, out fullH) || fullW <= 0 || fullH <= 0)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            bool lockTaken = false;
            int timerSlot = -1;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken)
                {
                    Interlocked.Increment(ref _idleSkips);
                    return;
                }

                DxDevice dev = _shared.Device;
                if (!EnsureGpuResourcesLocked(dev, fullW, fullH))
                {
                    Interlocked.Increment(ref _idleSkips);
                    return;
                }

                _blueNoisePhase += 0.61803399f;
                if (_blueNoisePhase >= 1.0f)
                    _blueNoisePhase -= 1.0f;

                SpotlightVolCbData cbData = VolumetricLightModel.PackSpotlightCb(
                    spotCount,
                    pointCount,
                    fullW,
                    fullH,
                    _halfW,
                    _halfH,
                    medium,
                    cfg.Quality,
                    _blueNoisePhase,
                    snap.DebugMode,
                    marchStepsOverride: adaptiveBudget.MarchSteps);

                UploadCb(ctx, _spotlightCb, ref cbData);
                if (spotCount > 0)
                    UploadStructuredArray(ctx, _spotLightBuf, _packedSpots, spotCount);
                if (pointCount > 0)
                    UploadStructuredArray(ctx, _pointLightBuf, _packedPoints, pointCount);

                timerSlot = _shared.Timer.Begin(GpuLayerId.Spotlights, ctx);

                // Clear SE RTV cache before binding private half-res RGBA16F render target
                h.SetRtvNull(sc.RenderContext);
                if (h.SetBlendState != null)
                    h.SetBlendState.Invoke(sc.RenderContext, NullBlendArgs);
                ctx.OutputMerger.SetBlendState(null);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);

                ctx.ClearRenderTargetView(_volLightRtv, new RawColor4(0f, 0f, 0f, 1f));
                ctx.OutputMerger.SetTargets((DepthStencilView)null, _volLightRtv);
                ctx.Rasterizer.SetViewport(0, 0, _halfW, _halfH);

                _shared.BindSharedPixelResources(ctx);
                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotSpotlightCb, _spotlightCb);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSpotLightBuffer, _spotLightSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotPointLightBuffer, _pointLightSrv);

                ShaderResourceView fallbackShadow = _shared.WhiteShadowFallbackSrv;
                for (int s = 0; s < SharedGpuSlotMap.SlotSpotShadowCount; s++)
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSpotShadowBase + s, _shadowSrvs[s] ?? fallbackShadow);
                ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotShadowCmpSampler, _shared.ShadowCmpSampler);

                h.SetShaders(sc.RenderContext, _marchVs, _marchPs);
                h.Draw(sc.RenderContext, 3, 0);

                _hasVolLightFrame = true;
                Interlocked.Increment(ref _activeDraws);
            }
            catch (Exception ex)
            {
                _faulted = true;
                _hasVolLightFrame = false;
                _initError = ex.Message;
                Log("VolumetricSpotlightPass Pass A runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Spotlights, ctx, timerSlot);
                // Critical: MUST unbind b11 (shared with VolumetricCloudPass in AfterAtmosphere) & all SRVs/samplers/RTV!
                try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotSpotlightCb, null); } catch { }
                try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotDepth, null); } catch { }
                try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSpotLightBuffer, null); } catch { }
                try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotPointLightBuffer, null); } catch { }
                for (int s = 0; s < SharedGpuSlotMap.SlotSpotShadowCount; s++)
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSpotShadowBase + s, null); } catch { }
                try { ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotShadowCmpSampler, null); } catch { }
                try { ctx.OutputMerger.ResetTargets(); } catch { }
                try { h.SetRtvNull(sc.RenderContext); } catch { }
                try { ctx.Rasterizer.SetViewport(0, 0, fullW, fullH); } catch { }
                try { h.SetScreenViewport(sc.RenderContext); } catch { }
                try
                {
                    if (h.SetBlendState != null)
                        h.SetBlendState.Invoke(sc.RenderContext, NullBlendArgs);
                    if (h.SetDepthStencilState != null)
                        h.SetDepthStencilState.Invoke(sc.RenderContext, NullDepthStencilArgs);
                    if (h.SetRasterizerState != null)
                        h.SetRasterizerState.Invoke(sc.RenderContext, NullRasterizerArgs);
                }
                catch { }
                // Scoped cleanup (PUL-75): only slots Pass A touched are cleared (shared PS set + b11 + t83.. + s9);
                // RenderBus.UnbindOwned would also clear untouched VS reservations. Tracked samplers are replayed last.
                SamplerState[] tracked = GetTrackedPixelSamplers(h, sc);
                try { _shared.UnbindSharedPixelResources(ctx, tracked); } catch { }
                try { SharedGpuResources.RestoreTrackedPixelSampler(ctx, tracked, SharedGpuSlotMap.SlotShadowCmpSampler); } catch { }
                for (int i = 0; i < _shadowSrvs.Length; i++)
                    _shadowSrvs[i] = null;
                if (lockTaken) Monitor.Exit(_resLock);
            }
        }

        void DrawAfterTransparent(StageContext sc)
        {
            if (!_hasVolLightFrame)
                return;

            _hasVolLightFrame = false;

            WeatherConfig cfg = _shared.PendingConfig;
            if (_disposed
                || !IsHealthy
                || cfg == null
                || !cfg.EnableSpotlights
                || !_shared.GpuReady)
            {
                return;
            }

            var ctx = sc.DeviceContext;
            var h = RenderBus.Handles;
            if (ctx == null || sc.RenderContext == null || h == null)
                return;

            object gb = h.GetGBufferMain();
            object lbuffer = sc.LBuffer ?? h.GetLiveLBuffer(gb);
            object depthStencil = sc.DepthStencil ?? h.GetLiveDepth(gb);
            ShaderResourceView depthSrv = h.GetLiveDepthRawSrv(depthStencil);
            if (lbuffer == null || depthSrv == null)
                return;

            bool lockTaken = false;
            bool boundAny = false;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken || _disposed || !_gpuReady
                    || _volLightSrv == null || _spotlightCb == null
                    || _compVs == null || _compPs == null || _additiveBlend == null)
                {
                    return;
                }

                // Single GpuLayerId.Spotlights timer bracket already recorded in Pass A (do not double-begin here)
                boundAny = true;
                h.SetScreenViewport(sc.RenderContext);
                h.SetRtv(sc.RenderContext, lbuffer);
                if (h.SetBlendState != null)
                    h.SetBlendState.Invoke(sc.RenderContext, NullBlendArgs);
                ctx.OutputMerger.SetBlendState(_additiveBlend);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _compVs, _compPs);

                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotSpotlightCb, _spotlightCb);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotVolLightBuffer, _volLightSrv);
                ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotClampSampler, _shared.LinearClamp);

                h.Draw(sc.RenderContext, 3, 0);
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("VolumetricSpotlightPass Pass B runtime fault (layer disabled): " + ex);
            }
            finally
            {
                // Returning before anything was bound (resources not ready) must never mutate render state.
                if (boundAny)
                {
                    try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotSpotlightCb, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotDepth, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotVolLightBuffer, null); } catch { }
                    try { ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotClampSampler, null); } catch { }
                    try { ctx.OutputMerger.SetBlendState(null); } catch { }
                    try { h.SetRtvNull(sc.RenderContext); } catch { }
                    try
                    {
                        if (h.SetBlendState != null)
                            h.SetBlendState.Invoke(sc.RenderContext, NullBlendArgs);
                        if (h.SetDepthStencilState != null)
                            h.SetDepthStencilState.Invoke(sc.RenderContext, NullDepthStencilArgs);
                        if (h.SetRasterizerState != null)
                            h.SetRasterizerState.Invoke(sc.RenderContext, NullRasterizerArgs);
                    }
                    catch { }
                    // Scoped cleanup (PUL-75): Pass B only touched b11, t66, the vol-light SRV and the clamp sampler.
                    try { SharedGpuResources.RestoreTrackedPixelSampler(ctx, GetTrackedPixelSamplers(h, sc), SharedGpuSlotMap.SlotClampSampler); } catch { }
                }
                if (lockTaken) Monitor.Exit(_resLock);
            }
        }

        Func<object, SamplerState[]> _getPixelSamplerCache;

        SamplerState[] GetTrackedPixelSamplers(Render11Handles h, StageContext sc)
        {
            return RenderReflectionCache.ReadTrackedPixelSamplers(ref _getPixelSamplerCache, h.GetPs, sc.RenderContext);
        }

        void ExtractAndPackLights(
            Render11Handles h,
            object cullResults,
            Vector3D fallbackCamPos,
            QualityPreset quality,
            VolumetricMediumParams medium,
            float gpuThrottle,
            out int spotCount,
            out int pointCount,
            out VolumetricAdaptiveBudget adaptiveBudget)
        {
            spotCount = 0;
            pointCount = 0;
            adaptiveBudget = default(VolumetricAdaptiveBudget);

            _spotCandidates.Clear();
            _pointCandidates.Clear();
            for (int i = 0; i < _shadowSrvs.Length; i++)
                _shadowSrvs[i] = null;
            for (int i = 0; i < _topShadowCandidates.Length; i++)
                _topShadowCandidates[i] = default(TopShadowCandidate);

            Vector3D camPos = fallbackCamPos;
            if (_getRenderCamPos != null)
            {
                try
                {
                    Vector3D rcPos = _getRenderCamPos();
                    if (CloudField.IsFiniteVec3D(rcPos))
                        camPos = rcPos;
                }
                catch
                {
                }
            }

            object shadowsMgr = null;
            if (h != null && h.ManagersShadows != null)
            {
                try { shadowsMgr = h.ManagersShadows.GetValue(null); }
                catch { shadowsMgr = null; }
            }

            IList spotList = null;
            if (_getCullSpotLights != null)
            {
                try { spotList = _getCullSpotLights(cullResults); }
                catch { spotList = null; }
            }

            bool canQueryShadows = shadowsMgr != null
                && _getShadowMap != null
                && _getRawSrv != null
                && (_createShadowMatrix != null || _getSpotlightViewProj != null);

            int topShadowCount = 0;
            try
            {
                if (spotList != null)
                {
                    int count = spotList.Count;
                    for (int i = 0; i < count; i++)
                    {
                        var lc = spotList[i] as MyLightComponent;
                        if (lc == null) continue;
                        IMyActor owner = lc.Owner;
                        if (owner == null || owner.IsDestroyed) continue;

                        UpdateRenderLightData data = lc.Data;
                        if (!data.SpotLightOn || data.SpotIntensity < 0.001f) continue;

                        MatrixD wm = owner.WorldMatrix;
                        Vector3D relD = wm.Translation - camPos;
                        Vector3 rel = new Vector3((float)relD.X, (float)relD.Y, (float)relD.Z);
                        Vector3 dir = new Vector3((float)wm.Forward.X, (float)wm.Forward.Y, (float)wm.Forward.Z);

                        int candidateIndex = _spotCandidates.Count;
                        _spotCandidates.Add(new SpotLightCandidate
                        {
                            CamRelPos = rel,
                            Direction = dir,
                            Range = data.SpotLight.Light.Range,
                            ApertureCos = data.SpotLight.ApertureCos,
                            LinearColor = data.SpotLight.Light.Color,
                            Falloff = data.SpotLight.Light.Falloff,
                            ShadowSlot = -1,
                            ShadowRange = 0f,
                            ShadowMatrix = default(Matrix),
                            EmitterRadius = data.SpotLight.Light._pad.Y,
                            InnerApertureCos = data.SpotLight.Light._pad.X,
                        });

                        if (!canQueryShadows || !data.CastShadows)
                            continue;

                        // Rank shadowed candidates by exact VolumetricLightModel relevance (nearest/brightest first)
                        // rather than arbitrary BVH/cull order so Phase 6's 16-light cached shadow pool never lets
                        // distant spotlights steal SpotShadow0..3 from nearby headlights or hangar beams.
                        float score;
                        float distSq;
                        if (!TryComputeShadowCandidatePriority(
                            rel,
                            dir,
                            data.SpotLight.Light.Range,
                            data.SpotLight.ApertureCos,
                            data.SpotLight.Light.Color,
                            out score,
                            out distSq))
                        {
                            continue;
                        }

                        if (!WouldQualifyForTopShadow(_topShadowCandidates, topShadowCount, score, distSq))
                            continue;

                        try
                        {
                            object depthTex = _getShadowMap(shadowsMgr, lc);
                            if (depthTex == null)
                                continue;

                            ShaderResourceView srv = _getRawSrv(depthTex);
                            if (srv == null || srv.IsDisposed)
                                continue;

                            Matrix shadowMat;
                            if (_createShadowMatrix != null)
                            {
                                shadowMat = _createShadowMatrix(lc);
                            }
                            else
                            {
                                MatrixD vp = _getSpotlightViewProj(lc);
                                shadowMat = Matrix.Transpose(MatrixD.CreateTranslation(camPos) * vp * MyMatrixHelpers.ClipspaceToTexture);
                            }

                            if (!IsFiniteMatrix(shadowMat))
                                continue;

                            float shadowRange = _getShadowRange != null ? _getShadowRange(lc) : data.SpotLight.Light.Range;
                            InsertTopShadowCandidate(
                                _topShadowCandidates,
                                ref topShadowCount,
                                new TopShadowCandidate
                                {
                                    CandidateIndex = candidateIndex,
                                    Score = score,
                                    DistSq = distSq,
                                    Srv = srv,
                                    ShadowMatrix = shadowMat,
                                    ShadowRange = shadowRange,
                                });
                        }
                        catch
                        {
                        }
                    }
                }

                // Assign volumetric shadow slots 0..3 ONLY to the highest-priority shadowed spotlight candidates.
                for (int k = 0; k < topShadowCount; k++)
                {
                    TopShadowCandidate winner = _topShadowCandidates[k];
                    _shadowSrvs[k] = winner.Srv;
                    SpotLightCandidate c = _spotCandidates[winner.CandidateIndex];
                    c.ShadowSlot = k;
                    c.ShadowRange = winner.ShadowRange;
                    c.ShadowMatrix = winner.ShadowMatrix;
                    _spotCandidates[winner.CandidateIndex] = c;
                }
            }
            finally
            {
                for (int k = 0; k < _topShadowCandidates.Length; k++)
                    _topShadowCandidates[k] = default(TopShadowCandidate);
            }

            IList pointList = null;
            if (_getCullPointLights != null)
            {
                try { pointList = _getCullPointLights(cullResults); }
                catch { pointList = null; }
            }

            if (pointList != null)
            {
                int count = pointList.Count;
                for (int i = 0; i < count; i++)
                {
                    var lc = pointList[i] as MyLightComponent;
                    if (lc == null) continue;
                    IMyActor owner = lc.Owner;
                    if (owner == null || owner.IsDestroyed) continue;

                    UpdateRenderLightData data = lc.Data;
                    if (!data.PointLightOn || data.PointIntensity < 0.001f) continue;

                    // Damage fire, explosions, and muzzle flashes are MyParticleLight actors
                    // (debug name "ParticleLight"). Their SBC range is tens of metres (damage
                    // smoke is 35 m at intensity ~25). A volumetric halo that large sits beside
                    // the flame sprites and slides with the camera as you strafe. The sprites
                    // and SE's own deferred light stay on the block; this pass only draws the
                    // extra fog ball, so particle lights are left out of it.
                    // Skip transient particle lights and RevaleMeteorBolide landscape lights (meteor cloud/fog glow
                    // already runs through LightningLights + LightningRibbon; a 4 km analytical fog ball would wash out rain/fog).
                    if (owner.DebugName == "ParticleLight" || owner.DebugName == MeteorBolideController.LightDebugName) continue;

                    MatrixD wm = owner.WorldMatrix;
                    // Anchor volumetric point-light halo at the physical light fixture (wm.Translation, matching
                    // SE's MyFlareRenderer bulb origin in MyLightComponent.cs:225), NOT pushed 0.5-5.0 m into
                    // mid-air by the surface PointOffset slider (fixes interior light halo origin displacement).
                    Vector3D worldPos = wm.Translation;
                    Vector3D relD = worldPos - camPos;
                    Vector3 rel = new Vector3((float)relD.X, (float)relD.Y, (float)relD.Z);

                    _pointCandidates.Add(new PointLightCandidate
                    {
                        CamRelPos = rel,
                        Range = data.PointLight.Range,
                        LinearColor = data.PointLight.Color,
                        Falloff = data.PointLight.Falloff,
                    });
                }
            }

            adaptiveBudget = VolumetricLightModel.ComputeAdaptiveVolumetricBudget(
                quality,
                medium,
                _spotCandidates.Count,
                gpuThrottle);
            spotCount = VolumetricLightModel.SelectAndPackSpotlights(_spotCandidates, _packedSpots, adaptiveBudget.MaxSpots);
            pointCount = VolumetricLightModel.SelectAndPackPointLights(_pointCandidates, _packedSpots, spotCount, _packedPoints, adaptiveBudget.MaxPoints);
        }

        internal static bool TryComputeShadowCandidatePriority(
            Vector3 camRelPos,
            Vector3 direction,
            float range,
            float apertureCos,
            Vector3 linearColor,
            out float score,
            out float distSq)
        {
            score = 0f;
            distSq = float.MaxValue;

            if (!IsFiniteVec3(camRelPos) || !IsFiniteVec3(direction) || !IsFiniteVec3(linearColor))
                return false;
            if (!IsFinite(range) || range <= VolumetricLightModel.MinSpotRangeMeters)
                return false;
            if (!IsFinite(apertureCos)
                || apertureCos >= VolumetricLightModel.MaxSpotApertureCos
                || apertureCos <= VolumetricLightModel.MinSpotApertureCos)
            {
                return false;
            }

            float dirLenSq = direction.LengthSquared();
            if (!IsFinite(dirLenSq) || dirLenSq < 1e-6f)
                return false;

            float r = linearColor.X > 0f ? linearColor.X : 0f;
            float g = linearColor.Y > 0f ? linearColor.Y : 0f;
            float b = linearColor.Z > 0f ? linearColor.Z : 0f;
            float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            if (!IsFinite(luma) || luma <= 1e-5f)
                return false;

            distSq = camRelPos.LengthSquared();
            if (!IsFinite(distSq))
                return false;

            float dist = (float)Math.Sqrt(distSq);
            float effectiveDist = Math.Max(1.0f, dist - range * 0.5f);
            score = (luma * range) / (effectiveDist * effectiveDist);
            if (!IsFinite(score))
                return false;

            return true;
        }

        internal static bool WouldQualifyForTopShadow(TopShadowCandidate[] top, int count, float score, float distSq)
        {
            if (top == null || top.Length == 0)
                return false;
            if (count < top.Length)
                return true;
            return IsBetterShadowCandidate(score, distSq, top[count - 1]);
        }

        internal static bool IsBetterShadowCandidate(float scoreA, float distSqA, TopShadowCandidate b)
        {
            if (scoreA > b.Score) return true;
            if (scoreA < b.Score) return false;
            return distSqA < b.DistSq;
        }

        internal static void InsertTopShadowCandidate(TopShadowCandidate[] top, ref int count, TopShadowCandidate entry)
        {
            if (top == null || top.Length == 0)
                return;

            int cap = top.Length;
            int pos = count;
            for (int i = 0; i < count; i++)
            {
                if (IsBetterShadowCandidate(entry.Score, entry.DistSq, top[i]))
                {
                    pos = i;
                    break;
                }
            }

            if (pos >= cap)
                return;

            int newCount = count < cap ? count + 1 : cap;
            for (int j = newCount - 1; j > pos; j--)
                top[j] = top[j - 1];
            top[pos] = entry;
            count = newCount;
        }

        static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }

        static bool IsFiniteVec3(Vector3 v)
        {
            return IsFinite(v.X) && IsFinite(v.Y) && IsFinite(v.Z);
        }

        static bool IsFiniteMatrix(Matrix m)
        {
            return IsFinite(m.M11) && IsFinite(m.M12) && IsFinite(m.M13) && IsFinite(m.M14)
                && IsFinite(m.M21) && IsFinite(m.M22) && IsFinite(m.M23) && IsFinite(m.M24)
                && IsFinite(m.M31) && IsFinite(m.M32) && IsFinite(m.M33) && IsFinite(m.M34)
                && IsFinite(m.M41) && IsFinite(m.M42) && IsFinite(m.M43) && IsFinite(m.M44);
        }

        void EnsureRender11Reflection(Render11Handles h, object cullResults)
        {
            if (_reflectDone)
            {
                if (!_loggedReflectSummary)
                    LogReflectionSummary();
                return;
            }

            lock (ReflectLock)
            {
                if (!_reflectDone)
                {
                    const BindingFlags InstAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    const BindingFlags StaticAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                    try
                    {
                        Type cullType = cullResults != null ? cullResults.GetType() : null;
                        Assembly r11Asm = h != null && h.Render11Type != null
                            ? h.Render11Type.Assembly
                            : (cullType != null ? cullType.Assembly : null);

                        if (cullType == null && r11Asm != null)
                            cullType = r11Asm.GetType("VRage.Render11.Culling.MyCullResults", throwOnError: false);

                        if (cullType != null)
                        {
                            FieldInfo fSpots = cullType.GetField("SpotLights", InstAll);
                            if (fSpots != null)
                                _getCullSpotLights = CompileFieldGetter<IList>(cullType, fSpots);

                            FieldInfo fPoints = cullType.GetField("PointLights", InstAll);
                            if (fPoints != null)
                                _getCullPointLights = CompileFieldGetter<IList>(cullType, fPoints);
                        }

                        Type lightComp11Type = r11Asm != null
                            ? r11Asm.GetType("VRage.Render11.Scene.Components.MyLightComponent", throwOnError: false)
                            : null;

                        if (lightComp11Type != null)
                        {
                            MethodInfo mCreateShadow = lightComp11Type.GetMethod("CreateShadowMatrix", InstAll, null, Type.EmptyTypes, null);
                            if (mCreateShadow != null && mCreateShadow.ReturnType == typeof(Matrix))
                                _createShadowMatrix = CompileNoArgMethod<Matrix>(lightComp11Type, mCreateShadow);

                            PropertyInfo pSpotVp = lightComp11Type.GetProperty("SpotlightViewProjection", InstAll);
                            if (pSpotVp != null && pSpotVp.PropertyType == typeof(MatrixD))
                                _getSpotlightViewProj = CompilePropertyGetter<MatrixD>(lightComp11Type, pSpotVp);

                            MethodInfo mShadowRange = lightComp11Type.GetMethod("ShadowRange", InstAll, null, Type.EmptyTypes, null);
                            if (mShadowRange != null && mShadowRange.ReturnType == typeof(float))
                                _getShadowRange = CompileNoArgMethod<float>(lightComp11Type, mShadowRange);
                        }

                        if (h != null && h.ShadowsType != null && lightComp11Type != null)
                        {
                            MethodInfo mGetShadowMap = h.ShadowsType.GetMethod("GetShadowMap", InstAll, null, new[] { lightComp11Type }, null);
                            if (mGetShadowMap != null)
                                _getShadowMap = CompileShadowMapGetter(h.ShadowsType, lightComp11Type, mGetShadowMap);
                        }

                        if (h != null && h.SrvBindableType != null && h.SrvBindableGetSrv != null)
                        {
                            _getRawSrv = CompileNoArgMethod<ShaderResourceView>(h.SrvBindableType, h.SrvBindableGetSrv);
                        }

                        if (h != null && h.Render11Type != null)
                        {
                            _getRenderCamPos = CompileRenderCamPosGetter(h.Render11Type, StaticAll, InstAll);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        _reflectDone = true;
                    }
                }
            }

            if (!_loggedReflectSummary)
                LogReflectionSummary();
        }

        void LogReflectionSummary()
        {
            _loggedReflectSummary = true;
            Log("VolumetricSpotlightPass VRage.Render11 reflection: spots="
                + (_getCullSpotLights != null)
                + ", points=" + (_getCullPointLights != null)
                + ", shadowMap=" + (_getShadowMap != null && _getRawSrv != null)
                + ", shadowMat=" + (_createShadowMatrix != null || _getSpotlightViewProj != null)
                + ", renderCam=" + (_getRenderCamPos != null));
        }

        static Func<object, TOut> CompileFieldGetter<TOut>(Type ownerType, FieldInfo field)
        {
            try
            {
                var pObj = Expression.Parameter(typeof(object), "o");
                var cast = Expression.Convert(pObj, ownerType);
                var fld = Expression.Field(cast, field);
                var body = Expression.Convert(fld, typeof(TOut));
                return Expression.Lambda<Func<object, TOut>>(body, pObj).Compile();
            }
            catch
            {
                return o => (TOut)field.GetValue(o);
            }
        }

        static Func<object, TOut> CompilePropertyGetter<TOut>(Type ownerType, PropertyInfo prop)
        {
            try
            {
                var pObj = Expression.Parameter(typeof(object), "o");
                var cast = Expression.Convert(pObj, ownerType);
                var acc = Expression.Property(cast, prop);
                var body = Expression.Convert(acc, typeof(TOut));
                return Expression.Lambda<Func<object, TOut>>(body, pObj).Compile();
            }
            catch
            {
                return o => (TOut)prop.GetValue(o, null);
            }
        }

        static Func<object, TOut> CompileNoArgMethod<TOut>(Type ownerType, MethodInfo method)
        {
            try
            {
                var pObj = Expression.Parameter(typeof(object), "o");
                var cast = Expression.Convert(pObj, ownerType);
                var call = Expression.Call(cast, method);
                var body = Expression.Convert(call, typeof(TOut));
                return Expression.Lambda<Func<object, TOut>>(body, pObj).Compile();
            }
            catch
            {
                return o => (TOut)method.Invoke(o, null);
            }
        }

        static Func<object, object, object> CompileShadowMapGetter(Type shadowsType, Type lightType, MethodInfo method)
        {
            try
            {
                var pMgr = Expression.Parameter(typeof(object), "mgr");
                var pLight = Expression.Parameter(typeof(object), "light");
                var call = Expression.Call(
                    Expression.Convert(pMgr, shadowsType),
                    method,
                    Expression.Convert(pLight, lightType));
                var body = Expression.Convert(call, typeof(object));
                return Expression.Lambda<Func<object, object, object>>(body, pMgr, pLight).Compile();
            }
            catch
            {
                return (mgr, light) => method.Invoke(mgr, new[] { light });
            }
        }

        static Func<Vector3D> CompileRenderCamPosGetter(Type render11Type, BindingFlags staticFlags, BindingFlags instFlags)
        {
            try
            {
                MemberInfo envMember = (MemberInfo)render11Type.GetField("Environment", staticFlags)
                    ?? render11Type.GetProperty("Environment", staticFlags);
                if (envMember == null) return null;

                Type envType = envMember is FieldInfo ? ((FieldInfo)envMember).FieldType : ((PropertyInfo)envMember).PropertyType;
                MemberInfo matMember = (MemberInfo)envType.GetField("Matrices", instFlags)
                    ?? envType.GetProperty("Matrices", instFlags);
                if (matMember == null) return null;

                Type matType = matMember is FieldInfo ? ((FieldInfo)matMember).FieldType : ((PropertyInfo)matMember).PropertyType;
                MemberInfo posMember = (MemberInfo)matType.GetField("CameraPosition", instFlags)
                    ?? matType.GetProperty("CameraPosition", instFlags);
                if (posMember == null) return null;

                Expression envExpr = envMember is FieldInfo
                    ? (Expression)Expression.Field(null, (FieldInfo)envMember)
                    : Expression.Property(null, (PropertyInfo)envMember);
                Expression matExpr = matMember is FieldInfo
                    ? (Expression)Expression.Field(envExpr, (FieldInfo)matMember)
                    : Expression.Property(envExpr, (PropertyInfo)matMember);
                Expression posExpr = posMember is FieldInfo
                    ? (Expression)Expression.Field(matExpr, (FieldInfo)posMember)
                    : Expression.Property(matExpr, (PropertyInfo)posMember);

                return Expression.Lambda<Func<Vector3D>>(Expression.Convert(posExpr, typeof(Vector3D))).Compile();
            }
            catch
            {
                return null;
            }
        }

        static void UploadCb(DxDeviceContext ctx, DxBuffer buf, ref SpotlightVolCbData data)
        {
            var box = ctx.MapSubresource(buf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                SharpDX.Utilities.Write(box.DataPointer, ref data);
            }
            finally
            {
                ctx.UnmapSubresource(buf, 0);
            }
        }

        static void UploadStructuredArray<T>(DxDeviceContext ctx, DxBuffer buf, T[] data, int count) where T : struct
        {
            if (buf == null || data == null || count <= 0)
                return;
            var box = ctx.MapSubresource(buf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                Utilities.Write(box.DataPointer, data, 0, count);
            }
            finally
            {
                ctx.UnmapSubresource(buf, 0);
            }
        }

        static bool TryGetResourceSize(Render11Handles h, object primary, object fallback, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (h == null || h.ResourceSize == null)
                return false;

            object target = primary ?? fallback;
            if (target != null)
            {
                try
                {
                    object raw = h.ResourceSize.Invoke(target, null);
                    if (raw is Vector2I)
                    {
                        Vector2I sz = (Vector2I)raw;
                        if (sz.X > 0 && sz.Y > 0)
                        {
                            width = sz.X;
                            height = sz.Y;
                            return true;
                        }
                    }
                }
                catch
                {
                }
            }

            if (fallback != null && !ReferenceEquals(fallback, target))
            {
                try
                {
                    object raw = h.ResourceSize.Invoke(fallback, null);
                    if (raw is Vector2I)
                    {
                        Vector2I sz = (Vector2I)raw;
                        if (sz.X > 0 && sz.Y > 0)
                        {
                            width = sz.X;
                            height = sz.Y;
                            return true;
                        }
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        void DisposeHalfResTargetLocked()
        {
            DisposeObj(ref _volLightSrv);
            DisposeObj(ref _volLightRtv);
            DisposeObj(ref _volLightTex);
            _rtFullW = 0;
            _rtFullH = 0;
            _halfW = 0;
            _halfH = 0;
        }

        void DisposeGpuResourcesLocked()
        {
            _gpuReady = false;
            _hasVolLightFrame = false;
            DisposeHalfResTargetLocked();
            DisposeObj(ref _additiveBlend);
            DisposeObj(ref _pointLightSrv);
            DisposeObj(ref _pointLightBuf);
            DisposeObj(ref _spotLightSrv);
            DisposeObj(ref _spotLightBuf);
            DisposeObj(ref _spotlightCb);
            DisposeObj(ref _compPs);
            DisposeObj(ref _compVs);
            DisposeObj(ref _marchPs);
            DisposeObj(ref _marchVs);
            _device = null;
        }

        static void DisposeObj<T>(ref T obj) where T : class, IDisposable
        {
            if (obj == null) return;
            try { obj.Dispose(); } catch { }
            obj = null;
        }

        public void Dispose()
        {
            _disposed = true;
            _hasVolLightFrame = false;
            if (_registered)
            {
                try { RenderBus.UnregisterPass(_passBeforeLightingId); } catch { }
                try { RenderBus.UnregisterPass(_passAfterTransparentId); } catch { }
                _registered = false;
            }
            lock (_resLock)
            {
                DisposeGpuResourcesLocked();
            }
        }

        void Log(string msg)
        {
            if (_log != null) _log(msg);
        }
    }
#endif
}
