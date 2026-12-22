using System;
using System.Runtime.InteropServices;
using System.Threading;
using RevRenderBus;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using VRageMath;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;

namespace Revale.Weather
{
    /// <summary>
    /// Layer 4c (AfterAtmosphere): Persistent forked HDR plasma lightning ribbon pass.
    /// Uploads active LightningSegments into a dynamic StructuredBuffer (VS t78) on
    /// the main Render Thread inside MyRender11.ProcessUpdates() via
    /// SharedGpuResources.ExtraImmediateUpload (zero deferred-context Map/Update calls),
    /// and renders additive HDR ribbons (LightningRibbon.hlsl) into LBuffer with
    /// manual read-only depth testing against t66 (no DSV bound).
    /// </summary>
    public sealed class LightningPass : IDisposable
    {
        public const int MaxSegments = 1024;

        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        readonly LightningSegmentGpu[] _uploadScratch = new LightningSegmentGpu[MaxSegments];

        bool _registered;
        volatile bool _gpuReady;
        volatile bool _initFailed;
        volatile bool _faulted;
        volatile bool _disposed;
        string _initError;
        int _initCount;
        DxDevice _gpuDevice;
        VertexShader _vs;
        PixelShader _ps;
        DxBuffer _segBuf;
        ShaderResourceView _segSrv;

        WeatherFrameSnapshot _lastUploadedSnap;
        long _lastUploadedSeq = -1;
        int _uploadedSegmentCount;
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
                    && !_shared.Timer.IsLayerTripped(GpuLayerId.Lightning);
            }
        }

        public double AverageGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetLayerAverageMs(GpuLayerId.Lightning) : 0.0; }
        }

        public double LastGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Lightning).LastMs : 0.0; }
        }

        public double PeakGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Lightning).PeakMs : 0.0; }
        }

        public bool SafetyTripped
        {
            get { return _shared != null && _shared.Timer.IsLayerTripped(GpuLayerId.Lightning); }
        }

        public string SafetyReason
        {
            get
            {
                if (_shared == null || !_shared.Timer.CutoffEnabled) return null;
                var b = _shared.Timer.GetBudget(GpuLayerId.Lightning);
                if (b.IsTripped) return b.TripReason;
                if (_shared.Timer.PrecipAndLightningBudget.IsTripped) return _shared.Timer.PrecipAndLightningBudget.TripReason;
                if (_shared.Timer.CombinedBudget.IsTripped) return _shared.Timer.CombinedBudget.TripReason;
                return null;
            }
        }

        public bool GpuReady { get { return _gpuReady && _shared != null && _shared.GpuReady; } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public int InitCount { get { return _initCount; } }
        public long DrawCount { get { return _activeDraws; } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long IdleSkips { get { return _idleSkips; } }
        public int UploadedSegmentCount { get { return Volatile.Read(ref _uploadedSegmentCount); } }

        public LightningPass(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".AfterAtmosphere.Lightning";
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
                    order: 30,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteLBuffer | PassNeeds.RestoreCascadeCbOld,
                    callback: DrawAfterAtmosphere,
                    maxFaults: 3);

                _registered = true;
                Log("LightningPass registered on RevRenderBus (AfterAtmosphere hooked=" + RenderBus.IsStageHooked(RenderStage.AfterAtmosphere) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "LightningPass registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            if (_shared != null)
                _shared.Timer.ResetLayer(GpuLayerId.Lightning);
        }

        public bool EnsureResources(DxDevice explicitDevice = null)
        {
            if (_initFailed) return false;
            if (!_shared.EnsureInitialized(explicitDevice))
                return false;

            DxDevice dev = explicitDevice ?? _shared.Device ?? (RenderBus.Ready ? RenderBus.GetDevice() : null);
            if (dev == null) return false;
            if (_gpuReady && SharedGpuResources.SameDevice(dev, _gpuDevice))
                return true;

            DisposeGpuResources();
            _gpuDevice = dev;

            try
            {
                string err;
                byte[] vsBytes = _shared.CompileShader("LightningRibbon.hlsl", "__vertex_shader", "vs_5_0", out err);
                if (vsBytes == null)
                    throw new Exception("LightningRibbon.hlsl VS compile failed: " + err);

                byte[] psBytes = _shared.CompileShader("LightningRibbon.hlsl", "__pixel_shader", "ps_5_0", out err);
                if (psBytes == null)
                    throw new Exception("LightningRibbon.hlsl PS compile failed: " + err);

                _vs = new VertexShader(dev, vsBytes);
                _ps = new PixelShader(dev, psBytes);

                int stride = Marshal.SizeOf(typeof(LightningSegmentGpu));
                _segBuf = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = MaxSegments * stride,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = stride,
                });
                _segSrv = new ShaderResourceView(dev, _segBuf);

                _gpuReady = true;
                _initError = null;
                _initCount++;
                Log("LightningPass initialized (LightningRibbon.hlsl + dynamic StructuredBuffer MaxSegments=" + MaxSegments + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("LightningPass shader/buffer init FAILED (layer disabled): " + ex);
                DisposeGpuResources();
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

            if (cfg == null
                || (!cfg.EnableLightning && !cfg.EnableMeteorFx)
                || snap == null
                || snap.LightningSegmentCount == 0
                || !IsHealthy)
            {
                Volatile.Write(ref _uploadedSegmentCount, 0);
                _lastUploadedSnap = (snap != null && snap.LightningSegmentCount == 0) ? snap : null;
                _lastUploadedSeq = snap != null ? snap.Sequence : -1;
                return;
            }

            // Ring-reused snapshots (G2) keep their reference, so also compare the publish sequence
            if (ReferenceEquals(snap, _lastUploadedSnap) && snap.Sequence == _lastUploadedSeq)
                return;

            if (!EnsureResources(dev))
                return;

            UploadSegments(immediateCtx, snap);
        }

        public int UploadSegments(DxDeviceContext ctx, WeatherFrameSnapshot snap)
        {
            if (ctx == null || snap == null || snap.LightningSegmentCount == 0)
            {
                Volatile.Write(ref _uploadedSegmentCount, 0);
                _lastUploadedSnap = snap;
                _lastUploadedSeq = snap != null ? snap.Sequence : -1;
                return 0;
            }

            DxDevice dev = _shared.Device ?? ctx.Device;
            if (!EnsureResources(dev))
                return 0;

            int count = Math.Min(Math.Min(snap.LightningSegmentCount, snap.LightningSegments.Length), MaxSegments);
            for (int i = 0; i < count; i++)
            {
                LightningSegment seg = snap.LightningSegments[i];
                Vector3 col = ResolveSegmentColor(snap, seg);
                float tierNorm = seg.BranchTier < 0
                    ? -(0.02f + Math.Min(1.0f, (-seg.BranchTier - 1) / 6.0f))
                    : (seg.BranchTier <= 0 ? 0f : (seg.BranchTier >= 3 ? 1f : (seg.BranchTier / 3.0f)));
                _uploadScratch[i] = new LightningSegmentGpu
                {
                    StartX = SanitizeFinite(seg.StartLocal.X, 0f),
                    StartY = SanitizeFinite(seg.StartLocal.Y, 0f),
                    StartZ = SanitizeFinite(seg.StartLocal.Z, 0f),
                    Width = SanitizeFinite(seg.Width, 0f),
                    EndX = SanitizeFinite(seg.EndLocal.X, 0f),
                    EndY = SanitizeFinite(seg.EndLocal.Y, 0f),
                    EndZ = SanitizeFinite(seg.EndLocal.Z, 0f),
                    Brightness = SanitizeFinite(seg.Brightness, 0f),
                    ColorR = col.X,
                    ColorG = col.Y,
                    ColorB = col.Z,
                    ColorA = tierNorm,
                };
            }

            var box = ctx.MapSubresource(_segBuf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                Utilities.Write(box.DataPointer, _uploadScratch, 0, count);
            }
            finally
            {
                ctx.UnmapSubresource(_segBuf, 0);
            }

            Volatile.Write(ref _uploadedSegmentCount, count);
            _lastUploadedSnap = snap;
            _lastUploadedSeq = snap.Sequence;
            return count;
        }

        void DrawAfterAtmosphere(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;

            if (_disposed
                || cfg == null
                || (!cfg.EnableLightning && !cfg.EnableMeteorFx)
                || snap == null
                || snap.LightningSegmentCount == 0
                || !IsHealthy)
            {
                _idleSkips++;
                return;
            }

            if (!_shared.GpuReady || !_shared.HasUploadedOnce || !_gpuReady)
            {
                _idleSkips++;
                return;
            }

            int segCount = Volatile.Read(ref _uploadedSegmentCount);
            if (segCount <= 0 || _segSrv == null || _vs == null || _ps == null)
            {
                _idleSkips++;
                return;
            }

            var ctx = sc.DeviceContext;
            if (ctx == null || sc.RenderContext == null)
                return;

            var h = RenderBus.Handles;
            if (h == null) return;

            object gb = h.GetGBufferMain();
            object lbuffer = sc.LBuffer ?? h.GetLiveLBuffer(gb);
            object depthStencil = sc.DepthStencil ?? h.GetLiveDepth(gb);
            var depthSrv = h.GetLiveDepthRawSrv(depthStencil);
            if (lbuffer == null || depthSrv == null)
                return;

            int timerSlot = -1;
            try
            {
                timerSlot = _shared.Timer.Begin(GpuLayerId.Lightning, ctx);

                // Bind ONLY LBuffer RTV (no DSV!) before binding depth SRV t66 to prevent D3D11 SRV/DSV hazard.
                h.SetScreenViewport(sc.RenderContext);
                h.SetRtv(sc.RenderContext, lbuffer);
                h.SetBlendAdditive(sc.RenderContext);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _ps);

                _shared.BindSharedVertexResources(ctx);
                _shared.BindSharedPixelResources(ctx);
                ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotLightningSegments, _segSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                _shared.BindWaterSurfaceMap(ctx, RenderBus.GetDevice() ?? _shared.Device, RenderBus.CurrentFrameGen, snap != null ? snap.PlanetEntityId : 0L);

                h.DrawInstanced(sc.RenderContext, 6, segCount, 0, 0);
                _activeDraws++;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("LightningPass runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Lightning, ctx, timerSlot);
                try { ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotLightningSegments, null); } catch { }
                try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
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
                try { _shared.UnbindSharedVertexResources(ctx); } catch { }
                try { _shared.UnbindSharedPixelResources(ctx); } catch { }
                try { RenderBus.UnbindOwned(_owner, ctx); } catch { }
            }
        }

        static Vector3 ResolveSegmentColor(WeatherFrameSnapshot snap, LightningSegment seg)
        {
            float sr = Math.Max(0f, SanitizeFinite(seg.Color.X, 0f));
            float sg = Math.Max(0f, SanitizeFinite(seg.Color.Y, 0f));
            float sb = Math.Max(0f, SanitizeFinite(seg.Color.Z, 0f));
            if (sr * sr + sg * sg + sb * sb > 1e-6f)
                return new Vector3(sr, sg, sb);

            if (snap.LightningLights != null && snap.LightningLightCount > 0)
            {
                Vector3 mid = (seg.StartLocal + seg.EndLocal) * 0.5f;
                int limit = Math.Min(snap.LightningLightCount, snap.LightningLights.Length);
                int bestIdx = -1;
                float bestDistSq = float.MaxValue;
                for (int i = 0; i < limit; i++)
                {
                    Vector3 d = snap.LightningLights[i].PosLocal - mid;
                    float dSq = d.LengthSquared();
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestIdx = i;
                    }
                }
                if (bestIdx >= 0)
                {
                    Vector3 c = snap.LightningLights[bestIdx].Color;
                    float r = Math.Max(0f, SanitizeFinite(c.X, 0f));
                    float g = Math.Max(0f, SanitizeFinite(c.Y, 0f));
                    float b = Math.Max(0f, SanitizeFinite(c.Z, 0f));
                    if (r * r + g * g + b * b > 1e-6f)
                        return new Vector3(r, g, b);
                }
            }
            return new Vector3(0.74f, 0.90f, 1.0f);
        }

        static float SanitizeFinite(float v, float fallback)
        {
            return (float.IsNaN(v) || float.IsInfinity(v)) ? fallback : v;
        }

        void DisposeGpuResources()
        {
            _gpuReady = false;
            _lastUploadedSnap = null;
            _uploadedSegmentCount = 0;
            DisposeObj(ref _segSrv);
            DisposeObj(ref _segBuf);
            DisposeObj(ref _vs);
            DisposeObj(ref _ps);
            _gpuDevice = null;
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
            DisposeGpuResources();
        }

        void Log(string msg)
        {
            if (_log != null) _log(msg);
        }
    }
}
