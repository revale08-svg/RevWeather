#if !WEATHER_NO_GAME
using System;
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
    /// BT-3 toroidal R32_UINT + R32_FLOAT imprint atlas (compute updates on ExtraImmediateUpload).
    /// Stage-scoped CS slots only: b0, t0, u0..u1 (never CS b1). Draw bindings exposed for SurfaceCoatingPass (t85/t86, b10).
    /// </summary>
    public sealed class ImprintAtlasPass : IDisposable
    {
        const GpuLayerId ImprintsLayer = GpuLayerId.Imprints;

        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly object _publishLock = new object();
        readonly object _resLock = new object();
        readonly ImprintStampGpu[] _stagedStamps = new ImprintStampGpu[ImprintAtlasCore.MaxStampsPerFrame];
        readonly ImprintStampGpu[] _uploadScratch = new ImprintStampGpu[ImprintAtlasCore.MaxStampsPerFrame];

        volatile bool _gpuReady;
        volatile bool _initFailed;
        volatile bool _faulted;
        volatile bool _disposed;
        string _initError;
        DxDevice _gpuDevice;
        int _atlasSize;

        Texture2D _dataTex;
        ShaderResourceView _dataSrv;
        UnorderedAccessView _dataUav;
        Texture2D _altTex;
        ShaderResourceView _altSrv;
        UnorderedAccessView _altUav;

        DxBuffer _stampBuf;
        ShaderResourceView _stampSrv;
        DxBuffer _updateCb;
        DxBuffer _atlasCb;

        ComputeShader _csFullClear;
        ComputeShader _csStripClear;
        ComputeShader _csApplyStamps;
        ComputeShader _csDecaySlice;

        bool _stagedDirty;
        int _stagedStampCount;
        ImprintAtlasCbData _stagedAtlasCb;
        ImprintUpdateCbData _stagedUpdateCb;
        bool _stagedFullClear;
        bool _stagedStripClear;
        bool _stagedRunDecay;
        int _stagedDesiredAtlasSize;
        volatile bool _stagedHasActiveContent;
        bool _stagedEnabled;
        bool _stagedHasPlanet;
        bool _needsGpuInitialClear;

        long _activeDispatches;

        public bool HasActiveContent { get { return _stagedHasActiveContent; } }
        public bool IsHealthy
        {
            get
            {
                return !_initFailed
                    && !_faulted
                    && !_disposed
                    && _shared != null
                    && !_shared.InitFailed
                    && !IsLayerTrippedSafe(_shared.Timer, ImprintsLayer);
            }
        }

        public ShaderResourceView AtlasDataSrv { get { return _dataSrv; } }
        public ShaderResourceView AtlasAltSrv { get { return _altSrv; } }
        public DxBuffer AtlasCb { get { return _atlasCb; } }
        public double AverageGpuMs { get { return GetLayerAverageMsSafe(_shared.Timer, ImprintsLayer); } }
        public bool SafetyTripped { get { return IsLayerTrippedSafe(_shared.Timer, ImprintsLayer); } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDispatches { get { return _activeDispatches; } }

        public ImprintAtlasPass(SharedGpuResources shared, Action<string> log)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
        }

        void Log(string message) { if (_log != null) _log(message); }

        /// <summary>Game-thread publish after ImprintController.Update (lock-safe, zero heap allocs).</summary>
        public void PublishUpdate(
            ImprintStampGpu[] stamps,
            int stampCount,
            ImprintAtlasCbData atlasCb,
            ImprintUpdateCbData updateCb,
            bool needsFullClear,
            bool needsStripClear,
            bool runDecay,
            int desiredAtlasSize,
            bool hasActiveContent,
            bool enabled,
            bool hasPlanet)
        {
            int n = stamps == null ? 0 : Math.Min(ImprintAtlasCore.MaxStampsPerFrame, Math.Min(stampCount, stamps.Length));
            lock (_publishLock)
            {
                if (needsFullClear)
                {
                    _stagedFullClear = true;
                    _stagedStripClear = false;
                    _stagedStampCount = 0;
                }
                else if (needsStripClear && !_stagedFullClear)
                {
                    if (_stagedStripClear)
                    {
                        int oldU = _stagedUpdateCb.OldCenterU;
                        int oldV = _stagedUpdateCb.OldCenterV;
                        int newU = updateCb.NewCenterU;
                        int newV = updateCb.NewCenterV;
                        _stagedUpdateCb.NewCenterU = newU;
                        _stagedUpdateCb.NewCenterV = newV;
                        int half = desiredAtlasSize > 0 ? desiredAtlasSize / 2 : (_stagedDesiredAtlasSize > 0 ? _stagedDesiredAtlasSize / 2 : ImprintAtlasCore.AtlasSizeHigh / 2);
                        if (Math.Abs(newU - oldU) >= half || Math.Abs(newV - oldV) >= half)
                        {
                            _stagedFullClear = true;
                            _stagedStripClear = false;
                            _stagedStampCount = 0;
                        }
                    }
                    else
                    {
                        _stagedStripClear = true;
                        _stagedUpdateCb.OldCenterU = updateCb.OldCenterU;
                        _stagedUpdateCb.OldCenterV = updateCb.OldCenterV;
                        _stagedUpdateCb.NewCenterU = updateCb.NewCenterU;
                        _stagedUpdateCb.NewCenterV = updateCb.NewCenterV;
                    }
                }

                int room = ImprintAtlasCore.MaxStampsPerFrame - _stagedStampCount;
                int append = Math.Min(room, n);
                for (int i = 0; i < append; i++)
                    _stagedStamps[_stagedStampCount + i] = stamps[i];
                _stagedStampCount += append;

                _stagedRunDecay |= runDecay;
                _stagedAtlasCb = atlasCb;
                int keepOldU = _stagedUpdateCb.OldCenterU;
                int keepOldV = _stagedUpdateCb.OldCenterV;
                int keepNewU = _stagedUpdateCb.NewCenterU;
                int keepNewV = _stagedUpdateCb.NewCenterV;
                bool keepStrip = _stagedStripClear && !_stagedFullClear;
                _stagedUpdateCb = updateCb;
                if (keepStrip)
                {
                    _stagedUpdateCb.OldCenterU = keepOldU;
                    _stagedUpdateCb.OldCenterV = keepOldV;
                    _stagedUpdateCb.NewCenterU = keepNewU;
                    _stagedUpdateCb.NewCenterV = keepNewV;
                }
                _stagedDesiredAtlasSize = desiredAtlasSize;
                _stagedHasActiveContent = hasActiveContent;
                _stagedEnabled = enabled;
                _stagedHasPlanet = hasPlanet;
                _stagedDirty = true;
            }
        }

        public bool TryGetDrawBindings(out ShaderResourceView dataSrv, out ShaderResourceView altSrv, out DxBuffer atlasCb)
        {
            dataSrv = null;
            altSrv = null;
            atlasCb = null;
            lock (_resLock)
            {
                if (!IsHealthy || !_gpuReady || !_stagedHasActiveContent || _dataSrv == null || _altSrv == null || _atlasCb == null)
                    return false;
                dataSrv = _dataSrv;
                altSrv = _altSrv;
                atlasCb = _atlasCb;
                return true;
            }
        }

        public void ResetSession()
        {
            lock (_publishLock)
            {
                _stagedStampCount = 0;
                _stagedDirty = false;
                _stagedHasActiveContent = false;
                _stagedFullClear = false;
                _stagedStripClear = false;
                _stagedRunDecay = false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            _shared.Timer.ResetLayer(ImprintsLayer);
        }

        bool ShouldAllocateLocked()
        {
            return _stagedEnabled && _stagedHasPlanet && (_stagedDirty || _stagedHasActiveContent);
        }

        bool EnsureGpuResourcesLocked(DxDevice device, int size)
        {
            if (_initFailed || _disposed || size <= 0)
                return false;
            if (!_shared.EnsureInitialized(device))
                return false;
            if (_gpuReady && _atlasSize == size && SharedGpuResources.SameDevice(device, _gpuDevice))
                return true;

            DisposeGpuResourcesLocked();
            _gpuDevice = device;
            _atlasSize = size;
            int n = size;

            try
            {
                string err;
                byte[] cs0 = _shared.CompileShader("ImprintUpdate.hlsl", "CsFullClear", "cs_5_0", out err);
                if (cs0 == null) throw new Exception("CsFullClear: " + err);
                byte[] cs1 = _shared.CompileShader("ImprintUpdate.hlsl", "CsStripClear", "cs_5_0", out err);
                if (cs1 == null) throw new Exception("CsStripClear: " + err);
                byte[] cs2 = _shared.CompileShader("ImprintUpdate.hlsl", "CsApplyStamps", "cs_5_0", out err);
                if (cs2 == null) throw new Exception("CsApplyStamps: " + err);
                byte[] cs3 = _shared.CompileShader("ImprintUpdate.hlsl", "CsDecaySlice", "cs_5_0", out err);
                if (cs3 == null) throw new Exception("CsDecaySlice: " + err);

                _csFullClear = new ComputeShader(device, cs0);
                _csStripClear = new ComputeShader(device, cs1);
                _csApplyStamps = new ComputeShader(device, cs2);
                _csDecaySlice = new ComputeShader(device, cs3);

                var texDesc = new Texture2DDescription
                {
                    Width = n,
                    Height = n,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R32_UInt,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
                    CpuAccessFlags = CpuAccessFlags.None,
                    OptionFlags = ResourceOptionFlags.None,
                };
                _dataTex = new Texture2D(device, texDesc);
                _dataSrv = new ShaderResourceView(device, _dataTex);
                _dataUav = new UnorderedAccessView(device, _dataTex);

                texDesc.Format = Format.R32_Float;
                _altTex = new Texture2D(device, texDesc);
                _altSrv = new ShaderResourceView(device, _altTex);
                _altUav = new UnorderedAccessView(device, _altTex);

                int stampStride = Marshal.SizeOf(typeof(ImprintStampGpu));
                if (stampStride != ImprintStampGpu.GpuByteSize)
                    throw new InvalidOperationException("ImprintStampGpu stride mismatch");

                _stampBuf = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = ImprintAtlasCore.MaxStampsPerFrame * stampStride,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = stampStride,
                });
                _stampSrv = new ShaderResourceView(device, _stampBuf);

                if (ImprintUpdateCbData.CbByteSize != 96 || ImprintAtlasCbData.CbByteSize != 112)
                    throw new InvalidOperationException("Imprint CB byte size mismatch");

                _updateCb = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = ImprintUpdateCbData.CbByteSize,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });
                _atlasCb = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = ImprintAtlasCbData.CbByteSize,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });

                _needsGpuInitialClear = true;
                _gpuReady = true;
                _initError = null;
                Log("ImprintAtlasPass GPU init " + n + "x" + n + " (FL11_0 R32_UINT+R32_FLOAT toroidal atlas)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("ImprintAtlasPass GPU init FAILED: " + ex);
                DisposeGpuResourcesLocked();
                return false;
            }
        }

        void UploadCb(DxDeviceContext ctx, DxBuffer buf, ref ImprintUpdateCbData data)
        {
            var box = ctx.MapSubresource(buf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try { Utilities.Write(box.DataPointer, ref data); }
            finally { ctx.UnmapSubresource(buf, 0); }
        }

        void UploadCb(DxDeviceContext ctx, DxBuffer buf, ref ImprintAtlasCbData data)
        {
            var box = ctx.MapSubresource(buf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try { Utilities.Write(box.DataPointer, ref data); }
            finally { ctx.UnmapSubresource(buf, 0); }
        }

        void DispatchCs(DxDeviceContext ctx, ComputeShader shader, int gx, int gy, int gz)
        {
            ctx.ComputeShader.Set(shader);
            ctx.Dispatch(gx, gy, gz);
            _activeDispatches++;
        }

        /// <summary>ExtraImmediateUpload on the render thread (SharedGpuResources).</summary>
        public void UploadOnImmediate(DxDevice dev, DxDeviceContext ctx, WeatherFrameSnapshot snap, WeatherConfig cfg)
        {
            if (_disposed || dev == null || ctx == null)
                return;

            int stampCount;
            ImprintAtlasCbData atlasCb;
            ImprintUpdateCbData updateCb;
            bool fullClear;
            bool stripClear;
            bool runDecay;
            int desiredSize;
            bool hasActive;
            bool enabled;
            bool hasPlanet;
            bool dirty;
            lock (_publishLock)
            {
                dirty = _stagedDirty;
                stampCount = _stagedStampCount;
                atlasCb = _stagedAtlasCb;
                updateCb = _stagedUpdateCb;
                fullClear = _stagedFullClear;
                stripClear = _stagedStripClear;
                runDecay = _stagedRunDecay;
                desiredSize = _stagedDesiredAtlasSize;
                hasActive = _stagedHasActiveContent;
                enabled = _stagedEnabled;
                hasPlanet = _stagedHasPlanet;
                for (int i = 0; i < stampCount; i++)
                    _uploadScratch[i] = _stagedStamps[i];

                _stagedDirty = false;
                _stagedStampCount = 0;
                _stagedFullClear = false;
                _stagedStripClear = false;
                _stagedRunDecay = false;
            }

            if (!enabled || !hasPlanet || cfg == null || !cfg.EnableImprints)
            {
                lock (_resLock)
                    DisposeGpuResourcesLocked();
                return;
            }

            if (!IsHealthy)
                return;

            lock (_resLock)
            {
                if (_disposed)
                    return;

                if (!dirty && _gpuReady && !_needsGpuInitialClear)
                    return;

                if (!EnsureGpuResourcesLocked(dev, desiredSize > 0 ? desiredSize : _atlasSize > 0 ? _atlasSize : ImprintAtlasCore.AtlasSizeHigh))
                    return;

                try
                {
                    ImprintAtlasCbData atlasLocal = atlasCb;
                    UploadCb(ctx, _atlasCb, ref atlasLocal);

                    bool doFullClear = fullClear || _needsGpuInitialClear;

                    bool runCs = doFullClear || stripClear || stampCount > 0 || (runDecay && !doFullClear);
                    if (!runCs)
                        return;

                    int n = _atlasSize;
                    int groupsN = (n + 7) / 8;
                    float texel = updateCb.TexelSizeM > 1e-6f ? updateCb.TexelSizeM : (n > 0 ? 1f : 1f);
                    float invTexel = updateCb.InvTexelSizeM > 1e-6f ? updateCb.InvTexelSizeM : 1f / Math.Max(texel, 1e-6f);
                    int timer = -1;
                    bool csBound = false;
                    try
                    {
                        timer = _shared.Timer.Begin(ImprintsLayer, ctx);
                        csBound = true;

                        ctx.ComputeShader.SetConstantBuffer(0, _updateCb);
                        ctx.ComputeShader.SetUnorderedAccessView(0, _dataUav);
                        ctx.ComputeShader.SetUnorderedAccessView(1, _altUav);

                        if (doFullClear)
                        {
                            ImprintUpdateCbData u = updateCb;
                            u.Mode = 0;
                            UploadCb(ctx, _updateCb, ref u);
                            DispatchCs(ctx, _csFullClear, groupsN, groupsN, 1);
                            _needsGpuInitialClear = false;
                        }
                        else if (stripClear)
                        {
                            int dU = Math.Abs(updateCb.NewCenterU - updateCb.OldCenterU);
                            int dV = Math.Abs(updateCb.NewCenterV - updateCb.OldCenterV);
                            int maxD = Math.Max(dU, dV);
                            if (maxD > 0)
                            {
                                ImprintUpdateCbData u = updateCb;
                                u.Mode = 1;
                                UploadCb(ctx, _updateCb, ref u);
                                DispatchCs(ctx, _csStripClear, groupsN, (maxD + 7) / 8, 1);
                            }
                        }

                        if (stampCount > 0)
                        {
                            var box = ctx.MapSubresource(_stampBuf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                            try { Utilities.Write(box.DataPointer, _uploadScratch, 0, stampCount); }
                            finally { ctx.UnmapSubresource(_stampBuf, 0); }

                            int minU = int.MaxValue;
                            int minV = int.MaxValue;
                            int maxU = int.MinValue;
                            int maxV = int.MinValue;
                            for (int si = 0; si < stampCount; si++)
                            {
                                ImprintStampGpu st = _uploadScratch[si];
                                float pad = st.HalfWidthM + Math.Max(texel * 1.35f, st.HalfWidthM * 0.28f) + texel;
                                float wMinU = Math.Min(st.StartU, st.EndU) - pad;
                                float wMaxU = Math.Max(st.StartU, st.EndU) + pad;
                                float wMinV = Math.Min(st.StartV, st.EndV) - pad;
                                float wMaxV = Math.Max(st.StartV, st.EndV) + pad;
                                int cMinU = (int)Math.Floor(wMinU * invTexel);
                                int cMaxU = (int)Math.Ceiling(wMaxU * invTexel);
                                int cMinV = (int)Math.Floor(wMinV * invTexel);
                                int cMaxV = (int)Math.Ceiling(wMaxV * invTexel);
                                if (cMinU < minU) minU = cMinU;
                                if (cMinV < minV) minV = cMinV;
                                if (cMaxU > maxU) maxU = cMaxU;
                                if (cMaxV > maxV) maxV = cMaxV;
                            }

                            int spanU = maxU - minU + 1;
                            int spanV = maxV - minV + 1;
                            if (spanU >= n)
                            {
                                minU = updateCb.NewCenterU - n / 2;
                                spanU = n;
                            }
                            if (spanV >= n)
                            {
                                minV = updateCb.NewCenterV - n / 2;
                                spanV = n;
                            }
                            if (spanU < 1) spanU = 1;
                            if (spanV < 1) spanV = 1;

                            ctx.ComputeShader.SetShaderResource(0, _stampSrv);
                            ImprintUpdateCbData u = updateCb;
                            u.Mode = 2;
                            u.StampCount = stampCount;
                            u.DirtyMinU = minU;
                            u.DirtyMinV = minV;
                            u.DirtySpanU = spanU;
                            u.DirtySpanV = spanV;
                            UploadCb(ctx, _updateCb, ref u);
                            DispatchCs(ctx, _csApplyStamps, (spanU + 7) / 8, (spanV + 7) / 8, 1);
                        }

                        if (runDecay && !doFullClear)
                        {
                            int sliceRows = (int)updateCb.DecaySliceRowCount;
                            if (sliceRows <= 0) sliceRows = Math.Max(1, n / ImprintAtlasCore.DecaySlices);
                            ImprintUpdateCbData u = updateCb;
                            u.Mode = 3;
                            UploadCb(ctx, _updateCb, ref u);
                            DispatchCs(ctx, _csDecaySlice, groupsN, (sliceRows + 7) / 8, 1);
                        }
                    }
                    finally
                    {
                        try { if (timer >= 0) _shared.Timer.End(ImprintsLayer, ctx, timer); } catch { }
                        if (csBound)
                        {
                            try { ctx.ComputeShader.SetUnorderedAccessView(0, null); } catch { }
                            try { ctx.ComputeShader.SetUnorderedAccessView(1, null); } catch { }
                            try { ctx.ComputeShader.SetShaderResource(0, null); } catch { }
                            try { ctx.ComputeShader.SetConstantBuffer(0, null); } catch { }
                            try { ctx.ComputeShader.Set(null); } catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _faulted = true;
                    _initError = ex.Message;
                    Log("ImprintAtlasPass upload fault: " + ex);
                }
            }
        }

        void DisposeGpuResourcesLocked()
        {
            _gpuReady = false;
            _atlasSize = 0;
            if (_dataUav != null) { try { _dataUav.Dispose(); } catch { } _dataUav = null; }
            if (_dataSrv != null) { try { _dataSrv.Dispose(); } catch { } _dataSrv = null; }
            if (_dataTex != null) { try { _dataTex.Dispose(); } catch { } _dataTex = null; }
            if (_altUav != null) { try { _altUav.Dispose(); } catch { } _altUav = null; }
            if (_altSrv != null) { try { _altSrv.Dispose(); } catch { } _altSrv = null; }
            if (_altTex != null) { try { _altTex.Dispose(); } catch { } _altTex = null; }
            if (_stampSrv != null) { try { _stampSrv.Dispose(); } catch { } _stampSrv = null; }
            if (_stampBuf != null) { try { _stampBuf.Dispose(); } catch { } _stampBuf = null; }
            if (_updateCb != null) { try { _updateCb.Dispose(); } catch { } _updateCb = null; }
            if (_atlasCb != null) { try { _atlasCb.Dispose(); } catch { } _atlasCb = null; }
            if (_csFullClear != null) { try { _csFullClear.Dispose(); } catch { } _csFullClear = null; }
            if (_csStripClear != null) { try { _csStripClear.Dispose(); } catch { } _csStripClear = null; }
            if (_csApplyStamps != null) { try { _csApplyStamps.Dispose(); } catch { } _csApplyStamps = null; }
            if (_csDecaySlice != null) { try { _csDecaySlice.Dispose(); } catch { } _csDecaySlice = null; }
            _gpuDevice = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ResetSession();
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