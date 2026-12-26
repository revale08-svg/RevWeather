using System;
using System.Runtime.InteropServices;
using RevRenderBus;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;

namespace Revale.Weather
{
    /// <summary>
    /// Layer 1 (BeforeLighting): Deferred G-Buffer weather surface coating pass
    /// (wetness, puddles, rain ripples, 16-direction downhill wall streaks, snow, Mars dust, volcanic ash, shoreline wet band).
    /// Consumes SharedGpuResources (b8, RoomMask t68, RoofHeightmap t69, LUTs t70/t71/t73, s10/s11).
    ///
    /// Path A (HasActiveCoating): full 3-copy MRT pass; when the terrain stencil tagger is live the stencil SRV is bound on PS t84
    /// (always unbound in finally) so the shoreline wet band is restricted to terrain.
    /// Path B (clear day, HasVisibleShoreCoating): bandwidth-lean shore-only pass - GB2-only copy, GB1 read live, hardware stencil
    /// test (0x20) on the read-only DSV, multiplicative RGB blend into GB0 and green-only gloss write into GB2.
    /// Publishes "RevaleWeather/ShoreCoatState" so Tidewright can drop its legacy swash wetness only while this pass really ran.
    /// </summary>
    public sealed class SurfaceCoatingPass : IDisposable
    {
        /// <summary>PS slot of the live depth-buffer stencil SRV (X24_TYPELESS_G8_UINT view).</summary>
        public const int SlotStencil = 84;

        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;

        bool _registered;
        bool _shadersReady;
        bool _initFailed;
        bool _faulted;
        bool _shoreShaderFailed;
        string _initError;
        DxDevice _shaderDevice;
        VertexShader _vs;
        PixelShader _ps;
        PixelShader _psShore;
        PixelShader _psImprintOnly;
        bool _imprintShaderFailed;
        DxBuffer _disabledImprintCb;

        /// <summary>BT-3 toroidal atlas bindings for fused Path A and clear-day Path C (optional).</summary>
        public ImprintAtlasPass ImprintAtlas { get; set; }

        long _activeDraws;
        long _shoreDraws;
        long _idleSkips;

        // ShoreCoatState publisher (ScalarDataOnly, preallocated: 0 B/frame)
        readonly float[] _shoreMeta = new float[OceanShoreState.ShoreCoatMetaLength];
        readonly object[] _shoreBag;
        bool _shorePublished;
        readonly RenderTargetView[] _shoreRtvs = new RenderTargetView[2];

        public bool IsHealthy
        {
            get
            {
                return _registered
                    && !_initFailed
                    && !_faulted
                    && (_shared == null || (!_shared.InitFailed && !_shared.Timer.IsLayerTripped(GpuLayerId.Coating)));
            }
        }

        public double AverageGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetLayerAverageMs(GpuLayerId.Coating) : 0.0; }
        }

        public double LastGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Coating).LastMs : 0.0; }
        }

        public double PeakGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Coating).PeakMs : 0.0; }
        }

        public bool SafetyTripped
        {
            get { return _shared != null && _shared.Timer.IsLayerTripped(GpuLayerId.Coating); }
        }

        public string SafetyReason
        {
            get
            {
                if (_shared == null || !_shared.Timer.CutoffEnabled) return null;
                var b = _shared.Timer.GetBudget(GpuLayerId.Coating);
                if (b.IsTripped) return b.TripReason;
                if (_shared.Timer.CombinedBudget.IsTripped) return _shared.Timer.CombinedBudget.TripReason;
                return null;
            }
        }

        public bool GpuReady { get { return _shadersReady && _shared != null && _shared.GpuReady; } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long ShoreOnlyDraws { get { return _shoreDraws; } }
        public long IdleSkips { get { return _idleSkips; } }
        public bool ShoreCoatPublished { get { return _shorePublished; } }

        public string ShoreStatus
        {
            get
            {
                return "published=" + _shorePublished + " shoreOnlyDraws=" + _shoreDraws
                    + (_shoreShaderFailed ? " (ShoreOnlyPS compile failed)" : string.Empty)
                    + (_imprintShaderFailed ? " (ImprintOnlyPS compile failed)" : string.Empty);
            }
        }

        public SurfaceCoatingPass(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".BeforeLighting.SurfaceCoating";
            _shoreBag = SharedResourceBag.Create(_owner, SharedResourceKind.ScalarDataOnly, IntPtr.Zero, IntPtr.Zero, null,
                0, 0, 0, 0, 0, 0, 0, 0, _shoreMeta);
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
                    stage: RenderStage.BeforeLighting,
                    order: 100,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteGBuffer,
                    callback: DrawBeforeLighting,
                    maxFaults: 3);

                _registered = true;
                Log("SurfaceCoatingPass registered on RevRenderBus (BeforeLighting hooked=" + RenderBus.IsStageHooked(RenderStage.BeforeLighting) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "SurfaceCoatingPass registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            if (_shared != null)
                _shared.Timer.ResetLayer(GpuLayerId.Coating);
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
                byte[] vsBytes = _shared.CompileShader("WeatherCoat.hlsl", "__vertex_shader", "vs_5_0", out err);
                if (vsBytes == null)
                    throw new Exception("WeatherCoat.hlsl VS compile failed: " + err);

                byte[] psBytes = _shared.CompileShader("WeatherCoat.hlsl", "__pixel_shader", "ps_5_0", out err);
                if (psBytes == null)
                    throw new Exception("WeatherCoat.hlsl PS compile failed: " + err);

                _vs = new VertexShader(dev, vsBytes);
                _ps = new PixelShader(dev, psBytes);

                // The shore-only entry is optional: a compile failure disables only the clear-day path.
                _shoreShaderFailed = false;
                byte[] shoreBytes = _shared.CompileShader("WeatherCoat.hlsl", "ShoreOnlyPS", "ps_5_0", out err);
                if (shoreBytes != null)
                {
                    _psShore = new PixelShader(dev, shoreBytes);
                }
                else
                {
                    _shoreShaderFailed = true;
                    Log("SurfaceCoatingPass ShoreOnlyPS compile FAILED (clear-day shore path disabled): " + err);
                }

                _imprintShaderFailed = false;
                byte[] imprintBytes = _shared.CompileShader("WeatherCoat.hlsl", "ImprintOnlyPS", "ps_5_0", out err);
                if (imprintBytes != null)
                    _psImprintOnly = new PixelShader(dev, imprintBytes);
                else
                {
                    _imprintShaderFailed = true;
                    Log("SurfaceCoatingPass ImprintOnlyPS compile FAILED (clear-day imprint path disabled): " + err);
                }

                EnsureGpuResources(dev);

                _shadersReady = true;
                _initError = null;
                Log("SurfaceCoatingPass shaders compiled (WeatherCoat.hlsl)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("SurfaceCoatingPass shader init FAILED (layer disabled): " + ex);
                DisposeShaders();
                return false;
            }
        }

        Func<object, SamplerState[]> _trackedSamplerGetter;
        readonly SubmergedCoatingGate _submergedGate = new SubmergedCoatingGate();

        void EnsureGpuResources(DxDevice device)
        {
            if (device == null || _disabledImprintCb != null)
                return;
            var zero = new ImprintAtlasCbData();
            _disabledImprintCb = DxBuffer.Create(device, BindFlags.ConstantBuffer, ref zero);
        }

        void DisposeGpuResources()
        {
            if (_disabledImprintCb != null)
            {
                try { _disabledImprintCb.Dispose(); } catch { }
                _disabledImprintCb = null;
            }
        }

        void PublishShoreCoat()
        {
            _shoreMeta[0] = 1f;
            _shoreMeta[1] = 1f;
            if (RenderBus.PublishSharedResource(_owner, OceanShoreState.ShoreCoatKey, _shoreBag))
                _shorePublished = true;
        }

        /// <summary>Withdraws ShoreCoatState so Tidewright restores its full standalone swash wetness.</summary>
        void RevokeShoreCoat()
        {
            if (!_shorePublished) return;
            _shorePublished = false;
            _shoreMeta[0] = 0f;
            try { RenderBus.RevokeSharedResource(_owner, OceanShoreState.ShoreCoatKey); } catch { }
        }

        void Skip()
        {
            _idleSkips++;
            RevokeShoreCoat();
        }

        void DrawBeforeLighting(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;

            if (cfg == null || (!cfg.EnableCoating && !cfg.EnableImprints) || snap == null || !IsHealthy)
            {
                Skip();
                return;
            }

            var h = RenderBus.Handles;
            if (h != null && sc.DepthStencil != null)
                TerrainStencilTagHooks.NoteDepthStencil(h, sc.DepthStencil);
            bool stencilActive = TerrainStencilTagHooks.IsStencilTagActive;

            // Independent decision: full-weather pass when anything is actively coating, else clear-day imprint-only or shore-only.
            bool full = cfg.EnableCoating && snap.HasActiveCoating;
            ShaderResourceView impData = null;
            ShaderResourceView impAlt = null;
            DxBuffer impCb = null;
            bool imprintsReady = cfg.EnableImprints
                && ImprintAtlas != null
                && ImprintAtlas.TryGetDrawBindings(out impData, out impAlt, out impCb);
            bool wantImprintOnly = snap.HasPlanet && !snap.SkipWhenSubmerged && imprintsReady && !_imprintShaderFailed;
            bool hasWaterMap = snap.HasPlanet
                && _shared.HasValidWaterSurfaceMap(RenderBus.GetDevice() ?? _shared.Device, RenderBus.CurrentFrameGen, snap.PlanetEntityId);
            bool shoreOnly = !full && !wantImprintOnly
                && CoatingPassPolicy.ShouldRunShoreOnly(cfg.EnableCoating, snap, stencilActive, _submergedGate, hasWaterMap);
            if (!full && !wantImprintOnly && !shoreOnly)
            {
                Skip();
                return;
            }

            if (!_shared.GpuReady || !_shared.HasUploadedOnce)
            {
                Skip();
                return;
            }

            if (full && !CoatingPassPolicy.ShouldRun(cfg.EnableCoating, snap, _submergedGate))
            {
                Skip();
                return;
            }

            if (sc.DeviceContext == null || sc.DepthStencil == null || sc.RenderContext == null || h == null)
            {
                Skip();
                return;
            }

            if (!EnsureShaders())
            {
                Skip();
                return;
            }

            _shared.SyncRenderCamera(sc.DeviceContext);

            bool shoreWithStencil = cfg.EnableCoating && stencilActive && snap.DebugMode == DebugOverlayMode.Off
                && snap.HasPlanet && (snap.PlanetSeaRadius > OceanShoreState.MinSeaRadiusM || hasWaterMap);
            bool ran;
            if (full)
                ran = DrawFullWeather(sc, h, snap, shoreWithStencil, impData, impAlt, impCb);
            else if (wantImprintOnly && _psImprintOnly != null)
                ran = DrawImprintOnly(sc, h, snap, shoreWithStencil, impData, impAlt, impCb);
            else if (CoatingPassPolicy.ShouldRunShoreOnly(cfg.EnableCoating, snap, stencilActive, _submergedGate, hasWaterMap))
                ran = DrawShoreOnly(sc, h, snap);
            else
                ran = false;
            if (ran) PublishShoreCoat();
            else RevokeShoreCoat();
        }

        /// <summary>Path A. Returns true when the shoreline wet band was evaluated with a live stencil tag this frame.</summary>
        bool DrawFullWeather(StageContext sc, Render11Handles h, WeatherFrameSnapshot snap, bool shoreWithStencil, ShaderResourceView impData, ShaderResourceView impAlt, DxBuffer impCb)
        {
            var ctx = sc.DeviceContext;
            object gb = h.GetGBufferMain();
            object gb0 = h.GetGBuffer0(gb);
            object gb1 = h.GetGBuffer1(gb);
            object gb2 = h.GetGBuffer2(gb);
            var rtvs = h.GetGBufferRtvs(gb);
            var depthSrv = h.GetLiveDepthRawSrv(sc.DepthStencil);
            if (gb0 == null || gb1 == null || gb2 == null || rtvs == null || rtvs.Length < 3 || depthSrv == null)
                return false;

            bool imprintStencilActive = snap != null && snap.HasPlanet && !snap.SkipWhenSubmerged
                && TerrainStencilTagHooks.IsStencilTagActive && impData != null;
            ShaderResourceView stencilSrv = null;
            if (shoreWithStencil || imprintStencilActive)
                stencilSrv = h.GetRawSrv(TerrainStencilTagHooks.GetSrvStencil(sc.DepthStencil));
            bool shoreEval = shoreWithStencil && stencilSrv != null;
            bool stencilBind = stencilSrv != null && (shoreWithStencil || (imprintStencilActive && impData != null));
            DxBuffer imprintCbBind = impCb ?? _disabledImprintCb;

            object copy0 = null, copy1 = null, copy2 = null;
            int timerSlot = -1;
            bool boundAny = false;
            bool stencilBound = false;
            bool imprintBound = false;
            bool drew = false;
            try
            {
                copy0 = h.BorrowRtvCopy(sc.RenderContext, gb0, Format.R8G8B8A8_UNorm_SRgb, "RevWeather.Coat.GB0");
                copy1 = h.BorrowRtvCopy(sc.RenderContext, gb1, Format.R10G10B10A2_UNorm, "RevWeather.Coat.GB1");
                copy2 = h.BorrowRtvCopy(sc.RenderContext, gb2, Format.R8G8B8A8_UNorm, "RevWeather.Coat.GB2");
                var srv0 = h.GetRawSrv(copy0);
                var srv1 = h.GetRawSrv(copy1);
                var srv2 = h.GetRawSrv(copy2);
                if (srv0 == null || srv1 == null || srv2 == null)
                    return false;

                timerSlot = _shared.Timer.Begin(GpuLayerId.Coating, ctx);

                boundAny = true;
                h.SetScreenViewport(sc.RenderContext);
                h.SetRtvs(sc.RenderContext, rtvs);
                if (h.SetBlendState != null)
                    h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _ps);

                _shared.BindSharedPixelResources(ctx);
                _shared.BindWaterSurfaceMap(ctx, RenderBus.GetDevice() ?? _shared.Device, RenderBus.CurrentFrameGen, snap != null ? snap.PlanetEntityId : 0L);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotSceneOrGb0, srv0);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, srv1);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb2, srv2);
                if (stencilBind)
                {
                    ctx.PixelShader.SetShaderResource(SlotStencil, stencilSrv);
                    stencilBound = true;
                }

                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotImprintCb, imprintCbBind);
                if (impData != null && impAlt != null)
                {
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotImprintData, impData);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotImprintAlt, impAlt);
                    imprintBound = true;
                }

                h.Draw(sc.RenderContext, 3, 0);
                _activeDraws++;
                drew = shoreEval;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                drew = false;
                Log("SurfaceCoatingPass runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Coating, ctx, timerSlot);
                if (boundAny)
                {
                    // Scoped cleanup (PUL-75): clear exactly the slots this pass binds (shared set + t65/t66/t67/t72/t84), then
                    // replay Keen's tracked s10/s11. Returning before binding anything never touches render state.
                    try { h.SetRtvNull(sc.RenderContext); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotSceneOrGb0, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb2, null); } catch { }
                    if (stencilBound) try { ctx.PixelShader.SetShaderResource(SlotStencil, null); } catch { }
                    try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotImprintCb, null); } catch { }
                    if (imprintBound)
                    {
                        try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotImprintData, null); } catch { }
                        try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotImprintAlt, null); } catch { }
                    }
                    try { _shared.UnbindWaterSurfaceMap(ctx); } catch { }
                    SamplerState[] tracked = RenderReflectionCache.ReadTrackedPixelSamplers(ref _trackedSamplerGetter, h.GetPs, sc.RenderContext);
                    try { _shared.UnbindSharedPixelResources(ctx, tracked); } catch { }
                }
                if (copy0 != null) try { h.ReleaseBorrowed(copy0); } catch { }
                if (copy1 != null) try { h.ReleaseBorrowed(copy1); } catch { }
                if (copy2 != null) try { h.ReleaseBorrowed(copy2); } catch { }
            }
            return drew;
        }

        /// <summary>Path C (clear day, imprints only). Returns true when shoreline wetness was evaluated with stencil this frame.</summary>
        bool DrawImprintOnly(StageContext sc, Render11Handles h, WeatherFrameSnapshot snap, bool shoreWithStencil, ShaderResourceView impData, ShaderResourceView impAlt, DxBuffer impCb)
        {
            if (impData == null || impAlt == null || impCb == null)
                return false;

            var ctx = sc.DeviceContext;
            object gb = h.GetGBufferMain();
            object gb0 = h.GetGBuffer0(gb);
            object gb1 = h.GetGBuffer1(gb);
            object gb2 = h.GetGBuffer2(gb);
            var rtvs = h.GetGBufferRtvs(gb);
            var depthSrv = h.GetLiveDepthRawSrv(sc.DepthStencil);
            if (gb0 == null || gb1 == null || gb2 == null || rtvs == null || rtvs.Length < 3 || depthSrv == null)
                return false;

            bool imprintStencilActive = snap != null && snap.HasPlanet && !snap.SkipWhenSubmerged
                && TerrainStencilTagHooks.IsStencilTagActive && impData != null;
            ShaderResourceView stencilSrv = null;
            if (shoreWithStencil || imprintStencilActive)
                stencilSrv = h.GetRawSrv(TerrainStencilTagHooks.GetSrvStencil(sc.DepthStencil));
            bool shoreEval = shoreWithStencil && stencilSrv != null;
            bool stencilBind = stencilSrv != null && (shoreWithStencil || (imprintStencilActive && impData != null));

            object copy0 = null, copy1 = null, copy2 = null;
            int timerSlot = -1;
            bool boundAny = false;
            bool stencilBound = false;
            bool drew = false;
            try
            {
                copy0 = h.BorrowRtvCopy(sc.RenderContext, gb0, Format.R8G8B8A8_UNorm_SRgb, "RevWeather.Imprint.GB0");
                copy1 = h.BorrowRtvCopy(sc.RenderContext, gb1, Format.R10G10B10A2_UNorm, "RevWeather.Imprint.GB1");
                copy2 = h.BorrowRtvCopy(sc.RenderContext, gb2, Format.R8G8B8A8_UNorm, "RevWeather.Imprint.GB2");
                var srv0 = h.GetRawSrv(copy0);
                var srv1 = h.GetRawSrv(copy1);
                var srv2 = h.GetRawSrv(copy2);
                if (srv0 == null || srv1 == null || srv2 == null)
                    return false;

                timerSlot = _shared.Timer.Begin(GpuLayerId.Imprints, ctx);

                boundAny = true;
                h.SetScreenViewport(sc.RenderContext);
                h.SetRtvs(sc.RenderContext, rtvs);
                if (h.SetBlendState != null)
                    h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _psImprintOnly);

                _shared.BindSharedPixelResources(ctx);
                _shared.BindWaterSurfaceMap(ctx, RenderBus.GetDevice() ?? _shared.Device, RenderBus.CurrentFrameGen, snap != null ? snap.PlanetEntityId : 0L);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotSceneOrGb0, srv0);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, srv1);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb2, srv2);
                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotImprintCb, impCb);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotImprintData, impData);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotImprintAlt, impAlt);
                if (stencilBind)
                {
                    ctx.PixelShader.SetShaderResource(SlotStencil, stencilSrv);
                    stencilBound = true;
                }

                h.Draw(sc.RenderContext, 3, 0);
                _activeDraws++;
                drew = shoreEval;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                drew = false;
                Log("SurfaceCoatingPass imprint-only runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Imprints, ctx, timerSlot);
                if (boundAny)
                {
                    try { h.SetRtvNull(sc.RenderContext); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotSceneOrGb0, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb2, null); } catch { }
                    if (stencilBound) try { ctx.PixelShader.SetShaderResource(SlotStencil, null); } catch { }
                    try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotImprintCb, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotImprintData, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotImprintAlt, null); } catch { }
                    try { _shared.UnbindWaterSurfaceMap(ctx); } catch { }
                    SamplerState[] tracked = RenderReflectionCache.ReadTrackedPixelSamplers(ref _trackedSamplerGetter, h.GetPs, sc.RenderContext);
                    try { _shared.UnbindSharedPixelResources(ctx, tracked); } catch { }
                }
                if (copy0 != null) try { h.ReleaseBorrowed(copy0); } catch { }
                if (copy1 != null) try { h.ReleaseBorrowed(copy1); } catch { }
                if (copy2 != null) try { h.ReleaseBorrowed(copy2); } catch { }
            }
            return drew;
        }

        /// <summary>
        /// Path B (clear day). Fail-closed: needs the live tagger, the read-only DSV, both Keen-managed states and live GB1.
        /// Copies ONLY GB2 (0 GB0 / 0 GB1 copies); the copy and the draw are measured together.
        /// </summary>
        bool DrawShoreOnly(StageContext sc, Render11Handles h, WeatherFrameSnapshot snap)
        {
            if (_psShore == null || !TerrainStencilTagHooks.IsStencilTagActive || !TerrainStencilTagHooks.BindingReady)
                return false;

            object stencilTest = TerrainStencilTagHooks.ShoreStencilTestState;
            object blend = TerrainStencilTagHooks.ShoreBlendState;
            object dsvRo = TerrainStencilTagHooks.GetDsvRo(sc.DepthStencil);
            object gb = h.GetGBufferMain();
            object gb1 = h.GetGBuffer1(gb);
            object gb2 = h.GetGBuffer2(gb);
            var rtvs = h.GetGBufferRtvs(gb);
            var depthSrv = h.GetLiveDepthRawSrv(sc.DepthStencil);
            var gb1Srv = h.GetRawSrv(gb1);
            if (stencilTest == null || blend == null || dsvRo == null || gb1 == null || gb2 == null || rtvs == null || rtvs.Length < 3
                || rtvs[0] == null || rtvs[2] == null || depthSrv == null || gb1Srv == null)
                return false;

            var ctx = sc.DeviceContext;
            object copy2 = null;
            int timerSlot = -1;
            bool boundAny = false;
            bool drew = false;
            try
            {
                // GpuTimer BEFORE the GB2 copy so copy + draw are measured together.
                timerSlot = _shared.Timer.Begin(GpuLayerId.Coating, ctx);
                copy2 = h.BorrowRtvCopy(sc.RenderContext, gb2, Format.R8G8B8A8_UNorm, "RevWeather.Coat.GB2");
                var srv2 = h.GetRawSrv(copy2);
                if (srv2 == null)
                    return false;

                boundAny = true;
                h.SetRtvNull(sc.RenderContext);
                _shoreRtvs[0] = rtvs[0];
                _shoreRtvs[1] = rtvs[2];
                TerrainStencilTagHooks.SetRtvsWithDsv(sc.RenderContext, dsvRo, _shoreRtvs);
                h.SetScreenViewport(sc.RenderContext);
                TerrainStencilTagHooks.SetBlend(sc.RenderContext, blend);
                TerrainStencilTagHooks.SetDepthStencil(sc.RenderContext, stencilTest, TerrainStencilTagHooks.VoxelStencilRef);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _psShore);

                _shared.BindSharedPixelResources(ctx);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, gb1Srv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb2, srv2);
                _shared.BindWaterSurfaceMap(ctx, RenderBus.GetDevice() ?? _shared.Device, RenderBus.CurrentFrameGen, snap != null ? snap.PlanetEntityId : 0L);

                h.Draw(sc.RenderContext, 3, 0);
                _shoreDraws++;
                drew = true;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                drew = false;
                Log("SurfaceCoatingPass shore-only runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Coating, ctx, timerSlot);
                if (boundAny)
                {
                    try { h.SetRtvNull(sc.RenderContext); } catch { }
                    try { if (h.SetBlendState != null) h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs); } catch { }
                    try { h.SetDepthIgnore(sc.RenderContext); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb2, null); } catch { }
                    try { _shared.UnbindWaterSurfaceMap(ctx); } catch { }
                    SamplerState[] tracked = RenderReflectionCache.ReadTrackedPixelSamplers(ref _trackedSamplerGetter, h.GetPs, sc.RenderContext);
                    try { _shared.UnbindSharedPixelResources(ctx, tracked); } catch { }
                }
                _shoreRtvs[0] = null;
                _shoreRtvs[1] = null;
                if (copy2 != null) try { h.ReleaseBorrowed(copy2); } catch { }
            }
            return drew;
        }

        void DisposeShaders()
        {
            DisposeGpuResources();
            _shadersReady = false;
            try { if (_vs != null) _vs.Dispose(); } catch { }
            try { if (_ps != null) _ps.Dispose(); } catch { }
            try { if (_psShore != null) _psShore.Dispose(); } catch { }
            try { if (_psImprintOnly != null) _psImprintOnly.Dispose(); } catch { }
            _vs = null;
            _ps = null;
            _psShore = null;
            _psImprintOnly = null;
            _shaderDevice = null;
        }

        public void Dispose()
        {
            RevokeShoreCoat();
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
