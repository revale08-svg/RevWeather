using System;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Pure C# + VRageMath state tracker and screen-space gravity/wind projector for
    /// Layer 5b (First-Person Closed-Helmet Visor). Zero SharpDX/Render11/Sandbox/Audio/UI refs.
    /// </summary>
    public sealed class VisorWeatherState
    {
        public const double RainBuildTau = 1.2;
        public const double RainClearTau = 2.8;
        public const double FrostBuildTau = 3.0;
        public const double FrostClearTau = 3.5;
        public const double GritBuildTau = 2.0;
        public const double GritClearTau = 3.0;

        public const float ActiveThreshold = 0.002f;
        const float ZeroSnapThreshold = 0.0005f;

        public float Rain { get; private set; }
        public float Frost { get; private set; }
        public float Grit { get; private set; }

        public bool HasActive
        {
            get { return Rain > ActiveThreshold || Frost > ActiveThreshold || Grit > ActiveThreshold; }
        }

        /// <summary>
        /// Strict 6-part activation guard for screen-space helmet visor optics.
        /// Returns true ONLY when the player is on a planet, above water, in first-person,
        /// controlling their live character (not spectator/remote/turret), outside a closed cockpit,
        /// with helmet closed, visor layer enabled, and visorIntensity &gt; 0.001.
        /// </summary>
        public static bool CanRenderVisor(
            bool hasPlanet,
            bool cameraUnderwater,
            bool isFirstPerson,
            bool isSpectatorOrRemote,
            bool inClosedCockpit,
            bool helmetEnabled,
            bool enableVisor,
            float visorIntensity)
        {
            return hasPlanet
                && !cameraUnderwater
                && isFirstPerson
                && !isSpectatorOrRemote
                && !inClosedCockpit
                && helmetEnabled
                && enableVisor
                && !float.IsNaN(visorIntensity)
                && !float.IsInfinity(visorIntensity)
                && visorIntensity > 0.001f;
        }

        /// <summary>
        /// Returns true when vanilla BloomDirtRatio lens dirt is optically appropriate
        /// (either suppression is disabled, or the player is in first-person looking through a closed
        /// helmet visor or closed cockpit glass). Returns false with bare eyes / open visor / 3P / spectator.
        /// </summary>
        public static bool ShouldAllowLensDirt(
            bool isFirstPerson,
            bool isSpectatorOrRemote,
            bool helmetEnabled,
            bool inClosedCockpit,
            bool suppressOpenVisorLensDirt)
        {
            return !suppressOpenVisorLensDirt
                || (isFirstPerson && !isSpectatorOrRemote && (helmetEnabled || inClosedCockpit));
        }

        public const float DefaultBloomScale = 0.70f;
        public const float MinBloomScale = 0.0f;
        public const float MaxBloomScale = 2.0f;
        public const float MinOpenVisorBloomCompensation = 0.035f;

        public struct BloomLiveState
        {
            public bool Owned;
            public float SavedDirtRatio;
            public float SavedBloomMult;
            public float LastWrittenDirtRatio;
            public float LastWrittenBloomMult;
        }

        public static float SanitizeBloomScale(float scale)
        {
            if (float.IsNaN(scale) || float.IsInfinity(scale))
                return DefaultBloomScale;
            return ClampRange(scale, MinBloomScale, MaxBloomScale);
        }

        /// <summary>
        /// Bloom multiplier factor applied when the visor is open and lens dirt is zeroed.
        /// Matches Keen tonemapping (<c>Tonemapping/Main.hlsl</c> lines 36-37):
        /// <c>eff = M * (D * r + (1 - r))</c>, where <c>D</c> is smudge luminance from
        /// <c>GameContent/Textures/SunGlare/Dirt.dds</c> (1024x1024 BC4U; measured distribution:
        /// p10=0.0000, p25=0.0000, p50=0.0190, mean=0.0352, p90=0.1014, max=0.5216).
        /// On clean lens pixels <c>D = 0</c>, so <c>eff = M * (1 - r)</c>; scaling <c>M</c> by
        /// <c>(1 - r)</c> (vanilla <c>r = 0.75</c> -> <c>0.25</c>) preserves exact clean-screen
        /// equivalence across visor open/close while removing smudge-ring peaks (<c>D &gt; 0</c>).
        /// The <see cref="MinOpenVisorBloomCompensation"/> floor (<c>0.035f</c>) matches
        /// <c>Dirt.dds</c> mean luminance when a mod forces <c>r = 1.0</c>.
        /// </summary>
        public static float ComputeOpenVisorBloomCompensation(float savedDirtRatio)
        {
            float r = Clamp01(savedDirtRatio);
            return Math.Max(MinOpenVisorBloomCompensation, 1.0f - r);
        }

        public static void StepBloomControl(
            ref BloomLiveState state,
            float currentDirtRatio,
            float currentBloomMult,
            bool allowLensDirt,
            float bloomScale,
            out bool shouldWrite,
            out float outDirtRatio,
            out float outBloomMult)
        {
            float scale = SanitizeBloomScale(bloomScale);
            float curDirt = Clamp01(currentDirtRatio);
            float curMult = (float.IsNaN(currentBloomMult) || float.IsInfinity(currentBloomMult) || currentBloomMult < 0f)
                ? 0f
                : currentBloomMult;
            bool needsOverride = !allowLensDirt || Math.Abs(scale - 1.0f) > 1e-4f;

            if (state.Owned)
            {
                bool dirtExternal = Math.Abs(curDirt - state.LastWrittenDirtRatio) > 1e-4f;
                bool multExternal = Math.Abs(curMult - state.LastWrittenBloomMult) > 1e-5f;
                if (dirtExternal) state.SavedDirtRatio = curDirt;
                if (multExternal) state.SavedBloomMult = curMult;
            }

            if (!needsOverride)
            {
                if (state.Owned)
                {
                    float nextDirt = Math.Abs(curDirt - state.LastWrittenDirtRatio) <= 1e-4f ? state.SavedDirtRatio : curDirt;
                    float nextMult = Math.Abs(curMult - state.LastWrittenBloomMult) <= 1e-5f ? state.SavedBloomMult : curMult;
                    state.Owned = false;
                    outDirtRatio = nextDirt;
                    outBloomMult = nextMult;
                    shouldWrite = Math.Abs(nextDirt - curDirt) > 1e-5f || Math.Abs(nextMult - curMult) > 1e-6f;
                    return;
                }

                shouldWrite = false;
                outDirtRatio = curDirt;
                outBloomMult = curMult;
                return;
            }

            if (!state.Owned)
            {
                state.SavedDirtRatio = curDirt;
                state.SavedBloomMult = curMult;
                state.Owned = true;
            }

            float targetDirt = allowLensDirt ? state.SavedDirtRatio : 0f;
            float dirtComp = allowLensDirt ? 1.0f : ComputeOpenVisorBloomCompensation(state.SavedDirtRatio);
            float targetMult = state.SavedBloomMult * dirtComp * scale;
            state.LastWrittenDirtRatio = targetDirt;
            state.LastWrittenBloomMult = targetMult;
            outDirtRatio = targetDirt;
            outBloomMult = targetMult;
            shouldWrite = Math.Abs(curDirt - targetDirt) > 1e-5f || Math.Abs(curMult - targetMult) > 1e-6f;
        }

        public static void ComputeRestoreBloom(
            ref BloomLiveState state,
            float currentDirtRatio,
            float currentBloomMult,
            out bool writeDirt,
            out float restoreDirt,
            out bool writeMult,
            out float restoreMult)
        {
            if (!state.Owned)
            {
                writeDirt = false;
                restoreDirt = currentDirtRatio;
                writeMult = false;
                restoreMult = currentBloomMult;
                return;
            }

            float curDirt = Clamp01(currentDirtRatio);
            float curMult = (float.IsNaN(currentBloomMult) || float.IsInfinity(currentBloomMult) || currentBloomMult < 0f)
                ? 0f
                : currentBloomMult;
            writeDirt = Math.Abs(curDirt - state.LastWrittenDirtRatio) <= 1e-4f;
            restoreDirt = state.SavedDirtRatio;
            writeMult = Math.Abs(curMult - state.LastWrittenBloomMult) <= 1e-5f;
            restoreMult = state.SavedBloomMult;
            state.Owned = false;
        }

        /// <summary>
        /// Projects UN-NORMALIZED physical gravity (-planetUp) onto helmet screen-right (camRight) and
        /// screen-down (-camUp) so sqrt(gx^2 + gy^2) == sin(alpha) in [0..1] (0 when looking straight up/down,
        /// 1 when upright or rolled 90 deg in jetpack) for true Furmidge contact-angle hysteresis physics.
        /// </summary>
        public static void ProjectRawScreenGravity(
            Vector3 planetUp,
            Vector3 camRight,
            Vector3 camUp,
            out float rawGravX,
            out float rawGravY)
        {
            Vector3 pUp = SanitizeUnit(planetUp, Vector3.Up);
            Vector3 right = SanitizeUnit(camRight, Vector3.Right);
            Vector3 up = SanitizeUnit(camUp, Vector3.Up);
            Vector3 screenDown = -up;
            Vector3 physDown = -pUp;

            float gx = Vector3.Dot(physDown, right);
            float gy = Vector3.Dot(physDown, screenDown);
            rawGravX = ClampRange(float.IsNaN(gx) || float.IsInfinity(gx) ? 0f : gx, -1f, 1f);
            rawGravY = ClampRange(float.IsNaN(gy) || float.IsInfinity(gy) ? 1f : gy, -1f, 1f);
        }

        /// <summary>
        /// Projects physical gravity (-planetUp) onto screen-right (camRight) and screen-down (-camUp)
        /// so gravY &gt; 0 corresponds to UV +Y (downward on screen), normalizing safely with fallback (0, 1)
        /// when looking straight up/down. Also projects relative air velocity onto screen axes clamped to [-1.5, 1.5].
        /// </summary>
        public static void ProjectScreenGravityAndWind(
            Vector3 planetUp,
            Vector3 camRight,
            Vector3 camUp,
            Vector3 camVel,
            Vector3 windDir,
            float windGust,
            out float gravX,
            out float gravY,
            out float windX,
            out float windY)
        {
            Vector3 pUp = SanitizeUnit(planetUp, Vector3.Up);
            Vector3 right = SanitizeUnit(camRight, Vector3.Right);
            Vector3 up = SanitizeUnit(camUp, Vector3.Up);
            Vector3 screenDown = -up;

            Vector3 physDown = -pUp;
            float gx = Vector3.Dot(physDown, right);
            float gy = Vector3.Dot(physDown, screenDown);
            float gLenSq = gx * gx + gy * gy;
            if (!float.IsNaN(gLenSq) && !float.IsInfinity(gLenSq) && gLenSq > 1e-4f)
            {
                float invLen = 1.0f / (float)Math.Sqrt(gLenSq);
                gravX = gx * invLen;
                gravY = gy * invLen;
            }
            else
            {
                gravX = 0f;
                gravY = 1f;
            }

            Vector3 safeVel = IsFiniteVec3(camVel) ? camVel : Vector3.Zero;
            Vector3 safeWind = IsFiniteVec3(windDir) ? windDir : Vector3.Zero;
            float safeGust = Clamp01(windGust);

            Vector3 relAir = safeWind * (3.0f + 9.0f * safeGust) - safeVel;
            float rawWx = Vector3.Dot(relAir, right) * (1.0f / 12.0f);
            float rawWy = Vector3.Dot(relAir, screenDown) * (1.0f / 12.0f);

            windX = ClampRange(rawWx, -1.5f, 1.5f);
            windY = ClampRange(rawWy, -1.5f, 1.5f);
        }

        public void Step(
            double dt,
            WeatherArchetype archetype,
            float intensity,
            CameraShelterState shelter,
            bool canRender)
        {
            if (!canRender)
            {
                Reset();
                return;
            }

            double safeDt = (double.IsNaN(dt) || double.IsInfinity(dt) || dt < 0.0)
                ? 0.0
                : Math.Min(dt, 10.0);
            float safeInt = Clamp01(intensity);

            float targetRain = 0f;
            float targetFrost = 0f;
            float targetGrit = 0f;

            if (shelter == CameraShelterState.OpenOutdoors && safeInt > 0.01f)
            {
                switch (archetype)
                {
                    case WeatherArchetype.Rain:
                    case WeatherArchetype.Thunderstorm:
                        targetRain = safeInt;
                        break;

                    case WeatherArchetype.Hail:
                        targetRain = safeInt;
                        targetFrost = safeInt * 0.35f;
                        break;

                    case WeatherArchetype.Snow:
                        targetFrost = safeInt * 0.72f;
                        break;

                    case WeatherArchetype.Blizzard:
                        targetFrost = safeInt;
                        break;

                    case WeatherArchetype.Sandstorm:
                        targetGrit = safeInt * 0.95f;
                        break;

                    case WeatherArchetype.Dust:
                    case WeatherArchetype.VolcanicAsh:
                    case WeatherArchetype.AlienSpores:
                        targetGrit = safeInt * 0.65f;
                        break;
                }
            }

            Rain = Approach(Rain, targetRain, safeDt, targetRain > Rain ? RainBuildTau : RainClearTau);
            Frost = Approach(Frost, targetFrost, safeDt, targetFrost > Frost ? FrostBuildTau : FrostClearTau);
            Grit = Approach(Grit, targetGrit, safeDt, targetGrit > Grit ? GritBuildTau : GritClearTau);

            if (Rain < ZeroSnapThreshold && targetRain == 0f) Rain = 0f;
            if (Frost < ZeroSnapThreshold && targetFrost == 0f) Frost = 0f;
            if (Grit < ZeroSnapThreshold && targetGrit == 0f) Grit = 0f;
        }

        public void Reset()
        {
            Rain = 0f;
            Frost = 0f;
            Grit = 0f;
        }

        static float Approach(float current, float target, double dt, double tau)
        {
            if (dt <= 0.0 || tau <= 1e-4)
                return target;
            float alpha = 1.0f - (float)Math.Exp(-dt / tau);
            float next = current + (target - current) * alpha;
            if (target == 0f && next > 0f)
            {
                float floorStep = (float)(dt * (0.20 / tau));
                next = Math.Max(0f, next - floorStep);
            }
            return Clamp01(next);
        }

        static Vector3 SanitizeUnit(Vector3 v, Vector3 fallback)
        {
            if (!IsFiniteVec3(v))
                return fallback;
            float lenSq = v.LengthSquared();
            if (float.IsNaN(lenSq) || float.IsInfinity(lenSq) || lenSq < 1e-6f)
                return fallback;
            return v / (float)Math.Sqrt(lenSq);
        }

        static bool IsFiniteVec3(Vector3 v)
        {
            return !float.IsNaN(v.X) && !float.IsInfinity(v.X)
                && !float.IsNaN(v.Y) && !float.IsInfinity(v.Y)
                && !float.IsNaN(v.Z) && !float.IsInfinity(v.Z);
        }

        static float Clamp01(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }

        static float ClampRange(float v, float lo, float hi)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return 0f;
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
