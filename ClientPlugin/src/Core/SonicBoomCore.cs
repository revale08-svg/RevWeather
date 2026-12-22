using System;
using System.Runtime.InteropServices;
using VRageMath;

namespace Revale.Weather
{
    public struct CraftKinematicsSample
    {
        public long EntityId;
        public Vector3D Position;
        public Vector3 Velocity;
        public float RadiusM;
        public float AirDensity;
        public float AltitudeAboveGroundM;
        public bool IsControlledByLocalPlayer;
        /// <summary>True for large-grid crafts (selects the 325 m/s default max speed; small grids use 350 m/s).</summary>
        public bool IsLargeGrid;
        /// <summary>EnvironmentDefinition Small/LargeShipMaxSpeed in m/s; 0 (or &lt;= 50) selects the SE default.</summary>
        public float MaxSpeedMps;
        /// <summary>Unit vector planet center -> craft. Zero (default) = unknown frame: the reentry descent/latch gate is bypassed (legacy behavior).</summary>
        public Vector3 PlanetUp;
        /// <summary>Atmosphere thickness above the surface in meters (planet AtmosphereRadius - AverageRadius; &gt;= 2000 when populated).</summary>
        public float AtmoThicknessM;
        /// <summary>Total mass of the craft's physical grid group in kg (drives heavy-ship multi-crack booms); 0 = unknown/light.</summary>
        public float MassKg;
        /// <summary>True when the local observer is aboard this craft or any grid of its connected physical group (cabin thump, never an external flyby boom).</summary>
        public bool IsOnboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AeroCollarGpu
    {
        public float CenterX, CenterY, CenterZ, CoreRadiusM;
        public float FwdX, FwdY, FwdZ, ConeLengthM;
        public float Opacity, MachNumber, ConeTanHalfAngle, Seed;
        public float TintR, TintG, TintB, TimePhase;
    }

    public struct SonicBoomAudioEvent
    {
        public long EventId;
        public Vector3D EmissionWorldPos;
        public float Volume;
        public float PitchScale;
        public bool IsOwnCraftBarrierBreak;
        public float MachNumber;
        public float DistanceMeters;
        /// <summary>Observer is aboard the booming craft (2D cabin thump bank, no shelter/helmet muffle).</summary>
        public bool IsOnboard;
        /// <summary>Booming craft is a large-grid ship (selects the deeper Large-Grid WAV bank).</summary>
        public bool IsLargeGrid;
    }

    /// <summary>Listener-local, fixed-capacity sonic and visual simulation; Update has no steady-state allocations.</summary>
    public sealed class SonicBoomCore
    {
        public const float DefaultMach1Mps = 120.0f;
        public const float MinMach1Mps = 60.0f, MaxMach1Mps = 400.0f;
        public const float TransonicMinMach = 0.88f, TransonicMaxMach = 1.06f;
        public const float SonicRearmMach = 0.86f, BoomCooldownSec = 4.0f;
        public const float MinAirDensity = 0.08f, MaxAcousticRangeM = 5000.0f;
        public const int MaxTrackedCrafts = 16, MaxCollars = 16, MaxAudioEvents = 16;
        public const float DefaultLargeMaxSpeedMps = 325.0f, DefaultSmallMaxSpeedMps = 350.0f;
        public const float PlasmaMinOpacity = 0.06f;
        public const float PlasmaEnterLevel = 0.45f, PlasmaEnterSec = 0.20f;
        public const float PlasmaExitLevel = 0.32f, PlasmaExitSec = 0.50f;
        public const float PlasmaPreviewDurationSec = 4f;
        public const string SonicBoomCue = "WM_Lightning";
        public const float DensityScaleMinAir = 0.05f;
        public const float HeavyShipMassKg = 800000f, SuperHeavyShipMassKg = 2500000f;
        public const float HeavyCrack2DelaySec = 0.14f, HeavyCrack3DelaySec = 0.28f;
        public const float HeavyCrack2Volume = 0.82f, HeavyCrack3Volume = 0.68f;
        public const float DecelCatchUpMach = 0.96f;
        public const float SilenceMinMach = 1.02f;
        const int MaxPendingBooms = 16;
        const double OwnBoomMinGapSec = 1.0;
        const int PreviewSlot = MaxTrackedCrafts;
        const int PlasmaPreviewSlot = MaxTrackedCrafts + 1;
        const float PreviewDurationSec = 4f;

        struct Track
        {
            public bool Active, Seen, Armed, HasConeDistance, HasPrevious, PlasmaBlackout;
            public bool PassActive, BoomFiredForCurrentPass, SilenceCandidate;
            public long Id;
            public float PreviousMach, PreviousConeDistance, PlasmaTimer, ReentryLatch01, PassPeakMach;
            public double LastBoomTime;
            public Vector3D PreviousPosition;
        }

        struct PendingBoom
        {
            public double DueTime;
            public Vector3D Position;
            public float Mach, Distance, Radius, Density, VolumeScale;
            public bool Own, Onboard, Large;
        }

        readonly Track[] _tracks = new Track[MaxTrackedCrafts + 2];
        readonly PendingBoom[] _pending = new PendingBoom[MaxPendingBooms];
        int _pendingCount;
        double _lastOwnBoomTime = -1e9;
        Vector3D _previewStart;
        Vector3 _previewDirection;
        float _previewDensity, _previewMach1, _previewAge;
        Vector3D _plasmaStart;
        Vector3 _plasmaDirection;
        float _plasmaDensity, _plasmaAge;
        double _time;
        long _eventSequence;
        bool _sonicEnabled = true;

        public readonly AeroCollarGpu[] Collars = new AeroCollarGpu[MaxCollars];
        public readonly SonicBoomAudioEvent[] AudioEvents = new SonicBoomAudioEvent[MaxAudioEvents];
        /// <summary>Entity ids of external craft currently approaching supersonically ahead of their Mach cone (their thruster sound is muted by the game layer).</summary>
        public readonly long[] SilencedEntityIds = new long[MaxTrackedCrafts];
        public int SilencedCount { get; private set; }
        /// <summary>Enables SilencedEntityIds computation (EnableSonicApproachSilence). Off = SilencedCount is always 0.</summary>
        public bool ApproachSilenceEnabled { get; set; }
        public int CollarCount { get; private set; }
        public int AudioEventCount { get; private set; }
        public bool PreviewActive { get { return _tracks[PreviewSlot].Active; } }
        public bool PlasmaPreviewActive { get { return _tracks[PlasmaPreviewSlot].Active; } }
        /// <summary>0..1 reentry plasma level of the local player's controlled grid (or the plasma preview); drives cockpit/visor glow.</summary>
        public float LocalCockpitPlasma01 { get; private set; }
        /// <summary>True while the local grid is in reentry plasma radio blackout (hysteresis: enter 0.45 @ 0.2 s, exit 0.32 @ 0.5 s).</summary>
        public bool LocalPlasmaBlackout { get; private set; }

        static float Clamp(float value, float lo, float hi)
        {
            return float.IsNaN(value) ? lo : Math.Max(lo, Math.Min(hi, value));
        }

        static float Smooth(float lo, float hi, float value)
        {
            float t = Clamp((value - lo) / (hi - lo), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        public static float ComputeLocalSpeedOfSound(float refMach1Mps, float airDensity, float altitudeM)
        {
            // Density-scaled Mach 1 (exact reference at 1.0 atm) with the cooler upper-troposphere altitude term.
            float cold = Smooth(500f, 12000f, Math.Max(0f, altitudeM));
            return ComputeDensityScaledMach1(refMach1Mps, airDensity) * (1.0f - 0.10f * cold);
        }

        /// <summary>c_eff = base * (0.84 + 0.16 * clamp01(density)) when density &gt;= 0.05, else the unscaled base (clamped 60..400).</summary>
        public static float ComputeDensityScaledMach1(float refMach1Mps, float airDensity)
        {
            float reference = Clamp(refMach1Mps, MinMach1Mps, MaxMach1Mps);
            if (float.IsNaN(airDensity) || airDensity < DensityScaleMinAir) return reference;
            return reference * (0.84f + 0.16f * Clamp(airDensity, 0f, 1f));
        }

        /// <summary>Reentry descent gate: exact 0 for level flight and climbs; ramps with downward speed 30..55 m/s and dive angle sin 0.12..0.24.</summary>
        public static float ComputeReentryDescentGate(Vector3 velocity, Vector3 planetUp)
        {
            float speed = velocity.Length();
            if (!(speed >= 1f) || float.IsInfinity(speed)) return 0f;
            float vDown = -Vector3.Dot(velocity, planetUp);
            float sinDive = vDown / speed;
            return Smooth(30f, 55f, vDown) * Smooth(0.12f, 0.24f, sinDive);
        }

        /// <summary>
        /// Upper-atmosphere reentry latch: arms (0.8 s) only while descending hard high in the atmosphere / thin air, holds while the descent
        /// continues fast enough, otherwise decays over 3 s. Level flight and climbs can never arm it.
        /// </summary>
        public static float AdvanceReentryLatch(float currentLatch, float airDensity, float altAglM, float atmoThicknessM,
            float speedMps, float onsetMps, float descentGate, float dt)
        {
            float altFrac = altAglM / Math.Max(atmoThicknessM, 2000f);
            float upperZone = Math.Max(Smooth(0.28f, 0.55f, altFrac), Smooth(0.25f, 0.06f, airDensity));
            float latch = Clamp(currentLatch, 0f, 1f);
            if (descentGate > 0.10f && (upperZone * descentGate > 0.20f || (airDensity < 0.08f && descentGate > 0.25f)))
                latch = Math.Min(1f, latch + dt / 0.8f);
            else if (latch > 0.01f && descentGate >= 0.15f && speedMps >= 0.55f * onsetMps && (altFrac >= 0.12f || descentGate >= 0.30f))
            {
                // hold
            }
            else
                latch = Math.Max(0f, latch - dt / 3.0f);
            return Clamp(latch, 0f, 1f);
        }

        public static float ComputeCondensationOpacity(float mach, float airDensity, float moistureBoost01)
        {
            if (airDensity < MinAirDensity || mach <= TransonicMinMach || mach >= TransonicMaxMach) return 0f;
            float bell = Smooth(TransonicMinMach, 0.965f, mach) * (1f - Smooth(1.005f, TransonicMaxMach, mach));
            return Clamp(bell * Smooth(MinAirDensity, 0.24f, airDensity) * (0.76f + 0.24f * Clamp(moistureBoost01, 0f, 1f)), 0f, 1f);
        }

        /// <summary>
        /// Effective ablation onset speed (m/s), unified with Discoverse + SEDrag.Core.CalculateAblationSpeed.
        /// Vanilla saves (maxSpeed 100) fall back to Discoverse defaults so they never glow.
        /// </summary>
        public static float ComputeAblationSpeedMps(bool isLargeGrid, float maxSpeedMps)
        {
            float effectiveMax = (IsFinite(maxSpeedMps) && maxSpeedMps > 150.0f)
                ? maxSpeedMps
                : (isLargeGrid ? DefaultLargeMaxSpeedMps : DefaultSmallMaxSpeedMps);
            if (effectiveMax >= 5000.0f) return 3591.0f;
            return effectiveMax / 1.2f + 20.0f;
        }

        static bool IsFinite(float v) { return !float.IsNaN(v) && !float.IsInfinity(v); }

        /// <summary>
        /// Normalized Sutton-Graves stagnation heating: sqrt(rho) * sqrt(5 / Rn) * (v / Va)^3 with Rn = clamp(0.5 * radius, 1, 20).
        /// Returns H (0 for vacuum/invalid input, capped at 64); plasma01 = clamp01(0.45 * H).
        /// </summary>
        public static float ComputeReentryHeating(float airSpeedMps, float airDensity, float craftRadiusM,
            float ablationSpeedMps, out float plasma01)
        {
            plasma01 = 0f;
            if (!IsFinite(airSpeedMps) || !IsFinite(airDensity) || !IsFinite(craftRadiusM) || !IsFinite(ablationSpeedMps)
                || airDensity <= 1e-4f || airSpeedMps <= 0f || ablationSpeedMps <= 1f)
                return 0f;
            float rn = Clamp(0.5f * craftRadiusM, 1.0f, 20.0f);
            float ratio = airSpeedMps / ablationSpeedMps;
            double h = Math.Sqrt(airDensity) * Math.Sqrt(5.0 / rn) * ratio * ratio * ratio;
            if (double.IsNaN(h) || double.IsInfinity(h)) return 0f;
            float heat = (float)Math.Min(64.0, h);
            plasma01 = Clamp(0.45f * heat, 0f, 1f);
            return heat;
        }

        /// <summary>Positive outside/ahead, non-positive inside the aft cone. No additional travel-time delay.</summary>
        public static float ComputeMachConeSignedDistance(Vector3D craftPos, Vector3 craftVelDir, float mach,
            Vector3D listenerPos, out Vector3D retardedEmitPos, out float lateralDistM)
        {
            retardedEmitPos = craftPos;
            Vector3D delta = listenerPos - craftPos;
            double dirLenSq = craftVelDir.LengthSquared();
            if (dirLenSq < 1e-8 || mach <= 1.001f || float.IsNaN(mach))
            {
                lateralDistM = (float)delta.Length();
                return float.MaxValue;
            }
            Vector3D dir = new Vector3D(craftVelDir.X, craftVelDir.Y, craftVelDir.Z) / Math.Sqrt(dirLenSq);
            double axialBehind = -Vector3D.Dot(delta, dir);
            double lateral = (delta + axialBehind * dir).Length();
            lateralDistM = (float)lateral;
            double tan = 1.0 / Math.Sqrt((double)mach * mach - 1.0);
            if (axialBehind <= 0) return (float)Math.Min(float.MaxValue, lateral - axialBehind * tan + 0.001);
            // Acoustic ray to listener L is perpendicular to Mach cone: retarded emission point E lies behind closest approach by +lateral*tan(mu),
            // satisfying Distance(craftPos, E) / Distance(E, L) == M at exact cone crossing (lateral == axialBehind * tan).
            double offset = Math.Min(MaxAcousticRangeM * 2.0, Math.Max(0.0, axialBehind + lateral * tan));
            retardedEmitPos = craftPos - offset * dir;
            return (float)Math.Max(-float.MaxValue, Math.Min(float.MaxValue, lateral - axialBehind * tan));
        }

        public void TriggerPreview(Vector3D cameraPos, Vector3 cameraForward, Vector3 planetUp, float airDensity, float refMach1Mps)
        {
            Vector3 fwd = cameraForward.LengthSquared() > 1e-6f ? Vector3.Normalize(cameraForward) : Vector3.Forward;
            Vector3 up = planetUp.LengthSquared() > 1e-6f ? Vector3.Normalize(planetUp) : Vector3.Up;
            Vector3 side = Vector3.Cross(fwd, up);
            if (side.LengthSquared() < 1e-6f) side = Vector3.Cross(fwd, Math.Abs(fwd.Y) < 0.9f ? Vector3.Up : Vector3.Right);
            side.Normalize();
            _previewDirection = side;
            _previewStart = cameraPos + fwd * 160f - side * 300f;
            _previewDensity = Math.Max(0.5f, Clamp(airDensity, 0f, 2f));
            _previewMach1 = (float.IsNaN(refMach1Mps) || refMach1Mps <= 0f) ? DefaultMach1Mps : Clamp(refMach1Mps, MinMach1Mps, MaxMach1Mps);
            _previewAge = 0f;
            _tracks[PreviewSlot] = new Track { Active = true, Seen = true, Armed = true, Id = long.MinValue, LastBoomTime = -BoomCooldownSec };
        }

        /// <summary>Starts a 4-second hypersonic reentry fireball flyby ~150 m ahead (plasma01 ramps 0 -> 0.92 -> 0).</summary>
        public void TriggerPlasmaPreview(Vector3D cameraPos, Vector3 cameraForward, Vector3 planetUp, float airDensity)
        {
            Vector3 fwd = cameraForward.LengthSquared() > 1e-6f ? Vector3.Normalize(cameraForward) : Vector3.Forward;
            Vector3 up = planetUp.LengthSquared() > 1e-6f ? Vector3.Normalize(planetUp) : Vector3.Up;
            Vector3 side = Vector3.Cross(fwd, up);
            if (side.LengthSquared() < 1e-6f) side = Vector3.Cross(fwd, Math.Abs(fwd.Y) < 0.9f ? Vector3.Up : Vector3.Right);
            side.Normalize();
            _plasmaDirection = side;
            _plasmaStart = cameraPos + fwd * 150f - side * 300f;
            _plasmaDensity = Math.Max(0.5f, Clamp(airDensity, 0f, 2f));
            _plasmaAge = 0f;
            _tracks[PlasmaPreviewSlot] = new Track { Active = true, Seen = true, Id = long.MinValue + 1 };
        }

        public void Update(double dtSec, Vector3D listenerPos, Vector3 listenerVel, float refMach1Mps,
            float moistureBoost01, CraftKinematicsSample[] samples, int sampleCount)
        {
            Update(dtSec, listenerPos, listenerVel, refMach1Mps, moistureBoost01, samples, sampleCount, true, false);
        }

        public void Update(double dtSec, Vector3D listenerPos, Vector3 listenerVel, float refMach1Mps,
            float moistureBoost01, CraftKinematicsSample[] samples, int sampleCount, bool enableSonic, bool enablePlasma)
        {
            float dt = (float)Math.Max(0.0, Math.Min(1.0, double.IsNaN(dtSec) ? 0.0 : dtSec));
            _time += dt;
            _sonicEnabled = enableSonic;
            CollarCount = 0;
            LocalCockpitPlasma01 = 0f;
            LocalPlasmaBlackout = false;
            AudioEventCount = 0;
            SilencedCount = 0;
            for (int i = 0; i < MaxTrackedCrafts; i++) { _tracks[i].Seen = false; _tracks[i].SilenceCandidate = false; }
            if (!enableSonic) _pendingCount = 0;
            else FlushPendingBooms();
            int n = samples == null ? 0 : Math.Min(Math.Max(0, sampleCount), samples.Length);
            for (int i = 0; i < n; i++)
            {
                CraftKinematicsSample sample = samples[i];
                int slot = -1;
                for (int j = 0; j < MaxTrackedCrafts; j++)
                    if (_tracks[j].Active && _tracks[j].Id == sample.EntityId) { slot = j; break; }
                if (slot < 0)
                    for (int j = 0; j < MaxTrackedCrafts; j++)
                        if (!_tracks[j].Active) { slot = j; break; }
                if (slot < 0)
                    for (int j = 0; j < MaxTrackedCrafts; j++)
                        if (!_tracks[j].Seen) { slot = j; break; }
                if (slot < 0) continue;
                if (!_tracks[slot].Active || _tracks[slot].Id != sample.EntityId)
                    _tracks[slot] = new Track
                    {
                        Active = true, Id = sample.EntityId, LastBoomTime = -BoomCooldownSec,
                        Armed = !sample.IsControlledByLocalPlayer ||
                            sample.Velocity.Length() / ComputeLocalSpeedOfSound(refMach1Mps, sample.AirDensity, sample.AltitudeAboveGroundM) < 0.96f
                    };
                ProcessSample(slot, sample, listenerPos, listenerVel, refMach1Mps, moistureBoost01);
                _tracks[slot].Seen = true;
                if (enablePlasma) ProcessPlasma(slot, sample, listenerPos, dt, false);
                else ResetPlasmaState(slot);
            }
            for (int i = 0; i < MaxTrackedCrafts; i++)
            {
                if (!_tracks[i].Seen) { _tracks[i].Active = false; continue; }
                if (_tracks[i].SilenceCandidate && ApproachSilenceEnabled && enableSonic)
                    SilencedEntityIds[SilencedCount++] = _tracks[i].Id;
            }

            if (enableSonic && _tracks[PreviewSlot].Active)
            {
                float age = _previewAge;
                float mach = 0.96f + 0.08f * Math.Min(1f, age / PreviewDurationSec);
                float previewCEff = ComputeLocalSpeedOfSound(_previewMach1, _previewDensity, 0f);
                CraftKinematicsSample ghost = new CraftKinematicsSample
                {
                    EntityId = long.MinValue,
                    Position = _previewStart + _previewDirection * (age * 125f),
                    Velocity = _previewDirection * (previewCEff * mach),
                    RadiusM = 6f, AirDensity = _previewDensity
                };
                if (CollarCount == MaxCollars) CollarCount--;
                ProcessSample(PreviewSlot, ghost, listenerPos, listenerVel, _previewMach1, 0.6f);
                _previewAge += dt;
                if (_previewAge >= PreviewDurationSec - 1e-4f) _tracks[PreviewSlot].Active = false;
            }
            else if (!enableSonic) _tracks[PreviewSlot].Active = false;

            if (enablePlasma && _tracks[PlasmaPreviewSlot].Active)
            {
                float age = _plasmaAge;
                float target = 0.92f * (float)Math.Sin(Math.PI * Math.Min(1f, age / PlasmaPreviewDurationSec));
                float ablation = ComputeAblationSpeedMps(false, 0f);
                const float ghostRadius = 8f;
                float speed = Math.Max(1f, SpeedForPlasma(target, _plasmaDensity, ghostRadius, ablation));
                CraftKinematicsSample ghost = new CraftKinematicsSample
                {
                    EntityId = long.MinValue + 1,
                    Position = _plasmaStart + _plasmaDirection * (age * 150f),
                    Velocity = _plasmaDirection * speed,
                    RadiusM = ghostRadius, AirDensity = _plasmaDensity
                };
                if (CollarCount == MaxCollars) CollarCount--;
                ProcessPlasma(PlasmaPreviewSlot, ghost, listenerPos, dt, true);
                _plasmaAge += dt;
                if (_plasmaAge >= PlasmaPreviewDurationSec - 1e-4f) _tracks[PlasmaPreviewSlot].Active = false;
            }
            else if (!enablePlasma) _tracks[PlasmaPreviewSlot].Active = false;
        }

        static float SpeedForPlasma(float target01, float density, float radius, float ablationSpeed)
        {
            float rn = Clamp(0.5f * radius, 1f, 20f);
            double k = Math.Sqrt(Math.Max(1e-4f, density)) * Math.Sqrt(5.0 / rn);
            double h = Math.Max(0f, target01) / 0.45;
            return (float)(ablationSpeed * Math.Pow(h / k, 1.0 / 3.0));
        }

        void ResetPlasmaState(int slot)
        {
            _tracks[slot].PlasmaBlackout = false;
            _tracks[slot].PlasmaTimer = 0f;
            _tracks[slot].ReentryLatch01 = 0f;
        }

        void ProcessPlasma(int slot, CraftKinematicsSample s, Vector3D listener, float dt, bool preview)
        {
            float speed = s.Velocity.Length();
            float plasma01 = 0f, heat = 0f;
            float ablation = ComputeAblationSpeedMps(s.IsLargeGrid, s.MaxSpeedMps);
            if (speed >= 1e-4f)
                heat = ComputeReentryHeating(speed, s.AirDensity, s.RadiusM, ablation, out plasma01);

            // Reentry-only gate (/rw plasmapreview bypasses it; an unset PlanetUp frame keeps the legacy ungated behavior).
            if (!preview && s.PlanetUp.LengthSquared() > 0.25f)
            {
                Vector3 up = Vector3.Normalize(s.PlanetUp);
                float gate = ComputeReentryDescentGate(s.Velocity, up);
                float latch = AdvanceReentryLatch(_tracks[slot].ReentryLatch01, s.AirDensity, s.AltitudeAboveGroundM,
                    s.AtmoThicknessM, speed, ablation, gate, dt);
                _tracks[slot].ReentryLatch01 = latch;
                plasma01 = plasma01 * gate * Smooth(0f, 0.25f, latch);
            }

            // Per-track hysteresis (zero allocations): enter >= 0.45 for 0.20 s, exit <= 0.32 for 0.50 s.
            const float eps = 1e-4f;
            if (!_tracks[slot].PlasmaBlackout)
            {
                if (plasma01 >= PlasmaEnterLevel)
                {
                    _tracks[slot].PlasmaTimer += dt;
                    if (_tracks[slot].PlasmaTimer >= PlasmaEnterSec - eps)
                    {
                        _tracks[slot].PlasmaBlackout = true;
                        _tracks[slot].PlasmaTimer = 0f;
                    }
                }
                else _tracks[slot].PlasmaTimer = 0f;
            }
            else
            {
                if (plasma01 <= PlasmaExitLevel)
                {
                    _tracks[slot].PlasmaTimer += dt;
                    if (_tracks[slot].PlasmaTimer >= PlasmaExitSec - eps)
                    {
                        _tracks[slot].PlasmaBlackout = false;
                        _tracks[slot].PlasmaTimer = 0f;
                    }
                }
                else _tracks[slot].PlasmaTimer = 0f;
            }

            if (preview || s.IsControlledByLocalPlayer)
            {
                if (plasma01 > LocalCockpitPlasma01 && plasma01 > PlasmaMinOpacity) LocalCockpitPlasma01 = plasma01;
                if (_tracks[slot].PlasmaBlackout) LocalPlasmaBlackout = true;
            }

            if (plasma01 <= PlasmaMinOpacity || CollarCount >= MaxCollars) return;
            Vector3D rel = s.Position - listener;
            Vector3 dir = s.Velocity / speed;
            // Generous sheath: wraps visibly outside a 1P cockpit canopy; the wake streams 45..340 m behind the nose.
            float radius = Clamp(Math.Max(s.RadiusM * 1.18f, 3.0f), 3f, 240f);
            float t = Clamp(heat / 1.6f, 0f, 1f);
            Collars[CollarCount++] = new AeroCollarGpu
            {
                CenterX = (float)rel.X, CenterY = (float)rel.Y, CenterZ = (float)rel.Z, CoreRadiusM = radius,
                FwdX = dir.X, FwdY = dir.Y, FwdZ = dir.Z,
                ConeLengthM = Clamp(radius * (6.0f + 10.0f * plasma01), 45f, 340f),
                // ABI lock: NEGATIVE opacity marks a plasma-sheath instance; positive opacity stays the vapor collar.
                Opacity = -plasma01, MachNumber = heat,
                ConeTanHalfAngle = 0.58f + (0.34f - 0.58f) * plasma01,
                Seed = (uint)s.EntityId * (1f / uint.MaxValue),
                TintR = 1f, TintG = 0.42f + 0.46f * t, TintB = 0.10f + 0.50f * t,
                TimePhase = (float)(_time % 1024.0)
            };
        }

        void ProcessSample(int slot, CraftKinematicsSample s, Vector3D listener, Vector3 listenerVel, float reference, float moisture)
        {
            Track track = _tracks[slot];
            float speed = s.Velocity.Length();
            if (speed < 1e-4f) return;
            Vector3 dir = s.Velocity / speed;
            float cEff = ComputeLocalSpeedOfSound(reference, s.AirDensity, s.AltitudeAboveGroundM);
            float mach = speed / cEff;
            float dist = (float)Vector3D.Distance(s.Position, listener);
            if (track.HasPrevious && Vector3D.DistanceSquared(s.Position, track.PreviousPosition) > 90000.0)
            {
                track.HasConeDistance = false;
                track.Armed = false;
                track.PassActive = false;
            }
            if (!track.HasPrevious && mach < 0.96f) track.Armed = true;
            if (mach < SonicRearmMach) track.Armed = true;
            float opacity = ComputeCondensationOpacity(mach, s.AirDensity, moisture);
            if (_sonicEnabled && opacity > 0.01f && CollarCount < MaxCollars)
            {
                Vector3D rel = s.Position - listener;
                float radius = Clamp(s.RadiusM, 1f, 50f);
                float coneLength = radius * 2.35f;
                Collars[CollarCount++] = new AeroCollarGpu
                {
                    CenterX = (float)rel.X, CenterY = (float)rel.Y, CenterZ = (float)rel.Z, CoreRadiusM = radius,
                    FwdX = dir.X, FwdY = dir.Y, FwdZ = dir.Z, ConeLengthM = coneLength,
                    Opacity = opacity, MachNumber = mach, ConeTanHalfAngle = 0.34f + 0.28f * Smooth(0.88f, 1.06f, mach),
                    Seed = (uint)s.EntityId * (1f / uint.MaxValue), TintR = 0.88f, TintG = 0.94f, TintB = 1f,
                    TimePhase = (float)(_time % 1024.0)
                };
            }
            bool inAir = s.AirDensity >= MinAirDensity && dist <= MaxAcousticRangeM;
            float ownRange = s.IsOnboard ? Math.Max(60f, s.RadiusM * 2f + 60f) : 60f;
            bool own = (s.IsControlledByLocalPlayer || s.IsOnboard) && dist <= ownRange;
            bool cooldown = _time - track.LastBoomTime >= BoomCooldownSec;

            if (mach >= 1.005f && !track.PassActive)
            {
                track.PassActive = true;
                track.BoomFiredForCurrentPass = false;
                track.PassPeakMach = mach;
            }
            else if (track.PassActive && mach > track.PassPeakMach) track.PassPeakMach = mach;

            if (own && inAir && track.HasPrevious && track.Armed && cooldown && track.PreviousMach < 1f && mach >= 1f
                && _time - _lastOwnBoomTime >= OwnBoomMinGapSec)
            {
                Emit(s.Position, mach, dist, s.RadiusM, s.AirDensity, true, true, 1f, s.IsLargeGrid);
                ScheduleHeavyCracks(s.Position, dir, mach, dist, s.RadiusM, s.AirDensity, true, true, s.MassKg, s.IsLargeGrid);
                track.LastBoomTime = _time;
                track.Armed = false;
                track.BoomFiredForCurrentPass = true;
                _lastOwnBoomTime = _time;
            }
            Vector3D emit;
            float lateral;
            float signed = ComputeMachConeSignedDistance(s.Position, dir, mach, listener, out emit, out lateral);
            bool external = !own && !s.IsOnboard;
            // Allow external supersonic jets circling back for a fresh flyby to rearm once cleanly >50 m outside the cone and past cooldown.
            if (external && !track.Armed && cooldown && track.HasConeDistance && signed > 50f)
            {
                track.Armed = true;
                track.BoomFiredForCurrentPass = false;
            }
            if (external && mach >= 1.005f && inAir && track.HasConeDistance && track.PreviousConeDistance > 0f
                && signed <= 0f && track.Armed && cooldown)
            {
                Emit(emit, mach, dist, s.RadiusM, s.AirDensity, false, false, 1f, s.IsLargeGrid);
                ScheduleHeavyCracks(emit, dir, mach, dist, s.RadiusM, s.AirDensity, false, false, s.MassKg, s.IsLargeGrid);
                track.LastBoomTime = _time;
                track.Armed = false;
                track.BoomFiredForCurrentPass = true;
            }

            // Deceleration wave catch-up: a supersonic craft braking subsonic before its Mach cone ever reached the observer
            // still delivers its shockwave, delayed by the acoustic travel time dist / c_eff.
            if (track.PassActive && mach < DecelCatchUpMach)
            {
                if (!track.BoomFiredForCurrentPass && external && !s.IsControlledByLocalPlayer && inAir && cooldown
                    && track.PassPeakMach >= 1.005f)
                {
                    float delay = dist / Math.Max(1f, cEff);
                    SchedulePending(_time + delay, s.Position, track.PassPeakMach, dist, s.RadiusM, s.AirDensity, false, false, 1f, s.IsLargeGrid);
                    ScheduleHeavyCracks(s.Position, dir, track.PassPeakMach, dist, s.RadiusM, s.AirDensity, false, false, s.MassKg, s.IsLargeGrid, delay);
                    track.LastBoomTime = _time;
                }
                track.PassActive = false;
                track.BoomFiredForCurrentPass = false;
            }

            // Supersonic approach silence: external craft ahead of its Mach cone, boom not yet delivered to the observer.
            if (external && !s.IsControlledByLocalPlayer && inAir && mach >= SilenceMinMach && track.Armed
                && track.PassActive && !track.BoomFiredForCurrentPass)
            {
                Vector3D toObs = listener - s.Position;
                double toObsLen = toObs.Length();
                if (toObsLen > 1e-3)
                {
                    double dot = Vector3D.Dot(new Vector3D(dir.X, dir.Y, dir.Z), toObs / toObsLen);
                    track.SilenceCandidate = dot > 1.0 / mach;
                }
            }

            track.HasConeDistance = mach > 1.001f && inAir;
            track.PreviousConeDistance = signed;
            track.PreviousMach = mach;
            track.PreviousPosition = s.Position;
            track.Seen = true;
            track.HasPrevious = true;
            _tracks[slot] = track;
        }

        void ScheduleHeavyCracks(Vector3D position, Vector3 dir, float mach, float distance, float radius, float density,
            bool own, bool onboard, float massKg, bool large, float baseDelaySec = 0f)
        {
            if (!_sonicEnabled || !(massKg >= HeavyShipMassKg)) return;
            // Nose / mid / stern N-wave shock cones: secondary cracks originate progressively aft along the hull.
            Vector3D back = new Vector3D(-dir.X, -dir.Y, -dir.Z) * Math.Max(2f, radius);
            SchedulePending(_time + baseDelaySec + HeavyCrack2DelaySec, position + back * 0.9, mach, distance, radius, density, own, onboard, HeavyCrack2Volume, large);
            if (massKg >= SuperHeavyShipMassKg)
                SchedulePending(_time + baseDelaySec + HeavyCrack3DelaySec, position + back * 1.8, mach, distance, radius, density, own, onboard, HeavyCrack3Volume, large);
        }

        void SchedulePending(double dueTime, Vector3D position, float mach, float distance, float radius, float density,
            bool own, bool onboard, float volumeScale, bool large)
        {
            if (_pendingCount >= MaxPendingBooms) return;
            _pending[_pendingCount++] = new PendingBoom
            {
                DueTime = dueTime, Position = position, Mach = mach, Distance = distance, Radius = radius,
                Density = density, Own = own, Onboard = onboard, VolumeScale = volumeScale, Large = large
            };
        }

        void FlushPendingBooms()
        {
            int i = 0;
            while (i < _pendingCount)
            {
                if (_pending[i].DueTime <= _time + 1e-6)
                {
                    PendingBoom b = _pending[i];
                    _pending[i] = _pending[--_pendingCount];
                    Emit(b.Position, b.Mach, b.Distance, b.Radius, b.Density, b.Own, b.Onboard, b.VolumeScale, b.Large);
                }
                else i++;
            }
        }

        void Emit(Vector3D position, float mach, float distance, float radius, float density, bool own, bool onboard, float volumeScale, bool large)
        {
            if (!_sonicEnabled || AudioEventCount >= MaxAudioEvents) return;
            // The engine's own 3D distance curve attenuates true-position cues, so only a mild shaping term remains here.
            float gain = Clamp(density, 0f, 1f) * Clamp(0.55f + radius / 25f, 0.5f, 1.5f)
                * Clamp(0.8f + (mach - 1f) * 0.5f, 0.6f, 1.5f)
                * volumeScale
                / (1f + distance / 6000f);
            AudioEvents[AudioEventCount++] = new SonicBoomAudioEvent
            {
                EventId = ++_eventSequence, EmissionWorldPos = position, Volume = Clamp(gain, 0f, 1.5f),
                PitchScale = own ? 0.96f : Clamp(1.16f + 0.08f * (mach - 1f), 1.15f, 1.30f),
                IsOwnCraftBarrierBreak = own, MachNumber = mach, DistanceMeters = distance, IsOnboard = onboard, IsLargeGrid = large
            };
        }

        public void Clear()
        {
            Array.Clear(_tracks, 0, _tracks.Length);
            _pendingCount = 0;
            _lastOwnBoomTime = -1e9;
            _previewAge = 0f;
            _plasmaAge = 0f;
            CollarCount = 0;
            AudioEventCount = 0;
            SilencedCount = 0;
            LocalCockpitPlasma01 = 0f;
            LocalPlasmaBlackout = false;
        }
    }
}
