using System;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// GPU-packed helmet-visor water droplet or curved rivulet bead (32 bytes = 2 float4s).
    /// Coordinates are in helmet-fixed visor space: x in [-aspect/2, +aspect/2], y in [-0.5, +0.5].
    /// </summary>
    public struct VisorDropGpu
    {
        public float X;
        public float Y;
        public float Radius;
        public float KindAndAlpha; // >0 = active drop (alpha in (0,1]), <0 = pinned trail/rivulet bead (-alpha)

        public float VelX;
        public float VelY;
        public float SpeedNorm;    // [0..1] for velocity-aligned teardrop elongation along live curved path
        public float Seed;         // [0..1] per-drop organic lobe phase
    }

    /// <summary>
    /// Pure C# + VRageMath stateful helmet-visor raindrop physics simulator based on:
    ///   - Furmidge (1962), "Studies at phase interfaces. I. The sliding of liquid drops on solid surfaces"
    ///     (contact-angle hysteresis retention F_adh ~ k * R vs gravity F_g ~ m * g * sin(alpha),
    ///      yielding critical sliding radius R_c and mass-dependent terminal velocity v ~ (R^3 - R_c^3)/R).
    ///   - Kaneda, Ikeda &amp; Yamashita (1999), "Animation of water droplets moving down a surface"
    ///     (volume-conserving coalescence R_new = (R1^3 + R2^3)^(1/3), surface-affinity meandering,
    ///      curved wet trail / rivulet shedding with mass loss &amp; stalling).
    ///
    /// Drops live in helmet-fixed visor coordinates so jetpack/camera roll keeps pinned drops glued
    /// to the helmet glass while moving drops visibly curve their trajectory toward the live gravity
    /// direction and roll completely off the screen edges (never fading out mid-screen while raining).
    /// </summary>
    public sealed class VisorDropletSim
    {
        public const int MaxActiveDrops = 160;
        public const int MaxTrailBeads = 320;
        public const int MaxGpuDrops = MaxActiveDrops + MaxTrailBeads; // 480

        public const int TileCols = 16;
        public const int TileRows = 10;
        public const int TileCount = TileCols * TileRows; // 160
        public const int MaxDropsPerTile = 48;
        public const int TileStride = MaxDropsPerTile + 1; // [0]=count, [1..48]=drop indices (mirrors VISOR_TILE_STRIDE in VisorGlass.hlsl)
        public const int TileBufferInts = TileCount * TileStride; // 7840 uints (~30.6 KB)

        // Physical Furmidge & Kaneda constants in visor height units (1.0 = ~140 mm close-to-eye visor height)
        public const float MinDropRadius = 0.0036f;       // ~1.0 mm diameter
        public const float MaxDropRadius = 0.0155f;       // ~4.3 mm diameter (realistic millimeter scale!)
        public const float BaseCriticalRadius = 0.0092f;  // ~2.6 mm diameter at sin(alpha) = 1.0 (l_c = 2.7 mm!)
        const float GravityCoeff = 95000.0f;              // scales R^3 * sinAlpha into visor acceleration
        const float ViscousDragCoeff = 9.5f;              // hydrodynamic drag proportional to R * v
        const float DryEvapDurationSec = 5.0f;            // dries completely ~5s after rain ends / entering shelter

        struct ActiveDrop
        {
            public bool Alive;
            public float X;
            public float Y;
            public float Radius;
            public float Vx;
            public float Vy;
            public float TrailDistAccum;
            public float Seed;
            public float RoughnessBias; // local surface-tension affinity (-1..+1)
            public bool IsRivuletMaker; // ~45% of heavy drops pull closely-spaced sinuous rivulets
            public bool IsRunoff;       // surfacing burst: drain off bottom edge, never dry-shrink mid-visor
        }

        struct TrailBead
        {
            public bool Alive;
            public float X;
            public float Y;
            public float Radius;
            public float MaxRadius;
            public float AgeSec;
            public float MaxLifeSec;
            public float Seed;
            public float DirX;
            public float DirY;
        }

        readonly ActiveDrop[] _drops = new ActiveDrop[MaxActiveDrops];
        readonly TrailBead[] _trails = new TrailBead[MaxTrailBeads];
        int _trailWriteCursor;
        uint _rng = 0x7A4E91C3u;
        float _spawnAccum;
        float _lastAspect = 16.0f / 9.0f;

        public int ActiveDropCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < MaxActiveDrops; i++)
                    if (_drops[i].Alive) n++;
                return n;
            }
        }

        public int ActiveTrailCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < MaxTrailBeads; i++)
                    if (_trails[i].Alive) n++;
                return n;
            }
        }

        public bool HasAnyDrops
        {
            get
            {
                for (int i = 0; i < MaxActiveDrops; i++)
                    if (_drops[i].Alive) return true;
                for (int i = 0; i < MaxTrailBeads; i++)
                    if (_trails[i].Alive) return true;
                return false;
            }
        }

        public bool HasAnyRunoffDrops
        {
            get
            {
                for (int i = 0; i < MaxActiveDrops; i++)
                    if (_drops[i].Alive && _drops[i].IsRunoff) return true;
                return false;
            }
        }

        public void Reset()
        {
            Array.Clear(_drops, 0, _drops.Length);
            Array.Clear(_trails, 0, _trails.Length);
            _trailWriteCursor = 0;
            _spawnAccum = 0f;
        }

        /// <summary>
        /// Deterministic helper for unit tests: spawns a single drop with explicit helmet-space position and radius.
        /// </summary>
        public int SpawnDropForTest(float x, float y, float radius, bool rivuletMaker = true)
        {
            for (int i = 0; i < MaxActiveDrops; i++)
            {
                if (!_drops[i].Alive)
                {
                    _drops[i] = new ActiveDrop
                    {
                        Alive = true,
                        X = x,
                        Y = y,
                        Radius = Clamp(radius, MinDropRadius, MaxDropRadius),
                        Vx = 0f,
                        Vy = 0f,
                        TrailDistAccum = 0f,
                        Seed = NextFloat(),
                        RoughnessBias = NextSigned() * 0.25f,
                        IsRivuletMaker = rivuletMaker,
                    };
                    return i;
                }
            }
            return -1;
        }

        public bool TryGetDropForTest(int idx, out float x, out float y, out float radius, out float vx, out float vy)
        {
            if (idx >= 0 && idx < MaxActiveDrops && _drops[idx].Alive)
            {
                x = _drops[idx].X;
                y = _drops[idx].Y;
                radius = _drops[idx].Radius;
                vx = _drops[idx].Vx;
                vy = _drops[idx].Vy;
                return true;
            }
            x = y = radius = vx = vy = 0f;
            return false;
        }

        /// <summary>
        /// Advances stateful Furmidge + Kaneda droplet physics by dt seconds.
        /// gravX/gravY is the UN-NORMALIZED projection of physical -planetUp onto helmet screen (Right, Down),
        /// so its length equals sin(alpha) in [0..1] (0 when looking straight up/down, 1 when upright or rolled 90 deg).
        /// </summary>
        public void Step(
            double dtSeconds,
            float rainRate,
            float gravX,
            float gravY,
            float windX,
            float windY,
            float aspect,
            bool canRender)
        {
            if (!canRender)
            {
                Reset();
                return;
            }

            float dt = (double.IsNaN(dtSeconds) || double.IsInfinity(dtSeconds) || dtSeconds <= 0.0)
                ? 0f
                : (float)Math.Min(dtSeconds, 0.10);
            if (dt <= 0f)
                return;

            float safeAspect = (float.IsNaN(aspect) || float.IsInfinity(aspect) || aspect < 0.5f)
                ? (16.0f / 9.0f)
                : Clamp(aspect, 0.5f, 4.0f);
            _lastAspect = safeAspect;
            float halfW = 0.5f * safeAspect;
            const float halfH = 0.5f;

            float safeRain = Clamp01(rainRate);
            float gx = SanitizeFinite(gravX, 0f);
            float gy = SanitizeFinite(gravY, 1f);
            float sinAlpha = (float)Math.Sqrt(gx * gx + gy * gy);
            if (sinAlpha > 1.0f)
            {
                gx /= sinAlpha;
                gy /= sinAlpha;
                sinAlpha = 1.0f;
            }

            float wx = Clamp(SanitizeFinite(windX, 0f), -1.5f, 1.5f);
            float wy = Clamp(SanitizeFinite(windY, 0f), -1.5f, 1.5f);

            bool naturalRunoffDrain = safeRain <= 0.01f && HasAnyRunoffDrops;

            // 1. Raindrop nucleation (lands randomly across the helmet visor while actively raining)
            if (safeRain > 0.01f)
            {
                float dropsPerSec = (18.0f + 54.0f * safeRain) * safeRain;
                _spawnAccum += dropsPerSec * dt;
                int toSpawn = (int)_spawnAccum;
                if (toSpawn > 10) toSpawn = 10;
                _spawnAccum -= toSpawn;

                for (int s = 0; s < toSpawn; s++)
                    TrySpawnRaindrop(halfW, halfH, safeRain);
            }
            else
            {
                _spawnAccum = 0f;
            }

            // 2. Active droplet growth, Furmidge hysteresis break-free, curved gravity integration & edge exit
            // Critical radius at sinAlpha=1: R_c = BaseCriticalRadius (~2.6mm dia) -> F_adh / F_g scales with R_c^2 / R^2
            float rcSq = BaseCriticalRadius * BaseCriticalRadius;
            float dryShrinkRate = (MaxDropRadius / DryEvapDurationSec) * dt;

            for (int i = 0; i < MaxActiveDrops; i++)
            {
                if (!_drops[i].Alive)
                    continue;

                ActiveDrop d = _drops[i];

                // Gentle ambient mist accumulation while raining (so pinned drops naturally swell & coalesce!)
                if (safeRain > 0.01f)
                {
                    float growthR = (0.00055f + 0.00095f * d.Seed) * safeRain * dt;
                    d.Radius = Math.Min(MaxDropRadius, d.Radius + growthR);
                }
                else if (!d.IsRunoff)
                {
                    // Rain stopped / sheltered: evaporate cleanly over ~5 seconds (never while raining!)
                    d.Radius -= dryShrinkRate * (0.75f + 0.50f * d.Seed);
                    // Kill strictly AFTER the packed alpha (Smoothstep(0.54..0.96 * MinDropRadius)) has reached 0.
                    if (d.Radius <= MinDropRadius * 0.50f)
                    {
                        _drops[i].Alive = false;
                        continue;
                    }
                }

                // Furmidge (1962) force balance per unit mass:
                //   a_grav = GravityCoeff * R^2 * sin(alpha) * (R / R) -> net force F_g - F_adh ~ (R^3 * sinAlpha - R * rcSq)
                //   Dividing by mass m ~ R^3:
                //     netAccelMag = GravityCoeff * max(0, R^2 * sinAlpha - rcSq * adhScale)
                float r2 = d.Radius * d.Radius;
                float speed = (float)Math.Sqrt(d.Vx * d.Vx + d.Vy * d.Vy);
                // Dynamic hysteresis is slightly lower than static hysteresis once drop breaks free (stick-slip!)
                float hystFactor = speed > 0.015f ? 0.80f : 1.0f;
                bool runoff = d.IsRunoff;
                // Surfacing runoff always drains toward the visor bottom (+Y): screen-down gravity floor, strong roll damping.
                float effGx = runoff ? gx * 0.08f : gx;
                float effGy = runoff ? Math.Max(gy, 0.55f) : gy;
                float effMag = (float)Math.Sqrt(effGx * effGx + effGy * effGy);
                float effDirX = effMag > 1e-4f ? effGx / effMag : 0f;
                float effDirY = effMag > 1e-4f ? effGy / effMag : 1f;
                float stickScale = runoff ? 0.30f : 1.0f;
                float effectiveRcSq = rcSq * hystFactor * (0.88f + 0.24f * d.Seed) * stickScale;

                // Subtle airflow contribution (only strong headwind/flight gently nudges drops, never dominates gravity)
                float driveX = effGx + wx * 0.08f;
                float driveY = effGy + wy * 0.08f;
                float driveMag = (float)Math.Sqrt(driveX * driveX + driveY * driveY);
                float excess = r2 * driveMag - effectiveRcSq;
                if (runoff && excess <= 0f && driveMag > 1e-4f)
                    excess = effectiveRcSq * 0.42f;

                if (excess > 0f && driveMag > 1e-4f)
                {
                    float dDirX = driveX / driveMag;
                    float dDirY = driveY / driveMag;
                    float dPerpX = -dDirY;
                    float dPerpY = dDirX;

                    // Kaneda (1999) glass micro-roughness meandering perpendicular to gravity
                    float meanderWave = (float)Math.Sin(d.X * 42.0 + d.Y * 37.0 + d.Seed * 25.13)
                        + 0.55f * (float)Math.Cos(d.X * 83.0 - d.Y * 61.0 + d.Seed * 13.7);
                    float meanderFrac = (0.18f * meanderWave + 0.10f * d.RoughnessBias) * Clamp01(excess / (rcSq * 1.4f));

                    // Mass-dependent acceleration: larger drops accelerate & reach much higher terminal velocity!
                    float accel = GravityCoeff * excess;
                    d.Vx += (dDirX + dPerpX * meanderFrac) * accel * dt;
                    d.Vy += (dDirY + dPerpY * meanderFrac) * accel * dt;

                    // Viscous hydrodynamic drag proportional to R * v -> terminal velocity v_t ~ (R^2 * sinAlpha - R_c^2) / R
                    float dragDamp = (float)Math.Exp(-ViscousDragCoeff * dt * (BaseCriticalRadius / Math.Max(d.Radius, MinDropRadius)));
                    d.Vx *= dragDamp;
                    d.Vy *= dragDamp;

                    // Cap realistic visor slide speed (~0.75 screen heights/sec for huge merged drops)
                    float curSpd = (float)Math.Sqrt(d.Vx * d.Vx + d.Vy * d.Vy);
                    if (curSpd > 0.78f)
                    {
                        float s = 0.78f / curSpd;
                        d.Vx *= s;
                        d.Vy *= s;
                        curSpd = 0.78f;
                    }

                    float stepDx = d.Vx * dt;
                    float stepDy = d.Vy * dt;
                    d.X += stepDx;
                    d.Y += stepDy;

                    float stepDist = (float)Math.Sqrt(stepDx * stepDx + stepDy * stepDy);
                    d.TrailDistAccum += stepDist;

                    // Kaneda (1999) curved trail & delicate rivulet shedding + gentle volume loss
                    float trailSpacing = d.IsRivuletMaker
                        ? Math.Max(d.Radius * 0.46f, 0.0042f)
                        : Math.Max(d.Radius * 1.45f, 0.0110f);
                    if (curSpd > 0.025f && d.TrailDistAccum >= trailSpacing && !runoff)
                    {
                        d.TrailDistAccum = 0f;
                        float invSpd = 1.0f / curSpd;
                        float dirX = d.Vx * invSpd;
                        float dirY = d.Vy * invSpd;
                        float trailR = d.IsRivuletMaker
                            ? Clamp(d.Radius * (0.28f + 0.14f * NextFloat()), 0.0022f, 0.0052f)
                            : Clamp(d.Radius * (0.22f + 0.14f * NextFloat()), 0.0018f, 0.0042f);

                        EmitTrailBead(
                            d.X - dirX * (d.Radius * 0.72f),
                            d.Y - dirY * (d.Radius * 0.72f),
                            trailR,
                            dirX,
                            dirY,
                            d.IsRivuletMaker ? (4.8f + 3.2f * NextFloat()) : (6.5f + 4.0f * NextFloat()));

                        // Realistic small mass loss into trail (surfacing runoff keeps volume until exit — no mid-visor pop)
                        if (!runoff)
                        {
                            float vol = d.Radius * d.Radius * d.Radius;
                            float lost = trailR * trailR * trailR * (d.IsRivuletMaker ? 0.32f : 0.22f);
                            if (vol > lost + MinDropRadius * MinDropRadius * MinDropRadius)
                                d.Radius = (float)Math.Pow(vol - lost, 1.0 / 3.0);
                        }
                    }
                }
                else
                {
                    // Pinned by Furmidge contact-angle hysteresis: brake rapidly to zero velocity, stay glued on glass!
                    float stopDamp = (float)Math.Exp(-24.0f * dt);
                    d.Vx *= stopDamp;
                    d.Vy *= stopDamp;
                    if (d.Vx * d.Vx + d.Vy * d.Vy < 1e-6f)
                    {
                        d.Vx = 0f;
                        d.Vy = 0f;
                    }
                    else
                    {
                        d.X += d.Vx * dt;
                        d.Y += d.Vy * dt;
                    }
                }

                // Surfacing runoff on a dry day: continuous gravity drain (never pop-out shrink); slide off the bottom edge.
                if (runoff)
                {
                    float r01 = Clamp01((d.Radius - MinDropRadius) / Math.Max(MaxDropRadius - MinDropRadius, 1e-5f));
                    float minDrift = 0.16f + 0.22f * r01;
                    float vAlong = d.Vx * effDirX + d.Vy * effDirY;
                    if (vAlong < minDrift)
                    {
                        float boost = (minDrift - vAlong) * Math.Min(1.0f, dt * 22.0f);
                        d.Vx += effDirX * boost;
                        d.Vy += effDirY * boost;
                    }
                    float meander = 0.06f * (float)Math.Sin(d.X * 52.0 + d.Y * 41.0 + d.Seed * 19.7)
                                  * Clamp01(excess > 0f ? excess / (rcSq * 2.0f) : 0.25f);
                    d.Vx += -effDirY * meander * dt * 8.0f;
                    d.Vy += effDirX * meander * dt * 8.0f;
                    if (excess <= 0f)
                    {
                        d.X += d.Vx * dt;
                        d.Y += d.Vy * dt;
                    }
                }

                // Drops ONLY despawn when they physically roll completely off the screen edge!
                float margin = runoff
                    ? (d.Radius * 1.6f + 0.012f)
                    : (d.Radius * 2.5f + 0.02f);
                if (d.X < -halfW - margin || d.X > halfW + margin || d.Y < -halfH - margin || d.Y > halfH + margin)
                {
                    _drops[i].Alive = false;
                    continue;
                }

                _drops[i] = d;
            }

            // 3. Real Volume- & Momentum-Conserving Coalescence (Kaneda 1999):
            //    When any two drops touch (dist < (r1 + r2) * 0.78), they fuse into one larger drop!
            for (int i = 0; i < MaxActiveDrops; i++)
            {
                if (!_drops[i].Alive)
                    continue;

                ActiveDrop a = _drops[i];
                for (int j = i + 1; j < MaxActiveDrops; j++)
                {
                    if (!_drops[j].Alive)
                        continue;

                    ActiveDrop b = _drops[j];
                    float dx = b.X - a.X;
                    float dy = b.Y - a.Y;
                    float reach = (a.Radius + b.Radius) * 0.78f;
                    if (dx * dx + dy * dy <= reach * reach)
                    {
                        float vA = a.Radius * a.Radius * a.Radius;
                        float vB = b.Radius * b.Radius * b.Radius;
                        float vTot = vA + vB;
                        float invTot = 1.0f / Math.Max(vTot, 1e-12f);

                        a.X = (a.X * vA + b.X * vB) * invTot;
                        a.Y = (a.Y * vA + b.Y * vB) * invTot;
                        a.Vx = (a.Vx * vA + b.Vx * vB) * invTot;
                        a.Vy = (a.Vy * vA + b.Vy * vB) * invTot;
                        a.Radius = Math.Min(MaxDropRadius, (float)Math.Pow(vTot, 1.0 / 3.0));
                        a.IsRivuletMaker = a.IsRivuletMaker || b.IsRivuletMaker;
                        a.IsRunoff = a.IsRunoff || b.IsRunoff;

                        _drops[j].Alive = false;
                        _drops[i] = a;
                    }
                }
            }

            // 4. Age/evaporate pinned trail & rivulet beads (faster when dry, absorbed if swept by an active drop)
            float trailAgeRate = safeRain > 0.01f ? 1.0f : (naturalRunoffDrain ? 1.0f : 2.2f);
            for (int i = 0; i < MaxTrailBeads; i++)
            {
                if (!_trails[i].Alive)
                    continue;

                TrailBead t = _trails[i];
                t.AgeSec += dt * trailAgeRate;
                if (t.AgeSec >= t.MaxLifeSec)
                {
                    _trails[i].Alive = false;
                    continue;
                }

                float lifeFrac = t.AgeSec / Math.Max(t.MaxLifeSec, 0.1f);
                // Shrink smoothly only in the last 35% of trail life (or during dry-out)
                float shrink = 1.0f - Smoothstep(0.65f, 1.0f, lifeFrac);
                t.Radius = t.MaxRadius * shrink;
                // TrailOpticalAlpha is already exactly 0 at this radius (and from lifeFrac 0.96), so this kill is invisible.
                if (t.Radius <= TrailKillRadius)
                {
                    _trails[i].Alive = false;
                    continue;
                }
                _trails[i] = t;
            }
        }

        public const int SurfacingRunoffDrops = 48;
        public const int SurfacingRunoffStreaks = 12;

        /// <summary>
        /// Seeds the water-runoff burst of a helmet surfacing from the sea: a deterministic (xorshift, 0 B) spray of
        /// beads heavily weighted to the upper visor plus short wet streaks already running along gravity.
        /// Seeded drops stay under MaxDropRadius and never get rain growth on a dry day, so the sim's existing
        /// natural drain-off (IsRunoff, zero dry-shrink) and Furmidge sliding clear them off the bottom in ~3–7 s.
        /// </summary>
        public void SeedSurfacingRunoff(float aspect, float gravX, float gravY)
        {
            float safeAspect = (float.IsNaN(aspect) || float.IsInfinity(aspect) || aspect < 0.5f)
                ? _lastAspect
                : Clamp(aspect, 0.5f, 4.0f);
            _lastAspect = safeAspect;
            float halfW = 0.5f * safeAspect;
            const float halfH = 0.5f;

            float gx = SanitizeFinite(gravX, 0f);
            float gy = SanitizeFinite(gravY, 1f);
            float gm = (float)Math.Sqrt(gx * gx + gy * gy);
            float gDirX = gm > 1e-4f ? gx / gm : 0f;
            float gDirY = gm > 1e-4f ? gy / gm : 1f;
            // "Upper" visor = against gravity; rain-free drops release from there and slide down.
            float upX = -gDirX;
            float upY = -gDirY;

            // Re-seeding while the previous burst is still draining (wave bobbing) only tops up to the budget.
            int liveRunoff = 0;
            for (int i = 0; i < MaxActiveDrops; i++)
                if (_drops[i].Alive && _drops[i].IsRunoff) liveRunoff++;
            int runoffBudget = Math.Max(0, SurfacingRunoffDrops - liveRunoff);
            int streakBudget = (SurfacingRunoffStreaks * runoffBudget) / SurfacingRunoffDrops;

            for (int n = 0; n < runoffBudget; n++)
            {
                int slot = -1;
                for (int i = 0; i < MaxActiveDrops; i++)
                {
                    if (!_drops[i].Alive) { slot = i; break; }
                }
                if (slot < 0)
                    break;

                float u = NextFloat();
                float v = NextFloat();
                float x = (u * 2.0f - 1.0f) * halfW;
                float y = (v * 2.0f - 1.0f) * halfH;
                // Bias along the up axis: pull half of the beads toward the upper half of the glass.
                float along = x * upX + y * upY;
                if (along < 0f && NextFloat() < 0.5f)
                {
                    x = -x * 0.9f;
                    y = -y * 0.9f;
                }
                x = Clamp(x, -halfW, halfW);
                y = Clamp(y, -halfH, halfH);

                float r01 = NextFloat();
                float radius = MinDropRadius + (MaxDropRadius * 0.85f - MinDropRadius) * (r01 * r01 * 0.8f + 0.2f * r01);
                float seed = NextFloat();
                bool heavy = radius > BaseCriticalRadius * 0.9f;

                _drops[slot] = new ActiveDrop
                {
                    Alive = true,
                    X = x,
                    Y = y,
                    Radius = Clamp(radius, MinDropRadius, MaxDropRadius * 0.85f),
                    Vx = heavy ? gDirX * 0.06f : 0f,
                    Vy = heavy ? gDirY * 0.06f : 0f,
                    TrailDistAccum = 0f,
                    Seed = seed,
                    RoughnessBias = NextSigned(),
                    IsRivuletMaker = NextFloat() < 0.35f,
                    IsRunoff = true,
                };
            }

            // Short wet streaks: a chain of beads running with gravity from a point in the upper visor.
            float perpX = -gDirY;
            float perpY = gDirX;
            for (int sIdx = 0; sIdx < streakBudget; sIdx++)
            {
                float x0 = (NextFloat() * 2.0f - 1.0f) * halfW * 0.92f;
                float y0 = (NextFloat() * 2.0f - 1.0f) * halfH * 0.92f;
                float len = 0.07f + 0.16f * NextFloat();
                float sway = NextSigned() * 0.012f;
                float baseR = 0.0024f + 0.0022f * NextFloat();
                float life = 4.0f + 2.2f * NextFloat();
                const int beads = 7;
                for (int b = 0; b < beads; b++)
                {
                    float f = b / (float)(beads - 1);
                    float bx = x0 + gDirX * len * f + perpX * sway * (float)Math.Sin(f * 5.0f + sIdx);
                    float by = y0 + gDirY * len * f + perpY * sway * (float)Math.Sin(f * 5.0f + sIdx);
                    if (bx < -halfW || bx > halfW || by < -halfH || by > halfH)
                        continue;
                    EmitTrailBead(bx, by, baseR * (1.0f - 0.45f * f), gDirX, gDirY, life);
                }
            }
        }

        /// <summary>
        /// Packs active droplets + trail/rivulet beads into GPU buffer + 16x10 spatial tile acceleration grid.
        /// </summary>
        public int PackGpuBuffers(VisorDropGpu[] dstDrops, uint[] dstTiles, float aspect)
        {
            if (dstDrops == null || dstTiles == null || dstDrops.Length < MaxGpuDrops || dstTiles.Length < TileBufferInts)
                return 0;

            float safeAspect = (float.IsNaN(aspect) || float.IsInfinity(aspect) || aspect < 0.5f)
                ? _lastAspect
                : Clamp(aspect, 0.5f, 4.0f);
            float halfW = 0.5f * safeAspect;
            const float halfH = 0.5f;

            // Clear only tile count slots (index 0 of each tile) -> 160 writes
            for (int t = 0; t < TileCount; t++)
                dstTiles[t * TileStride] = 0u;

            int count = 0;

            // Pack active drops first (higher visual priority)
            for (int i = 0; i < MaxActiveDrops && count < MaxGpuDrops; i++)
            {
                if (!_drops[i].Alive)
                    continue;

                ActiveDrop d = _drops[i];
                float spd = (float)Math.Sqrt(d.Vx * d.Vx + d.Vy * d.Vy);
                float spdNorm = Clamp01(spd / 0.35f);
                float alpha = Smoothstep(MinDropRadius * 0.54f, MinDropRadius * 0.96f, d.Radius);
                if (alpha <= 0.002f)
                    continue;

                dstDrops[count] = new VisorDropGpu
                {
                    X = d.X,
                    Y = d.Y,
                    Radius = d.Radius,
                    KindAndAlpha = alpha,
                    VelX = d.Vx,
                    VelY = d.Vy,
                    SpeedNorm = spdNorm,
                    Seed = d.Seed,
                };
                BinDropIntoTiles(dstDrops, dstTiles, (uint)count, alpha, d.X, d.Y, d.Radius * 2.85f, halfW, halfH);
                count++;
            }

            // Pack curved trail & rivulet beads
            for (int i = 0; i < MaxTrailBeads && count < MaxGpuDrops; i++)
            {
                if (!_trails[i].Alive)
                    continue;

                TrailBead tb = _trails[i];
                float alpha = TrailOpticalAlpha(tb.Radius, tb.MaxRadius, tb.AgeSec, tb.MaxLifeSec);
                if (alpha <= 0.002f)
                    continue;

                dstDrops[count] = new VisorDropGpu
                {
                    X = tb.X,
                    Y = tb.Y,
                    Radius = tb.Radius,
                    KindAndAlpha = -alpha, // negative signals pinned trail/rivulet bead
                    VelX = tb.DirX,
                    VelY = tb.DirY,
                    SpeedNorm = 0.35f,
                    Seed = tb.Seed,
                };
                BinDropIntoTiles(dstDrops, dstTiles, (uint)count, alpha, tb.X, tb.Y, tb.Radius * 2.65f, halfW, halfH);
                count++;
            }

            return count;
        }

        static void BinDropIntoTiles(VisorDropGpu[] drops, uint[] tiles, uint dropIdx, float dropAlpha, float x, float y, float boundR, float halfW, float halfH)
        {
            float invW = 1.0f / (2.0f * halfW);
            float invH = 1.0f / (2.0f * halfH);
            float uMin = (x - boundR + halfW) * invW;
            float uMax = (x + boundR + halfW) * invW;
            float vMin = (y - boundR + halfH) * invH;
            float vMax = (y + boundR + halfH) * invH;

            int tx0 = (int)Math.Floor(uMin * TileCols);
            int tx1 = (int)Math.Floor(uMax * TileCols);
            int ty0 = (int)Math.Floor(vMin * TileRows);
            int ty1 = (int)Math.Floor(vMax * TileRows);

            if (tx1 < 0 || tx0 >= TileCols || ty1 < 0 || ty0 >= TileRows)
                return;

            if (tx0 < 0) tx0 = 0;
            if (tx1 >= TileCols) tx1 = TileCols - 1;
            if (ty0 < 0) ty0 = 0;
            if (ty1 >= TileRows) ty1 = TileRows - 1;

            for (int ty = ty0; ty <= ty1; ty++)
            {
                int rowBase = ty * TileCols;
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    int baseOff = (rowBase + tx) * TileStride;
                    uint c = tiles[baseOff];
                    if (c < MaxDropsPerTile)
                    {
                        tiles[baseOff + 1 + (int)c] = dropIdx;
                        tiles[baseOff] = c + 1u;
                    }
                    else
                    {
                        // On extreme tile crowding (>48 overlapping drops), replace only the faintest occupant
                        // so bright drops and rivulets are never popped off a tile by nearly invisible beads.
                        int faintSlot = -1;
                        float faintAlpha = dropAlpha;
                        for (int k = 0; k < MaxDropsPerTile; k++)
                        {
                            uint occ = tiles[baseOff + 1 + k];
                            float occAlpha = Math.Abs(drops[occ].KindAndAlpha);
                            if (occAlpha < faintAlpha)
                            {
                                faintAlpha = occAlpha;
                                faintSlot = k;
                            }
                        }
                        if (faintSlot >= 0)
                            tiles[baseOff + 1 + faintSlot] = dropIdx;
                    }
                }
            }
        }

        void TrySpawnRaindrop(float halfW, float halfH, float rainRate)
        {
            int slot = -1;
            for (int i = 0; i < MaxActiveDrops; i++)
            {
                if (!_drops[i].Alive)
                {
                    slot = i;
                    break;
                }
            }
            if (slot < 0)
                return;

            float x = (NextFloat() * 2.0f - 1.0f) * halfW;
            float y = (NextFloat() * 2.0f - 1.0f) * halfH;

            // Gentle density easing right over the dead-center 6% reticle (never a circular cutout!)
            if (x * x + y * y < 0.0045f && NextFloat() < 0.55f)
                return;

            // Realistic skewed drop size distribution: mostly fine 1.2..2.4 mm drops, occasional 2.6..3.3 mm heavier drops
            float u = NextFloat();
            float radius = MinDropRadius + (0.0068f * (u * u) + 0.0018f * u) * (0.80f + 0.25f * rainRate);
            radius = Clamp(radius, MinDropRadius, MaxDropRadius * 0.78f);

            _drops[slot] = new ActiveDrop
            {
                Alive = true,
                X = x,
                Y = y,
                Radius = radius,
                Vx = 0f,
                Vy = 0f,
                TrailDistAccum = 0f,
                Seed = NextFloat(),
                RoughnessBias = NextSigned(),
                IsRivuletMaker = NextFloat() < 0.48f,
            };
        }

        /// <summary>Radius at/below which a trail bead is killed; its optical alpha is exactly 0 by then.</summary>
        const float TrailKillRadius = 0.00080f;

        /// <summary>
        /// Packed optical alpha of a trail bead: smooth radius fade x life fade, exactly 0.000 before despawn.
        /// </summary>
        public static float TrailOpticalAlpha(float radius, float maxRadius, float ageSec, float maxLifeSec)
        {
            float radFade = Smoothstep(0.00082f, Math.Max(maxRadius * 0.72f, 0.0014f), radius);
            float lifeFrac = ageSec / Math.Max(maxLifeSec, 0.1f);
            float lifeFade = 1.0f - Smoothstep(0.55f, 0.96f, lifeFrac);
            return Clamp01(radFade * lifeFade);
        }

        /// <summary>Test hook: alive state, optical alpha and age of trail slot idx.</summary>
        public bool TryGetTrailForTest(int idx, out float alpha, out float ageSec)
        {
            if (idx >= 0 && idx < MaxTrailBeads && _trails[idx].Alive)
            {
                TrailBead t = _trails[idx];
                alpha = TrailOpticalAlpha(t.Radius, t.MaxRadius, t.AgeSec, t.MaxLifeSec);
                ageSec = t.AgeSec;
                return true;
            }
            alpha = 0f;
            ageSec = 0f;
            return false;
        }

        void EmitTrailBead(float x, float y, float radius, float dirX, float dirY, float maxLife)
        {
            // Prefer a dead slot; only recycle a bead that is already nearly invisible; otherwise drop the new bead.
            int slot = -1;
            for (int k = 0; k < MaxTrailBeads; k++)
            {
                int i = _trailWriteCursor + k;
                if (i >= MaxTrailBeads) i -= MaxTrailBeads;
                if (!_trails[i].Alive) { slot = i; break; }
            }
            if (slot < 0)
            {
                float faintest = 2.0f;
                int faintIdx = -1;
                for (int i = 0; i < MaxTrailBeads; i++)
                {
                    TrailBead f = _trails[i];
                    float a = TrailOpticalAlpha(f.Radius, f.MaxRadius, f.AgeSec, f.MaxLifeSec);
                    if (a < faintest) { faintest = a; faintIdx = i; }
                }
                if (faintIdx < 0 || faintest >= 0.03f)
                    return;
                slot = faintIdx;
            }
            _trailWriteCursor = slot + 1 >= MaxTrailBeads ? 0 : slot + 1;
            _trails[slot] = new TrailBead
            {
                Alive = true,
                X = x,
                Y = y,
                Radius = radius,
                MaxRadius = radius,
                AgeSec = 0f,
                MaxLifeSec = maxLife,
                Seed = NextFloat(),
                DirX = dirX,
                DirY = dirY,
            };
        }

        uint NextUInt()
        {
            uint s = _rng;
            if (s == 0u) s = 0x7A4E91C3u;
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            _rng = s;
            return s;
        }

        float NextFloat()
        {
            return (NextUInt() & 0x00FFFFFFu) / 16777216.0f;
        }

        float NextSigned()
        {
            return NextFloat() * 2.0f - 1.0f;
        }

        static float Clamp(float v, float lo, float hi)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) return lo;
            return v < lo ? lo : (v > hi ? hi : v);
        }

        static float Clamp01(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }

        static float SanitizeFinite(float v, float fallback)
        {
            return (float.IsNaN(v) || float.IsInfinity(v)) ? fallback : v;
        }

        static float Smoothstep(float e0, float e1, float x)
        {
            float t = Clamp01((x - e0) / Math.Max(e1 - e0, 1e-5f));
            return t * t * (3.0f - 2.0f * t);
        }
    }
}
