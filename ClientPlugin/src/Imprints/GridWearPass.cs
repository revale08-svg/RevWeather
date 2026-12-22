#if !WEATHER_NO_GAME
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using RevRenderBus;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.Weather
{
    /// <summary>
    /// BT-3 deferred instanced surface scorch &amp; hull battle-wear OBB decals (BeforeLighting order 105,
    /// running strictly after SurfaceCoatingPass order 100 so fresh scorch burns cleanly through snow).
    /// Reads Keen's GetGbuffer1CopyRtv when available; zero GB0/GB2 copy. Depth-tested in PS via DepthSrc (t66), DSV ignored.
    /// </summary>
    public sealed class GridWearPass : IDisposable
    {
        const GpuLayerId ImprintsLayer = GpuLayerId.Imprints;
        const int SlotWearCb = SharedGpuSlotMap.SlotCloudPassCb;
        const int SlotImprintData = SharedGpuSlotMap.SlotImprintData;

        static MethodInfo _miGbuffer1CopyRtv;

        readonly SharedGpuResources _shared;
        readonly ImprintAtlasPass _atlasPass;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        readonly object _publishLock = new object();
        readonly object _resLock = new object();
        readonly GridWearDecalGpu[] _pendingDecals = new GridWearDecalGpu[GridWearTracker.MaxDecals];
        readonly GridWearDecalGpu[] _uploadScratch = new GridWearDecalGpu[GridWearTracker.MaxDecals];

        bool _registered;
        volatile bool _gpuReady;
        volatile bool _initFailed;
        volatile bool _faulted;
        volatile bool _disposed;
        string _initError;
        DxDevice _gpuDevice;

        VertexShader _vs;
        PixelShader _ps;
        DxBuffer _decalBuf;
        ShaderResourceView _decalSrv;
        DxBuffer _wearCb;

        BlendState _decalBlend;
        RasterizerState _cullFront;

        int _pendingCount;
        int _gpuUploadedCount;
        float _uploadedStrength;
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
                    && !IsLayerTrippedSafe(_shared.Timer, ImprintsLayer);
            }
        }

        public double AverageGpuMs { get { return GetLayerAverageMsSafe(_shared.Timer, ImprintsLayer); } }
        public bool SafetyTripped { get { return IsLayerTrippedSafe(_shared.Timer, ImprintsLayer); } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long IdleSkips { get { return _idleSkips; } }

        public GridWearPass(SharedGpuResources shared, Action<string> log, ImprintAtlasPass atlasPass = null, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _atlasPass = atlasPass;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".BeforeLighting.GridWear";
        }

        void Log(string message) { if (_log != null) _log(message); }

        public void PublishDecals(GridWearDecalGpu[] src, int count, float strengthScale, float timeSec, QualityPreset quality)
        {
            int n = src == null || count <= 0 ? 0 : Math.Min(GridWearTracker.MaxDecals, Math.Min(count, src.Length));
            lock (_publishLock)
            {
                for (int i = 0; i < n; i++)
                    _pendingDecals[i] = src[i];
                _uploadedStrength = strengthScale;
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
            _shared.Timer.ResetLayer(ImprintsLayer);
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
                    stage: RenderStage.BeforeLighting,
                    order: 105,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteGBuffer,
                    callback: DrawBeforeLighting,
                    maxFaults: 3);
                _registered = true;
                Log("GridWearPass registered (BeforeLighting order 105)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("GridWearPass register failed: " + ex);
                return false;
            }
        }

        static void CreateDrawStates(DxDevice dev, ref BlendState blend, ref RasterizerState cullFront)
        {
            if (blend != null) { try { blend.Dispose(); } catch { } blend = null; }
            if (cullFront != null) { try { cullFront.Dispose(); } catch { } cullFront = null; }

            var blendDesc = new BlendStateDescription
            {
                AlphaToCoverageEnable = false,
                IndependentBlendEnable = true,
            };
            for (int i = 0; i < blendDesc.RenderTarget.Length; i++)
                blendDesc.RenderTarget[i].IsBlendEnabled = false;

            blendDesc.RenderTarget[0].IsBlendEnabled = true;
            blendDesc.RenderTarget[0].SourceBlend = BlendOption.One;
            blendDesc.RenderTarget[0].DestinationBlend = BlendOption.InverseSourceAlpha;
            blendDesc.RenderTarget[0].BlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[0].SourceAlphaBlend = BlendOption.Zero;
            blendDesc.RenderTarget[0].DestinationAlphaBlend = BlendOption.One;
            blendDesc.RenderTarget[0].AlphaBlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[0].RenderTargetWriteMask = ColorWriteMaskFlags.Red | ColorWriteMaskFlags.Green | ColorWriteMaskFlags.Blue;

            blendDesc.RenderTarget[1].IsBlendEnabled = true;
            blendDesc.RenderTarget[1].SourceBlend = BlendOption.SourceAlpha;
            blendDesc.RenderTarget[1].DestinationBlend = BlendOption.InverseSourceAlpha;
            blendDesc.RenderTarget[1].BlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[1].SourceAlphaBlend = BlendOption.Zero;
            blendDesc.RenderTarget[1].DestinationAlphaBlend = BlendOption.One;
            blendDesc.RenderTarget[1].AlphaBlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[1].RenderTargetWriteMask = ColorWriteMaskFlags.Red | ColorWriteMaskFlags.Green | ColorWriteMaskFlags.Blue;

            blendDesc.RenderTarget[2].IsBlendEnabled = true;
            blendDesc.RenderTarget[2].SourceBlend = BlendOption.One;
            blendDesc.RenderTarget[2].DestinationBlend = BlendOption.InverseSourceAlpha;
            blendDesc.RenderTarget[2].BlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[2].SourceAlphaBlend = BlendOption.Zero;
            blendDesc.RenderTarget[2].DestinationAlphaBlend = BlendOption.One;
            blendDesc.RenderTarget[2].AlphaBlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[2].RenderTargetWriteMask = ColorWriteMaskFlags.Red | ColorWriteMaskFlags.Green | ColorWriteMaskFlags.Blue;

            blend = new BlendState(dev, blendDesc);

            cullFront = new RasterizerState(dev, new RasterizerStateDescription
            {
                CullMode = CullMode.Front,
                FillMode = FillMode.Solid,
                IsFrontCounterClockwise = true,
                IsDepthClipEnabled = false,
            });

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
                byte[] vs = _shared.CompileShader("GridWearDecal.hlsl", "vs_main", "vs_5_0", out err);
                if (vs == null) throw new Exception("VS: " + err);
                byte[] ps = _shared.CompileShader("GridWearDecal.hlsl", "ps_main", "ps_5_0", out err);
                if (ps == null) throw new Exception("PS: " + err);
                _vs = new VertexShader(device, vs);
                _ps = new PixelShader(device, ps);

                int stride = Marshal.SizeOf(typeof(GridWearDecalGpu));
                if (stride != GridWearDecalGpu.GpuByteSize)
                    throw new InvalidOperationException("GridWearDecalGpu stride mismatch");

                _decalBuf = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = GridWearTracker.MaxDecals * stride,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = stride,
                });
                _decalSrv = new ShaderResourceView(device, _decalBuf);

                _wearCb = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = GridWearCbData.CbByteSize,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });

                CreateDrawStates(device, ref _decalBlend, ref _cullFront);

                _gpuReady = true;
                _initError = null;
                Log("GridWearPass initialized (GridWearDecal.hlsl, max decals=" + GridWearTracker.MaxDecals + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("GridWearPass GPU init FAILED: " + ex);
                DisposeGpuResourcesLocked();
                return false;
            }
        }

        public void UploadOnImmediate(DxDevice dev, DxDeviceContext ctx, WeatherConfig cfg)
        {
            if (_disposed || dev == null || ctx == null)
                return;

            int count;
            float strength;
            float timeSec;
            QualityPreset quality;
            lock (_publishLock)
            {
                count = _pendingCount;
                strength = _uploadedStrength;
                timeSec = _uploadedTime;
                quality = _uploadedQuality;
                for (int i = 0; i < count; i++)
                    _uploadScratch[i] = _pendingDecals[i];
            }

            if (count <= 0 || cfg == null || !(cfg.EnableBattleWear || cfg.EnableImprints) || !IsHealthy)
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
                    var box = ctx.MapSubresource(_decalBuf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                    try { Utilities.Write(box.DataPointer, _uploadScratch, 0, count); }
                    finally { ctx.UnmapSubresource(_decalBuf, 0); }

                    var cb = new GridWearCbData
                    {
                        ActiveCount = count,
                        TimeSeconds = timeSec,
                        QualityLevel = (float)quality,
                        StrengthScale = strength,
                        MaxDrawDist = 120f,
                        EmissiveScale = 1f,
                    };
                    box = ctx.MapSubresource(_wearCb, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                    try { Utilities.Write(box.DataPointer, ref cb); }
                    finally { ctx.UnmapSubresource(_wearCb, 0); }

                    Volatile.Write(ref _gpuUploadedCount, count);
                }
                catch (Exception ex)
                {
                    _faulted = true;
                    _initError = ex.Message;
                    Log("GridWearPass upload fault: " + ex);
                }
            }
        }

        static object TryGetGbuffer1CopyRtv(object gb)
        {
            if (gb == null) return null;
            if (_miGbuffer1CopyRtv == null)
            {
                _miGbuffer1CopyRtv = gb.GetType().GetMethod("GetGbuffer1CopyRtv", BindingFlags.Instance | BindingFlags.Public);
                if (_miGbuffer1CopyRtv == null)
                    _miGbuffer1CopyRtv = gb.GetType().GetMethod("GetGBuffer1CopyRtv", BindingFlags.Instance | BindingFlags.Public);
            }
            if (_miGbuffer1CopyRtv == null) return null;
            try { return _miGbuffer1CopyRtv.Invoke(gb, null); }
            catch { return null; }
        }

        void DrawBeforeLighting(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            int count = Volatile.Read(ref _gpuUploadedCount);
            if (_disposed
                || !IsHealthy
                || !_gpuReady
                || !_shared.GpuReady
                || !_shared.HasUploadedOnce
                || count <= 0
                || cfg == null
                || !(cfg.EnableBattleWear || cfg.EnableImprints))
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
            object borrowedGb1 = null;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken)
                    return;

                count = Volatile.Read(ref _gpuUploadedCount);
                if (_disposed || !_gpuReady || count <= 0 || _decalSrv == null || _wearCb == null || _vs == null || _ps == null)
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
                object gb1 = h.GetGBuffer1(gb);
                var rtvs = h.GetGBufferRtvs(gb);
                var depthSrv = h.GetLiveDepthRawSrv(sc.DepthStencil);
                if (rtvs == null || rtvs.Length < 3 || depthSrv == null)
                    return;

                object gb1Copy = TryGetGbuffer1CopyRtv(gb);
                ShaderResourceView gb1Srv;
                if (gb1Copy != null)
                {
                    gb1Srv = h.GetRawSrv(gb1Copy);
                }
                else
                {
                    borrowedGb1 = h.BorrowRtvCopy(sc.RenderContext, gb1, Format.R10G10B10A2_UNorm, "RevWeather.GridWear.GB1");
                    gb1Srv = h.GetRawSrv(borrowedGb1);
                }
                if (gb1Srv == null)
                    return;

                timer = _shared.Timer.Begin(ImprintsLayer, ctx);
                boundAny = true;
                h.SetScreenViewport(sc.RenderContext);
                h.SetRtvs(sc.RenderContext, rtvs);
                h.SetDepthIgnore(sc.RenderContext);
                if (_cullFront != null)
                    ctx.Rasterizer.State = _cullFront;
                if (_decalBlend != null)
                    ctx.OutputMerger.SetBlendState(_decalBlend);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _ps);

                _shared.BindSharedVertexResources(ctx);
                _shared.BindSharedPixelResources(ctx);

                ctx.VertexShader.SetConstantBuffer(SlotWearCb, _wearCb);
                ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotLightningSegments, _decalSrv);
                ctx.PixelShader.SetConstantBuffer(SlotWearCb, _wearCb);
                ctx.PixelShader.SetShaderResource(SlotImprintData, _decalSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, gb1Srv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotMacroLut, _shared.MacroLutSrv);

                h.DrawInstanced(sc.RenderContext, 36, count, 0, 0);
                _activeDraws++;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("GridWearPass draw fault: " + ex);
            }
            finally
            {
                try { if (timer >= 0) _shared.Timer.End(ImprintsLayer, ctx, timer); } catch { }
                if (boundAny)
                {
                    try { ctx.VertexShader.SetConstantBuffer(SlotWearCb, null); } catch { }
                    try { ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotLightningSegments, null); } catch { }
                    try { ctx.PixelShader.SetConstantBuffer(SlotWearCb, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SlotImprintData, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, null); } catch { }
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
                        try { ctx.OutputMerger.SetBlendState(null); } catch { }
                        try { ctx.Rasterizer.State = null; } catch { }
                    }
                    catch { }
                    SamplerState[] trackedVs = RenderReflectionCache.ReadTrackedVertexSamplers(ref _trackedVertexSamplerGetter, h.GetPs, sc.RenderContext);
                    try { _shared.UnbindSharedVertexResources(ctx, trackedVs); } catch { }
                    SamplerState[] tracked = RenderReflectionCache.ReadTrackedPixelSamplers(ref _trackedSamplerGetter, h.GetPs, sc.RenderContext);
                    try { _shared.UnbindSharedPixelResources(ctx, tracked); } catch { }
                }
                if (borrowedGb1 != null) try { h.ReleaseBorrowed(borrowedGb1); } catch { }
                if (lockTaken)
                    Monitor.Exit(_resLock);
            }
        }

        void DisposeGpuResourcesLocked()
        {
            _gpuReady = false;
            Volatile.Write(ref _gpuUploadedCount, 0);
            if (_decalSrv != null) { try { _decalSrv.Dispose(); } catch { } _decalSrv = null; }
            if (_decalBuf != null) { try { _decalBuf.Dispose(); } catch { } _decalBuf = null; }
            if (_wearCb != null) { try { _wearCb.Dispose(); } catch { } _wearCb = null; }
            if (_vs != null) { try { _vs.Dispose(); } catch { } _vs = null; }
            if (_ps != null) { try { _ps.Dispose(); } catch { } _ps = null; }
            if (_decalBlend != null) { try { _decalBlend.Dispose(); } catch { } _decalBlend = null; }
            if (_cullFront != null) { try { _cullFront.Dispose(); } catch { } _cullFront = null; }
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