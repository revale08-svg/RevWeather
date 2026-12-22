using System;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Zero-alloc GPU kick-dust particle ring (1024 slots). Replaces vanilla opaque wheel/foot dust.
    /// </summary>
    public sealed class KickDustSim
    {
        public const int MaxParticles = 1024;
        const float WheelSpeedGate = 1.35f;
        const float WheelSlipGate = 0.25f;
        const float HardSlipGate = 0.35f;

        struct KickParticleState
        {
            public bool Active;
            public Vector3D WorldPos;
            public Vector3 Velocity;
            public float AgeSec;
            public float LifetimeSec;
            public float StartRadiusM;
            public float EndRadiusM;
            public Vector3 BaseTint;
            public float PeakOpacity;
            public KickParticleKind Kind;
            public float Seed;
            public float SpinAngle;
            public float SpinRate;
            public float StretchFactor;
            public float GravityScale;
            public float Drag;
        }

        readonly KickParticleState[] _particles = new KickParticleState[MaxParticles];
        int _ringWrite;
        uint _rng = 0xC0FFEE42u;

        float _wheelEmitAccum;
        float _downwashAccum;
        float _gritEmitAccum;

        public int ActiveCount { get; private set; }

        public void EmitWheelKick(
            Vector3D contactPos,
            Vector3 surfaceNormal,
            Vector3 wheelVel,
            Vector3 planetUp,
            float wheelWidthM,
            float slip01,
            SurfaceMaterialInfo mat,
            float wetLevel,
            float snowLevel,
            float dt)
        {
            float speed = wheelVel.Length();
            if (speed < WheelSpeedGate && slip01 < WheelSlipGate)
                return;

            bool wet = wetLevel >= 0.25f;
            bool snow = mat.IsSnowy || snowLevel >= 0.30f;
            if (!wet && !snow && mat.IsHardSurface && snowLevel < 0.25f && wetLevel < 0.25f)
            {
                if (slip01 <= HardSlipGate)
                    return;
                EmitSparseGrit(contactPos, wheelVel, planetUp, 2, 0.14f, dt);
                return;
            }

            float rate = Clamp01((speed - 1.2f) / 14f) * mat.DustYield01 * (1f + slip01 * 0.75f) * (0.85f + Clamp01(wheelWidthM / 1.2f) * 0.2f);
            rate *= wet ? 0.85f : snow ? 0.95f : 1f;
            _wheelEmitAccum += rate * Math.Max(dt, 0.001f) * 28f;
            int budget = (int)_wheelEmitAccum;
            if (budget <= 0)
                return;
            _wheelEmitAccum -= budget;
            if (budget > 12)
                budget = 12;

            Vector3 back = wheelVel;
            if (back.LengthSquared() > 1e-8f)
                back = -back / speed;
            else
                back = Vector3.Backward;

            if (wet)
            {
                for (int i = 0; i < budget; i++)
                    SpawnParticle(ScatterHorizontal(contactPos, planetUp, wheelWidthM), back, planetUp, mat.DustTint, KickParticleKind.WetSpray,
                        Lerp(0.06f, 0.16f, NextFloat()), Lerp(0.22f, 0.48f, NextFloat()),
                        Lerp(0.08f, 0.22f, NextFloat()), Lerp(0.45f, 0.85f, NextFloat()), 0.8f, 2.2f, 1.4f);
            }
            else if (snow)
            {
                int plumes = Math.Max(1, budget * 2 / 3);
                int grit = budget - plumes;
                for (int i = 0; i < plumes; i++)
                    SpawnParticle(ScatterHorizontal(contactPos, planetUp, wheelWidthM), back, planetUp, new Vector3(0.78f, 0.84f, 0.92f), KickParticleKind.SnowPlume,
                        Lerp(0.14f, 0.28f, NextFloat()), Lerp(0.38f, 0.80f, NextFloat()),
                        Lerp(0.12f, 0.24f, NextFloat()), Lerp(0.60f, 1.15f, NextFloat()), 0.55f, 0.9f, 1.05f);
                for (int i = 0; i < grit; i++)
                    EmitSparseGrit(contactPos, wheelVel, planetUp, 1, 0.45f, dt);
            }
            else
            {
                int dust = Math.Max(1, budget * 2 / 3);
                int grit = budget - dust;
                for (int i = 0; i < dust; i++)
                    SpawnParticle(ScatterHorizontal(contactPos, planetUp, wheelWidthM), back, planetUp, mat.DustTint, KickParticleKind.FineDust,
                        Lerp(0.14f, 0.28f, NextFloat()), Lerp(0.45f, 0.95f, NextFloat()),
                        Lerp(0.12f, 0.22f, NextFloat()), Lerp(0.65f, 1.35f, NextFloat()), 0.22f, 0.45f, 0.95f);
                for (int i = 0; i < grit; i++)
                    EmitSparseGrit(contactPos, wheelVel, planetUp, 1, 0.50f, dt);
            }
        }

        public void EmitFootKick(
            Vector3D footPos,
            Vector3 forward,
            Vector3 planetUp,
            bool isRunning,
            SurfaceMaterialInfo mat,
            float wetLevel,
            float snowLevel)
        {
            bool wet = wetLevel >= 0.25f;
            bool snow = mat.IsSnowy || snowLevel >= 0.30f;
            if (!wet && !snow && mat.IsHardSurface && snowLevel < 0.25f && wetLevel < 0.25f)
                return;

            Vector3 back = SafeNormalize(forward, Vector3.Forward);
            back = -back;

            if (wet)
            {
                int n = 2 + (isRunning ? 1 : 0);
                for (int i = 0; i < n; i++)
                    SpawnParticle(footPos, back, planetUp, new Vector3(0.75f, 0.82f, 0.9f), KickParticleKind.WetSpray,
                        Lerp(0.06f, 0.12f, NextFloat()), Lerp(0.10f, 0.16f, NextFloat()),
                        Lerp(0.08f, 0.16f, NextFloat()), Lerp(0.28f, 0.55f, NextFloat()), 1.1f, 2.8f, 1.2f,
                        0.35f, 1.15f);
            }
            else if (snow)
            {
                int n = 2 + (isRunning ? 2 : 0);
                for (int i = 0; i < n; i++)
                    SpawnParticle(footPos, back, planetUp, new Vector3(0.8f, 0.86f, 0.94f), KickParticleKind.SnowPlume,
                        Lerp(0.08f, 0.16f, NextFloat()), Lerp(0.14f, 0.24f, NextFloat()),
                        Lerp(0.08f, 0.16f, NextFloat()), Lerp(0.28f, 0.55f, NextFloat()), 0.35f, 0.65f, 0.9f,
                        0.35f, 1.15f);
            }
            else
            {
                int dust = isRunning ? 3 : 2;
                for (int i = 0; i < dust; i++)
                    SpawnParticle(footPos, back, planetUp, mat.DustTint, KickParticleKind.FineDust,
                        Lerp(0.10f, 0.22f, NextFloat()), Lerp(0.18f, 0.28f, NextFloat()),
                        Lerp(0.08f, 0.13f, NextFloat()), Lerp(0.28f, 0.55f, NextFloat()), 0.15f, 0.35f, 0.85f,
                        0.35f, 1.15f);
                EmitSparseGrit(footPos, -back * 2f, planetUp, 2, 0.12f, 0.016f);
            }
        }

        public void EmitThrusterDownwash(
            Vector3D hitPos,
            Vector3 surfaceNormal,
            float radiusM,
            float strength01,
            ThrusterPlumeClass plumeClass,
            SurfaceMaterialInfo mat,
            float wetLevel,
            float snowLevel,
            float dt)
        {
            if (plumeClass == ThrusterPlumeClass.Atmospheric && wetLevel < 0.25f && snowLevel < 0.25f)
            {
                // still allow dust kick on loose ground
            }

            strength01 = Clamp01(strength01);
            if (mat.IsHardSurface && snowLevel < 0.20f && wetLevel < 0.25f)
                return;

            _downwashAccum += strength01 * Math.Max(dt, 0.001f) * 42f;
            int n = (int)_downwashAccum;
            if (n <= 0)
                return;
            _downwashAccum -= n;
            if (n > 14)
                n = 14;

            bool wet = wetLevel >= 0.25f;
            bool snow = mat.IsSnowy || snowLevel >= 0.30f;
            Vector3 nrm = SafeNormalize(surfaceNormal, Vector3.Up);
            float startRBase = Math.Max(0.24f, radiusM * 0.28f);
            float endRBase = Math.Max(0.85f, radiusM * 1.15f);
            float radialSpeed = Lerp(4.5f, 10.5f, strength01);

            for (int i = 0; i < n; i++)
            {
                float ang = NextFloat() * ((float)Math.PI * 2f);
                float ca = (float)Math.Cos(ang);
                float sa = (float)Math.Sin(ang);
                Vector3 radial = ca * Vector3.Right + sa * Vector3.Backward;
                Vector3 nrmCross = Vector3.Cross(nrm, Vector3.Cross(radial, nrm));
                radial = SafeNormalize(nrmCross, SafeNormalize(Vector3.Cross(nrm, Vector3.Right), Vector3.Right));
                float rad = Math.Max(0.15f, radiusM * 0.12f) * Lerp(0.35f, 0.95f, NextFloat());

                var kind = wet ? KickParticleKind.WetSpray : snow ? KickParticleKind.SnowPlume : KickParticleKind.DownwashRing;
                Vector3 tint = wet ? new Vector3(0.72f, 0.8f, 0.88f) : snow ? new Vector3(0.82f, 0.88f, 0.95f) : mat.DustTint;
                float peakOpacity = wet
                    ? Lerp(0.14f, 0.22f, NextFloat())
                    : snow
                        ? Lerp(0.18f, 0.26f, NextFloat())
                        : Lerp(0.16f, 0.24f, NextFloat());
                float startR = startRBase * Lerp(0.75f, 1.25f, NextFloat());
                float endR = endRBase * Lerp(0.8f, 1.35f, NextFloat());
                float lifetime = Lerp(0.55f, 1.10f, NextFloat());
                Vector3 vel = radial * radialSpeed + nrm * Lerp(0.35f, 1.25f, NextFloat());
                SpawnParticleWithVelocity(
                    hitPos + ToVector3D(radial) * rad,
                    vel,
                    nrm,
                    tint,
                    kind,
                    startR,
                    endR,
                    peakOpacity,
                    lifetime,
                    0.2f,
                    0.55f,
                    1.1f);
            }

            if (plumeClass == ThrusterPlumeClass.Hydrogen || plumeClass == ThrusterPlumeClass.Prototech)
            {
                int gritBurst = NextFloat() > 0.45f ? 2 : 1;
                for (int g = 0; g < gritBurst; g++)
                {
                    float ang = NextFloat() * ((float)Math.PI * 2f);
                    Vector3 rawRad = (float)Math.Cos(ang) * Vector3.Right + (float)Math.Sin(ang) * Vector3.Backward;
                    Vector3 tanCross = Vector3.Cross(nrm, Vector3.Cross(rawRad, nrm));
                    Vector3 radial = SafeNormalize(tanCross, SafeNormalize(Vector3.Cross(nrm, Vector3.Right), Vector3.Forward));
                    Vector3 gritVel = radial * Lerp(3.5f, 8.5f, strength01) + nrm * Lerp(0.2f, 0.65f, NextFloat());
                    SpawnParticleWithVelocity(
                        hitPos,
                        gritVel,
                        nrm,
                        new Vector3(0.95f, 0.42f, 0.18f),
                        KickParticleKind.GritFleck,
                        Lerp(0.025f, 0.055f, NextFloat()),
                        Lerp(0.04f, 0.08f, NextFloat()),
                        Lerp(0.12f, 0.22f, NextFloat()),
                        Lerp(0.35f, 0.65f, NextFloat()),
                        1.2f,
                        2.2f,
                        1.05f);
                }
            }
        }

        public void Step(float dt, Vector3 windVel, Vector3 planetUp)
        {
            if (dt <= 0f)
                return;

            Vector3 up = SafeNormalize(planetUp, Vector3.Up);

            int active = 0;
            for (int i = 0; i < MaxParticles; i++)
            {
                if (!_particles[i].Active)
                    continue;

                ref KickParticleState p = ref _particles[i];
                p.AgeSec += dt;
                if (p.AgeSec >= p.LifetimeSec)
                {
                    p.Active = false;
                    continue;
                }

                active++;
                float dragFactor = (float)Math.Exp(-p.Drag * dt);
                p.Velocity += windVel * (0.35f * dt);
                p.Velocity *= dragFactor;
                if (p.Kind == KickParticleKind.GritFleck || p.Kind == KickParticleKind.WetSpray)
                    p.Velocity += up * (-9.81f * p.GravityScale * dt);
                else
                    p.Velocity += up * (-2.2f * p.GravityScale * dt);

                p.WorldPos += ToVector3D(p.Velocity) * dt;
                p.SpinAngle += p.SpinRate * dt;
            }
            ActiveCount = active;
        }

        public int PackCameraRelative(Vector3D camPos, double maxDrawDistM, KickParticleGpu[] dst)
        {
            if (dst == null)
                return 0;

            int count = 0;
            double maxD2 = maxDrawDistM > 0 ? maxDrawDistM * maxDrawDistM : double.MaxValue;
            for (int i = 0; i < MaxParticles && count < dst.Length; i++)
            {
                if (!_particles[i].Active)
                    continue;

                ref KickParticleState p = ref _particles[i];
                Vector3D rel = p.WorldPos - camPos;
                if (rel.LengthSquared() > maxD2)
                    continue;

                float ageNorm = p.LifetimeSec > 1e-4f ? Clamp01(p.AgeSec / p.LifetimeSec) : 1f;
                float radius = Lerp(p.StartRadiusM, p.EndRadiusM, ageNorm);

                dst[count++] = new KickParticleGpu
                {
                    PosX = (float)rel.X,
                    PosY = (float)rel.Y,
                    PosZ = (float)rel.Z,
                    HalfRadiusM = radius * 0.5f,
                    VelX = p.Velocity.X,
                    VelY = p.Velocity.Y,
                    VelZ = p.Velocity.Z,
                    AgeNorm01 = ageNorm,
                    ColorR = p.BaseTint.X,
                    ColorG = p.BaseTint.Y,
                    ColorB = p.BaseTint.Z,
                    PeakOpacity = p.PeakOpacity,
                    Kind = (float)p.Kind,
                    Seed = p.Seed,
                    SpinAngleRad = p.SpinAngle,
                    StretchFactor = p.StretchFactor,
                };
            }
            return count;
        }

        public void TriggerPreview(Vector3D camPos, Vector3D camForward, Vector3D planetUp, float wetLevel, float snowLevel)
        {
            Vector3 fwd = ToVector3(camForward);
            if (fwd.LengthSquared() < 1e-8f)
                fwd = Vector3.Forward;
            else
                fwd.Normalize();
            Vector3 up = ToVector3(planetUp);
            if (up.LengthSquared() < 1e-8f)
                up = Vector3.Up;
            else
                up.Normalize();

            Vector3D center = camPos + ToVector3D(fwd) * 10.0;
            var mat = SurfaceMaterialClassifier.Classify("Soil", "Dirt", snowLevel, wetLevel, true);
            Vector3 wheelVel = fwd * 12f;
            EmitWheelKick(center, up, wheelVel, up, 0.42f, 0.35f, mat, wetLevel, snowLevel, 0.05f);
            EmitFootKick(center + ToVector3D(fwd) * 1.5, fwd, up, true, mat, wetLevel, snowLevel);
        }

        public void Clear()
        {
            for (int i = 0; i < MaxParticles; i++)
                _particles[i].Active = false;
            ActiveCount = 0;
            _wheelEmitAccum = 0f;
            _downwashAccum = 0f;
            _gritEmitAccum = 0f;
        }

        void EmitSparseGrit(Vector3D pos, Vector3 wheelVel, Vector3 planetUp, int count, float opacity, float dt)
        {
            _gritEmitAccum += count * opacity * Math.Max(dt, 0.001f) * 6.5f;
            int emit = (int)_gritEmitAccum;
            if (emit <= 0)
                return;
            _gritEmitAccum -= emit;
            if (emit > count)
                emit = count;
            count = emit;
            Vector3 back = wheelVel;
            float speed = back.Length();
            if (speed > 1e-4f)
                back = -back / speed;
            else
                back = Vector3.Backward;

            for (int i = 0; i < count; i++)
                SpawnParticle(pos, back, planetUp, new Vector3(0.5f, 0.48f, 0.45f), KickParticleKind.GritFleck,
                    Lerp(0.03f, 0.07f, NextFloat()), Lerp(0.04f, 0.09f, NextFloat()),
                    opacity, 0.55f, 1.8f, 3.5f, 1.25f);
        }

        void SpawnParticleWithVelocity(
            Vector3D pos,
            Vector3 velocity,
            Vector3 up,
            Vector3 tint,
            KickParticleKind kind,
            float startR,
            float endR,
            float peakOpacity,
            float lifetime,
            float gravityScale,
            float drag,
            float stretch)
        {
            int idx = _ringWrite;
            _ringWrite = (_ringWrite + 1) % MaxParticles;

            if (_particles[idx].Active)
            {
                for (int scan = 0; scan < MaxParticles; scan++)
                {
                    int j = (_ringWrite + scan) % MaxParticles;
                    if (!_particles[j].Active)
                    {
                        idx = j;
                        break;
                    }
                }
            }

            bool wasActive = _particles[idx].Active;
            float maxAlpha = kind == KickParticleKind.GritFleck
                ? 0.65f
                : (kind == KickParticleKind.SnowPlume ? 0.26f : 0.24f);

            _particles[idx] = new KickParticleState
            {
                Active = true,
                WorldPos = pos + ToVector3D(up) * 0.04,
                Velocity = velocity,
                AgeSec = 0f,
                LifetimeSec = Math.Max(0.15f, lifetime),
                StartRadiusM = startR,
                EndRadiusM = endR,
                BaseTint = tint,
                PeakOpacity = Math.Min(maxAlpha, peakOpacity),
                Kind = kind,
                Seed = NextFloat(),
                SpinAngle = NextFloat() * 6.28f,
                SpinRate = Lerp(-4f, 4f, NextFloat()),
                StretchFactor = stretch,
                GravityScale = gravityScale,
                Drag = drag,
            };
            if (!wasActive)
                ActiveCount++;
        }

        void SpawnParticle(
            Vector3D pos,
            Vector3 dir,
            Vector3 up,
            Vector3 tint,
            KickParticleKind kind,
            float startR,
            float endR,
            float peakOpacity,
            float lifetime,
            float gravityScale,
            float drag,
            float stretch,
            float launchSpeedMin = 1.5f,
            float launchSpeedMax = 6.5f)
        {
            int idx = _ringWrite;
            _ringWrite = (_ringWrite + 1) % MaxParticles;

            if (_particles[idx].Active)
            {
                for (int scan = 0; scan < MaxParticles; scan++)
                {
                    int j = (_ringWrite + scan) % MaxParticles;
                    if (!_particles[j].Active)
                    {
                        idx = j;
                        break;
                    }
                }
            }

            Vector3 vel = SafeNormalize(dir, Vector3.Backward);

            float lift = kind == KickParticleKind.WetSpray ? Lerp(0.25f, 0.55f, NextFloat()) : kind == KickParticleKind.FineDust ? 0.12f : 0.22f;
            vel = vel * Lerp(launchSpeedMin, launchSpeedMax, NextFloat()) + SafeNormalize(up, Vector3.Up) * lift;

            bool wasActive = _particles[idx].Active;
            float maxAlpha = kind == KickParticleKind.GritFleck
                ? 0.65f
                : (kind == KickParticleKind.SnowPlume ? 0.24f : 0.22f);

            _particles[idx] = new KickParticleState
            {
                Active = true,
                WorldPos = pos + ToVector3D(up) * 0.04,
                Velocity = vel,
                AgeSec = 0f,
                LifetimeSec = Math.Max(0.15f, lifetime),
                StartRadiusM = startR,
                EndRadiusM = endR,
                BaseTint = tint,
                PeakOpacity = Math.Min(maxAlpha, peakOpacity),
                Kind = kind,
                Seed = NextFloat(),
                SpinAngle = NextFloat() * 6.28f,
                SpinRate = Lerp(-4f, 4f, NextFloat()),
                StretchFactor = stretch,
                GravityScale = gravityScale,
                Drag = drag,
            };
            if (!wasActive)
                ActiveCount++;
        }

        Vector3D ScatterHorizontal(Vector3D pos, Vector3 up, float widthM)
        {
            float r = Math.Max(0.05f, widthM * 0.45f);
            Vector3 upN = SafeNormalize(up, Vector3.Up);
            Vector3 right = Vector3.Cross(upN, Vector3.Forward);
            if (right.LengthSquared() < 1e-6f)
                right = Vector3.Cross(upN, Vector3.Right);
            right = SafeNormalize(right, Vector3.Right);
            Vector3 side = Vector3.Cross(upN, right);
            float a = NextFloat() * 6.2831853f;
            Vector3 off = right * ((float)Math.Cos(a) * r) + side * ((float)Math.Sin(a) * r);
            return pos + ToVector3D(off);
        }

        float NextFloat()
        {
            _rng ^= _rng << 13;
            _rng ^= _rng >> 17;
            _rng ^= _rng << 5;
            return (_rng & 0xFFFFFFu) / 16777215f;
        }

        static Vector3 ToVector3(Vector3D v) => new Vector3((float)v.X, (float)v.Y, (float)v.Z);
        static Vector3D ToVector3D(Vector3 v) => new Vector3D(v.X, v.Y, v.Z);

        static float Clamp01(float v)
        {
            if (v <= 0f) return 0f;
            if (v >= 1f) return 1f;
            return v;
        }

        static float Lerp(float a, float b, float t) => a + (b - a) * Clamp01(t);

        static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
        {
            float lenSq = v.LengthSquared();
            if (lenSq < 1e-8f)
                return fallback;
            return v / (float)Math.Sqrt(lenSq);
        }
    }
}