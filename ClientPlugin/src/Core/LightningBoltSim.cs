using System;
using System.Collections.Generic;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Deterministic forked lightning simulator. Generates fixed 3D asymmetrically
    /// displaced 64-segment main return-stroke channel + 3 recursive tapered dielectric
    /// branch tiers (~184-224 segments per bolt, never re-randomized per tick) and
    /// modulates brightness with primary return stroke, restrike flicker, afterglow,
    /// and realistic branch-before-trunk tiered decay.
    /// </summary>
    public sealed class LightningBoltSim
    {
        public const int MaxActiveBolts = 16;
        public const int MaxActiveLights = 4;
        public const int TrunkSubdivisions = 6; // 2^6 = 64 trunk segments (~22 m each on a 1400 m bolt)
        const int RetiredHistoryCapacity = 64;
        internal const long PreviewStrikePrefix = 0x5257000000000000L;

        struct StoredSegment
        {
            public Vector3 OffsetStart;
            public Vector3 OffsetEnd;
            public float Width;
            public float BrightnessScale;
            public int BranchTier; // 0 = main trunk, 1 = primary fork, 2 = secondary sub-fork, 3 = tertiary hairline
            public float LeaderStartFrac; // [0..1], 0 = cloud top, 1 = ground touchdown
            public float LeaderEndFrac;   // [0..1]
        }

        struct ActiveBolt
        {
            public long Key;
            public int CreationTick;
            public Vector3D OriginWorld;
            public Vector3 LightOffsetLocal;
            public Vector3 Color;
            public float AgeSec;
            public float LeaderDurationSec;
            public float LifetimeSec;
            public float RestrikeStrength;
            public List<StoredSegment> Geometry;
        }

        struct RetiredKey
        {
            public long Key;
            public int CreationTick;
        }

        struct LightCandidate
        {
            public LightningLightData Data;
            public float Score;
        }

        readonly List<ActiveBolt> _bolts = new List<ActiveBolt>(MaxActiveBolts);
        // Geometry is exclusively sim-thread owned; only value-type segments escape in snapshots.
        readonly Stack<List<StoredSegment>> _retiredGeometry = new Stack<List<StoredSegment>>(MaxActiveBolts);
        readonly Vector3[] _trunk = new Vector3[(1 << TrunkSubdivisions) + 1];
        readonly Vector3[] _primary = new Vector3[9];
        readonly Vector3[] _secondary = new Vector3[5];
        readonly Vector3[] _tertiary = new Vector3[3];
        readonly List<LightningSegment> _segments = new List<LightningSegment>(2048);
        readonly List<LightningLightData> _activeLights = new List<LightningLightData>(MaxActiveLights);
        readonly List<LightCandidate> _lightCandidates = new List<LightCandidate>(MaxActiveBolts);
        readonly RetiredKey[] _retired = new RetiredKey[RetiredHistoryCapacity];
        int _retiredCursor;

        public IReadOnlyList<LightningSegment> Segments { get { return _segments; } }
        public IReadOnlyList<LightningLightData> ActiveLights { get { return _activeLights; } }
        public int ActiveBoltCount { get { return _bolts.Count; } }
        public float MaxFlashIntensity { get; private set; }
        public LightningBoltSim()
        {
            // Pre-warm 4 reusable List<StoredSegment>(256) so first AUTO storm bolts allocate 0 B.
            // Stack reuses them on Clear() / retire for steady-state zero-alloc.
            for (int i = 0; i < 4; i++)
                _retiredGeometry.Push(new List<StoredSegment>(256));
        }

        public void Clear()
        {
            for (int i = 0; i < _bolts.Count; i++)
                _retiredGeometry.Push(_bolts[i].Geometry);
            _bolts.Clear();
            _segments.Clear();
            _activeLights.Clear();
            _lightCandidates.Clear();
            Array.Clear(_retired, 0, _retired.Length);
            _retiredCursor = 0;
            MaxFlashIntensity = 0f;
        }

        /// <summary>
        /// Zero-alloc check whether a strike input represents a brand-new, non-preview (vanilla/mod) lightning strike
        /// not already tracked as active or recently retired. Uses the exact upper-32-bit prefix check so arbitrary
        /// 64-bit StrikeIds sharing individual bits with PreviewStrikePrefix are never falsely classified as previews.
        /// </summary>
        internal bool IsUnseenNonPreviewStrike(ActiveStrikeInput s)
        {
            if (!IsFiniteVec3D(s.Position))
                return false;
            if ((s.StrikeId & unchecked((long)0xFFFFFFFF00000000UL)) == PreviewStrikePrefix)
                return false;
            long key = ResolveKey(s);
            return !ContainsBolt(key, s.CreationTick) && !IsRetired(key, s.CreationTick);
        }

        public void Update(double dtSeconds, IReadOnlyList<ActiveStrikeInput> strikes, Vector3D cameraPos, Vector3 planetUp)
        {
            Update(dtSeconds, strikes, cameraPos, planetUp, Vector3D.Zero, 0f, 0f, false);
        }

        public void Update(
            double dtSeconds,
            IReadOnlyList<ActiveStrikeInput> strikes,
            Vector3D cameraPos,
            Vector3 planetUp,
            Vector3D cloudPlanetCenter,
            float cloudBaseRadius,
            float cloudTopRadius,
            bool hasCloudDeck,
            float previewIntensity = 1f)
        {
            float dt = (double.IsNaN(dtSeconds) || double.IsInfinity(dtSeconds) || dtSeconds <= 0.0)
                ? 0f
                : (float)Math.Min(dtSeconds, 10.0);

            Vector3 safeUp = SanitizeUp(planetUp);

            // Advance existing bolts & retire expired ones
            for (int i = _bolts.Count - 1; i >= 0; i--)
            {
                ActiveBolt b = _bolts[i];
                b.AgeSec += dt;
                if (b.AgeSec >= b.LifetimeSec)
                {
                    RecordRetired(b.Key, b.CreationTick);
                    _retiredGeometry.Push(b.Geometry);
                    _bolts.RemoveAt(i);
                }
                else
                {
                    _bolts[i] = b;
                }
            }

            // Spawn any newly observed strikes
            if (strikes != null)
            {
                for (int i = 0; i < strikes.Count; i++)
                {
                    if (_bolts.Count >= MaxActiveBolts)
                        break;

                    ActiveStrikeInput s = strikes[i];
                    if (!IsFiniteVec3D(s.Position))
                        continue;

                    long key = ResolveKey(s);
                    if (ContainsBolt(key, s.CreationTick) || IsRetired(key, s.CreationTick))
                        continue;

                    // Keep every lightning origin strictly INSIDE the storm cloud belly (NEVER poking out above the cloud top!)
                    ActiveStrikeInput clamped = ClampStrikeToCloudDeck(s, cloudPlanetCenter, cloudBaseRadius, cloudTopRadius, hasCloudDeck);
                    _bolts.Add(BuildBolt(key, clamped, safeUp));
                }
            }

            // Rebuild output segment list and top-4 light list relative to current cameraPos
            _segments.Clear();
            _activeLights.Clear();
            _lightCandidates.Clear();
            MaxFlashIntensity = 0f;

            Vector3D safeCam = IsFiniteVec3D(cameraPos) ? cameraPos : Vector3D.Zero;
            for (int i = 0; i < _bolts.Count; i++)
            {
                ActiveBolt b = _bolts[i];
                if (b.AgeSec < 0f || b.AgeSec >= b.LifetimeSec)
                    continue;
                float brightness = (b.Key & unchecked((long)0xFFFFFFFF00000000UL)) == PreviewStrikePrefix
                    ? previewIntensity : 1f;
                if (brightness <= 0f)
                    continue;

                Vector3 originLocal = (Vector3)(b.OriginWorld - safeCam);
                float ld = Math.Max(b.LeaderDurationSec, 0.05f);
                Vector3 phaseColor;
                float lightIntensity;

                if (b.AgeSec < ld)
                {
                    // Phase 1: Stepped Leader Propagation racing & branching downward from cloud to ground
                    float u = Clamp(b.AgeSec / ld, 0f, 1f);
                    float leaderHead = Math.Max(0.05f, u * (0.45f + 0.55f * u));
                    phaseColor = BlendPhaseColor(b.Color, new Vector3(0.66f, 0.80f, 1.0f));
                    lightIntensity = 0.15f + 0.15f * u;

                    for (int k = 0; k < b.Geometry.Count; k++)
                    {
                        StoredSegment seg = b.Geometry[k];
                        if (seg.LeaderStartFrac >= leaderHead)
                            continue;

                        Vector3 endOff = seg.OffsetEnd;
                        float segB;
                        if (seg.LeaderEndFrac > leaderHead)
                        {
                            // Smoothly clip the active growing tip and boost leader-tip ionization glow
                            float span = Math.Max(seg.LeaderEndFrac - seg.LeaderStartFrac, 1e-4f);
                            float partialT = Clamp((leaderHead - seg.LeaderStartFrac) / span, 0.05f, 1.0f);
                            endOff = Vector3.Lerp(seg.OffsetStart, seg.OffsetEnd, partialT);
                            segB = 0.80f * seg.BrightnessScale;
                        }
                        else
                        {
                            float behind = Math.Max(0f, leaderHead - seg.LeaderEndFrac);
                            float headGlow = (float)Math.Exp(-behind * 6.0f);
                            segB = Lerp(0.30f, 0.44f, headGlow) * seg.BrightnessScale;
                        }

                        _segments.Add(new LightningSegment
                        {
                            StartLocal = originLocal + seg.OffsetStart,
                            EndLocal = originLocal + endOff,
                            Width = seg.Width,
                            Brightness = segB * brightness,
                            BranchTier = seg.BranchTier,
                            Color = phaseColor,
                        });
                    }
                }
                else if (b.AgeSec < ld + 0.09f)
                {
                    // Phase 2: Explosive Return Stroke sweeping upward from ground (1.0) to cloud (0.0) over 0.032 s
                    float tPost = b.AgeSec - ld;
                    float returnWavePos = 1.0f - Clamp(tPost / 0.032f, 0f, 1f);
                    float strokeDecay = 1.0f - 0.25f * Smoothstep(0.035f, 0.09f, tPost);
                    phaseColor = BlendPhaseColor(b.Color, new Vector3(0.74f, 0.90f, 1.0f));
                    float waveProgress = 1.0f - returnWavePos;
                    lightIntensity = Lerp(0.65f, 1.0f, Smoothstep(0f, 0.30f, waveProgress)) * strokeDecay;

                    for (int k = 0; k < b.Geometry.Count; k++)
                    {
                        StoredSegment seg = b.Geometry[k];
                        bool hitByWave = seg.LeaderEndFrac >= returnWavePos;
                        float tierPeak = seg.BranchTier == 0
                            ? 1.25f
                            : (seg.BranchTier == 1 ? 0.85f : (seg.BranchTier == 2 ? 0.55f : 0.35f));
                        float segB = (hitByWave ? (tierPeak * strokeDecay) : 0.38f) * seg.BrightnessScale;

                        _segments.Add(new LightningSegment
                        {
                            StartLocal = originLocal + seg.OffsetStart,
                            EndLocal = originLocal + seg.OffsetEnd,
                            Width = seg.Width,
                            Brightness = segB * brightness,
                            BranchTier = seg.BranchTier,
                            Color = phaseColor,
                        });
                    }
                }
                else
                {
                    // Phase 3: Dart-Leader Restrike Flickers & Cooling Afterglow (branches cool & vanish before trunk)
                    float tPost = b.AgeSec - ld;
                    float postLife = Math.Max(b.LifetimeSec - ld, 0.20f);
                    float restrikePeak;
                    float trunkFlicker = ComputePostReturnFlicker(tPost, postLife, b.RestrikeStrength, out restrikePeak);
                    if (trunkFlicker <= 1e-4f)
                        continue;

                    float t1Env = 1.0f - Smoothstep(0.14f, 0.34f, tPost);
                    float t2Env = 1.0f - Smoothstep(0.11f, 0.24f, tPost);
                    float t3Env = 1.0f - Smoothstep(0.09f, 0.16f, tPost);

                    float tier0B = trunkFlicker;
                    float tier1B = trunkFlicker * 0.68f * t1Env;
                    float tier2B = trunkFlicker * 0.44f * t2Env;
                    float tier3B = trunkFlicker * 0.28f * t3Env;

                    float hotFrac = Clamp(restrikePeak, 0f, 1f);
                    Vector3 coolToHot = Vector3.Lerp(new Vector3(0.54f, 0.72f, 1.0f), new Vector3(0.74f, 0.90f, 1.0f), hotFrac);
                    phaseColor = BlendPhaseColor(b.Color, coolToHot);
                    lightIntensity = Clamp(trunkFlicker, 0f, 1.0f);

                    for (int k = 0; k < b.Geometry.Count; k++)
                    {
                        StoredSegment seg = b.Geometry[k];
                        float tierB = seg.BranchTier == 0
                            ? tier0B
                            : (seg.BranchTier == 1 ? tier1B : (seg.BranchTier == 2 ? tier2B : tier3B));
                        float segB = tierB * seg.BrightnessScale;
                        if (segB <= 1e-4f)
                            continue;

                        _segments.Add(new LightningSegment
                        {
                            StartLocal = originLocal + seg.OffsetStart,
                            EndLocal = originLocal + seg.OffsetEnd,
                            Width = seg.Width,
                            Brightness = segB * brightness,
                            BranchTier = seg.BranchTier,
                            Color = phaseColor,
                        });
                    }
                }
                lightIntensity *= brightness;

                Vector3 lightPos = originLocal + b.LightOffsetLocal;
                float distSq = lightPos.LengthSquared();
                float score = lightIntensity / (1.0f + distSq * 1e-6f);
                _lightCandidates.Add(new LightCandidate
                {
                    Data = new LightningLightData
                    {
                        PosLocal = lightPos,
                        Intensity = lightIntensity,
                        Color = phaseColor,
                        Pad = 0f,
                    },
                    Score = score,
                });
            }

            // Pick top MaxActiveLights (4) without LINQ allocations
            if (_lightCandidates.Count > 1)
            {
                _lightCandidates.Sort((a, b) => b.Score.CompareTo(a.Score));
            }

            int lightCount = Math.Min(_lightCandidates.Count, MaxActiveLights);
            for (int i = 0; i < lightCount; i++)
            {
                LightningLightData ld = _lightCandidates[i].Data;
                _activeLights.Add(ld);

                // Distance-attenuate camera-ambient globalFlash (ws_sunFlash.w) so distant/off-horizon
                // thunderstorms (8-35 km away) illuminate ONLY their own storm cloud via LightningLightsPosInt[0..3]
                // and NEVER flash clear overhead clouds across the player's sky at dusk/night!
                float distToCam = (float)Math.Sqrt(Math.Max(0f, ld.PosLocal.LengthSquared()));
                float camFlashAtten = (1.0f / (1.0f + (distToCam * distToCam) / (1800.0f * 1800.0f)))
                    * (1.0f - Smoothstep(3200.0f, 6500.0f, distToCam));
                float localFlash = ld.Intensity * camFlashAtten;
                if (localFlash > MaxFlashIntensity)
                    MaxFlashIntensity = localFlash;
            }
        }

        bool ContainsBolt(long key, int creationTick)
        {
            for (int i = 0; i < _bolts.Count; i++)
            {
                if (_bolts[i].Key == key && _bolts[i].CreationTick == creationTick)
                    return true;
            }
            return false;
        }

        bool IsRetired(long key, int creationTick)
        {
            for (int i = 0; i < _retired.Length; i++)
            {
                if (_retired[i].Key == key && _retired[i].CreationTick == creationTick && (key != 0 || creationTick != 0))
                    return true;
            }
            return false;
        }

        void RecordRetired(long key, int creationTick)
        {
            _retired[_retiredCursor] = new RetiredKey { Key = key, CreationTick = creationTick };
            _retiredCursor = (_retiredCursor + 1) % _retired.Length;
        }

        static long ResolveKey(ActiveStrikeInput s)
        {
            if (s.StrikeId != 0)
                return s.StrikeId;

            unchecked
            {
                long px = (long)Math.Round(s.Position.X * 100.0);
                long py = (long)Math.Round(s.Position.Y * 100.0);
                long pz = (long)Math.Round(s.Position.Z * 100.0);
                long h = px * 73856093L ^ py * 19349663L ^ pz * 83492791L;
                return h == 0 ? 1L : h;
            }
        }

        static uint ComputeSeed(ActiveStrikeInput s)
        {
            unchecked
            {
                long px = (long)Math.Round(s.Position.X * 100.0);
                long py = (long)Math.Round(s.Position.Y * 100.0);
                long pz = (long)Math.Round(s.Position.Z * 100.0);
                ulong posHash = (ulong)(px * 73856093L ^ py * 19349663L ^ pz * 83492791L);
                uint h32 = (uint)(posHash ^ (posHash >> 32));
                uint seed = h32 ^ (uint)s.CreationTick ^ (uint)(s.StrikeId ^ (s.StrikeId >> 32));
                return seed == 0u ? 0x9E3779B9u : seed;
            }
        }

        /// <summary>
        /// Clamps a strike's bolt length so its origin strictly sits inside the lower-middle belly
        /// of the volumetric storm cloud deck (rBase + 22%..48% of shell thickness) and NEVER pokes
        /// out into clear air above the cloud top.
        /// </summary>
        public static ActiveStrikeInput ClampStrikeToCloudDeck(
            ActiveStrikeInput s,
            Vector3D cloudPlanetCenter,
            float cloudBaseRadius,
            float cloudTopRadius,
            bool hasCloudDeck)
        {
            if (!hasCloudDeck || !IsFiniteVec3D(cloudPlanetCenter) || cloudBaseRadius <= 100f || cloudTopRadius <= cloudBaseRadius + 100f)
                return s;

            double strikeDist = (s.Position - cloudPlanetCenter).Length();
            if (double.IsNaN(strikeDist) || double.IsInfinity(strikeDist) || strikeDist < 100.0)
                return s;

            float deckThick = cloudTopRadius - cloudBaseRadius;
            // Anchor bolt top inside the dark storm-cloud charge center (28% up from base, never exceeding 55% of cloud thickness!)
            double targetBellyR = (double)cloudBaseRadius + (double)deckThick * 0.28;
            double maxCloudCeilR = (double)cloudBaseRadius + (double)deckThick * 0.55;

            double maxAllowedLen = maxCloudCeilR - strikeDist;
            double targetLen = targetBellyR - strikeDist;

            if (maxAllowedLen < 120.0)
                maxAllowedLen = 120.0;
            if (targetLen < 140.0)
                targetLen = Math.Min(maxAllowedLen, 140.0);

            float rawLen = SanitizeRange(s.BoltLength, 50f, 15000f, (float)targetLen);
            // Pull excessively tall vanilla SE bolts (2500..4000m) down into the cloud belly, and ensure short bolts reach the cloud base!
            float clampedLen = rawLen > (float)maxAllowedLen
                ? (float)targetLen
                : Math.Max(rawLen, (float)Math.Min(targetLen, maxAllowedLen));

            s.BoltLength = Clamp(clampedLen, 120f, (float)maxAllowedLen);
            // Keep top lateral offset modest so upper trunk stays well inside the storm cell
            if (s.BoltRadius > 45f || s.BoltRadius <= 0f)
                s.BoltRadius = 24f;
            return s;
        }

        ActiveBolt BuildBolt(long key, ActiveStrikeInput s, Vector3 up)
        {
            uint rng = ComputeSeed(s);

            float boltLength = SanitizeRange(s.BoltLength, 50f, 15000f, 2500f);
            float variation = SanitizeRange(s.BoltVariation, 1f, 1000f, 80f);
            float radius = SanitizeRange(s.BoltRadius, 0f, 500f, 35f);

            BuildTangentBasis(up, out Vector3 t1, out Vector3 t2);

            float topAngle = NextFloat(ref rng) * 6.2831853f;
            float topMag = (0.3f + 0.7f * NextFloat(ref rng)) * radius;
            Vector3 pBottom = Vector3.Zero;
            Vector3 pTop = up * boltLength + (t1 * (float)Math.Cos(topAngle) + t2 * (float)Math.Sin(topAngle)) * topMag;

            // 64-segment asymmetrically displaced main return-stroke channel (65 vertices)
            int trunkSegCount = 1 << TrunkSubdivisions;
            var trunk = _trunk;
            trunk[0] = pBottom;
            trunk[trunk.Length - 1] = pTop;
            float trunkDisp = Math.Min(variation * 1.45f, boltLength * 0.18f);
            SubdivideLine(trunk, 0, trunk.Length - 1, trunkDisp, t1, t2, ref rng);

            // Physical ribbon width carries BOTH the wide atmospheric glow halo AND the razor-thin inner core (~6% of quad)
            // Orient trunk segments top-to-bottom (cloud = 0.0 -> ground = 1.0) so stepped leader propagates cleanly downward.
            float baseHaloWidth = Clamp(boltLength * 0.0085f, 8.0f, 18.0f);
            int maxSegments = trunkSegCount + 8 * (8 + 2 * (4 + 2));
            var segs = _retiredGeometry.Count > 0 ? _retiredGeometry.Pop() : new List<StoredSegment>(maxSegments);
            segs.Clear();
            for (int idx = 0; idx < trunkSegCount; idx++)
            {
                int lowerVertex = trunkSegCount - 1 - idx;
                int upperVertex = lowerVertex + 1;
                float heightFrac = lowerVertex / (float)trunkSegCount;
                float groundFlare = 0.22f * (1.0f - Smoothstep(0.0f, 0.06f, heightFrac));
                float cloudFlare = 0.50f * Smoothstep(0.84f, 1.0f, heightFrac);
                float cloudGlowBoost = 0.15f * Smoothstep(0.86f, 1.0f, heightFrac);

                float leaderStart = idx / (float)trunkSegCount;
                float leaderEnd = (idx + 1) / (float)trunkSegCount;

                segs.Add(new StoredSegment
                {
                    OffsetStart = trunk[upperVertex],
                    OffsetEnd = trunk[lowerVertex],
                    Width = baseHaloWidth * (1.0f - 0.14f * heightFrac + groundFlare + cloudFlare),
                    BrightnessScale = 1.0f + cloudGlowBoost,
                    BranchTier = 0,
                    LeaderStartFrac = leaderStart,
                    LeaderEndFrac = leaderEnd,
                });
            }

            // 3-Tier Hierarchical Dielectric Branching (~160-224 total segments per bolt)
            // Tier 1 — Primary Forks (6-8 branches, 8 segments each) along 15%..85% of trunk height
            int primaryCount = 6 + (int)(NextUInt(ref rng) % 3u);
            float baseAz = NextFloat(ref rng) * 6.2831853f;
            const float DegToRad = 3.14159265f / 180.0f;

            for (int b = 0; b < primaryCount; b++)
            {
                float slotFrac = (b + 0.18f + 0.64f * NextFloat(ref rng)) / primaryCount;
                float heightFrac = 0.15f + 0.70f * slotFrac;
                int nodeIdx = (int)Math.Round(heightFrac * trunkSegCount);
                if (nodeIdx < 4) nodeIdx = 4;
                if (nodeIdx > trunkSegCount - 4) nodeIdx = trunkSegCount - 4;

                Vector3 root = trunk[nodeIdx];
                float rootHeight = Math.Max(Vector3.Dot(root, up), boltLength * 0.12f);
                float parentLeaderFrac = (trunkSegCount - nodeIdx) / (float)trunkSegCount;

                // Golden-angle azimuth progression + organic jitter so forks fan out naturally from every camera angle
                float az = baseAz + b * 2.3999632f + NextSigned(ref rng) * 0.55f;
                Vector3 lateral = t1 * (float)Math.Cos(az) + t2 * (float)Math.Sin(az);
                float theta = (25.0f + 30.0f * NextFloat(ref rng)) * DegToRad; // acute 25..55 deg from -up
                float cosT = (float)Math.Cos(theta);
                float sinT = (float)Math.Sin(theta);
                Vector3 branchDir = -up * cosT + lateral * sinT;

                float branchLen = boltLength * (0.12f + 0.26f * NextFloat(ref rng)); // 12%..38% of boltLength
                float maxSafeDown = (rootHeight * 0.94f) / Math.Max(cosT, 0.25f);
                if (branchLen > maxSafeDown)
                    branchLen = Math.Max(boltLength * 0.10f, maxSafeDown);

                var lvl1 = _primary;
                lvl1[0] = root;
                lvl1[8] = root + branchDir * branchLen;
                float lvl1Disp = Math.Min(branchLen * 0.14f, variation * 0.55f);
                SubdivideLine(lvl1, 0, 8, lvl1Disp, t1, t2, ref rng);

                float tier1Span = 0.16f + 0.12f * NextFloat(ref rng); // 0.16..0.28
                float tier1MaxEnd = Math.Min(parentLeaderFrac + tier1Span, 0.992f);
                float tier1EffSpan = Math.Max(tier1MaxEnd - parentLeaderFrac, 0.02f);
                float tier1BaseW = baseHaloWidth * 0.55f;

                for (int i = 0; i < 8; i++)
                {
                    float segFrac = i / 7.0f;
                    segs.Add(new StoredSegment
                    {
                        OffsetStart = lvl1[i],
                        OffsetEnd = lvl1[i + 1],
                        Width = Lerp(tier1BaseW, tier1BaseW * 0.22f, segFrac),
                        BrightnessScale = 0.85f - 0.28f * segFrac,
                        BranchTier = 1,
                        LeaderStartFrac = parentLeaderFrac + tier1EffSpan * (i / 8.0f),
                        LeaderEndFrac = parentLeaderFrac + tier1EffSpan * ((i + 1) / 8.0f),
                    });
                }

                // Tier 2 — Secondary Sub-Forks (2 per primary branch, 4 segments each)
                int secNodeA = 2 + (int)(NextUInt(ref rng) & 1u); // node 2 or 3
                int secNodeB = 5 + (int)(NextUInt(ref rng) & 1u); // node 5 or 6
                for (int sIdx = 0; sIdx < 2; sIdx++)
                {
                    int parentNode = sIdx == 0 ? secNodeA : secNodeB;
                    Vector3 secRoot = lvl1[parentNode];
                    float secAttachFrac = parentLeaderFrac + tier1EffSpan * (parentNode / 8.0f);
                    float secSign = (sIdx == 0 ? 1.0f : -1.0f) * (NextFloat(ref rng) > 0.2f ? 1.0f : -1.0f);
                    float secAz = az + secSign * (0.45f + 0.65f * NextFloat(ref rng));
                    Vector3 secLat = t1 * (float)Math.Cos(secAz) + t2 * (float)Math.Sin(secAz);
                    float secTheta = (20.0f + 30.0f * NextFloat(ref rng)) * DegToRad; // acute 20..50 deg from -up
                    Vector3 secDir = -up * (float)Math.Cos(secTheta) + secLat * (float)Math.Sin(secTheta);
                    float secLen = branchLen * (0.32f + 0.24f * NextFloat(ref rng));

                    var lvl2 = _secondary;
                    lvl2[0] = secRoot;
                    lvl2[4] = secRoot + secDir * secLen;
                    SubdivideLine(lvl2, 0, 4, secLen * 0.15f, t1, t2, ref rng);

                    float tier2Span = 0.09f + 0.07f * NextFloat(ref rng); // 0.09..0.16
                    float tier2MaxEnd = Math.Min(secAttachFrac + tier2Span, 0.996f);
                    float tier2EffSpan = Math.Max(tier2MaxEnd - secAttachFrac, 0.015f);
                    float tier2BaseW = baseHaloWidth * 0.28f;

                    for (int i = 0; i < 4; i++)
                    {
                        float segFrac = i / 3.0f;
                        segs.Add(new StoredSegment
                        {
                            OffsetStart = lvl2[i],
                            OffsetEnd = lvl2[i + 1],
                            Width = Lerp(tier2BaseW, tier2BaseW * 0.22f, segFrac),
                            BrightnessScale = 0.68f - 0.24f * segFrac,
                            BranchTier = 2,
                            LeaderStartFrac = secAttachFrac + tier2EffSpan * (i / 4.0f),
                            LeaderEndFrac = secAttachFrac + tier2EffSpan * ((i + 1) / 4.0f),
                        });
                    }

                    // Tier 3 — Tertiary Hairline Leaders (1 per secondary branch, 2 segments each)
                    Vector3 tertRoot = lvl2[2];
                    float tertAttachFrac = secAttachFrac + tier2EffSpan * 0.5f;
                    float tertAz = secAz + (NextFloat(ref rng) > 0.5f ? 1.0f : -1.0f) * (0.50f + 0.70f * NextFloat(ref rng));
                    Vector3 tertLat = t1 * (float)Math.Cos(tertAz) + t2 * (float)Math.Sin(tertAz);
                    float tertTheta = (20.0f + 32.0f * NextFloat(ref rng)) * DegToRad;
                    Vector3 tertDir = -up * (float)Math.Cos(tertTheta) + tertLat * (float)Math.Sin(tertTheta);
                    float tertLen = secLen * (0.38f + 0.26f * NextFloat(ref rng));

                    var lvl3 = _tertiary;
                    lvl3[0] = tertRoot;
                    lvl3[2] = tertRoot + tertDir * tertLen;
                    SubdivideLine(lvl3, 0, 2, tertLen * 0.16f, t1, t2, ref rng);

                    float tier3Span = 0.04f + 0.05f * NextFloat(ref rng); // 0.04..0.09
                    float tier3MaxEnd = Math.Min(tertAttachFrac + tier3Span, 0.999f);
                    float tier3EffSpan = Math.Max(tier3MaxEnd - tertAttachFrac, 0.01f);
                    float tier3BaseW = baseHaloWidth * 0.14f;

                    for (int i = 0; i < 2; i++)
                    {
                        float segFrac = i / 1.0f;
                        segs.Add(new StoredSegment
                        {
                            OffsetStart = lvl3[i],
                            OffsetEnd = lvl3[i + 1],
                            Width = Lerp(tier3BaseW, tier3BaseW * 0.22f, segFrac),
                            BrightnessScale = 0.54f - 0.20f * segFrac,
                            BranchTier = 3,
                            LeaderStartFrac = tertAttachFrac + tier3EffSpan * (i / 2.0f),
                            LeaderEndFrac = tertAttachFrac + tier3EffSpan * ((i + 1) / 2.0f),
                        });
                    }
                }
            }

            // Stepped leader duration 0.11..0.15 s, full bolt lifetime 0.68..0.84 s
            float leaderDuration = 0.11f + NextFloat(ref rng) * 0.04f;
            float lifetime = 0.68f + NextFloat(ref rng) * 0.16f;
            float restrike = 0.72f + NextFloat(ref rng) * 0.16f;

            return new ActiveBolt
            {
                Key = key,
                CreationTick = s.CreationTick,
                OriginWorld = s.Position,
                LightOffsetLocal = trunk[trunk.Length / 3], // ~33% up the trunk so ground fog + storm clouds catch the flash
                Color = NormalizeColor(s.Color),
                AgeSec = 0f,
                LeaderDurationSec = leaderDuration,
                LifetimeSec = lifetime,
                RestrikeStrength = restrike,
                Geometry = segs,
            };
        }

        static void SubdivideLine(Vector3[] pts, int i0, int i1, float dispScale, Vector3 t1, Vector3 t2, ref uint rng)
        {
            int span = i1 - i0;
            if (span <= 1) return;
            int mid = (i0 + i1) >> 1;

            // Asymmetric dielectric split + occasional sharp step-leader kink
            float splitT = 0.42f + 0.16f * NextFloat(ref rng);
            Vector3 avg = Vector3.Lerp(pts[i0], pts[i1], splitT);
            float kinkBoost = (span <= 16 && NextFloat(ref rng) < 0.18f)
                ? (1.45f + 0.45f * NextFloat(ref rng))
                : 1.0f;

            float r1 = NextSigned(ref rng);
            float r2 = NextSigned(ref rng);
            pts[mid] = avg + (t1 * r1 + t2 * r2) * (dispScale * kinkBoost);

            // Hurst-style ~0.58 persistence keeps crisp organic kinks down to fine segments
            float childScale = dispScale * 0.58f;
            SubdivideLine(pts, i0, mid, childScale, t1, t2, ref rng);
            SubdivideLine(pts, mid, i1, childScale, t1, t2, ref rng);
        }

        static float ComputePostReturnFlicker(float tPost, float postLife, float restrikeStrength, out float restrikePeak)
        {
            restrikePeak = 0f;
            if (tPost < 0f || postLife <= 1e-4f || tPost >= postLife)
                return 0f;

            float tail = 0.75f * (float)Math.Exp(-Math.Max(0f, tPost - 0.09f) / 0.055f);

            float d1 = (tPost - 0.15f) / 0.022f;
            float r1 = restrikeStrength * 1.05f * (float)Math.Exp(-d1 * d1);

            float d2 = (tPost - 0.29f) / 0.024f;
            float r2 = restrikeStrength * 0.68f * (float)Math.Exp(-d2 * d2);

            restrikePeak = Math.Max(r1, r2);
            float afterglow = 0.22f * (float)Math.Exp(-Math.Max(0f, tPost - 0.09f) * 3.8f);
            float fadeOut = 1.0f - Smoothstep(postLife * 0.78f, postLife, tPost);

            return (Math.Max(tail, restrikePeak) + afterglow) * fadeOut;
        }

        static Vector3 BlendPhaseColor(Vector3 boltBaseColor, Vector3 phaseColor)
        {
            Vector3 tinted = new Vector3(
                Clamp(boltBaseColor.X * phaseColor.X * 1.15f, 0f, 1f),
                Clamp(boltBaseColor.Y * phaseColor.Y * 1.15f, 0f, 1f),
                Clamp(boltBaseColor.Z * phaseColor.Z * 1.15f, 0f, 1f));
            return Vector3.Lerp(phaseColor, tinted, 0.30f);
        }

        static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

        public static float ComputeTierBrightness(float trunkFlicker, float ageSec, float lifetimeSec, int branchTier)
        {
            if (trunkFlicker <= 0f || ageSec < 0f || lifetimeSec <= 1e-4f || ageSec >= lifetimeSec)
                return 0f;
            if (branchTier <= 0)
                return trunkFlicker;

            float clamped = Clamp(trunkFlicker, 0f, 1.5f);
            if (branchTier == 1)
            {
                // Primary forks survive the first restrike then dim faster than the hot main channel after 0.18 s
                float tailFade = 1.0f - 0.78f * Smoothstep(0.18f, lifetimeSec * 0.85f, ageSec);
                return (float)Math.Pow(clamped, 1.25f) * tailFade;
            }
            if (branchTier == 2)
            {
                // Secondary sub-forks flash vividly during initial breakdown (0..0.16 s) and vanish before trunk afterglow
                float env = 1.0f - Smoothstep(0.07f, 0.17f, ageSec);
                return (float)Math.Pow(clamped, 1.45f) * env;
            }

            // Tertiary hairline twigs crackle briefly at breakdown onset (0..0.14 s) then vanish first
            float twigEnv = 1.0f - Smoothstep(0.04f, 0.14f, ageSec);
            return (float)Math.Pow(clamped, 1.65f) * twigEnv;
        }

        public static float ComputeFlickerBrightness(float ageSec, float lifetimeSec, float restrikeStrength)
        {
            if (ageSec < 0f || lifetimeSec <= 1e-4f || ageSec >= lifetimeSec)
                return 0f;

            float primary = (float)Math.Exp(-ageSec / 0.035f);

            float d2 = (ageSec - 0.125f) / 0.022f;
            float secondary = restrikeStrength * (float)Math.Exp(-d2 * d2);

            float d3 = (ageSec - 0.215f) / 0.020f;
            float tertiary = (restrikeStrength * 0.48f) * (float)Math.Exp(-d3 * d3);

            float afterglowRamp = Smoothstep(0.0f, 0.025f, ageSec);
            float afterglow = 0.18f * afterglowRamp * (float)Math.Exp(-ageSec * 4.5f);
            float fadeOut = 1.0f - Smoothstep(lifetimeSec * 0.82f, lifetimeSec, ageSec);

            return (Math.Max(primary, Math.Max(secondary, tertiary)) + afterglow) * fadeOut;
        }

        static Vector3 NormalizeColor(Vector3 raw)
        {
            if (!IsFiniteVec3(raw))
                return new Vector3(0.85f, 0.92f, 1.0f);

            float r = Math.Max(0f, raw.X);
            float g = Math.Max(0f, raw.Y);
            float b = Math.Max(0f, raw.Z);
            float maxC = Math.Max(r, Math.Max(g, b));
            if (maxC < 1e-4f)
                return new Vector3(0.85f, 0.92f, 1.0f);

            // SE WeatherEffects.sbc uses HDR color values around (85, 90, 100); normalize into [0..1]
            if (maxC > 1.5f)
            {
                r /= maxC;
                g /= maxC;
                b /= maxC;
            }
            return new Vector3(r, g, b);
        }

        static Vector3 SanitizeUp(Vector3 up)
        {
            if (!IsFiniteVec3(up) || up.LengthSquared() < 0.25f)
                return Vector3.Up;
            return Vector3.Normalize(up);
        }

        static void BuildTangentBasis(Vector3 up, out Vector3 t1, out Vector3 t2)
        {
            Vector3 refAxis = Math.Abs(up.Y) < 0.92f ? Vector3.Up : Vector3.Right;
            t1 = Vector3.Cross(refAxis, up);
            if (t1.LengthSquared() < 1e-6f)
                t1 = Vector3.Right;
            else
                t1.Normalize();
            t2 = Vector3.Normalize(Vector3.Cross(up, t1));
        }

        static uint NextUInt(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return state;
        }

        static float NextFloat(ref uint state)
        {
            return (NextUInt(ref state) & 0x00FFFFFFu) / 16777216.0f;
        }

        static float NextSigned(ref uint state)
        {
            return NextFloat(ref state) * 2.0f - 1.0f;
        }

        static float Smoothstep(float edge0, float edge1, float x)
        {
            float t = (x - edge0) / (edge1 - edge0);
            if (t < 0f) return 0f;
            if (t > 1f) return 1f;
            return t * t * (3f - 2f * t);
        }

        static float SanitizeRange(float v, float lo, float hi, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v <= lo)
                return fallback;
            return v > hi ? hi : v;
        }

        static float Clamp(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        static bool IsFiniteVec3(Vector3 v)
        {
            return !float.IsNaN(v.X) && !float.IsInfinity(v.X)
                && !float.IsNaN(v.Y) && !float.IsInfinity(v.Y)
                && !float.IsNaN(v.Z) && !float.IsInfinity(v.Z);
        }

        static bool IsFiniteVec3D(Vector3D v)
        {
            return !double.IsNaN(v.X) && !double.IsInfinity(v.X)
                && !double.IsNaN(v.Y) && !double.IsInfinity(v.Y)
                && !double.IsNaN(v.Z) && !double.IsInfinity(v.Z);
        }
    }
}
