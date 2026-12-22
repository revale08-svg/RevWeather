using System;
#if !WEATHER_NO_GAME
using System.Reflection;
using System.Threading;
using RevRenderBus;
using SharpDX.Direct3D;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Coordinates pre-glass OIT splitting so AtmosphericFogPass and PrecipitationPass render
    /// AFTER OIT billboards (preserving HopelessHydro shoreline water fogging) and strictly
    /// BEFORE 3D transparent glass (so 1P cockpit frost/raindrops and exterior windows sit
    /// physically ON TOP of blizzard fog &amp; falling snow and refract the already-fogged LBuffer).
    /// When no 3D glass renders on a frame (or reflection/OIT is unavailable), AtmosphericFogPass
    /// and PrecipitationPass fall back seamlessly to RenderStage.AfterTransparent.
    /// </summary>
    public sealed class PreGlassWeatherSplit
#if !WEATHER_NO_GAME
        : IDisposable
#endif
    {
        /// <summary>
        /// Pure, allocation-free camera gate shared by runtime and WEATHER_NO_GAME tests.
        /// Pre-glass OIT splitting only benefits views where nearby 3D glass (cockpit canopy,
        /// sheltered/windowed interior, or glass debug overlay) must layer on top of fog and
        /// precipitation. Skipping splits outdoors prevents distant transparent models entering
        /// the view frustum from switching deferred vs immediate fog/precip paths across yaw angles.
        /// </summary>
        public static bool ShouldSplitForCamera(WeatherFrameSnapshot snap, WeatherConfig cfg)
        {
            return cfg != null && cfg.EnableWorldGlass && snap != null
                && (snap.InClosedCockpit || snap.HasCockpitFrame || snap.ShelterState != CameraShelterState.OpenOutdoors || snap.DebugMode == DebugOverlayMode.Glass);
        }

#if !WEATHER_NO_GAME
        readonly SharedGpuResources _shared;
        readonly AtmosphericFogPass _fogPass;
        readonly PrecipitationPass _precipPass;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _beforeGlassPassId;
        readonly string _afterTransResetId;

        bool _registered;
        bool _reflectionResolved;
        bool _reflectionReady;
        bool _faulted;

        FieldInfo _fAccumTarget;
        FieldInfo _fCoverageTarget;
        ReflectionFastPaths.StaticFlagAccessors _oitFlag;
        MethodInfo _mResolveOit;
        MethodInfo _mSetupTargets;

        // Arguments are by value. Box the constant clear flag once rather than on every wet frame.
        readonly object[] _resolveArgs = new object[3];
        readonly object[] _setupArgs = { null, null, null, null, true };

        // Per-frame atomic coordination between BeforeTransparentGlass (deferred/worker) and AfterTransparent (immediate)
        int _splitRanThisFrame;
        int _fogRanBeforeGlass;
        int _precipRanBeforeGlass;

        long _splitCount;

        public bool IsReflectionReady { get { return _reflectionReady && !_faulted; } }
        public long SplitCount { get { return Interlocked.Read(ref _splitCount); } }

        public PreGlassWeatherSplit(
            SharedGpuResources shared,
            AtmosphericFogPass fogPass,
            PrecipitationPass precipPass,
            Action<string> log,
            string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _fogPass = fogPass;
            _precipPass = precipPass;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _beforeGlassPassId = _owner + ".BeforeTransparentGlass.PreGlassWeatherSplit";
            _afterTransResetId = _owner + ".AfterTransparent.PreGlassSplitReset";
        }

        public bool InitBus()
        {
            if (_registered) return true;
            if (!RenderBus.Init(_owner, _log))
                return false;

            try
            {
                // Order 5: strictly before WorldGlassPatch.BindForGlass (Order 10)
                RenderBus.RegisterPass(
                    id: _beforeGlassPassId,
                    owner: _owner,
                    stage: RenderStage.BeforeTransparentGlass,
                    order: 5,
                    needs: PassNeeds.None,
                    callback: OnBeforeTransparentGlass,
                    maxFaults: 3);

                // Order 25: strictly after AtmosphericFogPass (10) & PrecipitationPass (20)
                RenderBus.RegisterPass(
                    id: _afterTransResetId,
                    owner: _owner,
                    stage: RenderStage.AfterTransparent,
                    order: 25,
                    needs: PassNeeds.None,
                    callback: OnAfterTransparentReset,
                    maxFaults: 3);

                _registered = true;
                return true;
            }
            catch (Exception ex)
            {
                _faulted = true;
                Log("PreGlassWeatherSplit registration failed: " + ex.Message);
                return false;
            }
        }

        public bool ConsumeFogRanBeforeGlass()
        {
            return Interlocked.Exchange(ref _fogRanBeforeGlass, 0) != 0;
        }

        public bool ConsumePrecipRanBeforeGlass()
        {
            return Interlocked.Exchange(ref _precipRanBeforeGlass, 0) != 0;
        }

        public void ResetFrameFlags()
        {
            Interlocked.Exchange(ref _splitRanThisFrame, 0);
            Interlocked.Exchange(ref _fogRanBeforeGlass, 0);
            Interlocked.Exchange(ref _precipRanBeforeGlass, 0);
        }

        void EnsureReflection()
        {
            if (_reflectionResolved)
                return;
            _reflectionResolved = true;

            try
            {
                Type transType = FindType("VRageRender.MyTransparentRendering");
                Type render11Type = FindType("VRageRender.MyRender11");
                if (transType != null)
                {
                    const BindingFlags SN = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                    _fAccumTarget = transType.GetField("m_accumTarget", SN);
                    _fCoverageTarget = transType.GetField("m_coverageTarget", SN);
                    _mResolveOit = transType.GetMethod("ResolveOIT", SN);
                    _mSetupTargets = transType.GetMethod("SetupTargets", SN);
                }

                if (render11Type != null)
                {
                    // SE 1.211 declares `internal static MyRenderDebugOverrides DebugOverrides => m_debugOverrides;`
                    // (VRage.Render11/VRageRender/MyRender11.cs:322) - a static PROPERTY. The legacy GetField lookup
                    // always returned null here, so IsOitEnabled() blindly assumed OIT was on. CompileStaticFlag
                    // resolves the property first, falls back to a static field, and caches compiled getters so the
                    // per-frame read performs no reflection and allocates nothing.
                    _oitFlag = ReflectionFastPaths.CompileStaticFlag(render11Type, "DebugOverrides", "OIT");
                }

                _reflectionReady = _fAccumTarget != null
                    && _fCoverageTarget != null
                    && _mResolveOit != null
                    && _mSetupTargets != null;

                Log("PreGlassWeatherSplit VRage.Render11 reflection: ready=" + _reflectionReady
                    + ", accum=" + (_fAccumTarget != null)
                    + ", cov=" + (_fCoverageTarget != null)
                    + ", resolve=" + (_mResolveOit != null)
                    + ", setup=" + (_mSetupTargets != null)
                    + ", oitFlag=" + (_oitFlag != null)
                    + ", oitSource=" + (_oitFlag == null ? "none" : (_oitFlag.OwnerIsProperty ? "property" : "field")));
            }
            catch (Exception ex)
            {
                _reflectionReady = false;
                Log("PreGlassWeatherSplit reflection failed (falling back to AfterTransparent): " + ex.Message);
            }
        }

        static Type FindType(string fullName)
        {
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < asms.Length; i++)
            {
                Type t = asms[i].GetType(fullName, false);
                if (t != null)
                    return t;
            }
            return null;
        }

        bool IsOitEnabled()
        {
            ReflectionFastPaths.StaticFlagAccessors acc = _oitFlag;
            if (acc == null)
                return true;
            object dbg = acc.GetOwner();
            if (dbg == null)
                return true;
            return acc.GetFlag(dbg);
        }
        void OnBeforeTransparentGlass(StageContext sc)
        {
            if (_faulted || sc.Msaa || sc.RenderContext == null || sc.DeviceContext == null)
                return;

            if (!ShouldSplitForCamera(_shared.PendingSnapshot, _shared.PendingConfig))
                return;

            EnsureReflection();
            if (!_reflectionReady)
                return;

            bool wantFog = _fogPass != null && _fogPass.CanDrawNow(requirePrewarmedShaders: true);
            bool wantPrecip = _precipPass != null && _precipPass.CanDrawNow(requirePrewarmedShaders: true);
            if (!wantFog && !wantPrecip)
                return;

            var h = RenderBus.Handles;
            if (h == null)
                return;

            object gb = h.GetGBufferMain();
            object depthStencil = sc.DepthStencil ?? h.GetLiveDepth(gb);
            if (depthStencil == null)
                return;

            object accum = _fAccumTarget.GetValue(null);
            object cov = _fCoverageTarget.GetValue(null);
            bool oitOn = IsOitEnabled();
            if (oitOn && (accum == null || cov == null))
                return;

            // Only split once per frame even if both MyTransparentModelRenderer and GeometryRenderer.RenderTransparent run
            if (Interlocked.CompareExchange(ref _splitRanThisFrame, 1, 0) != 0)
                return;

            bool targetsUnbound = false;
            try
            {
                // 1. Resolve OIT billboards (including HopelessHydro shoreline water & particles) onto LBuffer
                if (oitOn)
                {
                    _resolveArgs[0] = sc.RenderContext;
                    _resolveArgs[1] = accum;
                    _resolveArgs[2] = cov;
                    _mResolveOit.Invoke(null, _resolveArgs);
                    h.SetPsSrv(sc.RenderContext, 0, null);
                    h.SetPsSrv(sc.RenderContext, 1, null);
                    h.SetRtvNull(sc.RenderContext);
                    targetsUnbound = true;
                }

                // 2. Render AtmosphericFog + Precipitation onto LBuffer (strictly AFTER billboards, strictly BEFORE 3D glass!)
                if (wantFog)
                {
                    targetsUnbound = true;
                    if (_fogPass.DrawIntoCurrentLBuffer(sc))
                        Volatile.Write(ref _fogRanBeforeGlass, 1);
                }

                if (wantPrecip)
                {
                    targetsUnbound = true;
                    if (_precipPass.DrawIntoCurrentLBuffer(sc))
                        Volatile.Write(ref _precipRanBeforeGlass, 1);
                }

                // 3. Unbind LBuffer RTV cleanly (preventing D3D11 RTV/SRV hazard when WorldGlassPatch binds LBuffer on t65)
                //    and restore freshly cleared OIT targets + DsvRoDepth for SE's 3D glass draw!
                RestoreGlassTargets(h, sc.RenderContext, depthStencil, accum, cov);
                targetsUnbound = false;

                Interlocked.Increment(ref _splitCount);
            }
            catch (Exception ex)
            {
                if (targetsUnbound)
                {
                    try { RestoreGlassTargets(h, sc.RenderContext, depthStencil, accum, cov); }
                    catch { }
                }
                _faulted = true;
                ResetFrameFlags();
                Log("PreGlassWeatherSplit fault (reverting fog/precip cleanly to AfterTransparent): " + ex.Message);
            }
            finally
            {
                ClearInvokeArgs();
            }
        }

        void RestoreGlassTargets(Render11Handles h, object rc, object depthStencil, object accum, object cov)
        {
            h.SetRtvNull(rc);
            _setupArgs[0] = rc;
            _setupArgs[1] = depthStencil;
            _setupArgs[2] = accum;
            _setupArgs[3] = cov;
            _mSetupTargets.Invoke(null, _setupArgs);
            h.SetTopologyAndLayout(rc, PrimitiveTopology.TriangleList, null);
        }


        void ClearInvokeArgs()
        {
            _resolveArgs[0] = null;
            _resolveArgs[1] = null;
            _resolveArgs[2] = null;
            _setupArgs[0] = null;
            _setupArgs[1] = null;
            _setupArgs[2] = null;
            _setupArgs[3] = null;
        }

        void OnAfterTransparentReset(StageContext sc)
        {
            ResetFrameFlags();
        }

        public void Dispose()
        {
            if (_registered)
            {
                try { RenderBus.UnregisterPass(_beforeGlassPassId); } catch { }
                try { RenderBus.UnregisterPass(_afterTransResetId); } catch { }
                _registered = false;
            }
            ClearInvokeArgs();
            ResetFrameFlags();
        }

        void Log(string msg)
        {
            if (_log != null) _log(msg);
        }
#endif
    }
}
