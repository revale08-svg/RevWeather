using System;
using RevRenderBus;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using DxDevice = SharpDX.Direct3D11.Device;

namespace Revale.Weather
{
    /// <summary>
    /// Layer 3 (AfterTransparent): Shelter-aware, height-stratified, Mie-scattered
    /// atmospheric fog, approaching storm-wall silhouettes, and lightning scatter pass.
    /// Runs after OIT billboards &amp; shoreline water (before MyToneMapping.Run), reading
    /// SharedGpuResources (b8, b9, t68 RoomMask, t69 RoofHeightmap, t70 MacroLUT, s10/s11)
    /// plus read-only depth (t66) and alpha-blending premultiplied fog into LBuffer.
    /// </summary>
    public sealed class AtmosphericFogPass : IDisposable
    {
        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        PreGlassWeatherSplit _preGlassSplit;

        public PreGlassWeatherSplit PreGlassSplit
        {
            get { return _preGlassSplit; }
            set { _preGlassSplit = value; }
        }

        public void PrewarmShaders()
        {
            if (_shadersReady && !SharedGpuResources.SameDevice(_shared.Device, _shaderDevice))
                DisposeShaders();
            if (_shadersReady)
                return;
            if (CanDrawNow())
            {
                EnsureShaders();
                return;
            }
            if (_shared.GpuReady && !SharedGpuResources.SameDevice(_shared.Device, _warmCacheDevice))
            {
                _warmCacheDevice = _shared.Device;
                if (_shared.HasCachedShader("AtmosphericFog.hlsl", "__vertex_shader", "vs_5_0")
                    && _shared.HasCachedShader("AtmosphericFog.hlsl", "__pixel_shader", "ps_5_0"))
                {
                    EnsureShaders();
                }
            }
        }

        bool _registered;
        bool _shadersReady;
        DxDevice _warmCacheDevice;
        bool _initFailed;
        bool _faulted;
        string _initError;
        DxDevice _shaderDevice;
        VertexShader _vs;
        PixelShader _ps;

        long _activeDraws;
        long _idleSkips;

        public bool IsHealthy
        {
            get
            {
                return _registered
                    && !_initFailed
                    && !_faulted
                    && _shared != null
                    && !_shared.InitFailed
                    && !_shared.Timer.IsLayerTripped(GpuLayerId.Fog);
            }
        }

        public double AverageGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetLayerAverageMs(GpuLayerId.Fog) : 0.0; }
        }

        public double LastGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Fog).LastMs : 0.0; }
        }

        public double PeakGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Fog).PeakMs : 0.0; }
        }

        public bool SafetyTripped
        {
            get { return _shared != null && _shared.Timer.IsLayerTripped(GpuLayerId.Fog); }
        }

        public string SafetyReason
        {
            get
            {
                if (_shared == null || !_shared.Timer.CutoffEnabled) return null;
                var b = _shared.Timer.GetBudget(GpuLayerId.Fog);
                if (b.IsTripped) return b.TripReason;
                if (_shared.Timer.CombinedBudget.IsTripped) return _shared.Timer.CombinedBudget.TripReason;
                return null;
            }
        }

        public bool GpuReady { get { return _shadersReady && _shared != null && _shared.GpuReady; } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long DrawCount { get { return _activeDraws; } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long IdleSkips { get { return _idleSkips; } }

        public AtmosphericFogPass(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".AfterTransparent.AtmosphericFog";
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
                    id: _passId,
                    owner: _owner,
                    stage: RenderStage.AfterTransparent,
                    order: 10,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteLBuffer,
                    callback: DrawAfterTransparent,
                    maxFaults: 3);

                _registered = true;
                Log("AtmosphericFogPass registered on RevRenderBus (AfterTransparent hooked=" + RenderBus.IsStageHooked(RenderStage.AfterTransparent) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "AtmosphericFogPass registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            if (_shared != null)
                _shared.Timer.ResetLayer(GpuLayerId.Fog);
        }

        bool EnsureShaders()
        {
            if (_initFailed) return false;
            if (!_shared.GpuReady)
                return false;

            DxDevice dev = _shared.Device;
            if (dev == null) return false;
            if (_shadersReady && SharedGpuResources.SameDevice(dev, _shaderDevice))
                return true;

            DisposeShaders();
            _shaderDevice = dev;

            try
            {
                string err;
                // RenderBus.CompileShader routes through MyShaderCompiler (__vertex_shader / __pixel_shader),
                // which delegate directly to vs_main / ps_main in AtmosphericFog.hlsl.
                byte[] vsBytes = _shared.CompileShader("AtmosphericFog.hlsl", "__vertex_shader", "vs_5_0", out err);
                if (vsBytes == null)
                    throw new Exception("AtmosphericFog.hlsl VS compile failed: " + err);

                byte[] psBytes = _shared.CompileShader("AtmosphericFog.hlsl", "__pixel_shader", "ps_5_0", out err);
                if (psBytes == null)
                    throw new Exception("AtmosphericFog.hlsl PS compile failed: " + err);

                _vs = new VertexShader(dev, vsBytes);
                _ps = new PixelShader(dev, psBytes);
                _shadersReady = true;
                _initError = null;
                Log("AtmosphericFogPass shaders compiled (AtmosphericFog.hlsl)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("AtmosphericFogPass shader init FAILED (layer disabled): " + ex);
                DisposeShaders();
                return false;
            }
        }

        public bool CanDrawNow(bool requirePrewarmedShaders = false)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;

            // Pillar 3: enable daytime clear-sky Rayleigh aerial perspective & marine horizon veil inside planetary
            // atmospheres without altering WeatherFrameSnapshot.FogDensity / HasActiveFog contracts.
            bool clearAerialReady = snap != null
                && cfg != null
                && snap.HasPlanet
                && (snap.PlanetAtmoRadius - snap.PlanetRefRadius) > 1000.0
                && snap.CamAltRel < (snap.PlanetAtmoRadius - snap.PlanetRefRadius) * 0.92
                && (snap.PlanetUp.X * snap.SunDirection.X + snap.PlanetUp.Y * snap.SunDirection.Y + snap.PlanetUp.Z * snap.SunDirection.Z) > -0.04f
                && cfg.FogDensityScale > 1e-4f;

            bool fogScaledOff = snap != null
                && cfg != null
                && !clearAerialReady
                && snap.FogDensity * cfg.FogDensityScale <= 1e-5f
                && snap.StormSphereCount == 0
                && snap.DebugMode != DebugOverlayMode.Fog;

            if (cfg == null
                || !cfg.EnableFog
                || snap == null
                || !snap.HasPlanet
                || snap.SkipWhenSubmerged
                || (!snap.HasActiveFog && !clearAerialReady && snap.DebugMode != DebugOverlayMode.Fog)
                || fogScaledOff
                || !IsHealthy)
            {
                return false;
            }

            if (!_shared.GpuReady || !_shared.HasUploadedOnce)
                return false;

            if (requirePrewarmedShaders && (!_shadersReady || !SharedGpuResources.SameDevice(_shared.Device, _shaderDevice)))
                return false;

            return true;
        }

        void DrawAfterTransparent(StageContext sc)
        {
            if (_preGlassSplit != null && _preGlassSplit.ConsumeFogRanBeforeGlass())
                return;

            DrawIntoCurrentLBuffer(sc);
        }

        public bool DrawIntoCurrentLBuffer(StageContext sc)
        {
            if (!CanDrawNow(requirePrewarmedShaders: false))
            {
                _idleSkips++;
                return false;
            }

            var ctx = sc.DeviceContext;
            if (ctx == null || sc.RenderContext == null || ctx.NativePointer == IntPtr.Zero)
                return false;

            DxDevice frameDev = RenderBus.GetDevice();
            bool sameDev;
            if (frameDev != null)
            {
                sameDev = SharedGpuResources.SameDevice(frameDev, _shared.Device);
            }
            else
            {
                DxDevice devWrapper = ctx.Device;
                sameDev = devWrapper != null && SharedGpuResources.SameDevice(devWrapper, _shared.Device);
            }
            if (!sameDev)
            {
                _shared.RequestImmediateSync();
                return false;
            }
            DxDevice shadowDev = frameDev ?? _shared.Device;

            if (!EnsureShaders())
                return false;

            var h = RenderBus.Handles;
            if (h == null) return false;

            object gb = h.GetGBufferMain();
            object lbuffer = sc.LBuffer ?? h.GetLiveLBuffer(gb);
            object depthStencil = sc.DepthStencil ?? h.GetLiveDepth(gb);
            var depthSrv = h.GetLiveDepthRawSrv(depthStencil);
            if (lbuffer == null || depthSrv == null)
                return false;

            int timerSlot = -1;
            bool drew = false;
            bool boundAny = false;
            try
            {
                timerSlot = _shared.Timer.Begin(GpuLayerId.Fog, ctx);
                boundAny = true;

                // Bind ONLY LBuffer RTV (no DSV!) before binding depth SRV t66 to prevent D3D11 SRV/DSV hazard.
                h.SetScreenViewport(sc.RenderContext);
                h.SetRtv(sc.RenderContext, lbuffer);
                h.SetBlendAlphaPremult(sc.RenderContext);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _ps);

                _shared.BindSharedPixelResources(ctx);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                WeatherFrameSnapshot fogSnap = _shared.PendingSnapshot;
                _shared.BindWaterSurfaceMap(ctx, shadowDev, RenderBus.CurrentFrameGen, fogSnap != null ? fogSnap.PlanetEntityId : 0L);
                ShaderResourceView shadow;
                SharpDX.Direct3D11.Buffer shadowMeta;
                bool hasShadow = _shared.TryGetCloudShadowBinding(shadowDev, RenderBus.CurrentFrameGen, out shadow, out shadowMeta);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudShadowCascade,
                    hasShadow ? shadow : _shared.WhiteShadowFallbackSrv);
                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, hasShadow ? shadowMeta : _shared.DisabledCloudShadowMetaCb);

                h.Draw(sc.RenderContext, 3, 0);
                _activeDraws++;
                drew = true;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("AtmosphericFogPass runtime fault (layer disabled): " + ex);
            }
            finally
            {
                try { if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Fog, ctx, timerSlot); } catch { }
                // Scoped cleanup (PUL-75): exactly the slots this pass binds (t66, cloud shadow, shared set); tracked s10/s11 replayed.
                if (boundAny)
                {
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudShadowCascade, null); } catch { }
                    try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, null); } catch { }
                    try { _shared.UnbindWaterSurfaceMap(ctx); } catch { }
                    try { h.SetRtvNull(sc.RenderContext); } catch { }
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
                    SamplerState[] tracked = RenderReflectionCache.ReadTrackedPixelSamplers(ref _trackedSamplerGetter, h.GetPs, sc.RenderContext);
                    try { _shared.UnbindSharedPixelResources(ctx, tracked); } catch { }
                }
            }
            return drew;
        }

        Func<object, SamplerState[]> _trackedSamplerGetter;

        void DisposeShaders()
        {
            _shadersReady = false;
            try { if (_vs != null) _vs.Dispose(); } catch { }
            try { if (_ps != null) _ps.Dispose(); } catch { }
            _vs = null;
            _ps = null;
            _shaderDevice = null;
            _warmCacheDevice = null;
        }

        public void Dispose()
        {
            if (_registered)
            {
                try { RenderBus.UnregisterPass(_passId); } catch { }
                _registered = false;
            }
            DisposeShaders();
        }

        void Log(string msg)
        {
            if (_log != null) _log(msg);
        }
    }
}
