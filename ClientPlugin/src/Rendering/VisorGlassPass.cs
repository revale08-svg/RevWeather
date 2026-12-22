using System;
using System.Runtime.InteropServices;
using VRageMath;

#if !WEATHER_NO_GAME
using System.Threading;
using RevRenderBus;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Matches VisorGlass.hlsl cbuffer VisorPassCB : register(b10) byte-for-byte
    /// (3 float4s = 48 bytes, 16-byte aligned).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VisorPassCbData
    {
        public CbFloat4 VisorLevels; // x=rain, y=frost, z=grit, w=intensityScale
        public CbFloat4 VisorMotion; // x=gravX, y=gravY, z=windX, w=windY
        public CbFloat4 VisorMeta;   // x=timeSeconds, y=aspect, z=lightningFlash, w=archetype + 0.49 * reentryPlasma01

        public static int CbByteSize
        {
            get { return Marshal.SizeOf(typeof(VisorPassCbData)); }
        }

        /// <summary>Plasma is packed into the fractional part of VisorMeta.w; 0.49 keeps (int)(w + 0.5) == archetype.</summary>
        public const float PlasmaPackScale = 0.49f;
        public const float PlasmaDrawThreshold = 0.02f;

        /// <summary>
        /// Reentry plasma level the visor pass may draw: first-person, closed helmet OR closed cockpit, plasma enabled
        /// (layers sharing cfg.EnableVisor), above the 0.02 draw threshold; otherwise exactly 0.
        /// </summary>
        public static float ResolveCockpitPlasma01(WeatherFrameSnapshot snap, WeatherConfig cfg)
        {
            if (snap == null || (cfg != null && (!cfg.EnableReentryPlasma || !cfg.EnableVisor)))
                return 0f;
            if (!snap.IsFirstPerson || !(snap.HelmetEnabled || snap.InClosedCockpit))
                return 0f;
            float p = SanitizeClamp(snap.LocalCockpitPlasma01, 0f, 1f);
            return p > PlasmaDrawThreshold ? p : 0f;
        }

        public static VisorPassCbData Pack(WeatherFrameSnapshot snap, WeatherConfig cfg, int fullW, int fullH)
        {
            var cb = default(VisorPassCbData);
            if (snap == null)
                return cb;

            float aspect = (fullW > 0 && fullH > 0)
                ? ((float)fullW / (float)fullH)
                : (16.0f / 9.0f);

            bool enabled = cfg == null || cfg.EnableVisor;
            float intensity = enabled
                ? SanitizeClamp(cfg != null ? cfg.VisorIntensity : snap.VisorIntensity, 0f, 2f)
                : 0f;

            // Rain/frost/grit never render inside a closed cockpit (only the reentry plasma rim may).
            bool weatherVisor = intensity > 0.001f && snap.IsFirstPerson && snap.HelmetEnabled && !snap.InClosedCockpit;
            float rain = weatherVisor
                ? Math.Max(SanitizeClamp(snap.VisorRain, 0f, 1f), snap.VisorDropCount > 0 ? 0.05f : 0f)
                : 0f;
            float frost = weatherVisor ? SanitizeClamp(snap.VisorFrost, 0f, 1f) : 0f;
            float grit = weatherVisor ? SanitizeClamp(snap.VisorGrit, 0f, 1f) : 0f;
            float plasma = ResolveCockpitPlasma01(snap, cfg);

            float gx = SanitizeFinite(snap.VisorScreenGravX, 0f);
            float gy = SanitizeFinite(snap.VisorScreenGravY, 1f);
            if (gx * gx + gy * gy < 1e-4f)
            {
                gx = 0f;
                gy = 1f;
            }

            cb.VisorLevels = new CbFloat4(rain, frost, grit, intensity);
            cb.VisorMotion = new CbFloat4(
                gx,
                gy,
                SanitizeClamp(snap.VisorWindX, -1.5f, 1.5f),
                SanitizeClamp(snap.VisorWindY, -1.5f, 1.5f));
            cb.VisorMeta = new CbFloat4(
                SanitizeFinite(snap.TimeSeconds, 0f),
                SanitizeClamp(aspect, 0.25f, 6.0f),
                SanitizeClamp(snap.LightningFlashIntensity, 0f, 4.0f),
                (float)(int)snap.EffectiveArchetype + plasma * PlasmaPackScale);
            return cb;
        }

        static float SanitizeFinite(float v, float fallback)
        {
            return (float.IsNaN(v) || float.IsInfinity(v)) ? fallback : v;
        }

        static float SanitizeClamp(float v, float lo, float hi)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return lo;
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }

#if !WEATHER_NO_GAME
    /// <summary>
    /// Layer 5b (AfterTransparent, order 30): First-person closed-helmet visor optics pass.
    /// Zero-cost immediate bypass (never calls GetSceneCopy()) unless helmet is closed outdoors
    /// on foot in first-person with active visor accumulation.
    /// </summary>
    public sealed class VisorGlassPass : IDisposable
    {
        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;

        bool _registered;
        bool _shadersReady;
        bool _initFailed;
        bool _faulted;
        bool _disposed;
        string _initError;

        DxDevice _shaderDevice;
        VertexShader _vs;
        PixelShader _ps;
        DxBuffer _visorCb;
        DxBuffer _visorDropsBuf;
        ShaderResourceView _visorDropsSrv;
        DxBuffer _visorTilesBuf;
        ShaderResourceView _visorTilesSrv;
        static readonly uint[] EmptyTiles = new uint[VisorDropletSim.TileBufferInts];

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
                    && !_shared.Timer.IsLayerTripped(GpuLayerId.Visor);
            }
        }

        public double AverageGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetLayerAverageMs(GpuLayerId.Visor) : 0.0; }
        }

        public double LastGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Visor).LastMs : 0.0; }
        }

        public double PeakGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Visor).PeakMs : 0.0; }
        }

        public bool SafetyTripped
        {
            get { return _shared != null && _shared.Timer.IsLayerTripped(GpuLayerId.Visor); }
        }

        public string SafetyReason
        {
            get
            {
                if (_shared == null || !_shared.Timer.CutoffEnabled) return null;
                var b = _shared.Timer.GetBudget(GpuLayerId.Visor);
                if (b.IsTripped) return b.TripReason;
                if (_shared.Timer.CombinedBudget.IsTripped) return _shared.Timer.CombinedBudget.TripReason;
                return null;
            }
        }

        public bool GpuReady { get { return _shadersReady && _shared != null && _shared.GpuReady; } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDraws { get { return Volatile.Read(ref _activeDraws); } }
        public long IdleSkips { get { return Volatile.Read(ref _idleSkips); } }

        public VisorGlassPass(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".AfterTransparent.VisorGlass";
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
                    order: 30,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteLBuffer,
                    callback: DrawAfterTransparent,
                    maxFaults: 3);

                _registered = true;
                Log("VisorGlassPass registered on RevRenderBus (AfterTransparent order=30 hooked=" + RenderBus.IsStageHooked(RenderStage.AfterTransparent) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "VisorGlassPass registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            if (_shared != null)
                _shared.Timer.ResetLayer(GpuLayerId.Visor);
        }

        bool EnsureGpuResources()
        {
            if (_initFailed || _disposed) return false;
            if (!_shared.GpuReady) return false;

            DxDevice dev = _shared.Device;
            if (dev == null) return false;
            if (_shadersReady && _visorCb != null && SharedGpuResources.SameDevice(dev, _shaderDevice))
                return true;

            DisposeGpuResources();
            _shaderDevice = dev;

            try
            {
                string err;
                byte[] vsBytes = _shared.CompileShader("VisorGlass.hlsl", "__vertex_shader", "vs_5_0", out err);
                if (vsBytes == null)
                    throw new Exception("VisorGlass.hlsl VS compile failed: " + err);

                byte[] psBytes = _shared.CompileShader("VisorGlass.hlsl", "__pixel_shader", "ps_5_0", out err);
                if (psBytes == null)
                    throw new Exception("VisorGlass.hlsl PS compile failed: " + err);

                _vs = new VertexShader(dev, vsBytes);
                _ps = new PixelShader(dev, psBytes);

                int cbBytes = ((VisorPassCbData.CbByteSize + 15) / 16) * 16;
                _visorCb = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = cbBytes,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });

                int dropStride = Marshal.SizeOf(typeof(VisorDropGpu));
                _visorDropsBuf = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = VisorDropletSim.MaxGpuDrops * dropStride,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = dropStride,
                });
                _visorDropsSrv = new ShaderResourceView(dev, _visorDropsBuf);

                _visorTilesBuf = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = VisorDropletSim.TileBufferInts * sizeof(uint),
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = sizeof(uint),
                });
                _visorTilesSrv = new ShaderResourceView(dev, _visorTilesBuf);

                _shadersReady = true;
                _initError = null;
                Log("VisorGlassPass shaders, VisorPassCB & stateful droplet buffers initialized (VisorGlass.hlsl)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("VisorGlassPass init FAILED (layer disabled): " + ex);
                DisposeGpuResources();
                return false;
            }
        }

        void DrawAfterTransparent(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;
            bool canDrawWeatherVisor = snap != null && snap.HasActiveVisor && snap.IsFirstPerson && snap.HelmetEnabled
                && !snap.InClosedCockpit && cfg != null && cfg.VisorIntensity > 0.001f;
            float plasma01 = VisorPassCbData.ResolveCockpitPlasma01(snap, cfg);

            // Strict zero-cost bypass BEFORE borrowing a scene copy
            if (_disposed
                || cfg == null
                || !cfg.EnableVisor
                || snap == null
                || !(canDrawWeatherVisor || plasma01 > 0f)
                || !IsHealthy
                || !_shared.GpuReady
                || !_shared.HasUploadedOnce)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            var ctx = sc.DeviceContext;
            var h = RenderBus.Handles;
            if (ctx == null || sc.RenderContext == null || h == null)
                return;

            if (!EnsureGpuResources())
                return;

            object gb = h.GetGBufferMain();
            object lbuffer = sc.LBuffer ?? h.GetLiveLBuffer(gb);
            if (lbuffer == null)
                return;

            object sceneCopy = sc.GetSceneCopy();
            var sceneSrv = h.GetRawSrv(sceneCopy);
            if (sceneSrv == null)
                return;

            int fullW = 1920;
            int fullH = 1080;
            int probeW, probeH;
            if (RenderReflectionCache.TryGetResourceSize(h, lbuffer, out probeW, out probeH))
            {
                fullW = probeW;
                fullH = probeH;
            }

            int timerSlot = -1;
            try
            {
                VisorPassCbData cbData = VisorPassCbData.Pack(snap, cfg, fullW, fullH);
                UploadCb(ctx, _visorCb, ref cbData);
                UploadVisorDropBuffers(ctx, snap.VisorDrops, snap.VisorDropCount, snap.VisorTiles);

                timerSlot = _shared.Timer.Begin(GpuLayerId.Visor, ctx);

                h.SetScreenViewport(sc.RenderContext);
                h.SetRtv(sc.RenderContext, lbuffer);
                if (h.SetBlendState != null)
                    h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _ps);

                _shared.BindSharedPixelResources(ctx);
                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotVisorPassCb, _visorCb);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSceneOrGb0, sceneSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotGb1, _visorDropsSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotGb2, _visorTilesSrv);

                h.Draw(sc.RenderContext, 3, 0);
                Interlocked.Increment(ref _activeDraws);
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("VisorGlassPass runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Visor, ctx, timerSlot);
                try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSceneOrGb0, null); } catch { }
                try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotGb1, null); } catch { }
                try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotGb2, null); } catch { }
                try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotVisorPassCb, null); } catch { }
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
                try { _shared.UnbindSharedPixelResources(ctx); } catch { }
                try { RenderBus.UnbindOwned(_owner, ctx); } catch { }
            }
        }

        static void UploadCb(DxDeviceContext ctx, DxBuffer buf, ref VisorPassCbData data)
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

        void UploadVisorDropBuffers(DxDeviceContext ctx, VisorDropGpu[] drops, int dropCount, uint[] tiles)
        {
            if (_visorDropsBuf == null || _visorTilesBuf == null)
                return;

            int safeCount = (drops != null && dropCount > 0) ? Math.Min(Math.Min(dropCount, drops.Length), VisorDropletSim.MaxGpuDrops) : 0;
            if (safeCount > 0)
            {
                var dropBox = ctx.MapSubresource(_visorDropsBuf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                try
                {
                    // R4: blittable bulk copy (no per-drop Marshal.StructureToPtr boxing)
                    SharpDX.Utilities.Write(dropBox.DataPointer, drops, 0, safeCount);
                }
                finally
                {
                    ctx.UnmapSubresource(_visorDropsBuf, 0);
                }
            }

            uint[] tileData = safeCount > 0 && tiles != null && tiles.Length >= VisorDropletSim.TileBufferInts
                ? tiles : EmptyTiles;

            var tileBox = ctx.MapSubresource(_visorTilesBuf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                SharpDX.Utilities.Write(tileBox.DataPointer, tileData, 0, VisorDropletSim.TileBufferInts);
            }
            finally
            {
                ctx.UnmapSubresource(_visorTilesBuf, 0);
            }
        }

        void DisposeGpuResources()
        {
            _shadersReady = false;
            try { if (_visorDropsSrv != null) _visorDropsSrv.Dispose(); } catch { }
            try { if (_visorDropsBuf != null) _visorDropsBuf.Dispose(); } catch { }
            try { if (_visorTilesSrv != null) _visorTilesSrv.Dispose(); } catch { }
            try { if (_visorTilesBuf != null) _visorTilesBuf.Dispose(); } catch { }
            try { if (_visorCb != null) _visorCb.Dispose(); } catch { }
            try { if (_vs != null) _vs.Dispose(); } catch { }
            try { if (_ps != null) _ps.Dispose(); } catch { }
            _visorDropsSrv = null;
            _visorDropsBuf = null;
            _visorTilesSrv = null;
            _visorTilesBuf = null;
            _visorCb = null;
            _vs = null;
            _ps = null;
            _shaderDevice = null;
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
#endif
}
