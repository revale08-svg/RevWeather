using System;
using System.Diagnostics;
using System.Threading;
using RevRenderBus;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRageMath;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.Weather
{
    /// <summary>
    /// Layer 2b (AfterAtmosphere order 20): 256x256 R11G11B10_Float world-space octahedral
    /// sky+cloud+skybox environment map published on RevRenderBus t100 ("RevaleWeather/SkyCloudOcta").
    /// Runs on planetary scenes including Clear days and underwater so water reflections and Snell's window
    /// always have a live sky/cloud environment without a second volumetric raymarch.
    /// </summary>
    public sealed class SkyCloudOctaPass : IDisposable
    {
        const float GpuLimitMs = 2.5f;
        const double GpuSustainSec = 4.0;
        const int RingSize = 4;

        readonly SharedGpuResources _shared;
        readonly VolumetricCloudPass _cloudPass;
        readonly AuroraPass _auroraPass;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        readonly object _resLock = new object();
        readonly LayerGpuBudget _gpuBudget = new LayerGpuBudget();
        readonly Query[] _tsStart = new Query[RingSize];
        readonly Query[] _tsEnd = new Query[RingSize];
        readonly int[] _tsPending = new int[RingSize];
        readonly float[] _octaMeta = new float[SkyCloudOctaMath.MetadataFloatCount];
        readonly object[] _octaBag = new object[SharedResourceBag.Length];

        bool _registered;
        bool _gpuReady;
        bool _initFailed;
        bool _faulted;
        bool _published;
        volatile bool _disposed;
        string _initError;
        int _tsWriteIdx;
        int _tsPendingCount;
        int _initCount;
        DxDevice _device;
        Texture2D _octaTex;
        RenderTargetView _octaRtv;
        ShaderResourceView _octaSrv;
        DxBuffer _octaCb;
        VertexShader _vs;
        PixelShader _ps;
        ShaderResourceView _cachedFarEnvSrv;
        long _cachedFarEnvGen = -1;
        long _activeDraws;

        Action<object, float, float> _setViewport;
        Func<object, SamplerState[]> _trackedSamplerGetter;

        public bool IsHealthy
        {
            get
            {
                return _registered
                    && !_initFailed
                    && !_faulted
                    && !SafetyTripped
                    && _shared != null
                    && !_shared.InitFailed;
            }
        }

        public double AverageGpuMs
        {
            get
            {
                double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                return _gpuBudget.GetDecayedAverageMs(now, LayerGpuBudget.DefaultIdleDecaySeconds);
            }
        }

        bool IsCutoffEnabled()
        {
            WeatherConfig cfg = _shared != null ? _shared.PendingConfig : null;
            return cfg != null && cfg.EnableGpuSafetyCutoff;
        }

        public bool SafetyTripped { get { return IsCutoffEnabled() && _gpuBudget.IsTripped; } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDraws { get { return Interlocked.Read(ref _activeDraws); } }

        public SkyCloudOctaPass(SharedGpuResources shared, VolumetricCloudPass cloudPass, Action<string> log, string owner = SharedGpuResources.Owner, AuroraPass auroraPass = null)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            if (cloudPass == null) throw new ArgumentNullException("cloudPass");
            _shared = shared;
            _cloudPass = cloudPass;
            _auroraPass = auroraPass;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".AfterAtmosphere.SkyCloudOcta";
        }

        public static bool WantsEnvironment(WeatherFrameSnapshot snap, WeatherConfig cfg)
        {
            return snap != null && snap.HasPlanet && (cfg == null || cfg.AnyLayerEnabled);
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
                var handles = RenderBus.Handles;
                _setViewport = RenderReflectionCache.CreateViewportSetter(handles.RenderContextType);
                _shared.ReserveSharedSlots(_owner);
                _shared.RegisterRenderThreadTick(_owner);

                RenderBus.RegisterPass(
                    id: _passId,
                    owner: _owner,
                    stage: RenderStage.AfterAtmosphere,
                    order: 20,
                    needs: PassNeeds.NonMsaa,
                    callback: DrawAfterAtmosphere,
                    maxFaults: 3);

                _registered = true;
                Log("SkyCloudOctaPass registered on RevRenderBus (AfterAtmosphere order=20 hooked=" + RenderBus.IsStageHooked(RenderStage.AfterAtmosphere) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "SkyCloudOctaPass registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSession()
        {
            lock (_resLock)
            {
                _faulted = false;
                _initError = null;
                _gpuBudget.Reset();
                _cachedFarEnvSrv = null;
                _cachedFarEnvGen = -1;
                RevokeOctaLocked();
            }
        }

        public void ResetSafety()
        {
            lock (_resLock)
            {
                _faulted = false;
                _initError = null;
                _gpuBudget.Reset();
            }
        }

        public void PrepareOnImmediate(DxDevice dev, DxDeviceContext immCtx)
        {
            if (_disposed || _initFailed || dev == null || immCtx == null)
                return;

            lock (_resLock)
            {
                if (_disposed || _initFailed)
                    return;

                WeatherFrameSnapshot snap = _shared.PendingSnapshot;
                WeatherConfig cfg = _shared.PendingConfig;
                if (_gpuReady && !SharedGpuResources.SameDevice(dev, _device))
                    DisposeGpuResourcesLocked();
                if (!WantsEnvironment(snap, cfg))
                {
                    RevokeOctaLocked();
                    return;
                }

                if (!_gpuReady || !SharedGpuResources.SameDevice(dev, _device))
                    EnsureGpuResourcesLocked(dev);

                if (_gpuReady)
                    PollGpuTimestampsLocked(immCtx, cfg);
            }
        }

        void EnsureGpuResourcesLocked(DxDevice dev)
        {
            if (_initFailed) return;
            DisposeGpuResourcesLocked();
            _device = dev;

            try
            {
                var desc = new Texture2DDescription
                {
                    Width = SkyCloudOctaMath.Width,
                    Height = SkyCloudOctaMath.Height,
                    MipLevels = SkyCloudOctaMath.MipLevels,
                    ArraySize = 1,
                    Format = Format.R11G11B10_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                    OptionFlags = ResourceOptionFlags.GenerateMipMaps,
                };
                _octaTex = new Texture2D(dev, desc);
                // RTV targets mip 0 only; GenerateMips cascades down to mip 3.
                _octaRtv = new RenderTargetView(dev, _octaTex, new RenderTargetViewDescription
                {
                    Format = Format.R11G11B10_Float,
                    Dimension = RenderTargetViewDimension.Texture2D,
                    Texture2D = new RenderTargetViewDescription.Texture2DResource { MipSlice = 0 }
                });
                // SRV exposes all 4 mips so rough-reflection samplers can hit prefiltered levels.
                _octaSrv = new ShaderResourceView(dev, _octaTex, new ShaderResourceViewDescription
                {
                    Format = Format.R11G11B10_Float,
                    Dimension = ShaderResourceViewDimension.Texture2D,
                    Texture2D = new ShaderResourceViewDescription.Texture2DResource { MostDetailedMip = 0, MipLevels = SkyCloudOctaMath.MipLevels }
                });

                int cbBytes = ((SkyCloudOctaCbData.CbByteSize + 15) / 16) * 16;
                _octaCb = VolumetricCloudPass.CreateDynamicCb(dev, cbBytes);

                string err;
                byte[] vsBytes = _shared.CompileShader("SkyCloudOcta.hlsl", "__vertex_shader", "vs_5_0", out err);
                if (vsBytes == null)
                    throw new Exception("SkyCloudOcta.hlsl VS compile failed: " + err);
                byte[] psBytes = _shared.CompileShader("SkyCloudOcta.hlsl", "__pixel_shader", "ps_5_0", out err);
                if (psBytes == null)
                    throw new Exception("SkyCloudOcta.hlsl PS compile failed: " + err);
                _vs = new VertexShader(dev, vsBytes);
                _ps = new PixelShader(dev, psBytes);

                var qDesc = new QueryDescription { Type = QueryType.Timestamp };
                for (int i = 0; i < RingSize; i++)
                {
                    _tsStart[i] = new Query(dev, qDesc);
                    _tsEnd[i] = new Query(dev, qDesc);
                    Volatile.Write(ref _tsPending[i], 0);
                }
                _tsWriteIdx = 0;
                _tsPendingCount = 0;

                SharedResourceBag.UpdateInPlace(
                    _octaBag, _owner, SharedResourceKind.Texture2D,
                    dev.NativePointer, _octaSrv.NativePointer,
                    _octaSrv, SkyCloudOctaMath.Width, SkyCloudOctaMath.Height, SkyCloudOctaMath.MipLevels,
                    (int)Format.R11G11B10_Float, 0, 0,
                    SkyCloudOctaMath.Width, SkyCloudOctaMath.Height, _octaMeta);

                _gpuReady = true;
                _initError = null;
                _initCount++;
                Log("SkyCloudOctaPass initialized (" + SkyCloudOctaMath.Width + "x" + SkyCloudOctaMath.Height + " R11G11B10_Float + SkyCloudOcta.hlsl)");
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("SkyCloudOctaPass GPU init FAILED: " + ex);
                DisposeGpuResourcesLocked();
            }
        }

        void DrawAfterAtmosphere(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;

            if (_disposed
                || !WantsEnvironment(snap, cfg)
                || !IsHealthy
                || !_shared.GpuReady
                || !_shared.HasUploadedOnce)
            {
                if (_published)
                {
                    bool revokeLock = false;
                    try
                    {
                        Monitor.TryEnter(_resLock, ref revokeLock);
                        if (revokeLock) RevokeOctaLocked();
                    }
                    finally { if (revokeLock) Monitor.Exit(_resLock); }
                }
                return;
            }

            var ctx = sc.DeviceContext;
            var h = RenderBus.Handles;
            if (ctx == null || sc.RenderContext == null || h == null || _setViewport == null)
                return;

            bool lockTaken = false;
            int ringIdx = -1;
            bool bindingsTouched = false;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken)
                    return;

                DxDevice ctxDev = ctx.Device;
                if (ctxDev == null || ctxDev.NativePointer == IntPtr.Zero)
                    ctxDev = RenderBus.GetDevice() ?? _shared.Device;
                if (_disposed || !_gpuReady || _octaRtv == null || _octaCb == null || _vs == null || _ps == null
                    || ctx.NativePointer == IntPtr.Zero
                    || !SharedGpuResources.SameDevice(ctxDev, _device))
                {
                    RevokeOctaLocked();
                    _shared.RequestImmediateSync();
                    return;
                }

                ShaderResourceView shapeSrv;
                ShaderResourceView wmSrv;
                float driftTheta;
                bool hasShapeTex = _cloudPass.TryGetOctaCloudInputs(_device, out shapeSrv, out wmSrv, out driftTheta);
                if (!hasShapeTex)
                    driftTheta = SanitizeFinite((float)CloudField.ComputeDriftTheta(snap.SyncedWorldTimeSec, snap.CloudBaseRadius), 0f);
                ShaderResourceView envSrv = TryGetFarEnvCube(h);

                DxBuffer auroraCb = null;
                ShaderResourceView auroraNoiseSrv = null;
                ShaderResourceView auroraRampSrv = null;
                bool hasAurora = _auroraPass != null && cfg != null && cfg.EnableAurora
                    && _auroraPass.TryGetOctaAuroraInputs(_device, out auroraCb, out auroraNoiseSrv, out auroraRampSrv);

                var cb = PackOctaCb(snap, cfg, driftTheta, wmSrv != null, envSrv != null, hasShapeTex, hasAurora);
                VolumetricCloudPass.UploadDynamicCb(ctx, _octaCb, ref cb);

                ringIdx = BeginTimestampLocked(ctx);
                bindingsTouched = true;

                // Clear engine RTV cache and update MyRenderContextState.m_viewport via _setViewport (PUL-75)
                h.SetRtvNull(sc.RenderContext);
                if (h.SetBlendState != null)
                    h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetShaders(sc.RenderContext, _vs, _ps);

                ctx.OutputMerger.SetTargets((DepthStencilView)null, _octaRtv);
                _setViewport(sc.RenderContext, SkyCloudOctaMath.Width, SkyCloudOctaMath.Height);

                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, _octaCb);
                ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotWrapSampler, _shared.LinearWrap);
                ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotClampSampler, _shared.LinearClamp);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudShape, shapeSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotWeatherMap, wmSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSkyboxEnvCube, envSrv);
                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudEnvCb, hasAurora ? auroraCb : null);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotAuroraNoise, hasAurora ? auroraNoiseSrv : null);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotOctaAuroraRamp, hasAurora ? auroraRampSrv : null);

                h.Draw(sc.RenderContext, 3, 0);

                // Unbind RTV before GenerateMips (D3D11 debug, WARP, and hardware all require this).
                ctx.OutputMerger.ResetTargets();
                h.SetRtvNull(sc.RenderContext);
                ctx.GenerateMips(_octaSrv);

                _octaMeta[0] = cb.PlanetUp.X;
                _octaMeta[1] = cb.PlanetUp.Y;
                _octaMeta[2] = cb.PlanetUp.Z;
                _octaMeta[3] = cb.CloudCoverage;
                _octaMeta[4] = cb.DayWeight;
                _octaMeta[5] = cb.SunDir.W;
                _octaMeta[6] = cb.InAtmo;
                _octaMeta[7] = 1f;

                SharedResourceBag.UpdateInPlace(
                    _octaBag, _owner, SharedResourceKind.Texture2D,
                    _device.NativePointer, _octaSrv.NativePointer, _octaSrv,
                    SkyCloudOctaMath.Width, SkyCloudOctaMath.Height, SkyCloudOctaMath.MipLevels,
                    (int)Format.R11G11B10_Float, 0, 0,
                    SkyCloudOctaMath.Width, SkyCloudOctaMath.Height, _octaMeta);

                _published = RenderBus.PublishSharedResource(_owner, SharedResourceKeys.SkyCloudOcta, _octaBag);
                Interlocked.Increment(ref _activeDraws);
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                if (lockTaken) RevokeOctaLocked();
                Log("SkyCloudOctaPass runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (bindingsTouched)
                    RestoreBindings(sc, ctx, h, ringIdx);
                if (lockTaken) Monitor.Exit(_resLock);
            }
        }

        void RestoreBindings(StageContext sc, DxDeviceContext ctx, Render11Handles h, int ringIdx)
        {
            try { if (ringIdx >= 0) EndTimestampLocked(ctx, ringIdx); } catch { }
            try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudShape, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotWeatherMap, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSkyboxEnvCube, null); } catch { }
            try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudEnvCb, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotAuroraNoise, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotOctaAuroraRamp, null); } catch { }
            try { ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotWrapSampler, null); } catch { }
            try { ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotClampSampler, null); } catch { }
            try { ctx.OutputMerger.ResetTargets(); } catch { }
            try { h.SetRtvNull(sc.RenderContext); } catch { }
            try { h.SetScreenViewport(sc.RenderContext); } catch { }
            try
            {
                if (h.SetBlendState != null)
                    h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs);
                if (h.SetDepthStencilState != null)
                    h.SetDepthStencilState.Invoke(sc.RenderContext, RenderReflectionCache.NullDepthStencilArgs);
                if (h.SetRasterizerState != null)
                    h.SetRasterizerState.Invoke(sc.RenderContext, RenderReflectionCache.NullRasterizerArgs);
            }
            catch { }
            try
            {
                SamplerState[] tracked = RenderReflectionCache.ReadTrackedPixelSamplers(ref _trackedSamplerGetter, h.GetPs, sc.RenderContext);
                if (tracked != null)
                {
                    SharedGpuResources.RestoreTrackedPixelSampler(ctx, tracked, SharedGpuSlotMap.SlotWrapSampler);
                    SharedGpuResources.RestoreTrackedPixelSampler(ctx, tracked, SharedGpuSlotMap.SlotClampSampler);
                }
            }
            catch { }
        }

        public static float ComputeEffectiveOctaCoverage(WeatherFrameSnapshot snap, float bias, bool cloudsEnabled)
        {
            return SkyCloudOctaMath.ComputeEffectiveOctaCoverage(snap, bias, cloudsEnabled);
        }

        public static SkyCloudOctaCbData PackOctaCb(WeatherFrameSnapshot snap, WeatherConfig cfg, float driftTheta, bool hasWeatherMap, bool hasSkyboxCube, bool hasShapeTex = true, bool hasAurora = false)
        {
            var cb = default(SkyCloudOctaCbData);
            if (snap == null || !snap.HasPlanet)
                return cb;

            Vector3 up = snap.PlanetUp;
            float upLenSq = up.LengthSquared();
            if (float.IsNaN(upLenSq) || float.IsInfinity(upLenSq) || upLenSq < 0.25f)
                up = Vector3.Up;
            else
                up = Vector3.Normalize(up);

            Vector3 sunDir = snap.SunDirection;
            float sunLenSq = sunDir.LengthSquared();
            if (float.IsNaN(sunLenSq) || float.IsInfinity(sunLenSq) || sunLenSq < 1e-6f)
                sunDir = up;
            else
                sunDir = Vector3.Normalize(sunDir);

            float sunElev = SanitizeFinite(Vector3.Dot(up, sunDir), 0f);
            float dayWeight = SkyCloudOctaMath.SmoothStep(-0.14f, 0.22f, sunElev);
            float horizonGlow = SkyCloudOctaMath.SmoothStep(-0.08f, 0.16f, sunElev) * (1f - 0.65f * dayWeight) + dayWeight * 0.25f;

            Vector3D ctrRel = (snap.HasCloudPlanet ? snap.CloudPlanetCenter : snap.PlanetCenter) - snap.CameraPos;
            float bias = SanitizeFinite(cfg != null ? cfg.CloudCoverageBias : snap.CloudCoverageBias, 0f);
            bool cloudsEnabled = cfg == null || cfg.EnableClouds;
            float coverage = ComputeEffectiveOctaCoverage(snap, bias, cloudsEnabled);

            Vector3 sunCol = new Vector3(
                SanitizeFinite(snap.SunColor.X, 1.0f),
                SanitizeFinite(snap.SunColor.Y, 0.98f),
                SanitizeFinite(snap.SunColor.Z, 0.94f));
            if (sunCol.LengthSquared() < 1e-6f)
                sunCol = new Vector3(1.0f, 0.98f, 0.94f);
            float sunLuma = sunCol.X * 0.2126f + sunCol.Y * 0.7152f + sunCol.Z * 0.0722f;
            float rBase = Math.Max(100f, SanitizeFinite(snap.CloudBaseRadius, 100f));
            float rTop = Math.Max(rBase + 200f, SanitizeFinite(snap.CloudTopRadius, rBase + 200f));
            float orbitFade = Math.Max(0f, SanitizeFinite(snap.CloudOrbitFade, 0f));

            cb.PlanetUp = new CbFloat4(up.X, up.Y, up.Z, 0f);
            cb.SunDir = new CbFloat4(sunDir.X, sunDir.Y, sunDir.Z, sunElev);
            cb.SunIrradiance = new CbFloat4(
                Math.Max(0f, sunCol.X) * 3.2f,
                Math.Max(0f, sunCol.Y) * 3.2f,
                Math.Max(0f, sunCol.Z) * 3.2f,
                Math.Max(sunLuma, 0.01f));
            cb.PlanetCtrCamRel = new CbFloat4(
                SanitizeFinite((float)ctrRel.X, 0f),
                SanitizeFinite((float)ctrRel.Y, 0f),
                SanitizeFinite((float)ctrRel.Z, 0f),
                (snap.HasCloudPlanet && cloudsEnabled) ? 1f : 0f);
            cb.CloudShellParams = new CbFloat4(rBase, rTop, orbitFade, hasAurora ? 1f : 0f);
            cb.CloudCoverage = coverage;
            cb.CloudDriftTheta = SanitizeFinite(driftTheta, 0f);
            cb.InAtmo = ComputeInAtmo(snap);
            cb.HasSkyboxCube = hasSkyboxCube ? 1f : 0f;
            cb.HasWeatherMap = hasWeatherMap ? 1f : 0f;
            cb.DayWeight = dayWeight;
            cb.HorizonGlow = horizonGlow;
            cb.Padding = hasShapeTex ? 1f : 0f; // OctaParams1.w: 1 = OctaCloudShapeTex bound, 0 = smooth coverage fallback
            cb.CloudTint = new CbFloat4(
                SanitizeFinite(snap.CloudTint.X, 0.92f),
                SanitizeFinite(snap.CloudTint.Y, 0.94f),
                SanitizeFinite(snap.CloudTint.Z, 0.98f),
                0f);
            return cb;
        }

        static float SanitizeFinite(float v, float fallback)
        {
            return (float.IsNaN(v) || float.IsInfinity(v)) ? fallback : v;
        }

        static float ComputeInAtmo(WeatherFrameSnapshot snap)
        {
            if (!snap.HasPlanet || snap.PlanetAtmoRadius <= snap.PlanetRefRadius + 100.0)
                return 0f;
            Vector3D camFromCtr = snap.CameraPos - snap.PlanetCenter;
            double camR = camFromCtr.Length();
            if (camR < 1.0) return 0f;
            double atmoFrac = (snap.PlanetAtmoRadius - camR) / Math.Max(snap.PlanetAtmoRadius - snap.PlanetRefRadius, 500.0);
            return SkyCloudOctaMath.SmoothStep(0f, 0.35f, (float)Math.Max(0.0, Math.Min(1.0, atmoFrac)));
        }

        ShaderResourceView TryGetFarEnvCube(Render11Handles h)
        {
            long gen = RenderBus.CurrentFrameGen;
            if (gen > 0 && gen == _cachedFarEnvGen)
            {
                var cached = _cachedFarEnvSrv;
                if (cached == null)
                    return null;
                if (!cached.IsDisposed && cached.NativePointer != IntPtr.Zero
                    && SharedGpuResources.SameDevice(cached.Device, _device))
                    return cached;
            }

            _cachedFarEnvSrv = null;
            _cachedFarEnvGen = gen > 0 ? gen : -1;
            try
            {
                if (h.ManagersEnvProbe == null || h.ProbeFarCubemap == null)
                    return null;
                object probe = h.ManagersEnvProbe.GetValue(null);
                if (probe == null) return null;
                object farCube = h.ProbeFarCubemap.GetValue(probe);
                var srv = h.GetRawSrv(farCube);
                if (srv != null && !srv.IsDisposed && srv.NativePointer != IntPtr.Zero
                    && SharedGpuResources.SameDevice(srv.Device, _device))
                {
                    _cachedFarEnvSrv = srv;
                }
            }
            catch
            {
                _cachedFarEnvSrv = null;
            }
            return _cachedFarEnvSrv;
        }

        int BeginTimestampLocked(DxDeviceContext ctx)
        {
            int idx = _tsWriteIdx;
            if (_tsStart[idx] == null || Volatile.Read(ref _tsPending[idx]) != 0)
                return -1;
            _tsWriteIdx = (idx + 1) % RingSize;
            try
            {
                ctx.End(_tsStart[idx]);
                return idx;
            }
            catch
            {
                return -1;
            }
        }

        void EndTimestampLocked(DxDeviceContext ctx, int idx)
        {
            if (idx < 0 || idx >= RingSize || _tsEnd[idx] == null) return;
            try
            {
                ctx.End(_tsEnd[idx]);
                Volatile.Write(ref _tsPending[idx], 1);
                Interlocked.Increment(ref _tsPendingCount);
            }
            catch { }
        }

        void PollGpuTimestampsLocked(DxDeviceContext immCtx, WeatherConfig cfg)
        {
            bool enforceCutoff = cfg != null && cfg.EnableGpuSafetyCutoff;
            if (!enforceCutoff)
                _gpuBudget.ClearTrip();
            if (_tsPendingCount <= 0 || immCtx == null)
                return;
            long freq = _shared.Timer.GpuFrequencyHz;
            if (freq <= 0)
                return;

            double nowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
            for (int i = 0; i < RingSize; i++)
            {
                if (Volatile.Read(ref _tsPending[i]) == 0 || _tsStart[i] == null || _tsEnd[i] == null)
                    continue;
                long t0, t1;
                if (!immCtx.GetData(_tsStart[i], AsynchronousFlags.DoNotFlush, out t0))
                    continue;
                if (!immCtx.GetData(_tsEnd[i], AsynchronousFlags.DoNotFlush, out t1))
                    continue;
                Volatile.Write(ref _tsPending[i], 0);
                Interlocked.Decrement(ref _tsPendingCount);
                if (t1 < t0) continue;
                double ms = (t1 - t0) * 1000.0 / freq;
                if (ms < 0.0 || ms > 250.0) continue;
                bool wasTripped = _gpuBudget.IsTripped;
                bool tripped = _gpuBudget.RecordAndCheckCutoff((float)ms, nowSec, GpuLimitMs, GpuSustainSec, maxGapSec: 0.5, enforceCutoff: enforceCutoff);
                if (!wasTripped && tripped)
                {
                    RevokeOctaLocked();
                    Log("SAFETY CUTOFF [SkyCloudOcta]: " + _gpuBudget.TripReason);
                }
            }
        }

        void RevokeOctaLocked()
        {
            if (_published)
            {
                _published = false;
                RenderBus.RevokeSharedResource(_owner, SharedResourceKeys.SkyCloudOcta);
            }
        }

        void DisposeGpuResourcesLocked()
        {
            RevokeOctaLocked();
            _gpuReady = false;
            try { if (_octaSrv != null) _octaSrv.Dispose(); } catch { }
            try { if (_octaRtv != null) _octaRtv.Dispose(); } catch { }
            try { if (_octaTex != null) _octaTex.Dispose(); } catch { }
            try { if (_octaCb != null) _octaCb.Dispose(); } catch { }
            try { if (_vs != null) _vs.Dispose(); } catch { }
            try { if (_ps != null) _ps.Dispose(); } catch { }
            _octaSrv = null;
            _octaRtv = null;
            _octaTex = null;
            _octaCb = null;
            _vs = null;
            _ps = null;
            _cachedFarEnvSrv = null;
            _cachedFarEnvGen = -1;
            Array.Clear(_octaBag, 0, _octaBag.Length);
            for (int i = 0; i < RingSize; i++)
            {
                try { if (_tsStart[i] != null) _tsStart[i].Dispose(); } catch { }
                try { if (_tsEnd[i] != null) _tsEnd[i].Dispose(); } catch { }
                _tsStart[i] = null;
                _tsEnd[i] = null;
                Volatile.Write(ref _tsPending[i], 0);
            }
            _tsPendingCount = 0;
            _device = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_registered)
            {
                try { RenderBus.UnregisterPass(_passId); } catch { }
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
}
