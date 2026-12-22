using System;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>One sampled live atmospheric meteor (filled by MeteorBolideController from MyMeteor + planet air density).</summary>
    public struct MeteorSampleInput
    {
        public long EntityId;
        public Vector3D Position;
        public Vector3 Velocity;
        public float AirDensity;
        public float RadiusM;
        public float AltitudeAboveGroundM;
    }

    /// <summary>World-space incandescent landscape light, calibrated to SE MyLightComponent (shaderFalloff = 1 / (0.001 + (Falloff / 1.5)^3)).</summary>
    public struct MeteorLightOutput
    {
        public Vector3D WorldPos;
        public float Range;
        public float Intensity;
        public float Falloff;
        public Vector3 ColorRgb;
    }

    /// <summary>Delayed 343 m/s 3D audio event (sonic boom / airburst shockwave) for WeatherAudioController.QueueThunder.</summary>
    public struct MeteorAudioCue
    {
        public long EventId;
        public Vector3D WorldPos;
        public string SoundCue;
        public float BaseGain;
    }

    /// <summary>
    /// Pure zero-allocation atmospheric meteor / bolide simulation (compiles under WEATHER_NO_GAME and in Torch).
    /// Tracks up to <see cref="MaxTrackedMeteors"/> live meteors (+ one purely visual preview bolide), up to
    /// <see cref="MaxImpactFlashes"/> airburst flashes, and emits camera-relative LightningSegment ribbons (NEGATIVE BranchTier
    /// = incandescent meteor plasma, see LightningRibbon.hlsl), world-space landscape lights and delayed audio cues.
    /// All output arrays are preallocated; steady-state Update() allocates nothing.
    /// </summary>
    public sealed class MeteorBolideCore
    {
        public const int MaxTrackedMeteors = 16;
        public const int MaxImpactFlashes = 6;
        public const int SegmentsPerMeteor = 7;
        public const int StreaksPerFlash = 5;
        public const int MaxAudioCues = 32;
        public const int MaxSnapshotLights = 4;

        public const float DescentFalloff = 2.6f;
        public const float DescentRangeMin = 2400f;
        public const float DescentRangeMax = 3600f;
        public const float DescentIntensityMin = 6.5f;
        public const float DescentIntensityMax = 15.0f;

        public const float FlashDurationSec = 0.85f;
        public const float FlashRange = 4000f;
        public const float FlashFalloff = 2.8f;
        public const float FlashPeakIntensity = 24.0f;
        public const float FlashStreakDurationSec = 0.22f;

        public const float PreviewDurationSec = 5.0f;
        public const float PreviewForwardMeters = 1400f;
        public const float SonicBoomMinDescentSec = 1.0f;
        public const float SonicBoomMaxRangeM = 8000f;
        public const float SonicBoomMinAirDensity = 0.12f;
        public const float ImpactMinAirDensity = 0.08f;
        public const float AtmosphericMinAirDensity = 0.02f;
        public const float MaxVisualRangeM = 40000f;
        public const string SonicBoomCue = "WM_Lightning";
        public const string ExplosionCue = "MeteorExplosion";
        /// <summary>Real SE 1.211 Audio.sbc cue (SubtypeId) that the logical ExplosionCue plays through.</summary>
        public const string ExplosionPlayCue = "ArcMeteorExplosion";

        /// <summary>Maps a core audio cue to an SE sound-pair SubtypeId ("MeteorExplosion" has no Audio.sbc entry).</summary>
        public static string ResolvePlayCue(string cue)
        {
            return string.Equals(cue, ExplosionCue, StringComparison.Ordinal) ? ExplosionPlayCue : cue;
        }

        /// <summary>Scale from SE MyLight intensity (6.5..24) to the 0..~1 intensity scale of LightningLightData cloud / fog glow.</summary>
        public const float SnapshotLightScale = 0.045f;

        const int HistoryCap = 8;
        const float HistorySpacingM = 25f;
        const int PreviewSlot = MaxTrackedMeteors;
        const int TrackSlots = MaxTrackedMeteors + 1;
        const int MaxLights = TrackSlots + MaxImpactFlashes;
        const int MaxSegments = TrackSlots * SegmentsPerMeteor + MaxImpactFlashes * StreaksPerFlash;

        static readonly Vector3 HeadGold = new Vector3(1.00f, 0.92f, 0.66f);
        static readonly Vector3 MidOrange = new Vector3(1.00f, 0.56f, 0.18f);
        static readonly Vector3 TailEmber = new Vector3(0.80f, 0.20f, 0.05f);
        static readonly Vector3 LightGold = new Vector3(1.00f, 0.72f, 0.34f);
        static readonly Vector3 LightHotGold = new Vector3(1.00f, 0.88f, 0.62f);
        static readonly Vector3 FlashWhiteGold = new Vector3(1.00f, 0.92f, 0.70f);
        static readonly Vector3 FlashAmber = new Vector3(0.95f, 0.38f, 0.08f);

        sealed class Track
        {
            public bool Active;
            public bool Seen;
            public bool BoomFired;
            public long Id;
            public Vector3D Pos;
            public Vector3 Vel;
            public float AirDensity;
            public float RadiusM;
            public float AltitudeM;
            public float DescentSec;
            public float Phase;
            public readonly Vector3D[] Hist = new Vector3D[HistoryCap];
            public int HistCount;
        }

        struct Flash
        {
            public bool Active;
            public Vector3D Pos;
            public float Age;
            public float Seed;
        }

        readonly Track[] _tracks = new Track[TrackSlots];
        readonly Flash[] _flashes = new Flash[MaxImpactFlashes];
        readonly float[] _lightScore = new float[MaxLights];
        readonly Vector3D[] _pathPts = new Vector3D[SegmentsPerMeteor + 1];

        // Preview bolide kinematics (slot PreviewSlot)
        Vector3D _previewStart;
        Vector3 _previewVel;
        float _previewAge;

        double _time;
        long _eventSeq;
        Vector3D _camPos;
        Vector3 _up = Vector3.Up;

        /// <summary>Live landscape lights (world space), sorted by descending camera-weighted score.</summary>
        public readonly MeteorLightOutput[] Lights = new MeteorLightOutput[MaxLights];
        public int LightCount { get; private set; }

        /// <summary>Top camera-relative lights in the cloud / fog glow scale (max 4), ready to fill spare LightningLightData slots.</summary>
        public readonly LightningLightData[] SnapshotLights = new LightningLightData[MaxSnapshotLights];
        public int SnapshotLightCount { get; private set; }

        /// <summary>Camera-relative plasma ribbons (negative BranchTier). Valid for the camera position passed to the last Update.</summary>
        public readonly LightningSegment[] Segments = new LightningSegment[MaxSegments];
        public int SegmentCount { get; private set; }

        /// <summary>Audio events emitted by the last Update (consume immediately).</summary>
        public readonly MeteorAudioCue[] AudioCues = new MeteorAudioCue[MaxAudioCues];
        public int AudioCueCount { get; private set; }

        public bool PreviewActive { get { return _tracks[PreviewSlot].Active; } }

        public int TrackedMeteorCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < MaxTrackedMeteors; i++)
                    if (_tracks[i].Active) n++;
                return n;
            }
        }

        public int ActiveFlashCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < _flashes.Length; i++)
                    if (_flashes[i].Active) n++;
                return n;
            }
        }

        public bool HasOutput { get { return SegmentCount > 0 || LightCount > 0; } }

        public MeteorBolideCore()
        {
            for (int i = 0; i < TrackSlots; i++)
                _tracks[i] = new Track();
        }

        public void Clear()
        {
            for (int i = 0; i < TrackSlots; i++)
            {
                _tracks[i].Active = false;
                _tracks[i].HistCount = 0;
            }
            for (int i = 0; i < _flashes.Length; i++)
                _flashes[i].Active = false;
            LightCount = 0;
            SnapshotLightCount = 0;
            SegmentCount = 0;
            AudioCueCount = 0;
        }

        /// <summary>
        /// Starts a purely visual descending bolide ~1.4 km ahead of the camera (no entity, no damage). Impact flash + delayed
        /// boom fire when it finishes (~5 s).
        /// </summary>
        public void TriggerPreview(Vector3D cameraPos, Vector3 cameraForward, Vector3 planetUp, float airDensity)
        {
            Vector3 up = SanitizeUp(planetUp);
            Vector3 fwd = IsFinite(cameraForward) && cameraForward.LengthSquared() > 1e-6f ? cameraForward : Vector3.Forward;
            Vector3 horiz = fwd - up * Vector3.Dot(fwd, up);
            if (horiz.LengthSquared() < 1e-4f)
            {
                horiz = Vector3.Cross(up, Math.Abs(up.Y) < 0.92f ? Vector3.Up : Vector3.Right);
            }
            horiz.Normalize();
            Vector3 side = Vector3.Cross(horiz, up);
            side.Normalize();

            Vector3D impact = cameraPos + ToD(horiz * PreviewForwardMeters + side * 180f - up * 12f);
            Vector3D start = cameraPos + ToD(horiz * (PreviewForwardMeters + 900f) + side * 520f + up * 1500f);
            Vector3D travel = impact - start;
            float inv = 1f / PreviewDurationSec;
            _previewStart = start;
            _previewVel = new Vector3((float)(travel.X * inv), (float)(travel.Y * inv), (float)(travel.Z * inv));
            _previewAge = 0f;

            Track t = _tracks[PreviewSlot];
            t.Active = true;
            t.Seen = true;
            t.BoomFired = false;
            t.Id = long.MinValue;
            t.Pos = start;
            t.Vel = _previewVel;
            t.AirDensity = Math.Max(IsFinite(airDensity) ? airDensity : 0f, 0.3f);
            t.RadiusM = 6f;
            t.AltitudeM = 1500f;
            t.DescentSec = 0f;
            t.Phase = 1.7f;
            t.HistCount = 0;
        }

        public void Update(double dtSeconds, Vector3D cameraPos, Vector3 planetUp, MeteorSampleInput[] samples, int sampleCount)
        {
            float dt = (double.IsNaN(dtSeconds) || double.IsInfinity(dtSeconds) || dtSeconds <= 0.0)
                ? 0f
                : (float)Math.Min(dtSeconds, 1.0);
            _time += dt;
            _camPos = cameraPos;
            _up = SanitizeUp(planetUp);

            LightCount = 0;
            SnapshotLightCount = 0;
            SegmentCount = 0;
            AudioCueCount = 0;

            // Age impact flashes first so flashes spawned below render their exact peak on frame 0.
            for (int i = 0; i < _flashes.Length; i++)
            {
                if (!_flashes[i].Active) continue;
                _flashes[i].Age += dt;
                if (_flashes[i].Age >= FlashDurationSec)
                    _flashes[i].Active = false;
            }

            for (int i = 0; i < MaxTrackedMeteors; i++)
                _tracks[i].Seen = false;

            if (samples != null)
            {
                int n = Math.Min(sampleCount, samples.Length);
                for (int i = 0; i < n; i++)
                {
                    MeteorSampleInput s = samples[i];
                    if (!IsFinite(s.Position) || !IsFinite(s.Velocity) || !IsFinite(s.AirDensity))
                        continue;
                    if (s.AirDensity < AtmosphericMinAirDensity)
                        continue;
                    bool isNew;
                    Track t = FindOrAdd(s.EntityId, out isNew);
                    if (t == null)
                        continue;
                    t.Seen = true;
                    t.Pos = s.Position;
                    t.Vel = s.Velocity;
                    t.AirDensity = s.AirDensity;
                    t.RadiusM = IsFinite(s.RadiusM) && s.RadiusM > 0f ? s.RadiusM : 1f;
                    t.AltitudeM = IsFinite(s.AltitudeAboveGroundM) ? s.AltitudeAboveGroundM : 0f;
                    if (!isNew)
                        t.DescentSec += dt;
                    PushHistory(t);
                }
            }

            // Preview bolide kinematics
            Track pv = _tracks[PreviewSlot];
            if (pv.Active)
            {
                _previewAge += dt;
                if (_previewAge >= PreviewDurationSec)
                {
                    pv.Seen = false;
                    pv.Pos = _previewStart + new Vector3D(_previewVel.X * PreviewDurationSec, _previewVel.Y * PreviewDurationSec, _previewVel.Z * PreviewDurationSec);
                    pv.DescentSec = PreviewDurationSec;
                }
                else
                {
                    pv.Seen = true;
                    pv.Pos = _previewStart + new Vector3D(_previewVel.X * _previewAge, _previewVel.Y * _previewAge, _previewVel.Z * _previewAge);
                    pv.Vel = _previewVel;
                    pv.DescentSec = _previewAge;
                    pv.AltitudeM = Math.Max(0f, 1500f * (1f - _previewAge / PreviewDurationSec));
                    PushHistory(pv);
                }
            }

            // Retire meteors that vanished: atmospheric impact / airburst
            for (int i = 0; i < TrackSlots; i++)
            {
                Track t = _tracks[i];
                if (!t.Active || t.Seen)
                    continue;
                if (t.AirDensity > ImpactMinAirDensity && t.DescentSec > 0.05f)
                    SpawnFlash(t.Pos);
                t.Active = false;
                t.HistCount = 0;
            }

            // Overhead sonic boom (once per meteor)
            for (int i = 0; i < TrackSlots; i++)
            {
                Track t = _tracks[i];
                if (!t.Active || t.BoomFired)
                    continue;
                if (t.AirDensity > SonicBoomMinAirDensity
                    && t.DescentSec > SonicBoomMinDescentSec
                    && (t.Pos - _camPos).LengthSquared() < (double)SonicBoomMaxRangeM * SonicBoomMaxRangeM)
                {
                    t.BoomFired = true;
                    EnqueueAudio(t.Pos, SonicBoomCue, 0.85f);
                }
            }

            EmitMeteorOutputs();
            EmitFlashOutputs();
            SortLightsAndBuildSnapshot();
        }

        Track FindOrAdd(long id, out bool isNew)
        {
            isNew = false;
            Track free = null;
            for (int i = 0; i < MaxTrackedMeteors; i++)
            {
                Track t = _tracks[i];
                if (t.Active)
                {
                    if (t.Id == id)
                        return t;
                }
                else if (free == null)
                {
                    free = t;
                }
            }
            if (free == null)
                return null;

            isNew = true;
            free.Active = true;
            free.Id = id;
            free.BoomFired = false;
            free.DescentSec = 0f;
            free.HistCount = 0;
            free.Phase = (float)((((ulong)id * 2654435761UL) & 0xFFFFUL) * (6.2831853 / 65536.0));
            return free;
        }

        static void PushHistory(Track t)
        {
            if (t.HistCount > 0 && (t.Pos - t.Hist[0]).LengthSquared() < (double)HistorySpacingM * HistorySpacingM)
                return;
            int n = Math.Min(t.HistCount, HistoryCap - 1);
            for (int i = n; i > 0; i--)
                t.Hist[i] = t.Hist[i - 1];
            t.Hist[0] = t.Pos;
            t.HistCount = n + 1;
        }

        void SpawnFlash(Vector3D pos)
        {
            int slot = -1;
            float oldest = -1f;
            for (int i = 0; i < _flashes.Length; i++)
            {
                if (!_flashes[i].Active) { slot = i; oldest = float.MaxValue; break; }
                if (_flashes[i].Age > oldest) { oldest = _flashes[i].Age; slot = i; }
            }
            if (slot < 0) slot = 0;
            _flashes[slot].Active = true;
            _flashes[slot].Pos = pos;
            _flashes[slot].Age = 0f;
            _flashes[slot].Seed = (float)(((_eventSeq + 1) * 0.6180339887) % 1.0) * 6.2831853f;
            EnqueueAudio(pos, ExplosionCue, 1.0f);
        }

        void EnqueueAudio(Vector3D pos, string cue, float gain)
        {
            if (AudioCueCount >= MaxAudioCues)
                return;
            _eventSeq++;
            AudioCues[AudioCueCount].EventId = unchecked(0x4D45000000000000L | (_eventSeq & 0x0000FFFFFFFFFFFFL));
            AudioCues[AudioCueCount].WorldPos = pos;
            AudioCues[AudioCueCount].SoundCue = cue;
            AudioCues[AudioCueCount].BaseGain = gain;
            AudioCueCount++;
        }

        void EmitMeteorOutputs()
        {
            for (int ti = 0; ti < TrackSlots; ti++)
            {
                Track t = _tracks[ti];
                if (!t.Active)
                    continue;

                Vector3D toCam = t.Pos - _camPos;
                double distSq = toCam.LengthSquared();
                if (distSq > (double)MaxVisualRangeM * MaxVisualRangeM)
                    continue;

                float dens = Saturate(t.AirDensity);
                float sizeT = Saturate(t.RadiusM / 6f);
                float rangeT = Saturate(0.55f * dens + 0.45f * sizeT);
                float speed = t.Vel.Length();

                // Turbulent ablation flicker + fragmentation surges
                float ph = t.Phase;
                float tm = (float)(_time % 600.0);
                float flicker = 1f + 0.17f * (float)Math.Sin(tm * 23.0f + ph)
                                   + 0.09f * (float)Math.Sin(tm * 57.0f + ph * 1.7f)
                                   + 0.05f * (float)Math.Sin(tm * 131.0f + ph * 0.6f);
                float s = Math.Max(0f, (float)Math.Sin(tm * 3.1f + ph * 2.3f));
                float s2 = s * s;
                float surge = s2 * s2 * s2;
                flicker += 0.42f * surge;

                if (LightCount < MaxLights)
                {
                    float baseI = Lerp(8.0f, 12.5f, rangeT);
                    float intensity = Clamp(baseI * flicker, DescentIntensityMin, DescentIntensityMax);
                    Lights[LightCount].WorldPos = t.Pos;
                    Lights[LightCount].Range = Lerp(DescentRangeMin, DescentRangeMax, rangeT);
                    Lights[LightCount].Intensity = intensity;
                    Lights[LightCount].Falloff = DescentFalloff;
                    Lights[LightCount].ColorRgb = Vector3.Lerp(LightGold, LightHotGold, Saturate(surge * 2.2f));
                    LightCount++;
                }

                // Plasma head + ablation trail polyline (real history, straight -velDir extension)
                if (SegmentCount + SegmentsPerMeteor > Segments.Length)
                    continue;

                Vector3 back;
                if (speed > 1e-3f)
                    back = -t.Vel / speed;
                else
                    back = -_up;

                float trailT = Saturate(0.5f * Saturate(speed / 500f) + 0.5f * Saturate(t.RadiusM / 8f));
                float trailLen = Lerp(180f, 340f, trailT);
                BuildTrailPath(t, back, trailLen);

                float headW = Clamp(6f + t.RadiusM * 1.6f, 7f, 13f);
                float headB = Lerp(3.0f, 4.5f, rangeT) * (0.93f + 0.07f * flicker);
                for (int j = 0; j < SegmentsPerMeteor; j++)
                {
                    float f = (j + 0.5f) / SegmentsPerMeteor;
                    Vector3D a = _pathPts[j] - _camPos;
                    Vector3D b = _pathPts[j + 1] - _camPos;
                    Vector3 col = f < 0.35f
                        ? Vector3.Lerp(HeadGold, MidOrange, f / 0.35f)
                        : Vector3.Lerp(MidOrange, TailEmber, (f - 0.35f) / 0.65f);
                    float segFlicker = 0.92f + 0.08f * (float)Math.Sin(tm * 41.0f + ph + j * 1.3f);
                    Segments[SegmentCount].StartLocal = new Vector3((float)a.X, (float)a.Y, (float)a.Z);
                    Segments[SegmentCount].EndLocal = new Vector3((float)b.X, (float)b.Y, (float)b.Z);
                    Segments[SegmentCount].Width = headW * (1f - 0.82f * f);
                    Segments[SegmentCount].Brightness = headB * (1f - 0.78f * f) * segFlicker;
                    Segments[SegmentCount].BranchTier = -(1 + (int)Math.Round(f * 6.0));
                    Segments[SegmentCount].Color = col;
                    SegmentCount++;
                }
            }
        }

        /// <summary>Fills _pathPts[0..7]: head, then 7 equal arc-length steps along the position history, extended straight along 'back'.</summary>
        void BuildTrailPath(Track t, Vector3 back, float trailLen)
        {
            Vector3D backD = ToD(back);
            _pathPts[0] = t.Pos;
            Vector3D prev = t.Pos;
            double walked = 0.0;
            int hi = 0;
            for (int j = 1; j <= SegmentsPerMeteor; j++)
            {
                double target = trailLen * j / SegmentsPerMeteor;
                while (true)
                {
                    if (hi >= t.HistCount)
                    {
                        _pathPts[j] = prev + backD * (target - walked);
                        break;
                    }
                    Vector3D next = t.Hist[hi];
                    Vector3D seg = next - prev;
                    double d = seg.Length();
                    if (walked + d >= target)
                    {
                        double u = (target - walked) / Math.Max(d, 1e-6);
                        _pathPts[j] = prev + seg * u;
                        break;
                    }
                    walked += d;
                    prev = next;
                    hi++;
                }
            }
        }

        void EmitFlashOutputs()
        {
            // Basis for radial airburst streaks
            Vector3 e1 = Vector3.Cross(Math.Abs(_up.Y) < 0.92f ? Vector3.Up : Vector3.Right, _up);
            e1.Normalize();
            Vector3 e2 = Vector3.Cross(_up, e1);

            for (int i = 0; i < _flashes.Length; i++)
            {
                if (!_flashes[i].Active)
                    continue;
                float age = _flashes[i].Age;
                Vector3D pos = _flashes[i].Pos;

                float fade = 1f - SmoothStep(0.60f, FlashDurationSec, age);
                float intensity = FlashPeakIntensity * (float)Math.Exp(-age * 4.5f) * fade;
                if (LightCount < MaxLights && intensity > 1e-3f)
                {
                    Lights[LightCount].WorldPos = pos;
                    Lights[LightCount].Range = FlashRange;
                    Lights[LightCount].Intensity = intensity;
                    Lights[LightCount].Falloff = FlashFalloff;
                    Lights[LightCount].ColorRgb = Vector3.Lerp(FlashWhiteGold, FlashAmber, Saturate(age / 0.5f));
                    LightCount++;
                }

                if (age < FlashStreakDurationSec
                    && (pos - _camPos).LengthSquared() < (double)MaxVisualRangeM * MaxVisualRangeM
                    && SegmentCount + StreaksPerFlash <= Segments.Length)
                {
                    float k01 = age / FlashStreakDurationSec;
                    float grow = (float)Math.Sqrt(Saturate(k01 * 1.6f));
                    float life = 1f - k01;
                    for (int k = 0; k < StreaksPerFlash; k++)
                    {
                        float ang = _flashes[i].Seed + k * (6.2831853f / StreaksPerFlash);
                        float lift = 0.15f + 0.45f * (float)(0.5 + 0.5 * Math.Sin(_flashes[i].Seed * 3.1f + k * 2.3f));
                        Vector3 dir = e1 * (float)Math.Cos(ang) + e2 * (float)Math.Sin(ang) + _up * lift;
                        dir.Normalize();
                        float len = 70f + 60f * (float)(0.5 + 0.5 * Math.Sin(_flashes[i].Seed * 7.3f + k * 1.9f));
                        Vector3D a = pos + ToD(dir * 8f) - _camPos;
                        Vector3D b = pos + ToD(dir * (8f + len * grow)) - _camPos;
                        Segments[SegmentCount].StartLocal = new Vector3((float)a.X, (float)a.Y, (float)a.Z);
                        Segments[SegmentCount].EndLocal = new Vector3((float)b.X, (float)b.Y, (float)b.Z);
                        Segments[SegmentCount].Width = 2f + 5f * life;
                        Segments[SegmentCount].Brightness = 4.5f * life;
                        Segments[SegmentCount].BranchTier = -(2 + (k % 3));
                        Segments[SegmentCount].Color = Vector3.Lerp(FlashWhiteGold, MidOrange, k01);
                        SegmentCount++;
                    }
                }
            }
        }

        void SortLightsAndBuildSnapshot()
        {
            for (int i = 0; i < LightCount; i++)
            {
                Vector3D d = Lights[i].WorldPos - _camPos;
                double rr = (double)Lights[i].Range * Lights[i].Range;
                _lightScore[i] = (float)(Lights[i].Intensity / (1.0 + d.LengthSquared() / rr));
            }

            // Insertion sort, descending score (<= 23 entries)
            for (int i = 1; i < LightCount; i++)
            {
                MeteorLightOutput li = Lights[i];
                float sc = _lightScore[i];
                int j = i - 1;
                while (j >= 0 && _lightScore[j] < sc)
                {
                    Lights[j + 1] = Lights[j];
                    _lightScore[j + 1] = _lightScore[j];
                    j--;
                }
                Lights[j + 1] = li;
                _lightScore[j + 1] = sc;
            }

            int n = Math.Min(LightCount, MaxSnapshotLights);
            for (int i = 0; i < n; i++)
            {
                Vector3D rel = Lights[i].WorldPos - _camPos;
                SnapshotLights[i].PosLocal = new Vector3((float)rel.X, (float)rel.Y, (float)rel.Z);
                SnapshotLights[i].Intensity = Lights[i].Intensity * SnapshotLightScale;
                SnapshotLights[i].Color = Lights[i].ColorRgb;
                SnapshotLights[i].Pad = 0f;
            }
            SnapshotLightCount = n;
        }

        static Vector3 SanitizeUp(Vector3 up)
        {
            if (!IsFinite(up) || up.LengthSquared() < 0.25f)
                return Vector3.Up;
            up.Normalize();
            return up;
        }

        static Vector3D ToD(Vector3 v)
        {
            return new Vector3D(v.X, v.Y, v.Z);
        }

        static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }

        static bool IsFinite(Vector3 v)
        {
            return IsFinite(v.X) && IsFinite(v.Y) && IsFinite(v.Z);
        }

        static bool IsFinite(Vector3D v)
        {
            return !double.IsNaN(v.X) && !double.IsInfinity(v.X)
                && !double.IsNaN(v.Y) && !double.IsInfinity(v.Y)
                && !double.IsNaN(v.Z) && !double.IsInfinity(v.Z);
        }

        static float Saturate(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        static float Clamp(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

        static float SmoothStep(float e0, float e1, float x)
        {
            float t = Saturate((x - e0) / (e1 - e0));
            return t * t * (3f - 2f * t);
        }
    }
}
