#if !WEATHER_NO_GAME
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using RevRenderBus;
using SharpDX.Direct3D11;

namespace Revale.Weather
{
    /// <summary>
    /// Wave 4E: tags terrain (voxel) pixels in the main G-Buffer with hardware stencil bit 5 (0x20) so the shoreline wet band can
    /// be restricted to real terrain (docks, hulls, characters, foliage clear the bit). Bit 5 is free on non-MSAA, non-stereo
    /// (cascades 0x0F, stereo 0x10, highlight/MSAA-edge 0xC0).
    ///
    /// Four opaque G-Buffer paths are rewritten with IL transpilers that swap the single
    /// MyRenderContext.SetDepthStencilState(IDepthStencilState,int) call for a static, zero-alloc helper touching ONLY the rc it is
    /// handed (worker deferred RCs keep independent MyRenderContextState caches):
    ///   (a) MyGBufferPass.RecordCommandsInternal(MyRenderableProxy)   - voxel proxies write 0x20, everything else 0x00
    ///   (b) MyGBufferPass.SetDepthStencilView(bool)                   - multi-instance / wireframe write path, ref 0x00
    ///   (c) MyGBufferRenderPass.DrawInstanceLodGroup                  - instanced grids/props, ref 0x00
    ///   (d) MyFoliageRenderingPass.Begin                              - foliage, ref 0x00
    /// Decal (DepthTestReadOnly) states are never touched. States are created through Keen's persistent managers
    /// (auto-rebuilt on device reset) and bound only through MyRenderContext so MyRenderContextState never desyncs (PUL-75).
    /// IsStencilTagActive is fail-closed: all four patches, live states, no MSAA, no stereo, stencil-capable depth buffer.
    /// </summary>
    public static class TerrainStencilTagHooks
    {
        public const string HarmonyId = "rev.revaleweather.terrainstencil";
        public const int VoxelStencilRef = 0x20;
        public const byte StencilBit = 0x20;
        public const int ExpectedPatchCount = 4;

        const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags Stat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        static readonly object _lock = new object();
        static Action<string> _log;
        static Harmony _harmony;
        static bool _installed;
        static bool _reflectionReady;
        static volatile int _patchesApplied;
        static int _replacedA, _replacedB, _replacedC, _replacedD;

        // Reflection (resolved once, immutable afterwards)
        static Type _rcType, _dssIface, _blendIface, _dssMgrType, _managersType, _gbufType, _render11Type, _stereoType,
            _voxelCellType, _proxyType, _depthStencilIface;
        static MethodInfo _setDssMethod;
        static Action<object, object, int> _setDss;
        static Action<object, object> _setBlend;
        static Action<object, object, RenderTargetView[]> _setRtvsDsv;
        static Func<object, object> _getDsvRo;
        static Func<object, object> _getSrvStencil;
        static Func<object> _getDssMgr, _getBlendMgr;
        static Func<object> _getDepthTestWrite, _getDefaultDepthState, _getGBufferMain;
        static Func<object, object> _getPassGBuffer, _getRenderPassGBuffer, _getProxyParent;
        static Func<bool> _msaa, _stereo, _complementary;

        // Keen-managed states
        static volatile object _voxelTagState;
        static volatile object _shoreStencilTestState;
        static volatile object _shoreBlendState;
        static object _dssMgrRef, _blendMgrRef;
        static volatile bool _statesReady;
        static volatile bool _depthHasStencil;

        static long _voxelTagDraws;
        static long _lastInitRequestTicks;
        static readonly Action _ensureStatesAction = EnsureStatesOnRenderThread;

        public static bool IsInstalled { get { return _installed; } }
        public static int PatchesApplied { get { return _patchesApplied; } }
        public static long VoxelTagDraws { get { return Interlocked.Read(ref _voxelTagDraws); } }
        public static bool StatesReady { get { return _statesReady; } }
        public static bool DepthHasStencil { get { return _depthHasStencil; } }

        /// <summary>Fail-closed live status (render thread; safe from any thread, no allocation).</summary>
        public static bool IsStencilTagActive
        {
            get
            {
                if (!_installed || _patchesApplied < ExpectedPatchCount || !_statesReady || !_depthHasStencil)
                    return false;
                return !IsMultisampled() && !IsStereo();
            }
        }

        public static string StatusString()
        {
            return "stencilTag=" + (IsStencilTagActive ? "ACTIVE" : "off")
                + " (installed=" + _installed + ", patches=" + _patchesApplied + "/" + ExpectedPatchCount
                + ", states=" + _statesReady + ", depthStencil=" + _depthHasStencil
                + ", msaa=" + IsMultisampled() + ", stereo=" + IsStereo()
                + ", voxelDraws=" + VoxelTagDraws + ")";
        }

        public static object ShoreStencilTestState { get { return _shoreStencilTestState; } }
        public static object ShoreBlendState { get { return _shoreBlendState; } }

        public static bool Install(Action<string> log)
        {
            lock (_lock)
            {
                _log = log;
                if (_installed)
                    return true;
                try
                {
                    if (Sandbox.MySandboxGame.IsDedicated)
                        return false;
                    if (!EnsureReflection())
                        return false;

                    _replacedA = _replacedB = _replacedC = _replacedD = 0;
                    var harmony = new Harmony(HarmonyId);
                    Type self = typeof(TerrainStencilTagHooks);
                    Type passType = AccessTools.TypeByName("VRageRender.MyGBufferPass");
                    Type renderPassType = AccessTools.TypeByName("VRage.Render11.GeometryStage2.RenderPass.MyGBufferRenderPass");
                    Type foliageType = AccessTools.TypeByName("VRageRender.MyFoliageRenderingPass");
                    if (passType == null || renderPassType == null || foliageType == null)
                    {
                        Log("[TerrainStencilTag] missing G-Buffer pass types; tagger disabled");
                        return false;
                    }

                    MethodInfo a = null;
                    foreach (MethodInfo m in passType.GetMethods(Inst | BindingFlags.DeclaredOnly))
                    {
                        ParameterInfo[] p = m.GetParameters();
                        if (m.Name == "RecordCommandsInternal" && p.Length == 1 && p[0].ParameterType == _proxyType)
                            a = m;
                    }
                    MethodInfo b = passType.GetMethod("SetDepthStencilView", Inst | BindingFlags.DeclaredOnly, null, new[] { typeof(bool) }, null);
                    MethodInfo c = renderPassType.GetMethod("DrawInstanceLodGroup", Inst | BindingFlags.DeclaredOnly);
                    MethodInfo d = foliageType.GetMethod("Begin", Inst | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (a == null || b == null || c == null || d == null)
                    {
                        Log("[TerrainStencilTag] hook target missing (a=" + (a != null) + " b=" + (b != null) + " c=" + (c != null) + " d=" + (d != null) + "); tagger disabled");
                        return false;
                    }

                    PatchOne(harmony, a, self.GetMethod("TranspilerA", Stat));
                    PatchOne(harmony, b, self.GetMethod("TranspilerB", Stat));
                    PatchOne(harmony, c, self.GetMethod("TranspilerC", Stat));
                    PatchOne(harmony, d, self.GetMethod("TranspilerD", Stat));

                    int applied = (_replacedA > 0 ? 1 : 0) + (_replacedB > 0 ? 1 : 0) + (_replacedC > 0 ? 1 : 0) + (_replacedD == 1 ? 1 : 0);
                    _harmony = harmony;
                    _installed = true;
                    _patchesApplied = applied;
                    OceanShoreState.StencilActiveProvider = ProbeActive;
                    Log("[TerrainStencilTag] installed: sites a=" + _replacedA + " b=" + _replacedB + " c=" + _replacedC + " d=" + _replacedD
                        + " => " + applied + "/" + ExpectedPatchCount + (applied == ExpectedPatchCount ? "" : " (INCOMPLETE: tagger stays fail-closed)"));
                    return applied == ExpectedPatchCount;
                }
                catch (Exception ex)
                {
                    Log("[TerrainStencilTag] install failed: " + ex.Message);
                    return false;
                }
            }
        }

        static bool ProbeActive() { return IsStencilTagActive; }

        public static void Uninstall()
        {
            lock (_lock)
            {
                OceanShoreState.StencilActiveProvider = null;
                _patchesApplied = 0;
                _installed = false;
                _depthHasStencil = false;
                try { if (_harmony != null) _harmony.UnpatchAll(HarmonyId); }
                catch (Exception ex) { Log("[TerrainStencilTag] unpatch failed: " + ex.Message); }
                _harmony = null;
                _log = null;
            }
        }

        static void PatchOne(Harmony harmony, MethodBase target, MethodInfo transpiler)
        {
            harmony.Patch(target, transpiler: new HarmonyMethod(transpiler));
        }

        static void Log(string msg)
        {
            Action<string> l = _log;
            if (l != null) { try { l(msg); } catch { } }
        }

        // ---------------------------------------------------------------- frame-level services

        /// <summary>Game thread: asks the render thread (MyRender11.ProcessUpdates) to create / refresh the Keen-managed states. ~1 Hz throttle.</summary>
        public static void RequestStateInit()
        {
            if (!_installed || _statesReady)
                return;
            long now = Stopwatch.GetTimestamp();
            long last = Interlocked.Read(ref _lastInitRequestTicks);
            if (last != 0L && now - last < Stopwatch.Frequency)
                return;
            Interlocked.Exchange(ref _lastInitRequestTicks, now);
            try
            {
                var h = RenderBus.Handles;
                if (h != null) h.EnqueueRenderUpdate(_ensureStatesAction);
            }
            catch { }
        }

        /// <summary>Render thread: records whether the live depth buffer exposes a stencil SRV (fail-closed on false).</summary>
        public static void NoteDepthStencil(Render11Handles h, object depthStencil)
        {
            bool has = false;
            try
            {
                if (h != null && depthStencil != null && _getSrvStencil != null)
                    has = h.GetRawSrv(_getSrvStencil(depthStencil)) != null;
            }
            catch { has = false; }
            _depthHasStencil = has;
            // Keen rebuilds states on device reset but may also recreate its managers; revalidate cheaply.
            if (_installed && _statesReady && !ManagersUnchanged())
                _statesReady = false;
        }

        static bool ManagersUnchanged()
        {
            try
            {
                return ReferenceEquals(_getDssMgr(), _dssMgrRef) && ReferenceEquals(_getBlendMgr(), _blendMgrRef);
            }
            catch { return false; }
        }

        static void EnsureStatesOnRenderThread()
        {
            try { EnsureStates(); }
            catch (Exception ex) { Log("[TerrainStencilTag] state creation failed: " + ex.Message); }
        }

        static bool EnsureStates()
        {
            lock (_lock)
            {
                if (!_installed || !_reflectionReady)
                    return false;
                object dssMgr = _getDssMgr();
                object blendMgr = _getBlendMgr();
                if (dssMgr == null || blendMgr == null)
                    return false;
                if (_voxelTagState != null && ReferenceEquals(dssMgr, _dssMgrRef) && ReferenceEquals(blendMgr, _blendMgrRef))
                {
                    _statesReady = true;
                    return true;
                }

                MethodInfo createDss = FindCreateResource(dssMgr.GetType());
                MethodInfo createBlend = FindCreateResource(blendMgr.GetType());
                if (createDss == null || createBlend == null)
                {
                    Log("[TerrainStencilTag] MyPersistentResourceManager.CreateResource not found");
                    return false;
                }

                bool compl = _complementary != null && _complementary();

                var tagOp = new DepthStencilOperationDescription
                {
                    Comparison = Comparison.Always,
                    FailOperation = StencilOperation.Keep,
                    DepthFailOperation = StencilOperation.Keep,
                    PassOperation = StencilOperation.Replace,
                };
                var tag = new DepthStencilStateDescription
                {
                    IsDepthEnabled = true,
                    DepthComparison = compl ? Comparison.Greater : Comparison.Less,
                    DepthWriteMask = DepthWriteMask.All,
                    IsStencilEnabled = true,
                    StencilReadMask = 0x00,
                    StencilWriteMask = StencilBit,
                    FrontFace = tagOp,
                    BackFace = tagOp,
                };
                var testOp = new DepthStencilOperationDescription
                {
                    Comparison = Comparison.Equal,
                    FailOperation = StencilOperation.Keep,
                    DepthFailOperation = StencilOperation.Keep,
                    PassOperation = StencilOperation.Keep,
                };
                var test = new DepthStencilStateDescription
                {
                    IsDepthEnabled = false,
                    DepthComparison = Comparison.Always,
                    DepthWriteMask = DepthWriteMask.Zero,
                    IsStencilEnabled = true,
                    StencilReadMask = StencilBit,
                    StencilWriteMask = 0x00,
                    FrontFace = testOp,
                    BackFace = testOp,
                };
                var blend = new BlendStateDescription();
                blend.IndependentBlendEnable = true;
                blend.RenderTarget[0].IsBlendEnabled = true;
                blend.RenderTarget[0].SourceBlend = BlendOption.DestinationColor;
                blend.RenderTarget[0].DestinationBlend = BlendOption.Zero;
                blend.RenderTarget[0].BlendOperation = BlendOperation.Add;
                blend.RenderTarget[0].SourceAlphaBlend = BlendOption.Zero;
                blend.RenderTarget[0].DestinationAlphaBlend = BlendOption.One;
                blend.RenderTarget[0].AlphaBlendOperation = BlendOperation.Add;
                blend.RenderTarget[0].RenderTargetWriteMask = ColorWriteMaskFlags.Red | ColorWriteMaskFlags.Green | ColorWriteMaskFlags.Blue;
                blend.RenderTarget[1].IsBlendEnabled = false;
                blend.RenderTarget[1].SourceBlend = BlendOption.One;
                blend.RenderTarget[1].DestinationBlend = BlendOption.Zero;
                blend.RenderTarget[1].BlendOperation = BlendOperation.Add;
                blend.RenderTarget[1].SourceAlphaBlend = BlendOption.One;
                blend.RenderTarget[1].DestinationAlphaBlend = BlendOption.Zero;
                blend.RenderTarget[1].AlphaBlendOperation = BlendOperation.Add;
                blend.RenderTarget[1].RenderTargetWriteMask = ColorWriteMaskFlags.Green;

                object vt = createDss.Invoke(dssMgr, new object[] { "RevWeather.VoxelTagState", tag });
                object st = createDss.Invoke(dssMgr, new object[] { "RevWeather.ShoreStencilTestState", test });
                object sb = createBlend.Invoke(blendMgr, new object[] { "RevWeather.ShoreBlendState", blend });
                if (vt == null || st == null || sb == null)
                    return false;

                _shoreStencilTestState = st;
                _shoreBlendState = sb;
                _dssMgrRef = dssMgr;
                _blendMgrRef = blendMgr;
                _voxelTagState = vt; // published last: helpers key off it
                _statesReady = true;
                Log("[TerrainStencilTag] Keen-managed states created (complementaryDepth=" + compl + ")");
                return true;
            }
        }

        static MethodInfo FindCreateResource(Type managerType)
        {
            for (Type t = managerType; t != null; t = t.BaseType)
            {
                foreach (MethodInfo m in t.GetMethods(Inst | BindingFlags.DeclaredOnly))
                {
                    if (m.Name == "CreateResource" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(string))
                        return m;
                }
            }
            return null;
        }

        // ---------------------------------------------------------------- Keen-managed binding helpers for SurfaceCoatingPass

        public static bool BindingReady
        {
            get { return _setDss != null && _setBlend != null && _setRtvsDsv != null && _getDsvRo != null; }
        }

        /// <summary>Compiled IDepthStencil.SrvStencil getter (no reflection Invoke / allocation per frame).</summary>
        public static object GetSrvStencil(object depthStencil) { return _getSrvStencil != null && depthStencil != null ? _getSrvStencil(depthStencil) : null; }
        public static object GetDsvRo(object depthStencil) { return _getDsvRo != null && depthStencil != null ? _getDsvRo(depthStencil) : null; }
        public static void SetRtvsWithDsv(object rc, object dsvBindable, RenderTargetView[] rtvs) { _setRtvsDsv(rc, dsvBindable, rtvs); }
        public static void SetBlend(object rc, object blendState) { _setBlend(rc, blendState); }
        public static void SetDepthStencil(object rc, object dss, int stencilRef) { _setDss(rc, dss, stencilRef); }

        // ---------------------------------------------------------------- reflection

        static bool IsMultisampled()
        {
            try { return _msaa == null || _msaa(); }
            catch { return true; }
        }

        static bool IsStereo()
        {
            try { return _stereo != null && _stereo(); }
            catch { return true; }
        }

        static bool EnsureReflection()
        {
            if (_reflectionReady)
                return true;
            _rcType = AccessTools.TypeByName("VRage.Render11.RenderContext.MyRenderContext");
            _dssIface = AccessTools.TypeByName("VRage.Render11.Resources.IDepthStencilState");
            _blendIface = AccessTools.TypeByName("VRage.Render11.Resources.IBlendState");
            _depthStencilIface = AccessTools.TypeByName("VRage.Render11.Resources.IDepthStencil");
            _dssMgrType = AccessTools.TypeByName("VRage.Render11.Resources.MyDepthStencilStateManager");
            _managersType = AccessTools.TypeByName("VRage.Render11.Common.MyManagers");
            _gbufType = AccessTools.TypeByName("VRage.Render11.Resources.MyGBuffer");
            _render11Type = AccessTools.TypeByName("VRageRender.MyRender11");
            _stereoType = AccessTools.TypeByName("VRageRender.MyStereoRender");
            _voxelCellType = AccessTools.TypeByName("VRageRender.MyVoxelCellComponent");
            _proxyType = AccessTools.TypeByName("VRageRender.MyRenderableProxy");
            Type passType = AccessTools.TypeByName("VRageRender.MyGBufferPass");
            Type renderPassType = AccessTools.TypeByName("VRage.Render11.GeometryStage2.RenderPass.MyGBufferRenderPass");
            Type dsvBindable = AccessTools.TypeByName("VRage.Render11.Resources.IDsvBindable");
            if (_rcType == null || _dssIface == null || _blendIface == null || _depthStencilIface == null || _dssMgrType == null
                || _managersType == null || _gbufType == null || _render11Type == null || _stereoType == null || _voxelCellType == null
                || _proxyType == null || passType == null || renderPassType == null || dsvBindable == null)
            {
                Log("[TerrainStencilTag] required Render11 types missing");
                return false;
            }

            _setDssMethod = _rcType.GetMethod("SetDepthStencilState", Inst, null, new[] { _dssIface, typeof(int) }, null);
            MethodInfo setBlend = null;
            foreach (MethodInfo m in _rcType.GetMethods(Inst))
            {
                if (m.Name == "SetBlendState" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == _blendIface)
                    setBlend = m;
            }
            MethodInfo setRtvsDsv = _rcType.GetMethod("SetRtvs", Inst, null, new[] { dsvBindable, typeof(RenderTargetView[]) }, null);
            PropertyInfo dsvRo = _depthStencilIface.GetProperty("DsvRo", Inst);
            PropertyInfo srvStencil = _depthStencilIface.GetProperty("SrvStencil", Inst);
            FieldInfo dssMgrField = _managersType.GetField("DepthStencilStates", Stat);
            FieldInfo blendMgrField = _managersType.GetField("BlendStates", Stat);
            FieldInfo dtw = _dssMgrType.GetField("DepthTestWrite", Stat);
            PropertyInfo ddsProp = _dssMgrType.GetProperty("DefaultDepthState", Stat);
            FieldInfo gbMain = _gbufType.GetField("Main", Stat);
            FieldInfo passGb = passType.GetField("GBuffer", Inst);
            FieldInfo rpGb = renderPassType.GetField("m_gbuffer", Inst);
            FieldInfo proxyParent = _proxyType.GetField("Parent", Inst);
            PropertyInfo msaa = _render11Type.GetProperty("MultisamplingEnabled", Stat);
            PropertyInfo stereo = _stereoType.GetProperty("Enable", Stat);
            FieldInfo compl = _render11Type.GetField("UseComplementaryDepthBuffer", Stat);
            if (_setDssMethod == null || setBlend == null || setRtvsDsv == null || dsvRo == null || srvStencil == null || dssMgrField == null || blendMgrField == null || dtw == null || ddsProp == null
                || gbMain == null || passGb == null || rpGb == null || proxyParent == null || msaa == null || stereo == null || compl == null)
            {
                Log("[TerrainStencilTag] required Render11 members missing");
                return false;
            }

            try
            {
                ParameterExpression rc = Expression.Parameter(typeof(object), "rc");
                ParameterExpression st = Expression.Parameter(typeof(object), "st");
                ParameterExpression sref = Expression.Parameter(typeof(int), "r");
                ParameterExpression arr = Expression.Parameter(typeof(RenderTargetView[]), "a");
                _setDss = Expression.Lambda<Action<object, object, int>>(
                    Expression.Call(Expression.Convert(rc, _rcType), _setDssMethod, Expression.Convert(st, _dssIface), sref), rc, st, sref).Compile();
                ParameterInfo[] bp = setBlend.GetParameters();
                _setBlend = Expression.Lambda<Action<object, object>>(
                    Expression.Call(Expression.Convert(rc, _rcType), setBlend, Expression.Convert(st, _blendIface),
                        Expression.Constant(null, bp[1].ParameterType)), rc, st).Compile();
                _setRtvsDsv = Expression.Lambda<Action<object, object, RenderTargetView[]>>(
                    Expression.Call(Expression.Convert(rc, _rcType), setRtvsDsv, Expression.Convert(st, dsvBindable), arr), rc, st, arr).Compile();
                _getDsvRo = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Property(Expression.Convert(rc, _depthStencilIface), dsvRo), typeof(object)), rc).Compile();
                _getSrvStencil = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Property(Expression.Convert(rc, _depthStencilIface), srvStencil), typeof(object)), rc).Compile();
                _getDssMgr = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Field(null, dssMgrField), typeof(object))).Compile();
                _getBlendMgr = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Field(null, blendMgrField), typeof(object))).Compile();
                _getDepthTestWrite = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Field(null, dtw), typeof(object))).Compile();
                _getDefaultDepthState = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Property(null, ddsProp), typeof(object))).Compile();
                _getGBufferMain = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Field(null, gbMain), typeof(object))).Compile();
                _getPassGBuffer = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Field(Expression.Convert(rc, passType), passGb), typeof(object)), rc).Compile();
                _getRenderPassGBuffer = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Field(Expression.Convert(rc, renderPassType), rpGb), typeof(object)), rc).Compile();
                _getProxyParent = Expression.Lambda<Func<object, object>>(
                    Expression.Convert(Expression.Field(Expression.Convert(rc, _proxyType), proxyParent), typeof(object)), rc).Compile();
                _msaa = Expression.Lambda<Func<bool>>(Expression.Property(null, msaa)).Compile();
                _stereo = Expression.Lambda<Func<bool>>(Expression.Property(null, stereo)).Compile();
                _complementary = Expression.Lambda<Func<bool>>(Expression.Field(null, compl)).Compile();
            }
            catch (Exception ex)
            {
                Log("[TerrainStencilTag] delegate compile failed: " + ex.Message);
                return false;
            }

            _reflectionReady = true;
            return true;
        }

        // ---------------------------------------------------------------- transpilers

        static IEnumerable<CodeInstruction> TranspilerA(IEnumerable<CodeInstruction> ins)
        {
            return Rewrite(ins, "HelperA", true, true, ref _replacedA);
        }

        static IEnumerable<CodeInstruction> TranspilerB(IEnumerable<CodeInstruction> ins)
        {
            return Rewrite(ins, "HelperB", true, true, ref _replacedB);
        }

        static IEnumerable<CodeInstruction> TranspilerC(IEnumerable<CodeInstruction> ins)
        {
            return Rewrite(ins, "HelperC", true, false, ref _replacedC);
        }

        static IEnumerable<CodeInstruction> TranspilerD(IEnumerable<CodeInstruction> ins)
        {
            return Rewrite(ins, "HelperD", false, false, ref _replacedD);
        }

        static List<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> ins, string helperName, bool pushThis, bool pushArg1, ref int replaced)
        {
            int n;
            List<CodeInstruction> r = TerrainStencilIlRewriter.Rewrite(ins, typeof(TerrainStencilTagHooks).GetMethod(helperName, Stat), _rcType, pushThis, pushArg1, out n);
            replaced = n;
            return r;
        }

        // ---------------------------------------------------------------- hot-path helpers (static, zero-alloc, rc-local)

        static bool EligibleWrite(object dss)
        {
            return ReferenceEquals(dss, _getDepthTestWrite()) || ReferenceEquals(dss, _getDefaultDepthState());
        }

        static bool TargetIsMain(object gbuffer)
        {
            return gbuffer != null && ReferenceEquals(gbuffer, _getGBufferMain());
        }

        static bool LiveGate()
        {
            return !IsMultisampled() && !IsStereo();
        }

        public static void HelperA(object rc, object dss, int sref, object pass, object proxy)
        {
            bool done = false;
            try
            {
                object tag = _voxelTagState;
                if (tag != null && _installed && EligibleWrite(dss) && LiveGate() && TargetIsMain(_getPassGBuffer(pass)))
                {
                    bool voxel = false;
                    if (proxy != null)
                    {
                        object parent = _getProxyParent(proxy);
                        voxel = parent != null && _voxelCellType.IsInstanceOfType(parent);
                    }
                    _setDss(rc, tag, voxel ? VoxelStencilRef : 0);
                    if (voxel) Interlocked.Increment(ref _voxelTagDraws);
                    done = true;
                }
            }
            catch { }
            if (!done) _setDss(rc, dss, sref);
        }

        public static void HelperB(object rc, object dss, int sref, object pass, bool readOnly)
        {
            bool done = false;
            try
            {
                object tag = _voxelTagState;
                if (!readOnly && tag != null && _installed && ReferenceEquals(dss, _getDepthTestWrite()) && LiveGate() && TargetIsMain(_getPassGBuffer(pass)))
                {
                    _setDss(rc, tag, 0);
                    done = true;
                }
            }
            catch { }
            if (!done) _setDss(rc, dss, sref);
        }

        public static void HelperC(object rc, object dss, int sref, object pass)
        {
            bool done = false;
            try
            {
                object tag = _voxelTagState;
                if (tag != null && _installed && EligibleWrite(dss) && LiveGate() && TargetIsMain(_getRenderPassGBuffer(pass)))
                {
                    _setDss(rc, tag, 0);
                    done = true;
                }
            }
            catch { }
            if (!done) _setDss(rc, dss, sref);
        }

        public static void HelperD(object rc, object dss, int sref)
        {
            bool done = false;
            try
            {
                object tag = _voxelTagState;
                if (tag != null && _installed && LiveGate())
                {
                    _setDss(rc, tag, 0);
                    done = true;
                }
            }
            catch { }
            if (!done) _setDss(rc, dss, sref);
        }
    }
}
#endif
