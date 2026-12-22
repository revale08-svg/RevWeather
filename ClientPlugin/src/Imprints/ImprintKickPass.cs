#if !WEATHER_NO_GAME
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using RevRenderBus;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.Weather
{
    /// <summary>
    /// BT-3 GPU ground-kick replacement (AfterTransparent order 22). Instanced billboards into LBuffer with weather-lit translucency.
    /// </summary>
    public sealed class ImprintKickPass : IDisposable
    {
        const GpuLayerId KickDustLayer = GpuLayerId.KickDust;

        readonly SharedGpuResources _shared;
        readonly ImprintAtlasPass _atlasPass;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        readonly object _publishLock = new object();
        readonly object _resLock = new object();
        readonly KickParticleGpu[] _pendingParticles = new KickParticleGpu[KickDustSim.MaxParticles];
        readonly KickParticleGpu[] _uploadScratch = new KickParticleGpu[KickDustSim.MaxParticles];

        bool _registered;
        volatile bool _gpuReady;
        volatile bool _initFailed;
        volatile bool _faulted;
        volatile bool _disposed;
        string _initError;
        DxDevice _gpuDevice;

        VertexShader _vs;
        PixelShader _ps;
        DxBuffer _particleBuf;
        ShaderResourceView _particleSrv;
        DxBuffer _passCb;

        int _pendingCount;
        int _gpuUploadedCount;
        float _uploadedIntensity;
        float _uploadedTime;
        QualityPreset _uploadedQuality;

        long _activeDraws;
        long _idleSkips;
        Func<object, SamplerState[]> _trackedSamplerGetter;
        Func<object, SamplerState[]> _trackedVertexSamplerGetter;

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
                    && !IsLayerTrippedSafe(_shared.Timer, KickDustLayer);
            }
        }

        public double AverageGpuMs { get { return GetLayerAverageMsSafe(_shared.Timer, KickDustLayer); } }
        public bool SafetyTripped { get { return IsLayerTrippedSafe(_shared.Timer, KickDustLayer); } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long IdleSkips { get { return _idleSkips; } }

        public ImprintKickPass(SharedGpuResources shared, Action<string> log, ImprintAtlasPass atlasPass = null, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _atlasPass = atlasPass;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".AfterTransparent.ImprintKick";
        }

        void Log(string message) { if (_log != null) _log(message); }

        public void PublishParticles(KickParticleGpu[] src, int count, float intensityScale, float timeSec, QualityPreset quality)
        {
            int n = src == null || count <= 0 ? 0 : Math.Min(KickDustSim.MaxParticles, Math.Min(count, src.Length));
            lock (_publishLock)
            {
                for (int i = 0; i < n; i++)
                    _pendingParticles[i] = src[i];
                _uploadedIntensity = intensityScale;
                _uploadedTime = timeSec;
                _uploadedQuality = quality;
                _pendingCount = n;
            }
        }

        public void ResetSession()
        {
            lock (_publishLock)
            {
                _pendingCount = 0;
                Volatile.Write(ref _gpuUploadedCount, 0);
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            _shared.Timer.ResetLayer(KickDustLayer);
        }

        public bool InitBus()
        {
            if (_registered) return true;
            if (!RenderBus.Init(_owner, _log))
            {
                _initFailed = true;
                _initError = "RevRenderBus failed to initialize";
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
                    order: 22,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteLBuffer | PassNeeds.RestoreCascadeCbOld,
                    callback: DrawAfterTransparent,
                    maxFaults: 3);
                _registered = true;
                Log("ImprintKickPass registered (AfterTransparent order 22)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("ImprintKickPass register failed: " + ex);
                return false;
            }
        }

        bool EnsureResourcesLocked(DxDevice device)
        {
            if (_initFailed || _disposed || !_shared.EnsureInitialized(device))
                return false;
            if (_gpuReady && SharedGpuResources.SameDevice(device, _gpuDevice))
                return true;

            DisposeGpuResourcesLocked();
            _gpuDevice = device;
            try
            {
                string err;
                byte[] vs = _shared.CompileShader("ImprintKick.hlsl", "vs_main", "vs_5_0", out err);
                if (vs == null) throw new Exception("VS: " + err);
                byte[] ps = _shared.CompileShader("ImprintKick.hlsl", "ps_main", "ps_5_0", out err);
                if (ps == null) throw new Exception("PS: " + err);
                _vs = new VertexShader(device, vs);
                _ps = new PixelShader(device, ps);

                int stride = Marshal.SizeOf(typeof(KickParticleGpu));
                if (stride != KickParticleGpu.GpuByteSize)
                    throw new InvalidOperationException("KickParticleGpu stride mismatch");

                _particleBuf = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = KickDustSim.MaxParticles * stride,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = stride,
                });
                _particleSrv = new ShaderResourceView(device, _particleBuf);

                _passCb = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = KickPassCbData.CbByteSize,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });

                _gpuReady = true;
                _initError = null;
                Log("ImprintKickPass initialized (ImprintKick.hlsl, max particles=" + KickDustSim.MaxParticles + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("ImprintKickPass GPU init FAILED: " + ex);
                DisposeGpuResourcesLocked();
                return false;
            }
        }

        public void UploadOnImmediate(DxDevice dev, DxDeviceContext ctx, WeatherConfig cfg)
        {
            if (_disposed || dev == null || ctx == null)
                return;

            int count;
            float intensity;
            float timeSec;
            QualityPreset quality;
            lock (_publishLock)
            {
                count = _pendingCount;
                intensity = _uploadedIntensity;
                timeSec = _uploadedTime;
                quality = _uploadedQuality;
                for (int i = 0; i < count; i++)
                    _uploadScratch[i] = _pendingParticles[i];
            }

            if (count <= 0 || cfg == null || !cfg.EnableKickDust || !IsHealthy)
            {
                Volatile.Write(ref _gpuUploadedCount, 0);
                return;
            }

            lock (_resLock)
            {
                if (!EnsureResourcesLocked(dev))
                    return;
                try
                {
                    var box = ctx.MapSubresource(_particleBuf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                    try { Utilities.Write(box.DataPointer, _uploadScratch, 0, count); }
                    finally { ctx.UnmapSubresource(_particleBuf, 0); }

                    var cb = new KickPassCbData
                    {
                        ActiveCount = count,
                        IntensityScale = intensity,
                        SoftDepthRangeM = 0.35f,
                        NearFadeStartM = 0.6f,
                        NearFadeEndM = 1.8f,
                        MaxDrawDistM = 90f,
                        QualityLevel = (float)quality,
                        CloudShadowValid = 0f,
                        TimeSeconds = timeSec,
                    };
                    box = ctx.MapSubresource(_passCb, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                    try { Utilities.Write(box.DataPointer, ref cb); }
                    finally { ctx.UnmapSubresource(_passCb, 0); }

                    Volatile.Write(ref _gpuUploadedCount, count);
                }
                catch (Exception ex)
                {
                    _faulted = true;
                    _initError = ex.Message;
                    Log("ImprintKickPass upload fault: " + ex);
                }
            }
        }

        void DrawAfterTransparent(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;
            int count = Volatile.Read(ref _gpuUploadedCount);
            if (_disposed
                || !IsHealthy
                || !_gpuReady
                || !_shared.GpuReady
                || !_shared.HasUploadedOnce
                || count <= 0
                || cfg == null
                || snap == null
                || snap.SkipWhenSubmerged
                || !cfg.EnableKickDust)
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
            int timer = -1;
            bool boundAny = false;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken)
                    return;

                count = Volatile.Read(ref _gpuUploadedCount);
                if (_disposed || !_gpuReady || count <= 0 || _particleSrv == null || _passCb == null || _vs == null || _ps == null)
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
                var depthSrv = h.GetLiveDepthRawSrv(sc.DepthStencil ?? h.GetLiveDepth(gb));
                if (lbuffer == null || depthSrv == null)
                    return;

                timer = _shared.Timer.Begin(KickDustLayer, ctx);
                boundAny = true;

                h.SetScreenViewport(sc.RenderContext);
                h.SetRtv(sc.RenderContext, lbuffer);
                h.SetBlendAlphaPremult(sc.RenderContext);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _ps);

                _shared.BindSharedVertexResources(ctx);
                _shared.BindSharedPixelResources(ctx);

                ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotLightningSegments, _particleSrv);
                ctx.VertexShader.SetConstantBuffer(SharedGpuSlotMap.SlotImprintCb, _passCb);
                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotImprintCb, _passCb);

                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotMacroLut, _shared.MacroLutSrv);

                h.DrawInstanced(sc.RenderContext, 6, count, 0, 0);
                _activeDraws++;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("ImprintKickPass draw fault: " + ex);
            }
            finally
            {
                try { if (timer >= 0) _shared.Timer.End(KickDustLayer, ctx, timer); } catch { }
                if (boundAny)
                {
                    try { ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotLightningSegments, null); } catch { }
                    try { ctx.VertexShader.SetConstantBuffer(SharedGpuSlotMap.SlotImprintCb, null); } catch { }
                    try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotImprintCb, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotMacroLut, null); } catch { }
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
                    SamplerState[] trackedVs = RenderReflectionCache.ReadTrackedVertexSamplers(ref _trackedVertexSamplerGetter, h.GetPs, sc.RenderContext);
                    try { _shared.UnbindSharedVertexResources(ctx, trackedVs); } catch { }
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
            Volatile.Write(ref _gpuUploadedCount, 0);
            if (_particleSrv != null) { try { _particleSrv.Dispose(); } catch { } _particleSrv = null; }
            if (_particleBuf != null) { try { _particleBuf.Dispose(); } catch { } _particleBuf = null; }
            if (_passCb != null) { try { _passCb.Dispose(); } catch { } _passCb = null; }
            if (_vs != null) { try { _vs.Dispose(); } catch { } _vs = null; }
            if (_ps != null) { try { _ps.Dispose(); } catch { } _ps = null; }
            _gpuDevice = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ResetSession();
            if (_registered)
            {
                try { RenderBus.UnregisterPass(_passId); } catch { }
                _registered = false;
            }
            lock (_resLock)
                DisposeGpuResourcesLocked();
        }

        static bool IsLayerTrippedSafe(GpuTimer timer, GpuLayerId layer)
        {
            if (timer == null || (int)layer >= (int)GpuLayerId.Count)
                return false;
            return timer.IsLayerTripped(layer);
        }

        static double GetLayerAverageMsSafe(GpuTimer timer, GpuLayerId layer)
        {
            if (timer == null || (int)layer >= (int)GpuLayerId.Count)
                return 0.0;
            return timer.GetLayerAverageMs(layer);
        }

    }
}
#endif