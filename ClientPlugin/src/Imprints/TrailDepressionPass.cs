#if !WEATHER_NO_GAME
using System;
using System.Collections.Generic;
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
    /// v0.5.3 high-res vanilla-stencil trail depression (BeforeLighting order 103: after SurfaceCoatingPass order 100,
    /// before GridWearPass order 105). Re-projects Keen's trail decal boxes captured by TrailBatchCapture and shades a
    /// depression + displaced rim from a lazily GPU-baked Poisson depth map of Keen's own NormalmapTexture.
    /// Reads GB0 / GB1 copies (post-WeatherCoat albedo); writes GB0 rgb, GB1 AO (.b, Min blend) and GB2 gloss (.g) only.
    /// </summary>
    public sealed class TrailDepressionPass : IDisposable
    {
        const GpuLayerId ImprintsLayer = GpuLayerId.TrailDepression;
        const int SlotTrailCb = SharedGpuSlotMap.SlotCloudPassCb;       // b10
        const int SlotInstancesVs = SharedGpuSlotMap.SlotLightningSegments; // t78
        const int SlotInstancesPs = SharedGpuSlotMap.SlotImprintData;   // t85
        const int SlotDepthRim = SharedGpuSlotMap.SlotImprintAlt;       // t86
        const int SlotNormal = SharedGpuSlotMap.SlotSpotShadow4;        // t87
        const int SlotAlpha = SharedGpuSlotMap.SlotSpotShadow5;         // t88

        const int BakeSize = 256;
        const int BakeCacheCap = 64;
        const int MaxBakesPerFrame = 2;
        const float MaxDrawDist = 220f;

        static readonly string[] BakeEntryPoints =
        {
            "CsExtractGrad", "CsDivAndFftRow", "CsFftColPoissonIfftCol", "CsIfftRowAndBorder",
            "CsMeasureScale", "CsFinalizeStats", "CsNormalizeWrite",
        };

        static Type _gbCopyType;
        static Func<object, object> _getGbuffer1CopyRtv;
        static Type _rcType;
        static Action<object> _resetComputeStageCache;

        struct BakeKey : IEquatable<BakeKey>
        {
            public readonly int MaterialId;
            public readonly int MaterialIndex;
            public readonly IntPtr NormalSrvPtr;

            public BakeKey(int materialId, int materialIndex, IntPtr normalSrvPtr)
            {
                MaterialId = materialId;
                MaterialIndex = materialIndex;
                NormalSrvPtr = normalSrvPtr;
            }

            public bool Equals(BakeKey o)
            {
                return MaterialId == o.MaterialId && MaterialIndex == o.MaterialIndex && NormalSrvPtr == o.NormalSrvPtr;
            }

            public override bool Equals(object obj)
            {
                return obj is BakeKey && Equals((BakeKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = MaterialId;
                    h = h * 397 ^ MaterialIndex;
                    h = h * 397 ^ NormalSrvPtr.GetHashCode();
                    return h;
                }
            }
        }

        sealed class BakeEntry
        {
            public Texture2D Tex;
            public ShaderResourceView Srv;
            public UnorderedAccessView Uav;

            public void Dispose()
            {
                if (Uav != null) { try { Uav.Dispose(); } catch { } Uav = null; }
                if (Srv != null) { try { Srv.Dispose(); } catch { } Srv = null; }
                if (Tex != null) { try { Tex.Dispose(); } catch { } Tex = null; }
            }
        }

        readonly SharedGpuResources _shared;
        readonly TrailBatchCapture _capture;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        readonly object _resLock = new object();
        readonly TrailInstanceGpu[] _snapInstances = new TrailInstanceGpu[TrailBatchCapture.MaxInstances];
        readonly TrailBatchMeta[] _snapBatches = new TrailBatchMeta[TrailBatchCapture.MaxBatches];
        readonly Dictionary<BakeKey, BakeEntry> _bakeCache = new Dictionary<BakeKey, BakeEntry>(BakeCacheCap);
        readonly List<BakeKey> _bakeOrder = new List<BakeKey>(BakeCacheCap);
        readonly ComputeShader[] _bakeCs = new ComputeShader[BakeEntryPoints.Length];
        readonly UnorderedAccessView[] _bakeUavs = new UnorderedAccessView[4];
        readonly DxBuffer[] _bakeBufs = new DxBuffer[4];

        bool _registered;
        volatile bool _gpuReady;
        volatile bool _initFailed;
        volatile bool _faulted;
        volatile bool _disposed;
        string _initError;
        DxDevice _gpuDevice;

        VertexShader _vs;
        PixelShader _ps;
        DxBuffer _instBuf;
        ShaderResourceView _instSrv;
        DxBuffer _trailCb;
        SamplerState _bakeSampler;
        BlendState _blend;
        RasterizerState _cullFront;

        long _activeDraws;
        long _idleSkips;
        int _bakedCount;
        int _lastCaptureGeneration = -1;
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

        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long IdleSkips { get { return _idleSkips; } }
        public int BakedStencilCount { get { return Volatile.Read(ref _bakedCount); } }
        public double AverageGpuMs { get { return GetLayerAverageMsSafe(_shared.Timer, ImprintsLayer); } }
        public bool SafetyTripped { get { return IsLayerTrippedSafe(_shared.Timer, ImprintsLayer); } }

        public TrailDepressionPass(SharedGpuResources shared, TrailBatchCapture capture, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            if (capture == null) throw new ArgumentNullException("capture");
            _shared = shared;
            _capture = capture;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".BeforeLighting.TrailDepression";
        }

        void Log(string message) { if (_log != null) _log(message); }

        public void ResetSession()
        {
            _capture.Clear();
            if (Monitor.TryEnter(_resLock))
            {
                try { DisposeBakeCacheLocked(); }
                finally { Monitor.Exit(_resLock); }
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
                    order: 103,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteGBuffer,
                    callback: DrawBeforeLighting,
                    maxFaults: 3);
                _registered = true;
                Log("TrailDepressionPass registered (BeforeLighting order 103)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("TrailDepressionPass register failed: " + ex);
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

            // RT0: GB0 albedo, SrcAlpha / InvSrcAlpha, RGB only
            blendDesc.RenderTarget[0].IsBlendEnabled = true;
            blendDesc.RenderTarget[0].SourceBlend = BlendOption.SourceAlpha;
            blendDesc.RenderTarget[0].DestinationBlend = BlendOption.InverseSourceAlpha;
            blendDesc.RenderTarget[0].BlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[0].SourceAlphaBlend = BlendOption.Zero;
            blendDesc.RenderTarget[0].DestinationAlphaBlend = BlendOption.One;
            blendDesc.RenderTarget[0].AlphaBlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[0].RenderTargetWriteMask = ColorWriteMaskFlags.Red | ColorWriteMaskFlags.Green | ColorWriteMaskFlags.Blue;

            // RT1: GB1 AO only (Blue, Min) - leaves Keen's packed normal in .xy untouched
            blendDesc.RenderTarget[1].IsBlendEnabled = true;
            blendDesc.RenderTarget[1].SourceBlend = BlendOption.One;
            blendDesc.RenderTarget[1].DestinationBlend = BlendOption.One;
            blendDesc.RenderTarget[1].BlendOperation = BlendOperation.Minimum;
            blendDesc.RenderTarget[1].SourceAlphaBlend = BlendOption.Zero;
            blendDesc.RenderTarget[1].DestinationAlphaBlend = BlendOption.One;
            blendDesc.RenderTarget[1].AlphaBlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[1].RenderTargetWriteMask = ColorWriteMaskFlags.Blue;

            // RT2: GB2 gloss only (Green), SrcAlpha / InvSrcAlpha
            blendDesc.RenderTarget[2].IsBlendEnabled = true;
            blendDesc.RenderTarget[2].SourceBlend = BlendOption.SourceAlpha;
            blendDesc.RenderTarget[2].DestinationBlend = BlendOption.InverseSourceAlpha;
            blendDesc.RenderTarget[2].BlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[2].SourceAlphaBlend = BlendOption.Zero;
            blendDesc.RenderTarget[2].DestinationAlphaBlend = BlendOption.One;
            blendDesc.RenderTarget[2].AlphaBlendOperation = BlendOperation.Add;
            blendDesc.RenderTarget[2].RenderTargetWriteMask = ColorWriteMaskFlags.Green;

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
                byte[] vs = _shared.CompileShader("TrailDepressionDecal.hlsl", "vs_main", "vs_5_0", out err);
                if (vs == null) throw new Exception("VS: " + err);
                byte[] ps = _shared.CompileShader("TrailDepressionDecal.hlsl", "ps_main", "ps_5_0", out err);
                if (ps == null) throw new Exception("PS: " + err);
                _vs = new VertexShader(device, vs);
                _ps = new PixelShader(device, ps);

                for (int i = 0; i < BakeEntryPoints.Length; i++)
                {
                    byte[] cs = _shared.CompileShader("TrailDepthBake.hlsl", BakeEntryPoints[i], "cs_5_0", out err);
                    if (cs == null) throw new Exception(BakeEntryPoints[i] + ": " + err);
                    _bakeCs[i] = new ComputeShader(device, cs);
                }

                int stride = Marshal.SizeOf(typeof(TrailInstanceGpu));
                if (stride != TrailInstanceGpu.GpuByteSize)
                    throw new InvalidOperationException("TrailInstanceGpu stride mismatch");
                if (Marshal.SizeOf(typeof(TrailDepressionCbData)) != TrailDepressionCbData.CbByteSize)
                    throw new InvalidOperationException("TrailDepressionCbData size mismatch");

                _instBuf = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = TrailBatchCapture.MaxInstances * stride,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = stride,
                });
                _instSrv = new ShaderResourceView(device, _instBuf);

                _trailCb = new DxBuffer(device, new BufferDescription
                {
                    SizeInBytes = TrailDepressionCbData.CbByteSize,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });

                // Baker scratch: GradBuf, FftBufA, FftBufB (65536 float2) + RowStats (516 float4: [0..255] pass1, [256..511] pass2, [512] final)
                int[] sizes = { BakeSize * BakeSize * 8, BakeSize * BakeSize * 8, BakeSize * BakeSize * 8, 516 * 16 };
                int[] strides = { 8, 8, 8, 16 };
                for (int i = 0; i < 4; i++)
                {
                    _bakeBufs[i] = new DxBuffer(device, new BufferDescription
                    {
                        SizeInBytes = sizes[i],
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.UnorderedAccess,
                        CpuAccessFlags = CpuAccessFlags.None,
                        OptionFlags = ResourceOptionFlags.BufferStructured,
                        StructureByteStride = strides[i],
                    });
                    _bakeUavs[i] = new UnorderedAccessView(device, _bakeBufs[i]);
                }

                _bakeSampler = new SamplerState(device, new SamplerStateDescription
                {
                    Filter = Filter.MinMagMipLinear,
                    AddressU = TextureAddressMode.Wrap,
                    AddressV = TextureAddressMode.Wrap,
                    AddressW = TextureAddressMode.Wrap,
                    ComparisonFunction = Comparison.Never,
                    MinimumLod = 0f,
                    MaximumLod = float.MaxValue,
                });

                CreateDrawStates(device, ref _blend, ref _cullFront);

                _gpuReady = true;
                _initError = null;
                Log("TrailDepressionPass initialized (TrailDepressionDecal.hlsl + TrailDepthBake.hlsl, max instances=" + TrailBatchCapture.MaxInstances + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("TrailDepressionPass GPU init FAILED: " + ex);
                DisposeGpuResourcesLocked();
                return false;
            }
        }

        /// <summary>
        /// Runs the 7-dispatch Poisson bake of normalSrv into outUav (256x256 R8G8B8A8_UNorm). bakeUavs = { GradBuf, FftBufA, FftBufB, RowStats }
        /// at CS u0..u3, outUav at u4, normalSrv at t0, linearWrap at s0. ALL CS bindings are cleared before returning
        /// (on success and on exception) so outUav's SRV may be bound to the PS afterwards.
        /// </summary>
        public static bool BakeDepthTextureOnContext(
            DxDeviceContext ctx,
            ComputeShader[] bakeCs,
            SamplerState linearWrap,
            ShaderResourceView normalSrv,
            UnorderedAccessView[] bakeUavs,
            UnorderedAccessView outUav)
        {
            if (ctx == null || bakeCs == null || bakeCs.Length < 7 || bakeUavs == null || bakeUavs.Length < 4
                || normalSrv == null || outUav == null || linearWrap == null)
                return false;

            var cs = ctx.ComputeShader;
            try
            {
                cs.SetShaderResource(0, normalSrv);
                cs.SetSampler(0, linearWrap);
                for (int i = 0; i < 4; i++)
                    cs.SetUnorderedAccessView(i, bakeUavs[i]);
                cs.SetUnorderedAccessView(4, outUav);

                cs.Set(bakeCs[0]); ctx.Dispatch(1, BakeSize, 1);
                cs.Set(bakeCs[1]); ctx.Dispatch(1, BakeSize, 1);
                cs.Set(bakeCs[2]); ctx.Dispatch(BakeSize, 1, 1);
                cs.Set(bakeCs[3]); ctx.Dispatch(1, BakeSize, 1);
                cs.Set(bakeCs[4]); ctx.Dispatch(1, BakeSize, 1);
                cs.Set(bakeCs[5]); ctx.Dispatch(1, 1, 1);
                cs.Set(bakeCs[6]); ctx.Dispatch(BakeSize / 16, BakeSize / 16, 1);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                // D3D11 hazard rule: a UAV must not stay bound while its SRV is bound to the PS.
                try { cs.SetShaderResource(0, null); } catch { }
                try { cs.SetSampler(0, null); } catch { }
                for (int i = 0; i < 5; i++)
                    try { cs.SetUnorderedAccessView(i, null); } catch { }
                try { cs.Set(null); } catch { }
            }
        }

        BakeEntry GetOrBakeLocked(DxDevice dev, DxDeviceContext ctx, object renderCtx, BakeKey key, ShaderResourceView normalSrv, ref int bakesThisFrame)
        {
            BakeEntry entry;
            if (_bakeCache.TryGetValue(key, out entry))
                return entry;
            if (bakesThisFrame >= MaxBakesPerFrame)
                return null;
            bakesThisFrame++;

            entry = new BakeEntry();
            try
            {
                entry.Tex = new Texture2D(dev, new Texture2DDescription
                {
                    Width = BakeSize,
                    Height = BakeSize,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
                    CpuAccessFlags = CpuAccessFlags.None,
                    OptionFlags = ResourceOptionFlags.None,
                });
                entry.Srv = new ShaderResourceView(dev, entry.Tex);
                entry.Uav = new UnorderedAccessView(dev, entry.Tex);
            }
            catch (Exception ex)
            {
                entry.Dispose();
                Log("TrailDepressionPass bake texture create failed: " + ex.Message);
                return null;
            }

            bool baked = BakeDepthTextureOnContext(ctx, _bakeCs, _bakeSampler, normalSrv, _bakeUavs, entry.Uav);
            // Keen's MyComputeStage shadows CS shader / UAV state; our raw-context bake desynced it.
            ResetComputeStageCache(renderCtx);
            if (!baked)
            {
                entry.Dispose();
                return null;
            }

            if (_bakeOrder.Count >= BakeCacheCap)
            {
                BakeKey oldest = _bakeOrder[0];
                _bakeOrder.RemoveAt(0);
                BakeEntry old;
                if (_bakeCache.TryGetValue(oldest, out old))
                {
                    _bakeCache.Remove(oldest);
                    old.Dispose();
                }
            }
            _bakeCache[key] = entry;
            _bakeOrder.Add(key);
            Volatile.Write(ref _bakedCount, _bakeCache.Count);
            return entry;
        }

        static ShaderResourceView ResolveSrv(Render11Handles h, object obj)
        {
            if (obj == null) return null;
            var srv = obj as ShaderResourceView;
            if (srv != null) return srv;
            try { return h.GetRawSrv(obj); }
            catch { return null; }
        }

        static object TryGetGbuffer1CopyRtv(object gb)
        {
            if (gb == null) return null;
            Type t = gb.GetType();
            if (!ReferenceEquals(_gbCopyType, t))
            {
                Func<object, object> d = null;
                try
                {
                    MethodInfo mi = t.GetMethod("GetGbuffer1CopyRtv", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null)
                        ?? t.GetMethod("GetGBuffer1CopyRtv", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                    if (mi != null && mi.ReturnType != typeof(void))
                    {
                        var p = System.Linq.Expressions.Expression.Parameter(typeof(object), "gb");
                        var call = System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Convert(p, t), mi);
                        d = System.Linq.Expressions.Expression.Lambda<Func<object, object>>(
                            System.Linq.Expressions.Expression.Convert(call, typeof(object)), p).Compile();
                    }
                }
                catch { d = null; }
                _getGbuffer1CopyRtv = d;
                _gbCopyType = t;
            }
            Func<object, object> f = _getGbuffer1CopyRtv;
            if (f == null) return null;
            try { return f(gb); }
            catch { return null; }
        }

        /// <summary>
        /// Clears Keen's MyComputeStage shadow cache (m_computeShader / m_uavs) on the render context after raw-context compute work,
        /// so the next Keen CS bind is not skipped as "already bound". Compiled once; no per-call allocation.
        /// </summary>
        static void ResetComputeStageCache(object rc)
        {
            if (rc == null) return;
            Type t = rc.GetType();
            if (!ReferenceEquals(_rcType, t))
            {
                Action<object> a = null;
                try { a = BuildResetComputeStage(t); }
                catch { a = null; }
                _resetComputeStageCache = a;
                _rcType = t;
            }
            Action<object> reset = _resetComputeStageCache;
            if (reset == null) return;
            try { reset(rc); }
            catch { }
        }

        static Action<object> BuildResetComputeStage(Type rcType)
        {
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var p = System.Linq.Expressions.Expression.Parameter(typeof(object), "rc");
            System.Linq.Expressions.Expression rcTyped = System.Linq.Expressions.Expression.Convert(p, rcType);
            System.Linq.Expressions.Expression stageExpr;
            PropertyInfo prop = rcType.GetProperty("ComputeShader", F);
            FieldInfo fld = prop == null ? rcType.GetField("ComputeShader", F) : null;
            if (prop != null) stageExpr = System.Linq.Expressions.Expression.Property(rcTyped, prop);
            else if (fld != null) stageExpr = System.Linq.Expressions.Expression.Field(rcTyped, fld);
            else return null;

            Type stageType = stageExpr.Type;
            if (stageType.IsValueType) return null;
            MethodInfo setUav = null;
            foreach (MethodInfo m in stageType.GetMethods(F))
            {
                ParameterInfo[] ps = m.GetParameters();
                if (m.Name == "SetUav" && !m.IsStatic && ps.Length == 2 && ps[0].ParameterType == typeof(int))
                {
                    setUav = m;
                    break;
                }
            }
            MethodInfo clear = stageType.GetMethod("ClearState", F, null, Type.EmptyTypes, null);
            if (setUav == null && clear == null) return null;

            var stage = System.Linq.Expressions.Expression.Variable(stageType, "stage");
            var body = new List<System.Linq.Expressions.Expression>();
            body.Add(System.Linq.Expressions.Expression.Assign(stage, stageExpr));
            var inner = new List<System.Linq.Expressions.Expression>();
            if (setUav != null)
            {
                Type argType = setUav.GetParameters()[1].ParameterType;
                for (int i = 0; i < 5; i++)
                    inner.Add(System.Linq.Expressions.Expression.Call(stage, setUav,
                        System.Linq.Expressions.Expression.Constant(i), System.Linq.Expressions.Expression.Default(argType)));
            }
            if (clear != null)
                inner.Add(System.Linq.Expressions.Expression.Call(stage, clear));
            inner.Add(System.Linq.Expressions.Expression.Empty());
            body.Add(System.Linq.Expressions.Expression.IfThen(
                System.Linq.Expressions.Expression.NotEqual(stage, System.Linq.Expressions.Expression.Constant(null, stageType)),
                System.Linq.Expressions.Expression.Block(typeof(void), inner)));
            body.Add(System.Linq.Expressions.Expression.Empty());
            return System.Linq.Expressions.Expression.Lambda<Action<object>>(
                System.Linq.Expressions.Expression.Block(typeof(void), new[] { stage }, body), p).Compile();
        }

        void DrawBeforeLighting(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            if (!_disposed && cfg != null && cfg.EnableImprints && ImprintSuppressionHooks.CaptureTrailBatches
                && IsHealthy && _shared.GpuReady && _shared.HasUploadedOnce)
                _capture.WaitForStagingIfInFlight(2);
            int totalInstances = _capture.InstanceCount;
            if (_disposed
                || cfg == null
                || !cfg.EnableImprints
                || !IsHealthy
                || !_capture.HasActive
                || totalInstances == 0
                || !_shared.GpuReady
                || !_shared.HasUploadedOnce)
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
            object borrowedGb0 = null;
            object borrowedGb1 = null;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken)
                    return;

                DxDevice frameDev = RenderBus.GetDevice();
                DxDevice currentDev = frameDev ?? ctx.Device;
                if (currentDev == null)
                    return;
                if (_gpuReady && !SharedGpuResources.SameDevice(currentDev, _gpuDevice))
                {
                    DisposeGpuResourcesLocked(); // device reset: rebuild below
                }
                if (!EnsureResourcesLocked(currentDev))
                    return;
                if (_disposed || _instSrv == null || _trailCb == null || _vs == null || _ps == null)
                {
                    _idleSkips++;
                    return;
                }

                if (_capture.Generation != _lastCaptureGeneration)
                {
                    DisposeBakeCacheLocked(); // capture Clear(): cached SRV pointers may be stale
                    _lastCaptureGeneration = _capture.Generation;
                }

                int batchCount;
                VRageMath.Vector3D capturedCamPos;
                bool hasCapturedCamPos;
                int total = _capture.CopySnapshot(_snapBatches, _snapInstances, out batchCount, out capturedCamPos, out hasCapturedCamPos);
                VRageMath.Vector3D currentCamPos;
                if (total > 0 && hasCapturedCamPos && ImprintSuppressionHooks.TryGetRenderCameraPosition(out currentCamPos))
                {
                    VRageMath.Vector3 delta = (VRageMath.Vector3)(capturedCamPos - currentCamPos);
                    float d2 = delta.LengthSquared();
                    if (d2 > 1e-10f && d2 < 1e6f)
                        TrailBatchCapture.RecenterInstances(_snapInstances, total, delta);
                }
                if (total <= 0 || batchCount <= 0)
                {
                    _idleSkips++;
                    return;
                }

                object gb = h.GetGBufferMain();
                object gb0 = h.GetGBuffer0(gb);
                object gb1 = h.GetGBuffer1(gb);
                var rtvs = h.GetGBufferRtvs(gb);
                var depthSrv = h.GetLiveDepthRawSrv(sc.DepthStencil);
                if (gb0 == null || gb1 == null || rtvs == null || rtvs.Length < 3 || depthSrv == null)
                    return;

                // Lazy bakes (max 2 new per frame) before any draw state is touched.
                int bakesThisFrame = 0;
                for (int b = 0; b < batchCount; b++)
                {
                    ShaderResourceView nrm = ResolveSrv(h, _snapBatches[b].NormalSrv);
                    if (nrm != null && !nrm.IsDisposed && nrm.NativePointer != IntPtr.Zero)
                        GetOrBakeLocked(currentDev, ctx, sc.RenderContext, new BakeKey(_snapBatches[b].MaterialIdInt, _snapBatches[b].MaterialIndex, nrm.NativePointer), nrm, ref bakesThisFrame);
                }

                // Upload all instances once
                var box = ctx.MapSubresource(_instBuf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                try { Utilities.Write(box.DataPointer, _snapInstances, 0, total); }
                finally { ctx.UnmapSubresource(_instBuf, 0); }

                borrowedGb0 = h.BorrowRtvCopy(sc.RenderContext, gb0, Format.R8G8B8A8_UNorm_SRgb, "RevWeather.Trail.GB0");
                ShaderResourceView gb0Srv = h.GetRawSrv(borrowedGb0);
                object gb1Copy = TryGetGbuffer1CopyRtv(gb);
                ShaderResourceView gb1Srv;
                if (gb1Copy != null)
                {
                    gb1Srv = h.GetRawSrv(gb1Copy);
                }
                else
                {
                    borrowedGb1 = h.BorrowRtvCopy(sc.RenderContext, gb1, Format.R10G10B10A2_UNorm, "RevWeather.Trail.GB1");
                    gb1Srv = h.GetRawSrv(borrowedGb1);
                }
                if (gb0Srv == null || gb1Srv == null)
                    return;

                WeatherFrameSnapshot snap = _shared.PendingSnapshot;
                float wetness = snap != null ? snap.Wetness : 0f;
                float snowLevel = snap != null ? snap.SnowLevel : 0f;

                timer = _shared.Timer.Begin(ImprintsLayer, ctx);
                boundAny = true;
                h.SetScreenViewport(sc.RenderContext);
                h.SetRtvs(sc.RenderContext, rtvs);
                h.SetDepthIgnore(sc.RenderContext);
                if (_cullFront != null)
                    ctx.Rasterizer.State = _cullFront;
                if (_blend != null)
                    ctx.OutputMerger.SetBlendState(_blend);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);
                h.SetShaders(sc.RenderContext, _vs, _ps);

                _shared.BindSharedVertexResources(ctx);
                _shared.BindSharedPixelResources(ctx);

                ctx.VertexShader.SetConstantBuffer(SlotTrailCb, _trailCb);
                ctx.VertexShader.SetShaderResource(SlotInstancesVs, _instSrv);
                ctx.PixelShader.SetConstantBuffer(SlotTrailCb, _trailCb);
                ctx.PixelShader.SetShaderResource(SlotInstancesPs, _instSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotSceneOrGb0, gb0Srv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, gb1Srv);

                bool drewAny = false;
                float strengthScale = cfg != null ? Math.Max(0.2f, Math.Min(2.0f, cfg.ImprintStrength)) : 1f;
                for (int b = 0; b < batchCount; b++)
                {
                    TrailBatchMeta meta = _snapBatches[b];
                    if (meta.InstanceCount <= 0)
                        continue;
                    ShaderResourceView nrm = ResolveSrv(h, meta.NormalSrv);
                    if (nrm == null || nrm.IsDisposed || nrm.NativePointer == IntPtr.Zero)
                        continue;
                    BakeEntry bake;
                    if (!_bakeCache.TryGetValue(new BakeKey(meta.MaterialIdInt, meta.MaterialIndex, nrm.NativePointer), out bake) || bake.Srv == null)
                        continue; // bake deferred to a later frame (2 per frame cap) or failed

                    ShaderResourceView alpha = ResolveSrv(h, meta.AlphaSrv);
                    if (alpha != null && (alpha.IsDisposed || alpha.NativePointer == IntPtr.Zero))
                        alpha = null;

                    var cb = new TrailDepressionCbData
                    {
                        BaseInstance = (uint)meta.FirstInstance,
                        InstanceCount = (uint)meta.InstanceCount,
                        StrengthScale = strengthScale,
                        RainWetness = wetness,
                        SnowLevel = snowLevel,
                        HasNormalMap = 1f,
                        HasAlphaMask = alpha != null ? 1f : 0f,
                        MaxDrawDist = MaxDrawDist,
                    };
                    box = ctx.MapSubresource(_trailCb, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
                    try { Utilities.Write(box.DataPointer, ref cb); }
                    finally { ctx.UnmapSubresource(_trailCb, 0); }

                    ctx.PixelShader.SetShaderResource(SlotDepthRim, bake.Srv);
                    ctx.PixelShader.SetShaderResource(SlotNormal, nrm);
                    ctx.PixelShader.SetShaderResource(SlotAlpha, alpha);

                    h.DrawInstanced(sc.RenderContext, 36, meta.InstanceCount, 0, 0);
                    drewAny = true;
                }
                if (drewAny) _activeDraws++;
                else _idleSkips++;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("TrailDepressionPass draw fault: " + ex);
            }
            finally
            {
                try { if (timer >= 0) _shared.Timer.End(ImprintsLayer, ctx, timer); } catch { }
                if (boundAny)
                {
                    try { ctx.VertexShader.SetConstantBuffer(SlotTrailCb, null); } catch { }
                    try { ctx.VertexShader.SetShaderResource(SlotInstancesVs, null); } catch { }
                    try { ctx.PixelShader.SetConstantBuffer(SlotTrailCb, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SlotInstancesPs, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotSceneOrGb0, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotGb1, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SlotDepthRim, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SlotNormal, null); } catch { }
                    try { ctx.PixelShader.SetShaderResource(SlotAlpha, null); } catch { }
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
                if (borrowedGb0 != null) try { h.ReleaseBorrowed(borrowedGb0); } catch { }
                if (borrowedGb1 != null) try { h.ReleaseBorrowed(borrowedGb1); } catch { }
                if (lockTaken)
                    Monitor.Exit(_resLock);
            }
        }

        void DisposeBakeCacheLocked()
        {
            foreach (var kv in _bakeCache)
                kv.Value.Dispose();
            _bakeCache.Clear();
            _bakeOrder.Clear();
            Volatile.Write(ref _bakedCount, 0);
        }

        void DisposeGpuResourcesLocked()
        {
            _gpuReady = false;
            DisposeBakeCacheLocked();
            for (int i = 0; i < _bakeCs.Length; i++)
                if (_bakeCs[i] != null) { try { _bakeCs[i].Dispose(); } catch { } _bakeCs[i] = null; }
            for (int i = 0; i < 4; i++)
            {
                if (_bakeUavs[i] != null) { try { _bakeUavs[i].Dispose(); } catch { } _bakeUavs[i] = null; }
                if (_bakeBufs[i] != null) { try { _bakeBufs[i].Dispose(); } catch { } _bakeBufs[i] = null; }
            }
            if (_bakeSampler != null) { try { _bakeSampler.Dispose(); } catch { } _bakeSampler = null; }
            if (_instSrv != null) { try { _instSrv.Dispose(); } catch { } _instSrv = null; }
            if (_instBuf != null) { try { _instBuf.Dispose(); } catch { } _instBuf = null; }
            if (_trailCb != null) { try { _trailCb.Dispose(); } catch { } _trailCb = null; }
            if (_vs != null) { try { _vs.Dispose(); } catch { } _vs = null; }
            if (_ps != null) { try { _ps.Dispose(); } catch { } _ps = null; }
            if (_blend != null) { try { _blend.Dispose(); } catch { } _blend = null; }
            if (_cullFront != null) { try { _cullFront.Dispose(); } catch { } _cullFront = null; }
            _gpuDevice = null;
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
            _capture.Clear();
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
