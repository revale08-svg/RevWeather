#if !WEATHER_NO_GAME
using System;
using System.Runtime.InteropServices;
using System.Threading;
using RevRenderBus;
using SharpDX;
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
    /// Layer 4d (AfterAtmosphere, Order 5): GPU Aurora Borealis. One fullscreen triangle (Aurora.hlsl) adds
    /// translucent Difference-Clouds HDR curtain emission + subtle sheltered ground bounce into LBuffer,
    /// reading read-only GBuffer0/1/2 (t65/t67/t72), Depth (t66), noise (t80) and GreenBlue ramp (t81).
    /// Registered BEFORE VolumetricCloudPass (Order 10) and unbinds all touched slots in finally so clouds
    /// naturally silhouette in front with zero slot contention.
    /// AuroraPassCB (b10, 208 B) is uploaded on the main Render Thread inside MyRender11.ProcessUpdates()
    /// via SharedGpuResources.ExtraImmediateUpload (zero deferred-context Map/Update calls); the draw
    /// callback skips with zero GPU work whenever the last upload was inactive.
    /// </summary>
    public sealed class AuroraPass : IDisposable
    {
        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        readonly object _resLock = new object();

        bool _registered;
        volatile bool _gpuReady;
        volatile bool _initFailed;
        volatile bool _faulted;
        volatile bool _disposed;
        volatile bool _uploadedActive;
        volatile bool _uploadedForOcta;
        string _initError;
        int _initCount;
        DxDevice _gpuDevice;
        VertexShader _vs;
        PixelShader _ps;
        DxBuffer _auroraCb;
        Texture2D _noiseTex;
        ShaderResourceView _noiseSrv;
        Texture2D _rampTex;
        ShaderResourceView _rampSrv;
        int _lastFullW = 1920;
        int _lastFullH = 1080;
        long _activeDraws;
        long _idleSkips;
        Func<object, SamplerState[]> _trackedSamplerGetter;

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
                    && !_shared.Timer.IsLayerTripped(GpuLayerId.Aurora);
            }
        }

        public double AverageGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetLayerAverageMs(GpuLayerId.Aurora) : 0.0; }
        }

        public double LastGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Aurora).LastMs : 0.0; }
        }

        public double PeakGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Aurora).PeakMs : 0.0; }
        }

        public bool SafetyTripped
        {
            get { return _shared != null && _shared.Timer.IsLayerTripped(GpuLayerId.Aurora); }
        }

        public string SafetyReason
        {
            get
            {
                if (_shared == null || !_shared.Timer.CutoffEnabled) return null;
                var b = _shared.Timer.GetBudget(GpuLayerId.Aurora);
                if (b.IsTripped) return b.TripReason;
                if (_shared.Timer.CombinedBudget.IsTripped) return _shared.Timer.CombinedBudget.TripReason;
                return null;
            }
        }

        public bool GpuReady { get { return _gpuReady && _shared != null && _shared.GpuReady; } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public int InitCount { get { return _initCount; } }
        public bool UploadedActive { get { return _uploadedActive; } }
        public long DrawCount { get { return _activeDraws; } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long IdleSkips { get { return _idleSkips; } }

        public AuroraPass(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".AfterAtmosphere.Aurora";
        }

        internal bool TryGetOctaAuroraInputs(DxDevice expectedDevice, out DxBuffer auroraCb, out ShaderResourceView noiseSrv, out ShaderResourceView rampSrv)
        {
            auroraCb = null;
            noiseSrv = null;
            rampSrv = null;
            if (_disposed || expectedDevice == null)
                return false;
            bool lockTaken = false;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken)
                    return false;
                if (_disposed || !_uploadedForOcta || !_gpuReady || !IsHealthy || !SharedGpuResources.SameDevice(_gpuDevice, expectedDevice))
                    return false;
                if (_auroraCb == null || _auroraCb.IsDisposed || _auroraCb.NativePointer == IntPtr.Zero
                    || _noiseSrv == null || _noiseSrv.IsDisposed || _noiseSrv.NativePointer == IntPtr.Zero
                    || _rampSrv == null || _rampSrv.IsDisposed || _rampSrv.NativePointer == IntPtr.Zero)
                    return false;
                auroraCb = _auroraCb;
                noiseSrv = _noiseSrv;
                rampSrv = _rampSrv;
                return true;
            }
            finally
            {
                if (lockTaken) Monitor.Exit(_resLock);
            }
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
                    stage: RenderStage.AfterAtmosphere,
                    order: 5,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteLBuffer | PassNeeds.RestoreCascadeCbOld,
                    callback: DrawAfterAtmosphere,
                    maxFaults: 3);

                _registered = true;
                Log("AuroraPass registered on RevRenderBus (AfterAtmosphere order 5, hooked=" + RenderBus.IsStageHooked(RenderStage.AfterAtmosphere) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "AuroraPass registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            if (_shared != null)
                _shared.Timer.ResetLayer(GpuLayerId.Aurora);
        }

        public void ResetSession()
        {
            lock (_resLock)
            {
                _uploadedActive = false;
                _uploadedForOcta = false;
            }
        }

        bool EnsureResourcesLocked(DxDevice explicitDevice = null)
        {
            if (_initFailed || _disposed) return false;
            if (!_shared.EnsureInitialized(explicitDevice))
                return false;

            DxDevice dev = explicitDevice ?? _shared.Device ?? (RenderBus.Ready ? RenderBus.GetDevice() : null);
            if (dev == null) return false;
            if (_gpuReady && SharedGpuResources.SameDevice(dev, _gpuDevice))
                return true;

            DisposeGpuResourcesLocked();
            _gpuDevice = dev;

            try
            {
                string err;
                byte[] vsBytes = _shared.CompileShader("Aurora.hlsl", "__vertex_shader", "vs_5_0", out err);
                if (vsBytes == null)
                    throw new Exception("Aurora.hlsl VS compile failed: " + err);

                byte[] psBytes = _shared.CompileShader("Aurora.hlsl", "__pixel_shader", "ps_5_0", out err);
                if (psBytes == null)
                    throw new Exception("Aurora.hlsl PS compile failed: " + err);

                _vs = new VertexShader(dev, vsBytes);
                _ps = new PixelShader(dev, psBytes);

                int cbBytes = ((AuroraPassCbData.CbByteSize + 15) / 16) * 16;
                _auroraCb = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = cbBytes,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });
                byte[] noise = AuroraNoiseGenerator.GenerateRgba512();
                var handle = GCHandle.Alloc(noise, GCHandleType.Pinned);
                try
                {
                    _noiseTex = new Texture2D(dev, new Texture2DDescription
                    {
                        Width = AuroraNoiseGenerator.Size,
                        Height = AuroraNoiseGenerator.Size,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.R8G8B8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Immutable,
                        BindFlags = BindFlags.ShaderResource,
                        CpuAccessFlags = CpuAccessFlags.None,
                    }, new[] { new DataBox(handle.AddrOfPinnedObject(), AuroraNoiseGenerator.Size * 4, noise.Length) });
                }
                finally
                {
                    handle.Free();
                }
                _noiseSrv = new ShaderResourceView(dev, _noiseTex);
                byte[] ramp = AuroraNoiseGenerator.GenerateColorRamp256();
                var rampHandle = GCHandle.Alloc(ramp, GCHandleType.Pinned);
                try
                {
                    _rampTex = new Texture2D(dev, new Texture2DDescription
                    {
                        Width = AuroraNoiseGenerator.RampSize,
                        Height = 1,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.R8G8B8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Immutable,
                        BindFlags = BindFlags.ShaderResource,
                        CpuAccessFlags = CpuAccessFlags.None,
                    }, new[] { new DataBox(rampHandle.AddrOfPinnedObject(), AuroraNoiseGenerator.RampSize * 4, ramp.Length) });
                }
                finally
                {
                    rampHandle.Free();
                }
                _rampSrv = new ShaderResourceView(dev, _rampTex);

                _gpuReady = true;
                _initError = null;
                _initCount++;
                Log("AuroraPass initialized (Aurora.hlsl + AuroraPassCB " + cbBytes + " B)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("AuroraPass shader/buffer init FAILED (layer disabled): " + ex);
                DisposeGpuResourcesLocked();
                return false;
            }
        }

        /// <summary>
        /// Runs exclusively on the main Render Thread inside MyRender11.ProcessUpdates()
        /// via SharedGpuResources.ExtraImmediateUpload.
        /// </summary>
        public void UploadOnImmediate(DxDevice dev, DxDeviceContext immediateCtx, WeatherFrameSnapshot snap, WeatherConfig cfg)
        {
            if (_disposed || dev == null || immediateCtx == null)
                return;

            lock (_resLock)
            {
                bool wantSurface = !_disposed
                    && cfg != null
                    && snap != null
                    && IsHealthy
                    && AuroraCore.ShouldDraw(snap, cfg.EnableAurora, cfg.AuroraOverride, cfg.AuroraLocalPreview, allowSubmerged: false);
                bool wantOcta = wantSurface
                    || (!_disposed
                        && cfg != null
                        && snap != null
                        && IsHealthy
                        && AuroraCore.ShouldDraw(snap, cfg.EnableAurora, cfg.AuroraOverride, cfg.AuroraLocalPreview, allowSubmerged: true));
                if (!wantOcta)
                {
                    _uploadedActive = false;
                    _uploadedForOcta = false;
                    return;
                }

                if (!EnsureResourcesLocked(dev) || _auroraCb == null)
                {
                    _uploadedActive = false;
                    _uploadedForOcta = false;
                    return;
                }

                try
                {
                    TryProbeLBufferSize();
                    AuroraPassCbData cb = AuroraCore.PackCb(snap, cfg.EnableAurora, cfg.AuroraOverride, _lastFullW, _lastFullH,
                        auroraLocalPreview: cfg.AuroraLocalPreview, allowSubmerged: true);
                    var box = immediateCtx.MapSubresource(_auroraCb, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                    try
                    {
                        Utilities.Write(box.DataPointer, ref cb);
                    }
                    finally
                    {
                        immediateCtx.UnmapSubresource(_auroraCb, 0);
                    }
                    _uploadedActive = wantSurface;
                    _uploadedForOcta = true;
                }
                catch (Exception ex)
                {
                    _uploadedActive = false;
                    _uploadedForOcta = false;
                    _faulted = true;
                    _initError = ex.Message;
                    Log("AuroraPass upload fault (layer disabled): " + ex);
                }
            }
        }

        void TryProbeLBufferSize()
        {
            try
            {
                var h = RenderBus.Handles;
                if (h == null) return;
                object gb = h.GetGBufferMain();
                object target = h.GetLiveLBuffer(gb) ?? h.GetLiveDepth(gb);
                int w, hh;
                if (RenderReflectionCache.TryGetResourceSize(h, target, out w, out hh))
                {
                    _lastFullW = w;
                    _lastFullH = hh;
                }
            }
            catch
            {
            }
        }

        void DrawAfterAtmosphere(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            if (_disposed
                || !_uploadedActive
                || !IsHealthy
                || _shared.PendingSnapshot == null
                || cfg == null
                || !cfg.EnableAurora)
            {
                _idleSkips++;
                return;
            }

            if (!_shared.GpuReady || !_shared.HasUploadedOnce || !_gpuReady)
            {
                _idleSkips++;
                return;
            }

            var ctx = sc.DeviceContext;
            if (ctx == null || sc.RenderContext == null || ctx.NativePointer == IntPtr.Zero)
                return;

            var h = RenderBus.Handles;
            if (h == null) return;

            bool lockTaken = false;
            int timerSlot = -1;
            bool boundAny = false;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken)
                    return;

                if (_disposed || !_uploadedActive || !_gpuReady || _auroraCb == null || _vs == null || _ps == null || _noiseSrv == null || _rampSrv == null)
                {
                    _idleSkips++;
                    return;
                }

                DxDevice frameDev = RenderBus.GetDevice();
                DxDevice currentDev = frameDev ?? ctx.Device;
                if (currentDev == null || !SharedGpuResources.SameDevice(currentDev, _gpuDevice))
                {
                    _shared.RequestImmediateSync();
                    return;
                }

                object gb = h.GetGBufferMain();
                object lbuffer = sc.LBuffer ?? h.GetLiveLBuffer(gb);
                object depthStencil = sc.DepthStencil ?? h.GetLiveDepth(gb);
                var depthSrv = h.GetLiveDepthRawSrv(depthStencil);
                if (lbuffer == null || depthSrv == null)
                    return;

                timerSlot = _shared.Timer.Begin(GpuLayerId.Aurora, ctx);
                boundAny = true;

                // Bind ONLY LBuffer RTV (no DSV!) before binding depth SRV t66 to prevent D3D11 SRV/DSV hazard.
                h.SetScreenViewport(sc.RenderContext);
                h.SetRtv(sc.RenderContext, lbuffer);
                h.SetBlendAdditive(sc.RenderContext);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _ps);

                _shared.BindSharedPixelResources(ctx);
                // b10 is shared with CloudPassCB: Aurora (order 5) unbinds it in finally before Clouds (order 10).
                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, _auroraCb);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotAuroraNoise, _noiseSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotAuroraRamp, _rampSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSceneOrGb0, gb != null ? h.GetRawSrv(h.GetGBuffer0(gb)) : null);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotGb1, gb != null ? h.GetRawSrv(h.GetGBuffer1(gb)) : null);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotGb2, gb != null ? h.GetRawSrv(h.GetGBuffer2(gb)) : null);

                // Pre-water linear Z from RevRenderEngine (shared t101, owned by RevRenderBus.Shared: never ReserveSlot).
                ShaderResourceView opaqueDepthSrv = null;
                int depthW, depthH;
                if (RenderBus.SupportsSharedResources
                    && RenderReflectionCache.TryGetResourceSize(h, depthStencil, out depthW, out depthH)
                    && depthW > 0 && depthH > 0)
                {
                    object[] bag = RenderBus.TryAcquireSharedResource(SharedResourceKeys.OpaqueDepthPyramid, RenderBus.CurrentFrameGen);
                    if (bag != null && bag.Length > SharedResourceBag.IdxHeight
                        && bag[SharedResourceBag.IdxDevicePtr] is IntPtr
                        && bag[SharedResourceBag.IdxWidth] is int
                        && bag[SharedResourceBag.IdxHeight] is int)
                    {
                        var srv = bag[SharedResourceBag.IdxSrvObject] as ShaderResourceView;
                        if (srv != null && !srv.IsDisposed
                            && AuroraCore.IsOpaqueDepthBagCompatible(
                                (IntPtr)bag[SharedResourceBag.IdxDevicePtr], currentDev.NativePointer, srv.NativePointer,
                                (int)bag[SharedResourceBag.IdxWidth], (int)bag[SharedResourceBag.IdxHeight], depthW, depthH))
                            opaqueDepthSrv = srv;
                    }
                }
                ctx.PixelShader.SetShaderResource(SharedResourceKeys.SlotOpaqueDepthPyramid, opaqueDepthSrv);

                h.Draw(sc.RenderContext, 3, 0);
                _activeDraws++;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("AuroraPass runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Aurora, ctx, timerSlot);
                // Scoped cleanup (PUL-75): restore only slots this pass touched and replay Keen's tracked PS samplers.
                if (boundAny)
                {
                    try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSceneOrGb0, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotGb1, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotGb2, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotAuroraNoise, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotAuroraRamp, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedResourceKeys.SlotOpaqueDepthPyramid, null); } catch { }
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
                if (lockTaken)
                    Monitor.Exit(_resLock);
            }
        }

        void DisposeGpuResourcesLocked()
        {
            _gpuReady = false;
            _uploadedActive = false;
            _uploadedForOcta = false;
            DisposeObj(ref _noiseSrv);
            DisposeObj(ref _rampSrv);
            DisposeObj(ref _rampTex);
            DisposeObj(ref _noiseTex);
            DisposeObj(ref _auroraCb);
            DisposeObj(ref _vs);
            DisposeObj(ref _ps);
            _gpuDevice = null; // Device belongs to RenderBus; never dispose it (PUL-82).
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
#endif
