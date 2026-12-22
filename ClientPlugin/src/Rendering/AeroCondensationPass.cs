#if !WEATHER_NO_GAME
using System;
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
    /// Layer 4e (AfterTransparent, Order 25 — BT-11 Part 1): Instanced camera-relative Prandtl-Glauert
    /// transonic condensation vapor collars. Game thread publishes collars into a lock-guarded staging
    /// buffer; immediate render thread uploads via Map(WriteDiscard) inside ProcessUpdates(). Zero draw
    /// calls and zero GPU time when no transonic craft is active.
    /// </summary>
    public sealed class AeroCondensationPass : IDisposable
    {
        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        readonly object _publishLock = new object();
        readonly object _resLock = new object();
        readonly AeroCollarGpu[] _pendingCollars = new AeroCollarGpu[SonicBoomCore.MaxCollars];
        readonly AeroCollarGpu[] _uploadScratch = new AeroCollarGpu[SonicBoomCore.MaxCollars];
        int _pendingCount;

        bool _registered;
        volatile bool _gpuReady;
        volatile bool _initFailed;
        volatile bool _faulted;
        volatile bool _disposed;
        string _initError;
        DxDevice _gpuDevice;
        VertexShader _vs;
        PixelShader _ps;
        DxBuffer _collarBuffer;
        ShaderResourceView _collarSrv;
        int _uploadedCollarCount;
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
                    && !_shared.InitFailed
                    && !_shared.Timer.IsLayerTripped(GpuLayerId.AeroCondensation);
            }
        }

        /// <summary>BT-11 Part 2: pass is healthy AND reentry plasma is enabled in the live config.</summary>
        public bool IsPlasmaHealthy
        {
            get
            {
                WeatherConfig cfg = _shared.PendingConfig;
                return IsHealthy && cfg != null && cfg.EnableReentryPlasma;
            }
        }

        public double AverageGpuMs { get { return _shared.Timer.GetLayerAverageMs(GpuLayerId.AeroCondensation); } }
        public bool SafetyTripped { get { return _shared.Timer.IsLayerTripped(GpuLayerId.AeroCondensation); } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long IdleSkips { get { return _idleSkips; } }
        public int UploadedCollarCount { get { return Volatile.Read(ref _uploadedCollarCount); } }

        public AeroCondensationPass(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".AfterTransparent.AeroCondensation";
        }

        void Log(string message) { if (_log != null) _log(message); }

        /// <summary>Game-thread lock-safe snapshot publish (zero allocations).</summary>
        public void PublishCollars(AeroCollarGpu[] src, int count)
        {
            int n = (src == null || count <= 0) ? 0 : Math.Min(SonicBoomCore.MaxCollars, Math.Min(src.Length, count));
            lock (_publishLock)
            {
                for (int i = 0; i < n; i++)
                    _pendingCollars[i] = src[i];
                _pendingCount = n;
            }
        }

        public void ResetSession()
        {
            lock (_publishLock)
                _pendingCount = 0;
            lock (_resLock)
                Volatile.Write(ref _uploadedCollarCount, 0);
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
                    order: 25,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteLBuffer | PassNeeds.RestoreCascadeCbOld,
                    callback: DrawAfterTransparent,
                    maxFaults: 3);
                _registered = true;
                Log("AeroCondensationPass registered on RevRenderBus (AfterTransparent order 25, hooked=" + RenderBus.IsStageHooked(RenderStage.AfterTransparent) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("AeroCondensationPass register failed: " + ex);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            _shared.Timer.ResetLayer(GpuLayerId.AeroCondensation);
        }

        bool EnsureResourcesLocked(DxDevice device)
        {
            if (_initFailed || _disposed || !_shared.EnsureInitialized(device)) return false;
            if (_gpuReady && SharedGpuResources.SameDevice(device, _gpuDevice)) return true;
            DisposeGpuResourcesLocked();
            _gpuDevice = device;
            try
            {
                string error;
                byte[] vs = _shared.CompileShader("AeroCondensation.hlsl", "__vertex_shader", "vs_5_0", out error);
                if (vs == null) throw new Exception("VS: " + error);
                byte[] ps = _shared.CompileShader("AeroCondensation.hlsl", "__pixel_shader", "ps_5_0", out error);
                if (ps == null) throw new Exception("PS: " + error);
                _vs = new VertexShader(device, vs);
                _ps = new PixelShader(device, ps);
                int stride = Marshal.SizeOf(typeof(AeroCollarGpu));
                if (stride != 64) throw new InvalidOperationException("AeroCollarGpu stride must equal 64 bytes");
                _collarBuffer = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = SonicBoomCore.MaxCollars * stride,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = stride
                });
                _collarSrv = new ShaderResourceView(device, _collarBuffer);
                _gpuReady = true;
                _initError = null;
                Log("AeroCondensationPass initialized (AeroCondensation.hlsl + dynamic StructuredBuffer MaxCollars=" + SonicBoomCore.MaxCollars + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("AeroCondensationPass GPU init FAILED: " + ex);
                DisposeGpuResourcesLocked();
                return false;
            }
        }

        /// <summary>Called exclusively from SharedGpuResources.ExtraImmediateUpload on the immediate render thread.</summary>
        public void UploadOnImmediate(DxDevice dev, DxDeviceContext immediateCtx, WeatherConfig cfg)
        {
            if (_disposed || dev == null || immediateCtx == null)
                return;

            lock (_resLock)
            {
                if (_disposed || cfg == null || !(cfg.EnableSonicBooms || cfg.EnableReentryPlasma) || !IsHealthy)
                {
                    Volatile.Write(ref _uploadedCollarCount, 0);
                    return;
                }

                int n;
                lock (_publishLock)
                {
                    n = _pendingCount;
                    for (int i = 0; i < n; i++)
                        _uploadScratch[i] = _pendingCollars[i];
                }

                if (n <= 0)
                {
                    Volatile.Write(ref _uploadedCollarCount, 0);
                    return;
                }

                if (!EnsureResourcesLocked(dev))
                {
                    Volatile.Write(ref _uploadedCollarCount, 0);
                    return;
                }

                try
                {
                    var box = immediateCtx.MapSubresource(_collarBuffer, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                    try { Utilities.Write(box.DataPointer, _uploadScratch, 0, n); }
                    finally { immediateCtx.UnmapSubresource(_collarBuffer, 0); }
                    Volatile.Write(ref _uploadedCollarCount, n);
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref _uploadedCollarCount, 0);
                    _faulted = true;
                    _initError = ex.Message;
                    Log("AeroCondensationPass upload fault: " + ex);
                }
            }
        }

        void DrawAfterTransparent(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            int collarCount = Volatile.Read(ref _uploadedCollarCount);
            if (_disposed
                || !IsHealthy
                || !_gpuReady
                || !_shared.GpuReady
                || !_shared.HasUploadedOnce
                || _shared.PendingSnapshot == null
                || cfg == null
                || !(cfg.EnableSonicBooms || cfg.EnableReentryPlasma)
                || collarCount <= 0)
            {
                _idleSkips++;
                return;
            }

            var ctx = sc.DeviceContext;
            if (ctx == null || sc.RenderContext == null || ctx.NativePointer == IntPtr.Zero) return;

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

                collarCount = Volatile.Read(ref _uploadedCollarCount);
                if (_disposed || !_gpuReady || collarCount <= 0 || _collarSrv == null || _vs == null || _ps == null)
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
                object depth = sc.DepthStencil ?? h.GetLiveDepth(gb);
                var depthSrv = h.GetLiveDepthRawSrv(depth);
                if (lbuffer == null || depthSrv == null) return;

                timer = _shared.Timer.Begin(GpuLayerId.AeroCondensation, ctx);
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
                ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotLightningSegments, _collarSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                h.DrawInstanced(sc.RenderContext, 6, collarCount, 0, 0);
                _activeDraws++;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("AeroCondensationPass draw fault: " + ex);
            }
            finally
            {
                try { if (timer >= 0) _shared.Timer.End(GpuLayerId.AeroCondensation, ctx, timer); } catch { }
                // Scoped cleanup (PUL-75): restore only slots this pass touched and replay Keen's tracked VS/PS samplers.
                if (boundAny)
                {
                    try { ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotLightningSegments, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { h.SetRtvNull(sc.RenderContext); } catch { }
                    try
                    {
                        if (h.SetBlendState != null) h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs);
                        if (h.SetDepthStencilState != null) h.SetDepthStencilState.Invoke(sc.RenderContext, RenderReflectionCache.NullDepthStencilArgs);
                        if (h.SetRasterizerState != null) h.SetRasterizerState.Invoke(sc.RenderContext, RenderReflectionCache.NullRasterizerArgs);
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
            Volatile.Write(ref _uploadedCollarCount, 0);
            if (_collarSrv != null) { try { _collarSrv.Dispose(); } catch { } _collarSrv = null; }
            if (_collarBuffer != null) { try { _collarBuffer.Dispose(); } catch { } _collarBuffer = null; }
            if (_vs != null) { try { _vs.Dispose(); } catch { } _vs = null; }
            if (_ps != null) { try { _ps.Dispose(); } catch { } _ps = null; }
            _gpuDevice = null; // Device belongs to RenderBus; never dispose it (PUL-82).
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_publishLock) _pendingCount = 0;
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
    }
}
#endif
