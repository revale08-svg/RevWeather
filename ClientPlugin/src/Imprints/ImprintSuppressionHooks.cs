using System;
using VRageMath;

#if !WEATHER_NO_GAME
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Voxels;
using Sandbox.Game;
using Sandbox.Game.Components;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.EntityComponents.Renders;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Game.ModAPI.Interfaces;
using VRage.ModAPI;
using VRage.Utils;
using VRage.Voxels;
using VRage.Game;
using VRageRender;
using VRageRender.Animations;
#endif

namespace Revale.Weather
{
    public struct WheelTrailCapture
    {
        public long WheelEntityId;
        public long SurfaceEntityId;
        public Vector3D Position;
        public Vector3D Normal;
        public Vector3D Forward;
        public string PhysicalMaterial;
        public string VoxelMaterial;
        public float HalfWidthM;
        public float SpeedMps;
        public float Slip01;
        public bool IsTerrain;
    }

    public struct FootstepCapture
    {
        public Vector3D Position;
        public Vector3D Normal;
        public Vector3D Forward;
        public string PhysicalMaterial;
        public string VoxelMaterial;
        public bool IsLeftFoot;
        public bool IsRunning;
        public bool IsSprinting;
        public bool IsTerrain;
    }

    public struct BlockDamageCapture
    {
        public long GridId;
        public Vector3I BlockCell;
        public Vector3 LocalPos;
        public Vector3 LocalNormal;
        public float Damage;
        public GridWearKind Kind;
    }

    public struct BlockIntegrityCapture
    {
        public long GridId;
        public Vector3I BlockCell;
        public float DamageRatio;
    }

    public struct ExplosionCapture
    {
        public Vector3D Center;
        public float Radius;
        public float Damage;
        public long HitEntityId;
    }

    /// <summary>
    /// Client-only Harmony collectors and fail-closed vanilla wheel/foot trail &amp; dust suppression.
    /// v0.5.2: vanilla footprints &amp; tire tracks are enhanced (longer life, weather burial, far-planet
    /// rescue, snow-covered deck/rock support) rather than suppressed.
    /// Policy predicates compile under <c>WEATHER_NO_GAME</c>; game hooks are behind <c>#if !WEATHER_NO_GAME</c>.
    /// </summary>
    public static class ImprintSuppressionHooks
    {
        public static volatile bool SuppressVanillaTrails;
        public static volatile bool EnhanceVanillaTrails;
        public static volatile bool SuppressVanillaKickDust;
        public static volatile bool CaptureEventsActive;
        public static volatile bool IsDedicatedOverride;

        // Weather inputs updated by ImprintController every tick
        public static volatile float WeatherSnowRate01;
        public static volatile float WeatherSnowLevel;
        public static volatile float WeatherRainRate01;
        public static volatile float WeatherDustRate01;
        public static volatile bool AllowSnowBypassTrails;
        public static volatile int ActiveTrailQualityLevel = 2;

        public static readonly TrailWeatherTracker TrailWeather = new TrailWeatherTracker();
        public static readonly TrailBatchCapture TrailBatches = new TrailBatchCapture();
        public static volatile bool CaptureTrailBatches = false;

        public static Action<WheelTrailCapture> OnWheelTrail;
        public static Action<FootstepCapture> OnFootstep;
        public static Action<BlockDamageCapture> OnBlockDamaged;
        public static Action<BlockIntegrityCapture> OnBlockIntegrityChanged;
        public static Action<ExplosionCapture> OnExplosion;

        /// <summary>Sentinel <c>aliveUntil</c> value that flags a snow-only trail decal across game-thread to render-thread.</summary>
        public const int SnowOnlyAliveUntilSentinel = int.MaxValue - 1;

        public static bool ShouldSuppressVanillaTrails(
            bool installed,
            bool isDedicated,
            bool busBeforeLightingActive,
            bool enableImprints,
            bool suppressCfg,
            bool imprintsHealthy,
            bool combinedTripped)
        {
            if (IsDedicatedOverride || isDedicated || !installed || combinedTripped)
                return false;
            return busBeforeLightingActive && enableImprints && suppressCfg && imprintsHealthy;
        }

        public static bool ShouldEnhanceVanillaTrails(
            bool installed,
            bool isDedicated,
            bool busBeforeLightingActive,
            bool enableImprints,
            bool imprintsHealthy,
            bool combinedTripped)
        {
            if (IsDedicatedOverride || isDedicated || !installed || combinedTripped)
                return false;
            return busBeforeLightingActive && enableImprints && imprintsHealthy;
        }

        public static bool ShouldSuppressVanillaKickDust(
            bool installed,
            bool isDedicated,
            bool busAfterTransActive,
            bool enableKickDust,
            bool suppressCfg,
            bool kickHealthy,
            bool combinedTripped)
        {
            if (IsDedicatedOverride || isDedicated || !installed || combinedTripped)
                return false;
            return busAfterTransActive && enableKickDust && suppressCfg && kickHealthy;
        }

#if !WEATHER_NO_GAME
        internal delegate bool ResolveTrailSrvsDel(MyStringId materialId, int materialIndex, out object normalSrv, out object alphaSrv);

        static readonly object _wheelGeomLock = new object();

        [ThreadStatic]
        static MyWheel _activeTrailWheel;

        [ThreadStatic]
        static MyCharacter _activeTrailCharacter;

        [ThreadStatic]
        static Vector3D _activeTrailForward;

        [ThreadStatic]
        static long _activeTrailEntityId;

        [ThreadStatic]
        static MyStringHash _activeTrailPhys;

        [ThreadStatic]
        static MyStringHash _activeTrailVox;

        [ThreadStatic]
        static bool _pendingSnowOnlyDecal;

        [ThreadStatic]
        static bool _inOurTrailStamp;

        static readonly List<KeyValuePair<MethodBase, MethodInfo>> _installedPatches =
            new List<KeyValuePair<MethodBase, MethodInfo>>();

        static Action<string> _log;
        static bool _reflectionReady;

        static MethodInfo _wheelAddTrails;
        static MethodInfo _characterAddTrails;
        static MethodInfo _handleAddDecal;
        static MethodInfo _wheelTrySpawnParticle;
        static MethodInfo _charWalkParticles0;
        static MethodInfo _charWalkParticles3;
        static MethodInfo _ikFeetStepSounds;
        static MethodInfo _addExplosion;

        static FieldInfo _wheelDustEffectField;
        static FieldInfo _wheelDustNameField;
        static FieldInfo _characterStepLeftField;
        static FieldInfo _soundLastFootSoundField;

        static readonly Dictionary<MyStringHash, WheelGeomCache> _wheelGeomBySubtype =
            new Dictionary<MyStringHash, WheelGeomCache>();

        struct WheelGeomCache
        {
            public float HalfWidthM;
            public float RadiusM;
        }

        [ThreadStatic]
        static int _ikFootSoundBefore;

        [ThreadStatic]
        static List<MyPhysics.HitInfo> _ikRayHits;

        // --- Render-thread reflection (VRage.Render11, NOT compile-time referenced) ---
        static bool _renderReflectionReady;
        static Type _screenDecalsType;
        static MethodInfo _sdAddDecal;
        static MethodInfo _sdPreprocess;
        static MethodInfo _sdPrepareBatches;
        static MethodInfo _sdRender;
        static MethodInfo _sdRenderGbuffer;
        static MethodInfo _sdClearDecals;
        static MethodInfo _sdOnSessionEnd;
        static MethodInfo _sdRemoveDecal;
        static MethodInfo _sdUpdateDecalsQuality;
        static FieldInfo _sdMaxTrailsNumberField;
        static FieldInfo _sdNodeMapTrailsField;
        static FieldInfo _sdJobsField;
        static FieldInfo _sdMaterialsField;
        static FieldInfo _sdDecalFlagsField;
        static FieldInfo _sdDecalIsTrailField;
        static FieldInfo _sdDecalMaterialIdField;
        static FieldInfo _sdDecalMaterialIndexField;
        static FieldInfo _sdDecalSourceTargetField;
        static FieldInfo _sdDecalMaterialField;
        static FieldInfo _sdDecalTexNormalField;
        static FieldInfo _sdDecalTexAlphaField;
        static MethodInfo _srvBindableGetSrv;
        static Type _srvBindableType;

        // TryGetDecalMateriald reflection
        static MethodInfo _tryGetDecalMateriald;
        static FieldInfo _decalMaterialsDictField;

        // Compiled delegates for render-thread use
        static Action<uint, bool> _removeDecalDelegate;
        static Func<uint, bool> _nodeMapTrailsContains;
        static Action<object, object, uint> _invokePrepareBatchesDelegate;
        static Action<object, Func<uint, float>> _scaleJobsFadeDelegate;
        static Action<object, TrailBatchCapture> _captureTrailJobsDelegate;
        static ResolveTrailSrvsDel _resolveTrailSrvsDelegate;
        static Func<Vector3D> _getRenderCameraPos;
        static readonly Func<uint, float> _getWeatherAlphaMulDelegate = GetTrailWeatherAlphaMul;

        static float GetTrailWeatherAlphaMul(uint id)
        {
            return TrailWeather.GetWeatherAlphaMul(id);
        }

        // State tracking for render-thread Preprocess
        static long _preprocessLastTicks;
        static int _preprocessFrameCount;
        static int[] _originalMaxTrailsNumber;
        static int[] _enhancedMaxTrailsRef;
        static volatile bool _trailQualityOverrideActive;
        static readonly List<uint> _expiredScratch = new List<uint>();

        public static bool IsInstalled { get; private set; }
        public static bool TrailHooked { get; private set; }
        public static bool WheelDustHooked { get; private set; }
        public static bool CharDustHooked { get; private set; }
        public static bool DeckFootHooked { get; private set; }
        public static bool ExplosionHooked { get; private set; }
        public static bool ScreenDecalsHooked { get; private set; }
        public static bool DecalMaterialHooked { get; private set; }
#else
        public static bool IsInstalled
        {
            get { return false; }
        }

        public static bool TrailHooked { get { return false; } }
        public static bool WheelDustHooked { get { return false; } }
        public static bool CharDustHooked { get { return false; } }
        public static bool DeckFootHooked { get { return false; } }
        public static bool ExplosionHooked { get { return false; } }
        public static bool ScreenDecalsHooked { get { return false; } }
        public static bool DecalMaterialHooked { get { return false; } }
#endif

        public static void ResetAllGates()
        {
            SuppressVanillaTrails = false;
            EnhanceVanillaTrails = false;
            SuppressVanillaKickDust = false;
            CaptureEventsActive = false;
            IsDedicatedOverride = false;
            WeatherSnowRate01 = 0f;
            WeatherSnowLevel = 0f;
            WeatherRainRate01 = 0f;
            WeatherDustRate01 = 0f;
            AllowSnowBypassTrails = false;
            ActiveTrailQualityLevel = 2;
            CaptureTrailBatches = false;
            TrailBatches.Clear();
        }

        public static bool TryGetRenderCameraPosition(out Vector3D pos)
        {
            pos = Vector3D.Zero;
#if !WEATHER_NO_GAME
            Func<Vector3D> get = _getRenderCameraPos;
            if (get == null)
                return false;
            try
            {
                pos = get();
                return IsFiniteVec3D(pos);
            }
            catch
            {
                return false;
            }
#else
            return false;
#endif
        }

        static bool IsFiniteVec3D(Vector3D v)
        {
            return !double.IsNaN(v.X) && !double.IsInfinity(v.X)
                && !double.IsNaN(v.Y) && !double.IsInfinity(v.Y)
                && !double.IsNaN(v.Z) && !double.IsInfinity(v.Z);
        }

        public static string StatusSummary()
        {
            return string.Format(
                CultureInvariant,
                "ImprintHooks installed={0} trail={1} wheelDust={2} charDust={3} deckFoot={4} explosion={5} supTrail={6} supKick={7} enhance={8} capture={9} sdHooked={10} matHooked={11} tracked={12}",
                IsInstalled,
                TrailHooked,
                WheelDustHooked,
                CharDustHooked,
                DeckFootHooked,
                ExplosionHooked,
                SuppressVanillaTrails,
                SuppressVanillaKickDust,
                EnhanceVanillaTrails,
                CaptureEventsActive,
                ScreenDecalsHooked,
                DecalMaterialHooked,
                TrailWeather.TrackedCount);
        }

        static readonly System.Globalization.CultureInfo CultureInvariant = System.Globalization.CultureInfo.InvariantCulture;

#if !WEATHER_NO_GAME
        static bool IsLiveDedicated()
        {
            return Sync.IsDedicated || MySandboxGame.IsDedicated || IsDedicatedOverride;
        }

        public static void Install(Harmony h, Action<string> log = null)
        {
            _log = log;
            if (h == null || IsInstalled)
                return;

            if (Sync.IsDedicated)
            {
                Log("[ImprintSuppressionHooks] Skipped patch installation on dedicated server.");
                return;
            }

            EnsureReflectionInitialized();

            MethodInfo wheelPrefix = typeof(ImprintSuppressionHooks).GetMethod(nameof(WheelAddTrailsPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo wheelFinalizer = typeof(ImprintSuppressionHooks).GetMethod(nameof(WheelAddTrailsFinalizer), BindingFlags.Static | BindingFlags.NonPublic);
            bool wheelTrailOk = TryPatch(h, _wheelAddTrails, wheelPrefix, null, null, wheelFinalizer, "MyWheel.AddTrails(6)");

            MethodInfo charPrefix = typeof(ImprintSuppressionHooks).GetMethod(nameof(CharacterAddTrailsPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo charFinalizer = typeof(ImprintSuppressionHooks).GetMethod(nameof(CharacterAddTrailsFinalizer), BindingFlags.Static | BindingFlags.NonPublic);
            bool charTrailOk = TryPatch(h, _characterAddTrails, charPrefix, null, null, charFinalizer, "MyCharacter.IMyTrackTrails.AddTrails(6)");

            MethodInfo decalPrefix = typeof(ImprintSuppressionHooks).GetMethod(nameof(HandleAddDecalPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            bool decalOk = TryPatch(h, _handleAddDecal, decalPrefix, null, null, null, "MyDecals.HandleAddDecal");

            bool wheelDustOk = TryPatch(h, _wheelTrySpawnParticle,
                typeof(ImprintSuppressionHooks).GetMethod(nameof(WheelTrySpawnParticlePrefix), BindingFlags.Static | BindingFlags.NonPublic),
                null, null, null, "MyRenderComponentWheel.TrySpawnParticle");

            bool charDust0Ok = TryPatch(h, _charWalkParticles0,
                typeof(ImprintSuppressionHooks).GetMethod(nameof(CharacterWalkParticles0Prefix), BindingFlags.Static | BindingFlags.NonPublic),
                null, null, null, "MyRenderComponentCharacter.TrySpawnWalkingParticles()");

            bool charDust3Ok = TryPatch(h, _charWalkParticles3,
                typeof(ImprintSuppressionHooks).GetMethod(nameof(CharacterWalkParticles3Prefix), BindingFlags.Static | BindingFlags.NonPublic),
                null, null, null, "MyRenderComponentCharacter.TrySpawnWalkingParticles(3)");

            MethodInfo ikPrefix = typeof(ImprintSuppressionHooks).GetMethod(nameof(IkFeetStepSoundsPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo ikPostfix = typeof(ImprintSuppressionHooks).GetMethod(nameof(IkFeetStepSoundsPostfix), BindingFlags.Static | BindingFlags.NonPublic);
            bool ikOk = TryPatch(h, _ikFeetStepSounds, ikPrefix, ikPostfix, null, null, "MyCharacterSoundComponent.IKFeetStepSounds");

            bool explosionOk = TryPatch(h, _addExplosion,
                null,
                typeof(ImprintSuppressionHooks).GetMethod(nameof(AddExplosionPostfix), BindingFlags.Static | BindingFlags.NonPublic),
                null, null, "MyExplosions.AddExplosion");

            TrailHooked = wheelTrailOk && charTrailOk && decalOk;
            WheelDustHooked = wheelDustOk;
            CharDustHooked = charDust0Ok && charDust3Ok;
            DeckFootHooked = ikOk;
            ExplosionHooked = explosionOk;

            // --- Render-thread hooks (MyScreenDecals via AppDomain reflection) ---
            bool sdOk = false;
            bool matOk = false;
            try
            {
                EnsureRenderReflection();
                if (_renderReflectionReady)
                {
                    Type self = typeof(ImprintSuppressionHooks);
                    BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic;

                    if (_sdAddDecal != null)
                        sdOk = TryPatch(h, _sdAddDecal, self.GetMethod(nameof(ScreenDecalAddDecalPrefix), stat), null, null, null, "MyScreenDecals.AddDecal");
                    else
                        sdOk = false;

                    bool preprocOk = false;
                    if (_sdPreprocess != null)
                        preprocOk = TryPatch(h, _sdPreprocess, self.GetMethod(nameof(ScreenDecalPreprocessPrefix), stat), null, null, null, "MyScreenDecals.Preprocess");

                    bool batchOk = false;
                    if (_sdRender != null && _sdPrepareBatches != null && _invokePrepareBatchesDelegate != null)
                        batchOk = TryPatch(h, _sdRender, null, null, self.GetMethod(nameof(ScreenDecalRenderTranspiler), stat), null, "MyScreenDecals.Render->PrepareMaterialBatches");

                    bool renderGbufOk = false;
                    if (_sdRenderGbuffer != null)
                        renderGbufOk = TryPatch(h, _sdRenderGbuffer, null, self.GetMethod(nameof(ScreenDecalRenderGbufferPostfix), stat), null, null, "MyScreenDecals.RenderGbuffer");

                    bool clearOk = false;
                    if (_sdClearDecals != null)
                        clearOk = TryPatch(h, _sdClearDecals, null, self.GetMethod(nameof(ScreenDecalClearPostfix), stat), null, null, "MyScreenDecals.ClearDecals");

                    bool sessOk = false;
                    if (_sdOnSessionEnd != null)
                        sessOk = TryPatch(h, _sdOnSessionEnd, null, self.GetMethod(nameof(ScreenDecalSessionEndPostfix), stat), null, null, "MyScreenDecals.OnSessionEnd");

                    sdOk = sdOk && preprocOk && batchOk && renderGbufOk && _scaleJobsFadeDelegate != null;
                    Log("[ImprintSuppressionHooks] ScreenDecals hooks: addDecal=" + sdOk + " preprocess=" + preprocOk + " batches=" + batchOk + " renderGbuf=" + renderGbufOk + " scaleDel=" + (_scaleJobsFadeDelegate != null) + " clear=" + clearOk + " session=" + sessOk);
                }

                if (_tryGetDecalMateriald != null)
                {
                    Type self = typeof(ImprintSuppressionHooks);
                    matOk = TryPatch(h, _tryGetDecalMateriald,
                        self.GetMethod(nameof(TryGetDecalMaterialdPrefix), BindingFlags.Static | BindingFlags.NonPublic),
                        null, null, null, "MyDecalMaterials.TryGetDecalMateriald");
                }
            }
            catch (Exception ex)
            {
                Log("[ImprintSuppressionHooks] render/material hook install failed: " + ex.Message);
            }
            ScreenDecalsHooked = sdOk;
            DecalMaterialHooked = matOk;

            IsInstalled = _installedPatches.Count > 0;
        }

        public static void Uninstall(Harmony h)
        {
            // Restore original trail queue sizes before unpatching
            RestoreVanillaTrailQueueSize();
            TrailWeather.Clear();

            ResetAllGates();
            ClearCharacterFootStampHistory();
            OnWheelTrail = null;
            OnFootstep = null;
            OnBlockDamaged = null;
            OnBlockIntegrityChanged = null;
            OnExplosion = null;

            if (h != null)
            {
                for (int i = _installedPatches.Count - 1; i >= 0; i--)
                {
                    KeyValuePair<MethodBase, MethodInfo> entry = _installedPatches[i];
                    try
                    {
                        h.Unpatch(entry.Key, entry.Value);
                    }
                    catch (Exception ex)
                    {
                        Log("[ImprintSuppressionHooks] Unpatch failed for " + entry.Key + ": " + ex.Message);
                    }
                }
            }

            _installedPatches.Clear();
            IsInstalled = false;
            TrailHooked = false;
            WheelDustHooked = false;
            CharDustHooked = false;
            DeckFootHooked = false;
            ExplosionHooked = false;
            ScreenDecalsHooked = false;
            DecalMaterialHooked = false;
            _log = null;
        }

        /// <summary>
        /// Marks all tracked vanilla trails immediately invisible (alpha=0) and requests removal via
        /// <c>MyRenderProxy.RemoveDecal</c> so they vanish cleanly on the next frame without a 6 s pop-back.
        /// Called by <c>/rw imprints clear</c>.
        /// </summary>
        public static void ClearAllVanillaTrails()
        {
            try
            {
                List<uint> ids = new List<uint>();
                TrailWeather.MarkAllExpired(ids);
                for (int i = 0; i < ids.Count; i++)
                {
                    try
                    {
                        MyRenderProxy.RemoveDecal(ids[i], true);
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        static void EnsureReflectionInitialized()
        {
            if (_reflectionReady)
                return;

            const BindingFlags instAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags statAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            Type wheelType = typeof(MyWheel);
            _wheelAddTrails = wheelType.GetMethod(
                "AddTrails",
                instAll,
                null,
                new[]
                {
                    typeof(Vector3D), typeof(Vector3D), typeof(Vector3D), typeof(long),
                    typeof(MyStringHash), typeof(MyStringHash)
                },
                null);

            Type trackTrailsIface = null;
            Type[] charIfaces = typeof(MyCharacter).GetInterfaces();
            for (int i = 0; i < charIfaces.Length; i++)
            {
                if (string.Equals(charIfaces[i].Name, "IMyTrackTrails", StringComparison.Ordinal))
                {
                    trackTrailsIface = charIfaces[i];
                    break;
                }
            }
            if (trackTrailsIface != null)
            {
                InterfaceMapping map = typeof(MyCharacter).GetInterfaceMap(trackTrailsIface);
                for (int i = 0; i < map.InterfaceMethods.Length; i++)
                {
                    MethodInfo im = map.InterfaceMethods[i];
                    ParameterInfo[] ps = im.GetParameters();
                    if (ps.Length == 6
                        && ps[0].ParameterType == typeof(Vector3D)
                        && ps[5].ParameterType == typeof(MyStringHash))
                    {
                        _characterAddTrails = map.TargetMethods[i];
                        break;
                    }
                }
            }

            Type decalsType = typeof(MyDecals);
            _handleAddDecal = decalsType.GetMethod(
                "HandleAddDecal",
                statAll,
                null,
                new[]
                {
                    typeof(IMyEntity), typeof(MyHitInfo), typeof(Vector3),
                    typeof(MyStringHash), typeof(MyStringHash), typeof(object),
                    typeof(float), typeof(MyStringHash), typeof(bool),
                    typeof(VRageRender.MyDecalFlags), typeof(int), typeof(List<uint>)
                },
                null);

            Type wheelRenderType = typeof(MyRenderComponentWheel);
            _wheelTrySpawnParticle = wheelRenderType.GetMethod(
                "TrySpawnParticle",
                instAll,
                null,
                new[] { typeof(string), typeof(Vector3D).MakeByRefType(), typeof(Vector3).MakeByRefType() },
                null);

            Type charRenderType = typeof(MyRenderComponentCharacter);
            _charWalkParticles0 = charRenderType.GetMethod("TrySpawnWalkingParticles", instAll, null, Type.EmptyTypes, null);
            _charWalkParticles3 = charRenderType.GetMethod(
                "TrySpawnWalkingParticles",
                instAll,
                null,
                new[] { typeof(MyVoxelPhysicsBody), typeof(Vector3), typeof(Vector3) },
                null);

            _ikFeetStepSounds = typeof(MyCharacterSoundComponent).GetMethod(
                "IKFeetStepSounds",
                instAll,
                null,
                new[] { typeof(MyEntity3DSoundEmitter), typeof(MySoundPair), typeof(bool) },
                null);

            _addExplosion = typeof(MyExplosions).GetMethod(
                "AddExplosion",
                statAll,
                null,
                new[] { typeof(MyExplosionInfo).MakeByRefType(), typeof(bool) },
                null);

            _wheelDustEffectField = wheelRenderType.GetField("m_dustParticleEffect", BindingFlags.Instance | BindingFlags.NonPublic);
            _wheelDustNameField = wheelRenderType.GetField("m_dustParticleName", BindingFlags.Instance | BindingFlags.NonPublic);
            _characterStepLeftField = typeof(MyCharacter).GetField("m_stepLeft", BindingFlags.Instance | BindingFlags.NonPublic);
            _soundLastFootSoundField = typeof(MyCharacterSoundComponent).GetField("m_lastFootSound", BindingFlags.Instance | BindingFlags.NonPublic);

            // TryGetDecalMateriald (private static on MyDecalMaterials, by-value params)
            _tryGetDecalMateriald = typeof(MyDecalMaterials).GetMethod(
                "TryGetDecalMateriald",
                statAll,
                null,
                new[] { typeof(string), typeof(string), typeof(List<MyDecalMaterial>).MakeByRefType(), typeof(MyStringHash) },
                null);
            _decalMaterialsDictField = typeof(MyDecalMaterials).GetField("m_decalMaterials", statAll);

            _reflectionReady = true;
        }

        static void EnsureRenderReflection()
        {
            if (_renderReflectionReady)
                return;

            const BindingFlags stat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            // Resolve VRage.Render11 assembly at runtime
            Assembly render11 = null;
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "VRage.Render11", StringComparison.Ordinal))
                {
                    render11 = asm;
                    break;
                }
            }
            if (render11 == null)
            {
                Log("[ImprintSuppressionHooks] VRage.Render11 assembly not loaded");
                return;
            }

            _screenDecalsType = render11.GetType("VRageRender.MyScreenDecals", false);
            if (_screenDecalsType == null)
            {
                Log("[ImprintSuppressionHooks] MyScreenDecals type not found");
                return;
            }

            Type decalTopoType = typeof(VRageRender.Messages.MyDecalTopoData);
            Type decalFlagsType = typeof(MyDecalFlags);
            Type cullQueryType = render11.GetType("VRage.Render11.Culling.MyCullQuery", false);
            Type rcType = render11.GetType("VRage.Render11.RenderContext.MyRenderContext", false);

            // AddDecal(uint id, uint[] parentIDs, ref MyDecalTopoData topoData, MyDecalFlags flags,
            //   string sourceTarget, string material, int matIndex, float renderSqDistance, bool isTrail, int timeUntilLive)
            _sdAddDecal = _screenDecalsType.GetMethod("AddDecal", stat | BindingFlags.Public | BindingFlags.NonPublic, null,
                new[] { typeof(uint), typeof(uint[]), decalTopoType.MakeByRefType(), decalFlagsType,
                    typeof(string), typeof(string), typeof(int), typeof(float), typeof(bool), typeof(int) }, null);

            // Preprocess(MyCullQuery cullQuery)
            if (cullQueryType != null)
            {
                _sdPreprocess = _screenDecalsType.GetMethod("Preprocess", stat | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { cullQueryType }, null);
                _sdRenderGbuffer = _screenDecalsType.GetMethod("RenderGbuffer", stat | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { cullQueryType }, null);
            }

            // PrepareMaterialBatches(MyRenderContext rc, List<MyScreenDecal> decals, uint sinceStartTs) - private
            // We need the actual inner List type. MyScreenDecal is private nested.
            // Also resolve MyScreenDecals.Render(MyRenderContext, IRtvTexture, ISrvBindable, bool) (zero modreq)
            // so we intercept PrepareMaterialBatches from its sole caller without Harmony 3 re-emitting
            // PrepareMaterialBatches IL (which calls MyActor.get_WorldMatrix() modreq(InAttribute) and faults on net48).
            Type screenDecalInner = _screenDecalsType.GetNestedType("MyScreenDecal", BindingFlags.NonPublic);
            if (rcType != null && screenDecalInner != null)
            {
                Type listDecalType = typeof(List<>).MakeGenericType(screenDecalInner);
                _sdPrepareBatches = _screenDecalsType.GetMethod("PrepareMaterialBatches", stat | BindingFlags.Public | BindingFlags.NonPublic, null,
                    new[] { rcType, listDecalType, typeof(uint) }, null);

                MethodInfo[] allDecalMethods = _screenDecalsType.GetMethods(stat | BindingFlags.Public | BindingFlags.NonPublic);
                for (int i = 0; i < allDecalMethods.Length; i++)
                {
                    MethodInfo candidate = allDecalMethods[i];
                    if (candidate.Name != "Render") continue;
                    ParameterInfo[] cp = candidate.GetParameters();
                    if (cp.Length == 4 && cp[0].ParameterType == rcType && cp[3].ParameterType == typeof(bool))
                    {
                        _sdRender = candidate;
                        break;
                    }
                }

                if (_sdPrepareBatches != null)
                {
                    try
                    {
                        ParameterExpression pRc = Expression.Parameter(typeof(object), "rc");
                        ParameterExpression pDecals = Expression.Parameter(typeof(object), "decals");
                        ParameterExpression pTs = Expression.Parameter(typeof(uint), "ts");
                        _invokePrepareBatchesDelegate = Expression.Lambda<Action<object, object, uint>>(
                            Expression.Call(
                                _sdPrepareBatches,
                                Expression.Convert(pRc, rcType),
                                Expression.Convert(pDecals, listDecalType),
                                pTs),
                            pRc, pDecals, pTs).Compile();
                    }
                    catch (Exception ex)
                    {
                        Log("[ImprintSuppressionHooks] prepareBatches invoke delegate compile failed: " + ex.Message);
                    }
                }
            }

            _sdClearDecals = _screenDecalsType.GetMethod("ClearDecals", stat | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            _sdOnSessionEnd = _screenDecalsType.GetMethod("OnSessionEnd", stat | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            _sdRemoveDecal = _screenDecalsType.GetMethod("RemoveDecal", stat | BindingFlags.Public | BindingFlags.NonPublic, null,
                new[] { typeof(uint), typeof(bool) }, null);
            _sdUpdateDecalsQuality = _screenDecalsType.GetMethod("UpdateDecalsQuality", stat | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);

            _sdMaxTrailsNumberField = _screenDecalsType.GetField("m_maxDecalTrailsNumber", stat);
            _sdNodeMapTrailsField = _screenDecalsType.GetField("m_nodeMapTrails", stat);
            _sdJobsField = _screenDecalsType.GetField("m_jobs", stat);
            _sdMaterialsField = _screenDecalsType.GetField("m_materials", stat);

            // Compile removeDecal delegate
            if (_sdRemoveDecal != null)
            {
                try
                {
                    ParameterExpression pId = Expression.Parameter(typeof(uint), "id");
                    ParameterExpression pImm = Expression.Parameter(typeof(bool), "imm");
                    _removeDecalDelegate = Expression.Lambda<Action<uint, bool>>(
                        Expression.Call(_sdRemoveDecal, pId, pImm), pId, pImm).Compile();
                }
                catch (Exception ex)
                {
                    Log("[ImprintSuppressionHooks] removeDecal delegate compile failed: " + ex.Message);
                }
            }

            // Compile nodeMapTrails.ContainsKey delegate
            if (_sdNodeMapTrailsField != null)
            {
                try
                {
                    object nodeMap = _sdNodeMapTrailsField.GetValue(null);
                    if (nodeMap != null)
                    {
                        MethodInfo containsKey = nodeMap.GetType().GetMethod("ContainsKey", inst, null, new[] { typeof(uint) }, null);
                        if (containsKey != null)
                        {
                            ParameterExpression pKey = Expression.Parameter(typeof(uint), "key");
                            Expression getField = Expression.Field(null, _sdNodeMapTrailsField);
                            _nodeMapTrailsContains = Expression.Lambda<Func<uint, bool>>(
                                Expression.Call(getField, containsKey, pKey), pKey).Compile();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log("[ImprintSuppressionHooks] nodeMapTrails delegate compile failed: " + ex.Message);
                }
            }

            if (screenDecalInner != null)
            {
                const BindingFlags anyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _sdDecalFlagsField = screenDecalInner.GetField("Flags", anyInst);
                _sdDecalIsTrailField = screenDecalInner.GetField("IsTrail", anyInst);
                _sdDecalMaterialIdField = screenDecalInner.GetField("MaterialId", anyInst);
                _sdDecalMaterialIndexField = screenDecalInner.GetField("MaterialIndex", anyInst);
                _sdDecalSourceTargetField = screenDecalInner.GetField("SourceTarget", anyInst);
                _sdDecalMaterialField = screenDecalInner.GetField("Material", anyInst);

                Type decalTexturesType = _screenDecalsType.GetNestedType("MyDecalTextures", BindingFlags.NonPublic);
                if (decalTexturesType != null)
                {
                    _sdDecalTexNormalField = decalTexturesType.GetField("NormalmapTexture", anyInst);
                    _sdDecalTexAlphaField = decalTexturesType.GetField("AlphamaskTexture", anyInst);
                }

                _srvBindableType = render11.GetType("VRage.Render11.Resources.ISrvBindable", false);
                if (_srvBindableType != null)
                    _srvBindableGetSrv = _srvBindableType.GetProperty("Srv", anyInst)?.GetGetMethod();

                if (decalTexturesType != null && _sdMaterialsField != null && _sdDecalTexNormalField != null
                    && _srvBindableType != null && _srvBindableGetSrv != null)
                {
                    try
                    {
                        _resolveTrailSrvsDelegate = BuildResolveTrailSrvsDelegate(
                            _sdMaterialsField,
                            decalTexturesType,
                            _sdDecalTexNormalField,
                            _sdDecalTexAlphaField,
                            _srvBindableType,
                            _srvBindableGetSrv);
                    }
                    catch (Exception ex)
                    {
                        Log("[ImprintSuppressionHooks] resolveTrailSrvs DynamicMethod failed: " + ex.Message);
                    }
                }
            }

            // Compile zero-alloc DynamicMethod to scale m_jobs[jobIdx].FadeAlpha in PrepareMaterialBatches
            if (screenDecalInner != null && _sdJobsField != null)
            {
                try
                {
                    Type jobType = _screenDecalsType.GetNestedType("MyDecalJob", BindingFlags.NonPublic);
                    if (jobType != null)
                    {
                        _scaleJobsFadeDelegate = BuildScaleJobsFadeDelegate(screenDecalInner, jobType, _sdJobsField);
                        _captureTrailJobsDelegate = BuildCaptureTrailJobsDelegate(screenDecalInner, jobType, _sdJobsField);
                    }
                }
                catch (Exception ex)
                {
                    Log("[ImprintSuppressionHooks] scaleJobsFade/captureTrail DynamicMethod failed: " + ex.Message);
                }
            }

            try
            {
                Type myRender11Type = render11.GetType("VRageRender.MyRender11", false);
                Type myEnvironmentType = render11.GetType("VRageRender.MyEnvironment", false);
                Type myEnvMatricesType = render11.GetType("VRageRender.MyEnvironmentMatrices", false);
                FieldInfo render11EnvField = myRender11Type != null ? myRender11Type.GetField("Environment", stat) : null;
                FieldInfo envMatricesField = myEnvironmentType != null ? myEnvironmentType.GetField("Matrices", inst) : null;
                FieldInfo cameraPosField = myEnvMatricesType != null ? myEnvMatricesType.GetField("CameraPosition", inst) : null;
                if (render11EnvField != null && envMatricesField != null && cameraPosField != null)
                {
                    _getRenderCameraPos = Expression.Lambda<Func<Vector3D>>(
                        Expression.Field(
                            Expression.Field(Expression.Field(null, render11EnvField), envMatricesField),
                            cameraPosField)).Compile();
                }
            }
            catch (Exception ex)
            {
                Log("[ImprintSuppressionHooks] render camera delegate compile failed: " + ex.Message);
            }

            _renderReflectionReady = _sdAddDecal != null;
            Log("[ImprintSuppressionHooks] render reflection: addDecal=" + (_sdAddDecal != null)
                + " preprocess=" + (_sdPreprocess != null) + " batches=" + (_sdPrepareBatches != null)
                + " removeDecal=" + (_sdRemoveDecal != null) + " maxTrails=" + (_sdMaxTrailsNumberField != null)
                + " nodeMap=" + (_sdNodeMapTrailsField != null) + " jobs=" + (_sdJobsField != null)
                + " materials=" + (_sdMaterialsField != null)
                + " scaleFade=" + (_scaleJobsFadeDelegate != null)
                + " captureTrail=" + (_captureTrailJobsDelegate != null)
                + " matd=" + (_tryGetDecalMateriald != null));
        }

        static bool TryPatch(Harmony h, MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo transpiler, MethodInfo finalizer, string label)
        {
            if (target == null)
            {
                Log("[ImprintSuppressionHooks] Missing target method: " + label);
                return false;
            }

            try
            {
                h.Patch(
                    target,
                    prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix != null ? new HarmonyMethod(postfix) : null,
                    transpiler != null ? new HarmonyMethod(transpiler) : null,
                    finalizer != null ? new HarmonyMethod(finalizer) : null);

                if (prefix != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, prefix));
                if (postfix != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, postfix));
                if (transpiler != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, transpiler));
                if (finalizer != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, finalizer));
                return true;
            }
            catch (Exception ex)
            {
                Log("[ImprintSuppressionHooks] Failed to patch " + label + ": " + ex.Message);
                return false;
            }
        }

        static void Log(string message)
        {
            if (_log != null)
                _log(message);
        }

        static void StopWheelDust(MyRenderComponentWheel render)
        {
            try
            {
                if (_wheelDustEffectField == null || render == null)
                    return;
                object effectObj = _wheelDustEffectField.GetValue(render);
                if (effectObj != null)
                {
                    MyParticleEffect effect = effectObj as MyParticleEffect;
                    if (effect != null)
                        effect.Stop(instant: false);
                    _wheelDustEffectField.SetValue(render, null);
                }
                if (_wheelDustNameField != null)
                    _wheelDustNameField.SetValue(render, string.Empty);
            }
            catch
            {
            }
        }

        static WheelGeomCache ResolveWheelGeom(MyWheel wheel)
        {
            MyStringHash sub = wheel.BlockDefinition.Id.SubtypeId;
            lock (_wheelGeomLock)
            {
                WheelGeomCache cached;
                if (_wheelGeomBySubtype.TryGetValue(sub, out cached))
                    return cached;

                BoundingBox local = wheel.PositionComp != null ? wheel.PositionComp.LocalAABB : default(BoundingBox);
                Vector3 ext = local.Extents;
                cached = new WheelGeomCache
                {
                    HalfWidthM = Math.Max(0.10f, ext.Y * 0.42f),
                    RadiusM = Math.Max(0.18f, Math.Max(ext.X, ext.Z) * 0.5f),
                };
                _wheelGeomBySubtype[sub] = cached;
                return cached;
            }
        }

        static void ClearActiveTrailContext()
        {
            _activeTrailWheel = null;
            _activeTrailCharacter = null;
            _activeTrailForward = Vector3D.Zero;
            _activeTrailEntityId = 0L;
            _activeTrailPhys = MyStringHash.NullOrEmpty;
            _activeTrailVox = MyStringHash.NullOrEmpty;
        }

        // ================================================================
        // Continuous native-stencil stamping (footprints + wheel tracks)
        // ================================================================

        public struct CharacterFootStampState
        {
            public Vector3D LastPos;
            public bool LastWasLeft;
            public double LastTimeSec;
            public bool HasStamp;
        }

        public struct WheelDecalSpec
        {
            public float MinSize;
            public float Spacing;
            public float XOffset;
            public MyStringHash TargetMaterial;
            public bool Valid;
        }

        struct WheelSpecKey : IEquatable<WheelSpecKey>
        {
            public MyStringHash Wheel;
            public MyStringHash Phys;
            public MyStringHash Vox;
            public bool SnowGrid;
            public bool SnowActive;

            public bool Equals(WheelSpecKey o)
            {
                return Wheel == o.Wheel && Phys == o.Phys && Vox == o.Vox && SnowGrid == o.SnowGrid && SnowActive == o.SnowActive;
            }

            public override bool Equals(object obj)
            {
                return obj is WheelSpecKey && Equals((WheelSpecKey)obj);
            }

            public override int GetHashCode()
            {
                int h = Wheel.GetHashCode();
                h = h * 31 + Phys.GetHashCode();
                h = h * 31 + Vox.GetHashCode();
                h = h * 31 + (SnowGrid ? 1 : 0) + (SnowActive ? 2 : 0);
                return h;
            }
        }

        const int MaxCharacterFootStamps = 64;
        const int MaxWheelCacheEntries = 128;
        const int MaxWheelSpecCacheEntries = 256;
        const string GenericDecalMaterial = "GenericMaterial";

        static readonly object _stampLock = new object();

        [ThreadStatic]
        static MyStorageData _voxelMatStorage;
        [ThreadStatic]
        static List<MyPhysics.HitInfo> _skyRayHits;
        static readonly float[] VoxelProbeDepths = { 0f, 0.25f, 0.75f, 1.25f };

        const int MaxClaimedWheels = 256;
        const double WheelClaimLeaseSec = 0.5;
        static readonly Dictionary<long, double> _claimedWheels = new Dictionary<long, double>(64);

        /// <summary>Marks a wheel as owned by the continuous stamper so Keen's MyWheel.AddTrails is skipped for it.</summary>
        public static void ClaimWheel(long wheelEntityId, double nowSec)
        {
            lock (_stampLock)
            {
                if (_claimedWheels.Count >= MaxClaimedWheels && !_claimedWheels.ContainsKey(wheelEntityId))
                    _claimedWheels.Clear();
                _claimedWheels[wheelEntityId] = nowSec;
            }
        }

        public static void ReleaseWheelClaim(long wheelEntityId)
        {
            lock (_stampLock)
                _claimedWheels.Remove(wheelEntityId);
        }

        public static bool IsWheelClaimed(long wheelEntityId, double nowSec)
        {
            double ts;
            lock (_stampLock)
            {
                return _claimedWheels.TryGetValue(wheelEntityId, out ts)
                    && nowSec - ts <= WheelClaimLeaseSec && ts <= nowSec + 1.0;
            }
        }

        static readonly Dictionary<long, CharacterFootStampState> _characterFootStamps =
            new Dictionary<long, CharacterFootStampState>(MaxCharacterFootStamps);
        static readonly Dictionary<MyStringHash, float> _wheelXOffsetCache =
            new Dictionary<MyStringHash, float>(MaxWheelCacheEntries);
        static readonly Dictionary<WheelSpecKey, WheelDecalSpec> _wheelSpecCache =
            new Dictionary<WheelSpecKey, WheelDecalSpec>(MaxWheelSpecCacheEntries);

        public static bool TryGetCharacterFootStamp(long charEntityId, out CharacterFootStampState state)
        {
            lock (_stampLock)
                return _characterFootStamps.TryGetValue(charEntityId, out state);
        }

        public static void RecordCharacterFootStamp(long charEntityId, Vector3D pos, bool isLeft, double timeSec)
        {
            lock (_stampLock)
            {
                if (_characterFootStamps.Count >= MaxCharacterFootStamps && !_characterFootStamps.ContainsKey(charEntityId))
                    _characterFootStamps.Clear();
                _characterFootStamps[charEntityId] = new CharacterFootStampState
                {
                    LastPos = pos,
                    LastWasLeft = isLeft,
                    LastTimeSec = timeSec,
                    HasStamp = true,
                };
            }
        }

        public static void ClearCharacterFootStamp(long charEntityId)
        {
            lock (_stampLock)
                _characterFootStamps.Remove(charEntityId);
        }

        /// <summary>Clears footstep history and wheel decal spec caches (session reset / definitions reload).</summary>
        public static void ClearCharacterFootStampHistory()
        {
            lock (_stampLock)
            {
                _characterFootStamps.Clear();
                _claimedWheels.Clear();
                _wheelXOffsetCache.Clear();
                _wheelSpecCache.Clear();
            }
        }

        public static bool TryResolveVoxelMaterialAt(MyVoxelBase voxel, Vector3D hitPos, Vector3 hitNormal, out MyStringHash voxelMat, out MyStringHash physMat)
        {
            voxelMat = MyStringHash.NullOrEmpty;
            physMat = MyStringHash.NullOrEmpty;
            if (voxel == null)
                return false;
            try
            {
                MyVoxelBase root = voxel.RootVoxel ?? voxel;
                if (root.Storage == null || root.PositionComp == null)
                    return false;
                MyDefinitionManager defMgr = MyDefinitionManager.Static;
                if (defMgr == null)
                    return false;

                MyStorageData buf = _voxelMatStorage;
                if (buf == null)
                {
                    buf = new MyStorageData(MyStorageDataTypeFlags.Material);
                    buf.Resize(Vector3I.One);
                    _voxelMatStorage = buf;
                }

                Vector3 n = hitNormal;
                if (n.LengthSquared() > 1e-8f)
                    n.Normalize();
                else
                    n = Vector3.Up;

                for (int k = 0; k < VoxelProbeDepths.Length; k++)
                {
                    Vector3D p = hitPos - (Vector3D)n * VoxelProbeDepths[k];
                    Vector3 localPos;
                    MyVoxelCoordSystems.WorldPositionToLocalPosition(
                        p,
                        root.PositionComp.WorldMatrixRef,
                        root.PositionComp.WorldMatrixInvScaled,
                        root.SizeInMetresHalf,
                        out localPos);
                    Vector3I voxelCoords = Vector3D.Floor((Vector3D)localPos) + root.StorageMin;
                    root.Storage.ReadRange(buf, MyStorageDataTypeFlags.Material, 0, voxelCoords, voxelCoords);
                    byte matIdx = buf.Material(0);
                    if (matIdx == byte.MaxValue)
                        continue;
                    MyVoxelMaterialDefinition def = defMgr.GetVoxelMaterialDefinition(matIdx);
                    if (def != null)
                    {
                        voxelMat = def.Id.SubtypeId;
                        physMat = def.MaterialTypeNameHash;
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True when nothing solid (grid/block/voxel, excluding the two ignored entities' hierarchies)
        /// lies within 45 m straight up: open sky. False = sheltered (roof, hangar, overhang).
        /// </summary>
        public static bool IsGridSpotSkyExposed(Vector3D hitPos, Vector3 upVec, List<MyPhysics.HitInfo> scratch, MyEntity ignoreA, MyEntity ignoreB)
        {
            if (scratch == null)
                return false;
            if (upVec.LengthSquared() > 1e-8f)
                upVec.Normalize();
            else
                upVec = Vector3.Up;
            scratch.Clear();
            try
            {
                MyPhysics.CastRay(hitPos + (Vector3D)upVec * 0.25, hitPos + (Vector3D)upVec * 45.0, scratch, 15);
                MyEntity topA = ignoreA != null ? ignoreA.GetTopMostParent() : null;
                MyEntity topB = ignoreB != null ? ignoreB.GetTopMostParent() : null;
                for (int i = 0; i < scratch.Count; i++)
                {
                    MyEntity h = scratch[i].HkHitInfo.GetHitEntity() as MyEntity;
                    if (h == null || h == ignoreA || h == ignoreB || h is MyCharacter)
                        continue;
                    MyEntity ht = h.GetTopMostParent();
                    if ((topA != null && ht == topA) || (topB != null && ht == topB))
                    {
                        // Ignore a rover's own fenders/undercarriage directly above the tire (<= 2.5 m),
                        // while still letting an overhead roof built on the same connected grid shelter a deck.
                        double hitAboveM = Vector3D.Dot(scratch[i].Position - hitPos, (Vector3D)upVec);
                        if (hitAboveM <= 2.5)
                            continue;
                    }
                    if (h is MyCubeGrid || h is MyCubeBlock || h is MyVoxelBase)
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                scratch.Clear();
            }
        }

        /// <summary>
        /// Resolves the grid that receives a decal and the forward vector in the space
        /// <c>MySlimBlock.AddDecals</c> expects (FatBlock-local when the block has a FatBlock, else grid-local).
        /// </summary>
        static bool ResolveGridDecalTarget(MyEntity surfaceEnt, Vector3D hitPos, Vector3 hitNormal, Vector3 worldForward, out MyEntity decalEntity, out Vector3 localForward)
        {
            decalEntity = null;
            localForward = Vector3.Forward;
            if (surfaceEnt == null)
                return false;

            MyCubeBlock hitBlock = surfaceEnt as MyCubeBlock;
            MySlimBlock slim = hitBlock != null ? hitBlock.SlimBlock : null;
            MyCubeGrid grid = slim != null
                ? slim.CubeGrid
                : (surfaceEnt as MyCubeGrid ?? surfaceEnt.GetTopMostParent() as MyCubeGrid);
            if (grid == null || grid.PositionComp == null)
                return false;

            if (slim == null)
            {
                Vector3D probeNear = hitPos - (Vector3D)hitNormal * 0.001;
                slim = grid.GetTargetedBlock(probeNear);
                if (slim == null)
                {
                    Vector3D probe = hitPos - (Vector3D)hitNormal * 0.05;
                    slim = grid.GetTargetedBlock(probe);
                    if (slim == null)
                        slim = grid.GetCubeBlock(grid.WorldToGridInteger(probe));
                }
            }

            MatrixD inv = (slim != null && slim.FatBlock != null && slim.FatBlock.PositionComp != null)
                ? slim.FatBlock.PositionComp.WorldMatrixInvScaled
                : grid.PositionComp.WorldMatrixInvScaled;

            Vector3 localNorm = Vector3.TransformNormal(hitNormal, inv);
            if (localNorm.LengthSquared() > 1e-8f)
                localNorm.Normalize();
            else
                localNorm = Vector3.Up;

            Vector3 lf = Vector3.TransformNormal(worldForward, inv);
            lf -= localNorm * Vector3.Dot(lf, localNorm);
            if (lf.LengthSquared() > 1e-6f)
            {
                lf.Normalize();
            }
            else
            {
                Vector3 refAxis = Math.Abs(localNorm.Y) < 0.9f ? Vector3.Up : Vector3.Right;
                lf = Vector3.Normalize(Vector3.Cross(localNorm, refAxis));
            }

            decalEntity = hitBlock != null ? (MyEntity)hitBlock : grid;
            localForward = lf;
            return true;
        }

        public static bool TryStampNativeFootprint(
            MyCharacter character,
            MyEntity surfaceEnt,
            Vector3D hitPos,
            Vector3 hitNormal,
            Vector3 forward,
            bool isLeft,
            MyStringHash voxelMat,
            MyStringHash physMat,
            double timeSec)
        {
            if (IsLiveDedicated() || !EnhanceVanillaTrails || _inOurTrailStamp
                || character == null || character.Definition == null || surfaceEnt == null)
                return false;

            // Verified (MyCharacter footprint stamping): left foot = FootprintMirroredDecal, right = FootprintDecal.
            MyStringHash decalSource = isLeft
                ? character.Definition.FootprintMirroredDecal
                : character.Definition.FootprintDecal;
            if (decalSource == MyStringHash.NullOrEmpty)
                return false;

            if (hitNormal.LengthSquared() > 1e-8f)
                hitNormal.Normalize();
            else
                hitNormal = Vector3.Up;

            Vector3 fwd = forward - hitNormal * Vector3.Dot(forward, hitNormal);
            if (fwd.LengthSquared() > 1e-8f)
                fwd.Normalize();
            else
                fwd = character.WorldMatrix.Forward;

            MyVoxelBase voxel = surfaceEnt as MyVoxelBase;
            if (voxel != null)
            {
                if (voxelMat == MyStringHash.NullOrEmpty && !AllowSnowBypassTrails)
                    return false; // dry terrain with unknown material: never bypass the decal blacklist

                string physStr = physMat != MyStringHash.NullOrEmpty ? physMat.String : GenericDecalMaterial;
                List<MyDecalMaterial> mats;
                bool ok = MyDecalMaterials.TryGetDecalMaterial(decalSource.String, physStr, out mats, voxelMat);
                if ((!ok || mats == null || mats.Count == 0) && physStr != GenericDecalMaterial)
                    ok = MyDecalMaterials.TryGetDecalMaterial(decalSource.String, GenericDecalMaterial, out mats, voxelMat);
                if (!ok || mats == null || mats.Count == 0 || mats[0] == null)
                    return false;

                _inOurTrailStamp = true;
                try
                {
                    MyDecals.HandleAddDecal(
                        voxel,
                        new MyHitInfo { Position = hitPos, Normal = hitNormal },
                        fwd,
                        mats[0].Target,
                        decalSource,
                        null,
                        30f,
                        voxelMat,
                        true,
                        MyDecalFlags.None,
                        int.MaxValue,
                        null);
                }
                finally
                {
                    _inOurTrailStamp = false;
                }
                RecordCharacterFootStamp(character.EntityId, hitPos, isLeft, timeSec);
                return true;
            }

            if (AllowSnowBypassTrails)
            {
                MyEntity decalEntity;
                Vector3 localFwd;
                if (!ResolveGridDecalTarget(surfaceEnt, hitPos, hitNormal, fwd, out decalEntity, out localFwd))
                    return false;

                List<MyPhysics.HitInfo> sky = _skyRayHits;
                if (sky == null)
                {
                    sky = new List<MyPhysics.HitInfo>(8);
                    _skyRayHits = sky;
                }
                if (!IsGridSpotSkyExposed(hitPos, character.WorldMatrix.Up, sky, character, null))
                    return false;

                _inOurTrailStamp = true;
                _pendingSnowOnlyDecal = true;
                try
                {
                    MyDecals.HandleAddDecal(
                        decalEntity,
                        new MyHitInfo { Position = hitPos, Normal = hitNormal },
                        localFwd,
                        MyStringHash.GetOrCompute(GenericDecalMaterial),
                        decalSource,
                        null,
                        30f,
                        MyStringHash.NullOrEmpty,
                        true,
                        MyDecalFlags.None,
                        SnowOnlyAliveUntilSentinel,
                        null);
                }
                finally
                {
                    _pendingSnowOnlyDecal = false;
                    _inOurTrailStamp = false;
                }
                RecordCharacterFootStamp(character.EntityId, hitPos, isLeft, timeSec);
                return true;
            }

            return false;
        }

        public static float GetWheelXOffset(MyStringHash wheelSubtype)
        {
            if (wheelSubtype == MyStringHash.NullOrEmpty)
                return 0f;

            float cached;
            lock (_stampLock)
            {
                if (_wheelXOffsetCache.TryGetValue(wheelSubtype, out cached))
                    return cached;
            }

            float xOffset = 0f;
            try
            {
                List<MyDecalMaterial> mats;
                if (MyDecalMaterials.TryGetDecalMaterial(wheelSubtype.String, GenericDecalMaterial, out mats, MyStringHash.NullOrEmpty)
                    && mats != null && mats.Count > 0 && mats[0] != null)
                    xOffset = mats[0].XOffset;
            }
            catch
            {
            }

            lock (_stampLock)
            {
                if (_wheelXOffsetCache.Count >= MaxWheelCacheEntries)
                    _wheelXOffsetCache.Clear();
                _wheelXOffsetCache[wheelSubtype] = xOffset;
            }
            return xOffset;
        }

        public static WheelDecalSpec ResolveWheelDecalSpec(MyStringHash wheelSubtype, MyStringHash physMat, MyStringHash voxelMat, bool isSnowGrid)
        {
            WheelDecalSpec spec = default(WheelDecalSpec);
            if (wheelSubtype == MyStringHash.NullOrEmpty)
                return spec;
            if (isSnowGrid ? !AllowSnowBypassTrails : (voxelMat == MyStringHash.NullOrEmpty && !AllowSnowBypassTrails))
                return spec; // disabled/submerged, or dry voxel with unknown material: fail closed

            var key = new WheelSpecKey
            {
                Wheel = wheelSubtype,
                Phys = isSnowGrid ? MyStringHash.NullOrEmpty : physMat,
                Vox = isSnowGrid ? MyStringHash.NullOrEmpty : voxelMat,
                SnowGrid = isSnowGrid,
                SnowActive = EnhanceVanillaTrails && AllowSnowBypassTrails,
            };
            lock (_stampLock)
            {
                if (_wheelSpecCache.TryGetValue(key, out spec))
                    return spec;
            }

            spec = default(WheelDecalSpec);
            try
            {
                List<MyDecalMaterial> mats;
                string src = wheelSubtype.String;
                bool ok;
                if (isSnowGrid)
                {
                    ok = MyDecalMaterials.TryGetDecalMaterial(src, GenericDecalMaterial, out mats, MyStringHash.NullOrEmpty);
                }
                else
                {
                    string physStr = physMat != MyStringHash.NullOrEmpty ? physMat.String : GenericDecalMaterial;
                    ok = MyDecalMaterials.TryGetDecalMaterial(src, physStr, out mats, voxelMat);
                    if ((!ok || mats == null || mats.Count == 0) && physStr != GenericDecalMaterial)
                        ok = MyDecalMaterials.TryGetDecalMaterial(src, GenericDecalMaterial, out mats, voxelMat);
                }

                if (ok && mats != null && mats.Count > 0 && mats[0] != null)
                {
                    MyDecalMaterial m = mats[0];
                    spec.MinSize = m.MinSize;
                    spec.Spacing = m.Spacing;
                    spec.XOffset = m.XOffset;
                    spec.TargetMaterial = isSnowGrid ? MyStringHash.GetOrCompute(GenericDecalMaterial) : m.Target;
                    spec.Valid = true;
                }
            }
            catch
            {
                spec = default(WheelDecalSpec);
            }

            lock (_stampLock)
            {
                if (_wheelSpecCache.Count >= MaxWheelSpecCacheEntries)
                    _wheelSpecCache.Clear();
                _wheelSpecCache[key] = spec;
            }
            return spec;
        }

        public static bool TryStampNativeWheelDecal(
            MyEntity surfaceEnt,
            Vector3D hitPos,
            Vector3 hitNormal,
            Vector3 worldForward,
            MyStringHash targetMaterial,
            MyStringHash wheelSource,
            MyStringHash voxelMat,
            bool isSnowGrid)
        {
            if (IsLiveDedicated() || !EnhanceVanillaTrails || _inOurTrailStamp
                || surfaceEnt == null || wheelSource == MyStringHash.NullOrEmpty)
                return false;

            if (hitNormal.LengthSquared() > 1e-8f)
                hitNormal.Normalize();
            else
                hitNormal = Vector3.Up;

            if (isSnowGrid && !AllowSnowBypassTrails)
                return false;

            MyEntity decalEntity = surfaceEnt;
            Vector3 stampForward = worldForward;
            if (surfaceEnt is MyVoxelBase)
            {
                if (voxelMat == MyStringHash.NullOrEmpty && !AllowSnowBypassTrails)
                    return false;
            }
            else if (!ResolveGridDecalTarget(surfaceEnt, hitPos, hitNormal, worldForward, out decalEntity, out stampForward))
            {
                return false;
            }

            _inOurTrailStamp = true;
            _pendingSnowOnlyDecal = isSnowGrid;
            try
            {
                MyDecals.HandleAddDecal(
                    decalEntity,
                    new MyHitInfo { Position = hitPos, Normal = hitNormal },
                    stampForward,
                    targetMaterial,
                    wheelSource,
                    null,
                    30f,
                    isSnowGrid ? MyStringHash.NullOrEmpty : voxelMat,
                    true,
                    MyDecalFlags.None,
                    isSnowGrid ? SnowOnlyAliveUntilSentinel : int.MaxValue,
                    null);
            }
            finally
            {
                _pendingSnowOnlyDecal = false;
                _inOurTrailStamp = false;
            }
            return true;
        }

        // ================================================================
        // Game-thread Harmony Prefixes / Postfixes / Finalizers
        // ================================================================

        static bool WheelAddTrailsPrefix(
            MyWheel __instance,
            Vector3D position,
            Vector3D normal,
            Vector3D forwardDirection,
            long entityId,
            MyStringHash physicalMaterial,
            MyStringHash voxelMaterial)
        {
            try
            {
                if (!IsLiveDedicated() && EnhanceVanillaTrails && __instance != null
                    && IsWheelClaimed(__instance.EntityId, MySandboxGame.TotalGamePlayTimeInMilliseconds * 0.001))
                    return false; // claimed by ImprintController.PollNearbyWheels (continuous stamper); others fall back to Keen

                if (!IsLiveDedicated() && __instance != null && (CaptureEventsActive || SuppressVanillaTrails || EnhanceVanillaTrails))
                {
                    _activeTrailWheel = __instance;
                    _activeTrailCharacter = null;
                    _activeTrailForward = forwardDirection;
                    _activeTrailEntityId = entityId;
                    _activeTrailPhys = physicalMaterial;
                    _activeTrailVox = voxelMaterial;
                }
            }
            catch
            {
            }

            return true;
        }

        static Exception WheelAddTrailsFinalizer(Exception __exception)
        {
            ClearActiveTrailContext();
            return __exception;
        }

        static bool CharacterAddTrailsPrefix(
            MyCharacter __instance,
            ref Vector3D position,
            Vector3D normal,
            Vector3D forwardDirection,
            long m_entity,
            MyStringHash physicalMaterial,
            MyStringHash voxelMaterial)
        {
            try
            {
                if (!IsLiveDedicated() && EnhanceVanillaTrails && DeckFootHooked)
                    return false; // IkFeetStepSoundsPostfix + fallback poller own all footprints

                if (!IsLiveDedicated() && __instance != null && (CaptureEventsActive || SuppressVanillaTrails || EnhanceVanillaTrails))
                {
                    _activeTrailCharacter = __instance;
                    _activeTrailWheel = null;
                    _activeTrailForward = forwardDirection;
                    _activeTrailEntityId = m_entity;
                    _activeTrailPhys = physicalMaterial;
                    _activeTrailVox = voxelMaterial;

                    // Far-planet float32 rescue: Keen's ContactPosition is float32 relative,
                    // which drifts visibly on far planets. Snap to 64-bit ground hit.
                    if (EnhanceVanillaTrails && __instance.PositionComp != null)
                    {
                        Vector3D charPos = __instance.PositionComp.GetPosition();
                        Vector3D normalD = normal;
                        if (normalD.LengthSquared() > 1e-8)
                            normalD.Normalize();
                        else
                            normalD = Vector3D.Up;
                        Vector3D diff = position - charPos;
                        double alongNormal = Vector3D.Dot(diff, normalD);
                        Vector3D horizDiff = diff - normalD * alongNormal;
                        double horizDist = horizDiff.Length();

                        if (horizDist > 0.85)
                        {
                            // Keen's float32 ContactPosition drifted — snap via 64-bit raycast
                            if (_ikRayHits == null)
                                _ikRayHits = new List<MyPhysics.HitInfo>(8);
                            _ikRayHits.Clear();
                            try
                            {
                                Vector3D up = normal;
                                if (up.LengthSquared() < 1e-8)
                                    up = Vector3D.Up;
                                MyPhysics.CastRay(charPos + up * 0.5, charPos - up * 1.5, _ikRayHits, 15);
                                float bestFrac = float.MaxValue;
                                for (int i = 0; i < _ikRayHits.Count; i++)
                                {
                                    MyEntity hitEnt = _ikRayHits[i].HkHitInfo.GetHitEntity() as MyEntity;
                                    if (hitEnt == null || hitEnt == __instance || hitEnt.GetTopMostParent() == __instance)
                                        continue;
                                    if (_ikRayHits[i].HkHitInfo.HitFraction < bestFrac)
                                    {
                                        bestFrac = _ikRayHits[i].HkHitInfo.HitFraction;
                                        position = _ikRayHits[i].Position;
                                    }
                                }
                            }
                            catch
                            {
                            }
                            finally
                            {
                                _ikRayHits.Clear();
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return true;
        }

        static Exception CharacterAddTrailsFinalizer(Exception __exception)
        {
            ClearActiveTrailContext();
            return __exception;
        }

        static bool HandleAddDecalPrefix(
            IMyEntity entity,
            MyHitInfo hitInfo,
            Vector3 forwardDirection,
            MyStringHash physicalMaterial,
            MyStringHash source,
            object customdata,
            float damage,
            MyStringHash voxelMaterial,
            bool isTrail,
            MyDecalFlags flags,
            ref int aliveUntil,
            List<uint> decals)
        {
            try
            {
                if (!IsLiveDedicated() && isTrail)
                {
                    MyWheel wheel = _activeTrailWheel;
                    MyCharacter character = _activeTrailCharacter;
                    if (CaptureEventsActive && (wheel != null || character != null))
                    {
                        Vector3 hitNormal = hitInfo.Normal;
                        if (hitNormal.LengthSquared() < 1e-8f)
                            hitNormal = Vector3.Up;
                        else
                            hitNormal.Normalize();

                        Vector3 forward = (Vector3)_activeTrailForward;
                        if (forward.LengthSquared() < 1e-8f && wheel != null)
                            forward = wheel.WorldMatrix.Forward;
                        if (forward.LengthSquared() < 1e-8f && character != null)
                            forward = character.WorldMatrix.Forward;
                        if (forward.LengthSquared() >= 1e-8f)
                            forward.Normalize();

                        MyStringHash phys = physicalMaterial;
                        if (phys == MyStringHash.NullOrEmpty)
                            phys = _activeTrailPhys;
                        MyStringHash vox = voxelMaterial;
                        if (vox == MyStringHash.NullOrEmpty)
                            vox = _activeTrailVox;

                        MyEntity surfaceEnt = null;
                        try
                        {
                            if (_activeTrailEntityId != 0L)
                                surfaceEnt = MyEntities.GetEntityById(_activeTrailEntityId);
                        }
                        catch
                        {
                        }
                        bool isTerrain = surfaceEnt is MyVoxelBase;

                        if (wheel != null)
                        {
                            Action<WheelTrailCapture> wheelRelay = OnWheelTrail;
                            if (wheelRelay != null)
                            {
                                WheelGeomCache geom = ResolveWheelGeom(wheel);
                                MyCubeGrid grid = wheel.CubeGrid;
                                Vector3 vel = Vector3.Zero;
                                if (grid != null && grid.Physics != null)
                                    vel = grid.Physics.LinearVelocity;

                                Vector3 normal = hitNormal;
                                Vector3 velFlat = vel - normal * Vector3.Dot(vel, normal);
                                if (velFlat.LengthSquared() > 0.04f)
                                    forward = Vector3.Normalize(velFlat);

                                float speed = vel.Length();
                                float slip = 0f;
                                if (speed > 0.1f)
                                    slip = Math.Abs(Vector3.Dot(velFlat, wheel.WorldMatrix.Down)) / Math.Max(speed, 0.1f);

                                wheelRelay(new WheelTrailCapture
                                {
                                    WheelEntityId = wheel.EntityId,
                                    SurfaceEntityId = _activeTrailEntityId,
                                    Position = hitInfo.Position,
                                    Normal = hitNormal,
                                    Forward = forward,
                                    PhysicalMaterial = phys == MyStringHash.NullOrEmpty ? string.Empty : phys.String,
                                    VoxelMaterial = vox == MyStringHash.NullOrEmpty ? string.Empty : vox.String,
                                    HalfWidthM = geom.HalfWidthM,
                                    SpeedMps = speed,
                                    Slip01 = slip,
                                    IsTerrain = isTerrain,
                                });
                            }
                        }
                        else if (character != null && !DeckFootHooked)
                        {
                            Action<FootstepCapture> footRelay = OnFootstep;
                            if (footRelay != null)
                            {
                                bool left = false;
                                if (_characterStepLeftField != null)
                                    left = !(bool)_characterStepLeftField.GetValue(character);

                                MyCharacterMovementEnum movement = character.GetCurrentMovementState();
                                int speedBits = movement.GetSpeed();

                                footRelay(new FootstepCapture
                                {
                                    Position = hitInfo.Position,
                                    Normal = hitNormal,
                                    Forward = forward,
                                    PhysicalMaterial = phys == MyStringHash.NullOrEmpty ? string.Empty : phys.String,
                                    VoxelMaterial = vox == MyStringHash.NullOrEmpty ? string.Empty : vox.String,
                                    IsLeftFoot = left,
                                    IsRunning = speedBits >= 1024,
                                    IsSprinting = speedBits >= 2048,
                                    IsTerrain = isTerrain,
                                });
                            }
                        }
                    }

                    // Snow-only trail tagging: either snow-deck stamp or snow-covered blacklisted voxel
                    if (_pendingSnowOnlyDecal)
                    {
                        aliveUntil = SnowOnlyAliveUntilSentinel;
                    }
                    else if (EnhanceVanillaTrails
                        && AllowSnowBypassTrails
                        && voxelMaterial != MyStringHash.NullOrEmpty
                        && TrailWeatherTracker.IsTrailSourceName(source.String)
                        && IsVoxelBlacklistedForTrail(source.String, physicalMaterial.String, voxelMaterial))
                    {
                        aliveUntil = SnowOnlyAliveUntilSentinel;
                    }

                    if (SuppressVanillaTrails && !_inOurTrailStamp)
                        return false;
                }
            }
            catch
            {
            }

            return true;
        }

        static bool WheelTrySpawnParticlePrefix(MyRenderComponentWheel __instance, ref bool __result)
        {
            try
            {
                if (!IsLiveDedicated() && SuppressVanillaKickDust)
                {
                    StopWheelDust(__instance);
                    __result = false;
                    return false;
                }
            }
            catch
            {
            }

            return true;
        }

        static bool CharacterWalkParticles0Prefix()
        {
            try
            {
                if (!IsLiveDedicated() && SuppressVanillaKickDust)
                    return false;
            }
            catch
            {
            }

            return true;
        }

        static bool CharacterWalkParticles3Prefix()
        {
            try
            {
                if (!IsLiveDedicated() && SuppressVanillaKickDust)
                    return false;
            }
            catch
            {
            }

            return true;
        }

        static void IkFeetStepSoundsPrefix(MyCharacterSoundComponent __instance)
        {
            try
            {
                if (_soundLastFootSoundField != null && __instance != null)
                    _ikFootSoundBefore = (int)_soundLastFootSoundField.GetValue(__instance);
            }
            catch
            {
                _ikFootSoundBefore = 0;
            }
        }

        static void IkFeetStepSoundsPostfix(MyCharacterSoundComponent __instance)
        {
            try
            {
                if (IsLiveDedicated() || (!CaptureEventsActive && !EnhanceVanillaTrails) || __instance == null || _soundLastFootSoundField == null)
                    return;

                int after = (int)_soundLastFootSoundField.GetValue(__instance);
                if (after == 0 || after == _ikFootSoundBefore)
                    return;

                if (__instance.StandingOnVoxel == null && __instance.StandingOnGrid == null)
                    return;

                MyCharacter character = __instance.Character;
                if (character == null || character.Closed || character.MarkedForClose || character.PositionComp == null)
                    return;

                Action<FootstepCapture> relay = CaptureEventsActive ? OnFootstep : null;
                if (relay == null && !EnhanceVanillaTrails)
                    return;

                bool left = after > 0;
                MyCharacterBone bone = null;
                if (character.AnimationController != null && character.Definition != null)
                {
                    int index;
                    string boneName = left
                        ? character.Definition.LeftAnkleBoneName
                        : character.Definition.RightAnkleBoneName;
                    bone = character.AnimationController.FindBone(boneName, out index);
                }

                float minY = character.PositionComp != null ? character.PositionComp.LocalAABB.Min.Y : 0f;
                Vector3 localFoot;
                if (bone != null)
                {
                    Vector3 bt = bone.AbsoluteTransform.Translation;
                    localFoot = new Vector3(bt.X, minY + 0.02f, bt.Z);
                }
                else
                {
                    localFoot = new Vector3(left ? -0.14f : 0.14f, minY + 0.02f, 0f);
                }

                Vector3D footPos = Vector3D.Transform((Vector3D)localFoot, character.WorldMatrix);
                Vector3 upVec = character.WorldMatrix.Up;
                if (upVec.LengthSquared() < 1e-8f)
                    upVec = Vector3.Up;
                else
                    upVec.Normalize();
                Vector3 hitNormal = upVec;
                bool isTerrain = __instance.StandingOnVoxel != null;
                MyEntity bestHitEnt = null;
                Vector3D ankleFootPos = footPos;
                bool rayHit = false;

                if (_ikRayHits == null)
                    _ikRayHits = new List<MyPhysics.HitInfo>(8);
                _ikRayHits.Clear();
                try
                {
                    MyPhysics.CastRay(footPos + (Vector3D)upVec * 0.45, footPos - (Vector3D)upVec * 0.55, _ikRayHits, 15);
                    float bestFrac = float.MaxValue;
                    for (int i = 0; i < _ikRayHits.Count; i++)
                    {
                        MyEntity hitEnt = _ikRayHits[i].HkHitInfo.GetHitEntity() as MyEntity;
                        if (hitEnt == null || hitEnt == character || hitEnt.GetTopMostParent() == character)
                            continue;
                        if (_ikRayHits[i].HkHitInfo.HitFraction < bestFrac)
                        {
                            bestFrac = _ikRayHits[i].HkHitInfo.HitFraction;
                            footPos = _ikRayHits[i].Position;
                            Vector3 n = _ikRayHits[i].HkHitInfo.Normal;
                            if (n.LengthSquared() > 1e-6f)
                                hitNormal = Vector3.Normalize(n);
                            isTerrain = hitEnt is MyVoxelBase;
                            bestHitEnt = hitEnt;
                        }
                    }
                    if (bestHitEnt == null)
                    {
                        // Ankle ray missed (overhang/edge): retry one centered ray and stamp only at the verified hit.
                        Vector3D charPos = character.PositionComp.GetPosition();
                        _ikRayHits.Clear();
                        MyPhysics.CastRay(charPos + (Vector3D)upVec * 0.65, charPos - (Vector3D)upVec * 0.65, _ikRayHits, 15);
                        float bestFrac2 = float.MaxValue;
                        for (int j = 0; j < _ikRayHits.Count; j++)
                        {
                            MyEntity hitEnt2 = _ikRayHits[j].HkHitInfo.GetHitEntity() as MyEntity;
                            if (hitEnt2 == null || hitEnt2 == character || hitEnt2.GetTopMostParent() == character)
                                continue;
                            if (_ikRayHits[j].HkHitInfo.HitFraction < bestFrac2)
                            {
                                bestFrac2 = _ikRayHits[j].HkHitInfo.HitFraction;
                                Vector3 n2 = _ikRayHits[j].HkHitInfo.Normal;
                                Vector3 hn = n2.LengthSquared() > 1e-6f ? Vector3.Normalize(n2) : upVec;
                                footPos = _ikRayHits[j].Position;
                                hitNormal = hn;
                                isTerrain = hitEnt2 is MyVoxelBase;
                                bestHitEnt = hitEnt2;
                            }
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    _ikRayHits.Clear();
                }
                rayHit = bestHitEnt != null;

                if (bestHitEnt == null)
                {
                    bestHitEnt = __instance.StandingOnVoxel as MyEntity;
                    if (bestHitEnt == null)
                        bestHitEnt = __instance.StandingOnGrid;
                }

                MyStringHash voxHash = MyStringHash.NullOrEmpty;
                MyStringHash physHash = MyStringHash.NullOrEmpty;
                MyVoxelBase hitVox = bestHitEnt as MyVoxelBase;
                if (hitVox != null)
                {
                    isTerrain = true;
                    TryResolveVoxelMaterialAt(hitVox, footPos, hitNormal, out voxHash, out physHash);
                }

                string voxMat = string.Empty;
                string physMat = isTerrain ? string.Empty : "Metal";
                if (isTerrain)
                {
                    if (voxHash != MyStringHash.NullOrEmpty)
                        voxMat = voxHash.String;
                    if (physHash != MyStringHash.NullOrEmpty)
                        physMat = physHash.String;
                    if (string.IsNullOrEmpty(voxMat) && string.IsNullOrEmpty(physMat))
                        voxMat = "Soil";
                }

                Vector3 forward = character.WorldMatrix.Forward;
                MyCharacterMovementEnum movement = character.GetCurrentMovementState();
                int speedBits = movement.GetSpeed();

                if (relay != null)
                {
                    relay(new FootstepCapture
                    {
                        Position = footPos,
                        Normal = hitNormal,
                        Forward = forward,
                        PhysicalMaterial = physMat,
                        VoxelMaterial = voxMat,
                        IsLeftFoot = left,
                        IsRunning = speedBits >= 1024,
                        IsSprinting = speedBits >= 2048,
                        IsTerrain = isTerrain,
                    });
                }

                // Continuous native footprint stencil on terrain and snow-covered decks
                if (EnhanceVanillaTrails && rayHit && bestHitEnt != null)
                {
                    TryStampNativeFootprint(
                        character,
                        bestHitEnt,
                        footPos,
                        hitNormal,
                        forward,
                        left,
                        voxHash,
                        physHash,
                        MySandboxGame.TotalGamePlayTimeInMilliseconds * 0.001);
                }
            }
            catch
            {
            }
        }

        static void AddExplosionPostfix(ref MyExplosionInfo explosionInfo, bool updateSync)
        {
            try
            {
                if (IsLiveDedicated() || !CaptureEventsActive)
                    return;

                Action<ExplosionCapture> relay = OnExplosion;
                if (relay == null)
                    return;

                long hitId = 0L;
                if (explosionInfo.HitEntity != null)
                    hitId = explosionInfo.HitEntity.EntityId;

                relay(new ExplosionCapture
                {
                    Center = explosionInfo.ExplosionSphere.Center,
                    Radius = (float)explosionInfo.ExplosionSphere.Radius,
                    Damage = explosionInfo.Damage,
                    HitEntityId = hitId,
                });
            }
            catch
            {
            }
        }

        // ================================================================
        // MyDecalMaterials.TryGetDecalMateriald Prefix (game-thread)
        // Snow-cover blacklist bypass: when snow covers terrain, allow trail
        // decals even on blacklisted voxel materials (rock, ice) so footprints
        // and tire tracks appear on snow-covered surfaces.
        // ================================================================

        static bool IsVoxelBlacklistedForTrail(string source, string target, MyStringHash voxelMaterial)
        {
            if (_decalMaterialsDictField == null || voxelMaterial == MyStringHash.NullOrEmpty || string.IsNullOrEmpty(source))
                return false;

            try
            {
                var dict = _decalMaterialsDictField.GetValue(null) as Dictionary<string, List<MyDecalMaterial>>;
                if (dict == null)
                    return false;

                string key = MyDecalMaterials.GetStringId(source, target);

                List<MyDecalMaterial> list;
                if (!dict.TryGetValue(key, out list) || list == null || list.Count == 0)
                {
                    string genericKey = MyDecalMaterials.GetStringId(source, "GenericMaterial");
                    if (!dict.TryGetValue(genericKey, out list) || list == null || list.Count == 0)
                        return false;
                }

                // True only if EVERY material variant would reject this voxelMaterial via Blacklist
                for (int i = 0; i < list.Count; i++)
                {
                    MyDecalMaterial m = list[i];
                    if (m == null)
                        continue;
                    if (m.Blacklist == null || !m.Blacklist.Contains(voxelMaterial))
                        return false;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        static Action<object, Func<uint, float>> BuildScaleJobsFadeDelegate(Type screenDecalType, Type decalJobType, FieldInfo jobsField)
        {
            const BindingFlags anyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo flagsField = screenDecalType.GetField("Flags", anyInst);
            FieldInfo idField = screenDecalType.GetField("ID", anyInst);
            FieldInfo isTrailField = screenDecalType.GetField("IsTrail", anyInst);
            FieldInfo fadeField = decalJobType.GetField("FadeAlpha", anyInst);
            if (flagsField == null || idField == null || fadeField == null)
                return null;

            Type listDecalType = typeof(List<>).MakeGenericType(screenDecalType);
            Type listJobType = typeof(List<>).MakeGenericType(decalJobType);

            MethodInfo decalsCountGet = listDecalType.GetProperty("Count").GetGetMethod();
            MethodInfo decalsItemGet = listDecalType.GetProperty("Item").GetGetMethod();
            MethodInfo jobsCountGet = listJobType.GetProperty("Count").GetGetMethod();
            MethodInfo jobsItemGet = listJobType.GetProperty("Item").GetGetMethod();
            MethodInfo jobsItemSet = listJobType.GetProperty("Item").GetSetMethod();
            MethodInfo funcInvoke = typeof(Func<uint, float>).GetMethod("Invoke");

            var dm = new DynamicMethod(
                "RevaleWeather_ScaleDecalJobsFade",
                typeof(void),
                new[] { typeof(object), typeof(Func<uint, float>) },
                screenDecalType.Module,
                skipVisibility: true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locDecals = il.DeclareLocal(listDecalType);   // 0
            LocalBuilder locJobs = il.DeclareLocal(listJobType);       // 1
            LocalBuilder locI = il.DeclareLocal(typeof(int));          // 2
            LocalBuilder locJobIdx = il.DeclareLocal(typeof(int));     // 3
            LocalBuilder locDecal = il.DeclareLocal(screenDecalType);  // 4
            LocalBuilder locMul = il.DeclareLocal(typeof(float));      // 5
            LocalBuilder locJob = il.DeclareLocal(decalJobType);       // 6
            LocalBuilder locDecalCount = il.DeclareLocal(typeof(int)); // 7
            LocalBuilder locJobCount = il.DeclareLocal(typeof(int));   // 8

            Label lblExit = il.DefineLabel();
            Label lblLoopCond = il.DefineLabel();
            Label lblLoopBody = il.DefineLabel();
            Label lblNextDecal = il.DefineLabel();
            Label lblIncJob = il.DefineLabel();

            // decals = decalsObj as List<MyScreenDecal>
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, listDecalType);
            il.Emit(OpCodes.Stloc, locDecals);
            il.Emit(OpCodes.Ldloc, locDecals);
            il.Emit(OpCodes.Brfalse, lblExit);

            // jobs = MyScreenDecals.m_jobs
            il.Emit(OpCodes.Ldsfld, jobsField);
            il.Emit(OpCodes.Stloc, locJobs);
            il.Emit(OpCodes.Ldloc, locJobs);
            il.Emit(OpCodes.Brfalse, lblExit);

            // decalCount = decals.Count; jobCount = jobs.Count;
            il.Emit(OpCodes.Ldloc, locDecals);
            il.Emit(OpCodes.Callvirt, decalsCountGet);
            il.Emit(OpCodes.Stloc, locDecalCount);

            il.Emit(OpCodes.Ldloc, locJobs);
            il.Emit(OpCodes.Callvirt, jobsCountGet);
            il.Emit(OpCodes.Stloc, locJobCount);

            // i = 0; jobIdx = 0;
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locI);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locJobIdx);
            il.Emit(OpCodes.Br, lblLoopCond);

            // Loop body
            il.MarkLabel(lblLoopBody);

            // d = decals[i]
            il.Emit(OpCodes.Ldloc, locDecals);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Callvirt, decalsItemGet);
            il.Emit(OpCodes.Stloc, locDecal);

            // if (d == null) continue;
            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Brfalse, lblNextDecal);

            // if ((d.Flags & MyDecalFlags.Closed) != 0) continue;
            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, flagsField);
            il.Emit(OpCodes.Ldc_I4, (int)MyDecalFlags.Closed);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue, lblNextDecal);

            // Fast-path: skip lock/lookup on non-trail decals (still increment jobIdx!)
            if (isTrailField != null)
            {
                il.Emit(OpCodes.Ldloc, locDecal);
                il.Emit(OpCodes.Ldfld, isTrailField);
                il.Emit(OpCodes.Brfalse_S, lblIncJob);
            }

            // mul = getAlphaMul(d.ID)
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, idField);
            il.Emit(OpCodes.Callvirt, funcInvoke);
            il.Emit(OpCodes.Stloc, locMul);

            // if (mul < 1.0f)
            il.Emit(OpCodes.Ldloc, locMul);
            il.Emit(OpCodes.Ldc_R4, 1.0f);
            il.Emit(OpCodes.Bge_Un_S, lblIncJob);

            // j = jobs[jobIdx]; j.FadeAlpha *= mul; jobs[jobIdx] = j;
            il.Emit(OpCodes.Ldloc, locJobs);
            il.Emit(OpCodes.Ldloc, locJobIdx);
            il.Emit(OpCodes.Callvirt, jobsItemGet);
            il.Emit(OpCodes.Stloc, locJob);

            il.Emit(OpCodes.Ldloca, locJob);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldfld, fadeField);
            il.Emit(OpCodes.Ldloc, locMul);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Stfld, fadeField);

            il.Emit(OpCodes.Ldloc, locJobs);
            il.Emit(OpCodes.Ldloc, locJobIdx);
            il.Emit(OpCodes.Ldloc, locJob);
            il.Emit(OpCodes.Callvirt, jobsItemSet);

            // jobIdx++
            il.MarkLabel(lblIncJob);
            il.Emit(OpCodes.Ldloc, locJobIdx);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locJobIdx);

            // i++
            il.MarkLabel(lblNextDecal);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locI);

            // Condition: i < decalCount && jobIdx < jobCount
            il.MarkLabel(lblLoopCond);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldloc, locDecalCount);
            il.Emit(OpCodes.Bge_S, lblExit);
            il.Emit(OpCodes.Ldloc, locJobIdx);
            il.Emit(OpCodes.Ldloc, locJobCount);
            il.Emit(OpCodes.Blt, lblLoopBody);

            il.MarkLabel(lblExit);
            il.Emit(OpCodes.Ret);

            return (Action<object, Func<uint, float>>)dm.CreateDelegate(typeof(Action<object, Func<uint, float>>));
        }

        internal static bool IsTrailDecalFootprint(string sourceTarget, string material)
        {
            return TrailWeatherTracker.IsFootprintSourceName(sourceTarget)
                || TrailWeatherTracker.IsFootprintSourceName(material);
        }

        /// <summary>Optional offline test seam for resolving a synthetic normal SRV when VRage.Render11 has no live session.</summary>
        internal static Func<int, int, object> TrailNormalSrvTestOverride = null;

        internal static bool TryResolveTrailSrvs(MyStringId materialId, int materialIndex, out object normalSrv, out object alphaSrv)
        {
            normalSrv = null;
            alphaSrv = null;
            Func<int, int, object> testOverride = TrailNormalSrvTestOverride;
            if (testOverride != null)
            {
                normalSrv = testOverride(materialId.Id, materialIndex);
                return normalSrv != null;
            }

            ResolveTrailSrvsDel resolve = _resolveTrailSrvsDelegate;
            if (resolve == null)
                return false;
            return resolve(materialId, materialIndex, out normalSrv, out alphaSrv);
        }

        internal static bool BeginTrailBatchFromHeader(
            MyStringId materialId,
            int materialIndex,
            string sourceTarget,
            string material,
            TrailBatchCapture capture,
            out int batchIndex,
            out bool isFootprint)
        {
            batchIndex = 0;
            isFootprint = IsTrailDecalFootprint(sourceTarget, material);
            object normSrv;
            object alphaSrv;
            if (!TryResolveTrailSrvs(materialId, materialIndex, out normSrv, out alphaSrv))
                return false;
            return capture.TryBeginMaterialBatch(materialId.Id, materialIndex, normSrv, alphaSrv, out batchIndex);
        }

        internal static ResolveTrailSrvsDel BuildResolveTrailSrvsDelegate(
            FieldInfo materialsField,
            Type decalTexturesType,
            FieldInfo normalTexField,
            FieldInfo alphaTexField,
            Type srvBindableType,
            MethodInfo getSrvMethod)
        {
            if (materialsField == null || decalTexturesType == null || normalTexField == null
                || srvBindableType == null || getSrvMethod == null)
                return null;

            Type dictType = materialsField.FieldType;
            Type listType = typeof(List<>).MakeGenericType(decalTexturesType);
            MethodInfo tryGetValue = dictType.GetMethod("TryGetValue", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo listCountGet = listType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public).GetGetMethod();
            MethodInfo listItemGet = listType.GetProperty("Item", BindingFlags.Instance | BindingFlags.Public).GetGetMethod();

            var dm = new DynamicMethod(
                "RevaleWeather_ResolveTrailSrvs",
                typeof(bool),
                new[] { typeof(MyStringId), typeof(int), typeof(object).MakeByRefType(), typeof(object).MakeByRefType() },
                materialsField.DeclaringType.Module,
                skipVisibility: true);

            ILGenerator il = dm.GetILGenerator();
            LocalBuilder locDict = il.DeclareLocal(dictType);
            LocalBuilder locList = il.DeclareLocal(listType);
            LocalBuilder locTex = il.DeclareLocal(decalTexturesType);
            LocalBuilder locNormalBindable = il.DeclareLocal(srvBindableType);
            LocalBuilder locAlphaBindable = il.DeclareLocal(srvBindableType);
            LocalBuilder locSrv = il.DeclareLocal(typeof(object));

            Label lblFail = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stind_Ref);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stind_Ref);

            il.Emit(OpCodes.Ldsfld, materialsField);
            il.Emit(OpCodes.Stloc, locDict);
            il.Emit(OpCodes.Ldloc, locDict);
            il.Emit(OpCodes.Brfalse, lblFail);

            il.Emit(OpCodes.Ldloc, locDict);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca, locList);
            il.Emit(OpCodes.Callvirt, tryGetValue);
            il.Emit(OpCodes.Brfalse, lblFail);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, lblFail);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locList);
            il.Emit(OpCodes.Callvirt, listCountGet);
            il.Emit(OpCodes.Bge, lblFail);

            il.Emit(OpCodes.Ldloc, locList);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, listItemGet);
            il.Emit(OpCodes.Stloc, locTex);

            // Normal SRV (required): addr FIRST, val SECOND for Stind_Ref; stack height == 0 at all lblFail branches
            il.Emit(OpCodes.Ldloca, locTex);
            il.Emit(OpCodes.Ldfld, normalTexField);
            il.Emit(OpCodes.Isinst, srvBindableType);
            il.Emit(OpCodes.Stloc, locNormalBindable);
            il.Emit(OpCodes.Ldloc, locNormalBindable);
            il.Emit(OpCodes.Brfalse, lblFail);
            il.Emit(OpCodes.Ldloc, locNormalBindable);
            il.Emit(OpCodes.Callvirt, getSrvMethod);
            il.Emit(OpCodes.Stloc, locSrv);
            il.Emit(OpCodes.Ldloc, locSrv);
            il.Emit(OpCodes.Brfalse, lblFail);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, locSrv);
            il.Emit(OpCodes.Stind_Ref);

            // Alpha SRV (optional): addr FIRST, val SECOND for Stind_Ref
            Label lblAlphaDone = il.DefineLabel();
            if (alphaTexField != null)
            {
                il.Emit(OpCodes.Ldloca, locTex);
                il.Emit(OpCodes.Ldfld, alphaTexField);
                il.Emit(OpCodes.Isinst, srvBindableType);
                il.Emit(OpCodes.Stloc, locAlphaBindable);
                il.Emit(OpCodes.Ldloc, locAlphaBindable);
                il.Emit(OpCodes.Brfalse_S, lblAlphaDone);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Ldloc, locAlphaBindable);
                il.Emit(OpCodes.Callvirt, getSrvMethod);
                il.Emit(OpCodes.Stind_Ref);
            }

            il.MarkLabel(lblAlphaDone);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(lblFail);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return (ResolveTrailSrvsDel)dm.CreateDelegate(typeof(ResolveTrailSrvsDel));
        }

        internal static bool TryBeginTrailCaptureForDecalList(
            object decalsListObj,
            TrailBatchCapture capture,
            out int batchIndex,
            out bool isFootprint)
        {
            batchIndex = 0;
            isFootprint = false;
            if (decalsListObj == null || capture == null || _sdDecalFlagsField == null || _sdDecalIsTrailField == null
                || _sdDecalMaterialIdField == null || _sdDecalMaterialIndexField == null)
                return false;

            var decals = decalsListObj as IList;
            if (decals == null || decals.Count == 0)
                return false;

            for (int i = 0; i < decals.Count; i++)
            {
                object d = decals[i];
                if (d == null)
                    continue;
                var flags = (MyDecalFlags)_sdDecalFlagsField.GetValue(d);
                if ((flags & MyDecalFlags.Closed) != 0)
                    continue;

                bool isTrail = (bool)_sdDecalIsTrailField.GetValue(d);
                if (!isTrail || (flags & MyDecalFlags.Transparent) != 0)
                    continue;

                MyStringId matId = (MyStringId)_sdDecalMaterialIdField.GetValue(d);
                int matIdx = (int)_sdDecalMaterialIndexField.GetValue(d);
                string st = (string)_sdDecalSourceTargetField.GetValue(d);
                string mat = (string)_sdDecalMaterialField.GetValue(d);
                return BeginTrailBatchFromHeader(matId, matIdx, st, mat, capture, out batchIndex, out isFootprint);
            }

            return false;
        }

        internal static Action<object, TrailBatchCapture> BuildCaptureTrailJobsDelegate(
            Type screenDecalType,
            Type decalJobType,
            FieldInfo jobsField)
        {
            const BindingFlags anyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo flagsField = screenDecalType.GetField("Flags", anyInst);
            FieldInfo isTrailField = screenDecalType.GetField("IsTrail", anyInst);
            FieldInfo materialIdField = screenDecalType.GetField("MaterialId", anyInst);
            FieldInfo materialIndexField = screenDecalType.GetField("MaterialIndex", anyInst);
            FieldInfo sourceTargetField = screenDecalType.GetField("SourceTarget", anyInst);
            FieldInfo materialNameField = screenDecalType.GetField("Material", anyInst);
            FieldInfo fadeField = decalJobType.GetField("FadeAlpha", anyInst);
            FieldInfo worldMatrixField = decalJobType.GetField("WorldMatrix", anyInst);
            if (flagsField == null || isTrailField == null || fadeField == null || worldMatrixField == null
                || materialIdField == null || materialIndexField == null || sourceTargetField == null || materialNameField == null)
                return null;

            Type listDecalType = typeof(List<>).MakeGenericType(screenDecalType);
            Type listJobType = typeof(List<>).MakeGenericType(decalJobType);

            MethodInfo decalsCountGet = listDecalType.GetProperty("Count").GetGetMethod();
            MethodInfo decalsItemGet = listDecalType.GetProperty("Item").GetGetMethod();
            MethodInfo jobsCountGet = listJobType.GetProperty("Count").GetGetMethod();
            MethodInfo jobsItemGet = listJobType.GetProperty("Item").GetGetMethod();

            MethodInfo beginBatchHeader = typeof(ImprintSuppressionHooks).GetMethod(
                nameof(BeginTrailBatchFromHeader),
                BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo appendInstance = typeof(TrailBatchCapture).GetMethod(
                nameof(TrailBatchCapture.AppendInstance),
                BindingFlags.Instance | BindingFlags.Public);
            MethodInfo finishBatch = typeof(TrailBatchCapture).GetMethod(
                nameof(TrailBatchCapture.FinishMaterialBatch),
                BindingFlags.Instance | BindingFlags.Public);

            var dm = new DynamicMethod(
                "RevaleWeather_CaptureDecalTrailJobs",
                typeof(void),
                new[] { typeof(object), typeof(TrailBatchCapture) },
                screenDecalType.Module,
                skipVisibility: true);

            ILGenerator il = dm.GetILGenerator();

            LocalBuilder locDecals = il.DeclareLocal(listDecalType);
            LocalBuilder locJobs = il.DeclareLocal(listJobType);
            LocalBuilder locI = il.DeclareLocal(typeof(int));
            LocalBuilder locJobIdx = il.DeclareLocal(typeof(int));
            LocalBuilder locDecal = il.DeclareLocal(screenDecalType);
            LocalBuilder locJob = il.DeclareLocal(decalJobType);
            LocalBuilder locDecalCount = il.DeclareLocal(typeof(int));
            LocalBuilder locJobCount = il.DeclareLocal(typeof(int));
            LocalBuilder locBatchIdx = il.DeclareLocal(typeof(int));
            LocalBuilder locIsFoot = il.DeclareLocal(typeof(bool));
            LocalBuilder locFade = il.DeclareLocal(typeof(float));
            LocalBuilder locK = il.DeclareLocal(typeof(int));

            Label lblAbort = il.DefineLabel();
            Label lblFinish = il.DefineLabel();
            Label lblLoopCond = il.DefineLabel();
            Label lblLoopBody = il.DefineLabel();
            Label lblNextDecal = il.DefineLabel();
            Label lblIncJob = il.DefineLabel();
            Label lblSkipAppend = il.DefineLabel();
            Label lblScanCond = il.DefineLabel();
            Label lblScanBody = il.DefineLabel();
            Label lblScanNext = il.DefineLabel();
            Label lblScanFound = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, listDecalType);
            il.Emit(OpCodes.Stloc, locDecals);
            il.Emit(OpCodes.Ldloc, locDecals);
            il.Emit(OpCodes.Brfalse, lblAbort);

            il.Emit(OpCodes.Ldsfld, jobsField);
            il.Emit(OpCodes.Stloc, locJobs);
            il.Emit(OpCodes.Ldloc, locJobs);
            il.Emit(OpCodes.Brfalse, lblAbort);

            il.Emit(OpCodes.Ldloc, locDecals);
            il.Emit(OpCodes.Callvirt, decalsCountGet);
            il.Emit(OpCodes.Stloc, locDecalCount);
            il.Emit(OpCodes.Ldloc, locDecalCount);
            il.Emit(OpCodes.Brfalse, lblAbort);

            il.Emit(OpCodes.Ldloc, locJobs);
            il.Emit(OpCodes.Callvirt, jobsCountGet);
            il.Emit(OpCodes.Stloc, locJobCount);
            il.Emit(OpCodes.Ldloc, locJobCount);
            il.Emit(OpCodes.Brfalse, lblAbort);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locK);
            il.Emit(OpCodes.Br, lblScanCond);

            il.MarkLabel(lblScanBody);
            il.Emit(OpCodes.Ldloc, locDecals);
            il.Emit(OpCodes.Ldloc, locK);
            il.Emit(OpCodes.Callvirt, decalsItemGet);
            il.Emit(OpCodes.Stloc, locDecal);
            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Brfalse, lblScanNext);

            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, flagsField);
            il.Emit(OpCodes.Ldc_I4, (int)MyDecalFlags.Closed);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue, lblScanNext);

            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, isTrailField);
            il.Emit(OpCodes.Brfalse, lblScanNext);

            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, flagsField);
            il.Emit(OpCodes.Ldc_I4, (int)MyDecalFlags.Transparent);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue, lblScanNext);

            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, materialIdField);
            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, materialIndexField);
            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, sourceTargetField);
            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, materialNameField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, locBatchIdx);
            il.Emit(OpCodes.Ldloca, locIsFoot);
            il.Emit(OpCodes.Call, beginBatchHeader);
            il.Emit(OpCodes.Brfalse, lblAbort);
            il.Emit(OpCodes.Br, lblScanFound);

            il.MarkLabel(lblScanNext);
            il.Emit(OpCodes.Ldloc, locK);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locK);

            il.MarkLabel(lblScanCond);
            il.Emit(OpCodes.Ldloc, locK);
            il.Emit(OpCodes.Ldloc, locDecalCount);
            il.Emit(OpCodes.Blt, lblScanBody);

            il.Emit(OpCodes.Br, lblAbort);

            il.MarkLabel(lblScanFound);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locI);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, locJobIdx);
            il.Emit(OpCodes.Br, lblLoopCond);

            il.MarkLabel(lblLoopBody);
            il.Emit(OpCodes.Ldloc, locDecals);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Callvirt, decalsItemGet);
            il.Emit(OpCodes.Stloc, locDecal);
            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Brfalse, lblNextDecal);

            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, flagsField);
            il.Emit(OpCodes.Ldc_I4, (int)MyDecalFlags.Closed);
            il.Emit(OpCodes.And);
            il.Emit(OpCodes.Brtrue, lblNextDecal);

            il.Emit(OpCodes.Ldloc, locDecal);
            il.Emit(OpCodes.Ldfld, isTrailField);
            il.Emit(OpCodes.Brfalse_S, lblIncJob);

            il.Emit(OpCodes.Ldloc, locJobs);
            il.Emit(OpCodes.Ldloc, locJobIdx);
            il.Emit(OpCodes.Callvirt, jobsItemGet);
            il.Emit(OpCodes.Stloc, locJob);

            il.Emit(OpCodes.Ldloca, locJob);
            il.Emit(OpCodes.Ldfld, fadeField);
            il.Emit(OpCodes.Stloc, locFade);
            il.Emit(OpCodes.Ldloc, locFade);
            il.Emit(OpCodes.Ldc_R4, 0.004f);
            il.Emit(OpCodes.Ble_Un_S, lblSkipAppend);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locBatchIdx);
            il.Emit(OpCodes.Ldloca, locJob);
            il.Emit(OpCodes.Ldflda, worldMatrixField);
            il.Emit(OpCodes.Ldloc, locFade);
            il.Emit(OpCodes.Ldloc, locIsFoot);
            il.Emit(OpCodes.Callvirt, appendInstance);
            il.Emit(OpCodes.Pop);

            il.MarkLabel(lblSkipAppend);
            il.MarkLabel(lblIncJob);
            il.Emit(OpCodes.Ldloc, locJobIdx);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locJobIdx);

            il.MarkLabel(lblNextDecal);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, locI);

            il.MarkLabel(lblLoopCond);
            il.Emit(OpCodes.Ldloc, locI);
            il.Emit(OpCodes.Ldloc, locDecalCount);
            il.Emit(OpCodes.Bge_S, lblFinish);
            il.Emit(OpCodes.Ldloc, locJobIdx);
            il.Emit(OpCodes.Ldloc, locJobCount);
            il.Emit(OpCodes.Blt, lblLoopBody);

            il.MarkLabel(lblFinish);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, locBatchIdx);
            il.Emit(OpCodes.Callvirt, finishBatch);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(lblAbort);
            il.Emit(OpCodes.Ret);

            return (Action<object, TrailBatchCapture>)dm.CreateDelegate(typeof(Action<object, TrailBatchCapture>));
        }

        static bool TryGetDecalMaterialdPrefix(string source, string target, ref MyStringHash voxelMaterial)
        {
            try
            {
                if (!EnhanceVanillaTrails || !AllowSnowBypassTrails)
                    return true;
                if (voxelMaterial == MyStringHash.NullOrEmpty)
                    return true;
                if (!TrailWeatherTracker.IsTrailSourceName(source))
                    return true;

                // Only bypass blacklist when voxelMaterial is actually blacklisted for this trail source
                // (prevents tagging normal Dirt/Snow/Sand prints as snow-only).
                if (IsVoxelBlacklistedForTrail(source, target, voxelMaterial))
                    voxelMaterial = MyStringHash.NullOrEmpty;
            }
            catch
            {
            }
            return true;
        }

        // ================================================================
        // Render-thread hooks (MyScreenDecals, resolved via AppDomain reflection)
        // ================================================================

        /// <summary>
        /// Prefix for <c>MyScreenDecals.AddDecal</c>: enhances trail decals with longer render distance,
        /// IgnoreOffScreenDeletion, and registers them in TrailWeather for weather burial.
        /// </summary>
        static void ScreenDecalAddDecalPrefix(
            uint id,
            ref MyDecalFlags flags,
            string sourceTarget,
            string material,
            ref float renderSqDistance,
            bool isTrail,
            ref int timeUntilLive)
        {
            try
            {
                if (!isTrail || !EnhanceVanillaTrails)
                    return;

                // Prevent off-screen deletion (vanilla 40s wipe)
                flags |= MyDecalFlags.IgnoreOffScreenDeletion;

                bool isFoot = TrailWeatherTracker.IsFootprintSourceName(sourceTarget)
                    || TrailWeatherTracker.IsFootprintSourceName(material);

                // Boost render distance: 80 m footprints, 220 m tire tracks
                float minSq = isFoot ? 6400f : 48400f;
                if (renderSqDistance < minSq)
                    renderSqDistance = minSq;

                // Snow-only strictly from game-thread sentinel (snow-deck stamp or snow-covered blacklisted voxel);
                // never infer from !World so non-snow grid trails keep normal clear persistence.
                bool isSnowOnly = (timeUntilLive == SnowOnlyAliveUntilSentinel);

                // Reset sentinel so vanilla expiry never fires
                timeUntilLive = int.MaxValue;

                TrailWeather.RegisterTrail(id, isFoot, isSnowOnly);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Prefix for <c>MyScreenDecals.Preprocess</c>: syncs trail queue size, advances weather,
        /// removes expired decals, and periodically prunes dead IDs.
        /// </summary>
        static void ScreenDecalPreprocessPrefix()
        {
            try
            {
                if (EnhanceVanillaTrails && CaptureTrailBatches)
                    TrailBatches.BeginFrame();
                else if (TrailBatches.HasActive)
                    TrailBatches.Clear();

                if (!EnhanceVanillaTrails)
                {
                    if (_trailQualityOverrideActive)
                        RestoreVanillaTrailQueueSize();
                    return;
                }

                // Sync trail queue size (once on state change, not every frame)
                EnsureEnhancedTrailQueueSize();

                // Compute dt from Stopwatch
                long now = Stopwatch.GetTimestamp();
                long prev = _preprocessLastTicks;
                float dt = 0f;
                if (prev != 0L)
                {
                    dt = (float)(now - prev) / Stopwatch.Frequency;
                    if (dt < 0f) dt = 0f;
                    if (dt > 1.0f) dt = 1.0f;
                }
                _preprocessLastTicks = now;

                // Advance weather burial
                _expiredScratch.Clear();
                TrailWeather.AdvanceWeather(dt, WeatherSnowRate01, WeatherSnowLevel, WeatherRainRate01, WeatherDustRate01, _expiredScratch);

                // Remove expired decals via compiled delegate
                Action<uint, bool> removeDecal = _removeDecalDelegate;
                if (removeDecal != null)
                {
                    for (int i = 0; i < _expiredScratch.Count; i++)
                    {
                        try
                        {
                            removeDecal(_expiredScratch[i], false);
                        }
                        catch
                        {
                        }
                    }
                }
                _expiredScratch.Clear();

                // Periodic prune every ~60 frames
                _preprocessFrameCount++;
                if (_preprocessFrameCount >= 60)
                {
                    _preprocessFrameCount = 0;
                    Func<uint, bool> contains = _nodeMapTrailsContains;
                    if (contains != null)
                    {
                        try
                        {
                            TrailWeather.PruneDeadIds(contains);
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// Postfix for <c>MyScreenDecals.PrepareMaterialBatches</c>: multiplies <c>FadeAlpha</c> in
        /// <c>m_jobs</c> by weather alpha for each tracked trail decal via zero-alloc compiled IL delegate.
        /// </summary>
        static void ScreenDecalRenderGbufferPostfix(object cullQuery)
        {
            try
            {
                Vector3D camPos;
                bool hasCamPos = TryGetRenderCameraPosition(out camPos);
                TrailBatches.PublishStagingFrame(camPos, hasCamPos);
            }
            catch
            {
            }
        }

        static IEnumerable<CodeInstruction> ScreenDecalRenderTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            MethodInfo target = _sdPrepareBatches;
            MethodInfo trampoline = typeof(ImprintSuppressionHooks).GetMethod(
                nameof(ScreenDecalPrepareBatchesTrampoline),
                BindingFlags.Static | BindingFlags.Public);

            if (target == null || trampoline == null || _invokePrepareBatchesDelegate == null)
            {
                Log("[ImprintSuppressionHooks] ScreenDecalRenderTranspiler: prerequisites missing; leaving vanilla IL intact.");
                return list;
            }

            int matchIdx = -1;
            int matchCount = 0;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ci = list[i];
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt)
                    && ci.operand is MethodInfo mi && mi == target)
                {
                    matchIdx = i;
                    matchCount++;
                }
            }

            if (matchCount != 1 || matchIdx < 0)
            {
                Log("[ImprintSuppressionHooks] ScreenDecalRenderTranspiler: expected 1 PrepareMaterialBatches call, found " + matchCount + "; leaving vanilla IL intact.");
                return list;
            }

            list[matchIdx].opcode = OpCodes.Call;
            list[matchIdx].operand = trampoline;
            return list;
        }

        public static void ScreenDecalPrepareBatchesTrampoline(object rc, object decals, uint sinceStartTs)
        {
            Action<object, object, uint> orig = _invokePrepareBatchesDelegate;
            if (orig != null)
                orig(rc, decals, sinceStartTs);
            ScreenDecalPrepareBatchesPostfix(rc, decals, sinceStartTs);
        }

        static void ScreenDecalPrepareBatchesPostfix(object rc, object decals, uint sinceStartTs)
        {
            try
            {
                if (!EnhanceVanillaTrails || decals == null)
                    return;

                if (TrailWeather.TrackedCount > 0)
                {
                    Action<object, Func<uint, float>> scaleDel = _scaleJobsFadeDelegate;
                    if (scaleDel != null)
                        scaleDel(decals, _getWeatherAlphaMulDelegate);
                }

                if (CaptureTrailBatches)
                {
                    Action<object, TrailBatchCapture> captureDel = _captureTrailJobsDelegate;
                    if (captureDel != null)
                        captureDel(decals, TrailBatches);
                }
            }
            catch (Exception ex)
            {
                // One-shot error log + graceful disable
                Log("[ImprintSuppressionHooks] PrepareBatches postfix fault (disabling): " + ex.Message);
                EnhanceVanillaTrails = false;
            }
        }

        static void ScreenDecalClearPostfix()
        {
            try
            {
                TrailBatches.Clear();
                TrailWeather.Clear();
            }
            catch
            {
            }
        }

        static void ScreenDecalSessionEndPostfix()
        {
            try
            {
                TrailBatches.Clear();
                TrailWeather.Clear();
                _trailQualityOverrideActive = false;
                _enhancedMaxTrailsRef = null;
                _preprocessLastTicks = 0L;
            }
            catch
            {
            }
        }

        // ================================================================
        // Trail queue size management
        // ================================================================

        static void EnsureEnhancedTrailQueueSize()
        {
            if (_sdMaxTrailsNumberField == null || _sdUpdateDecalsQuality == null)
                return;

            try
            {
                int[] current = _sdMaxTrailsNumberField.GetValue(null) as int[];
                if (current == null || current.Length != 3)
                    return;

                // Re-apply if never applied OR if MyScreenDecals.SetDecalGlobals swapped in a fresh array on world load
                if (_trailQualityOverrideActive && ReferenceEquals(current, _enhancedMaxTrailsRef))
                    return;

                // Save original vanilla array values
                _originalMaxTrailsNumber = new int[] { current[0], current[1], current[2] };

                // Enhanced sizes: [2048, 6144, 16384]
                current[0] = 2048;
                current[1] = 6144;
                current[2] = 16384;
                _enhancedMaxTrailsRef = current;

                _sdUpdateDecalsQuality.Invoke(null, null);
                _trailQualityOverrideActive = true;
            }
            catch (Exception ex)
            {
                Log("[ImprintSuppressionHooks] trail queue resize failed: " + ex.Message);
            }
        }

        static void RestoreVanillaTrailQueueSize()
        {
            if (!_trailQualityOverrideActive)
                return;
            if (_sdMaxTrailsNumberField == null || _sdUpdateDecalsQuality == null)
                return;

            try
            {
                int[] current = _sdMaxTrailsNumberField.GetValue(null) as int[];
                if (current != null && current.Length == 3 && _originalMaxTrailsNumber != null)
                {
                    current[0] = _originalMaxTrailsNumber[0];
                    current[1] = _originalMaxTrailsNumber[1];
                    current[2] = _originalMaxTrailsNumber[2];
                    _sdUpdateDecalsQuality.Invoke(null, null);
                }
            }
            catch
            {
            }
            _trailQualityOverrideActive = false;
            _enhancedMaxTrailsRef = null;
        }
#endif
    }
}
