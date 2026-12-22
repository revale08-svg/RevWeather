using System;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Fixed pool of grid-local battle-wear decals (max 512). Rigidly tracked in block space,
    /// packed to camera-relative OBB instances each frame (zero allocations in hot paths).
    /// </summary>
    public sealed class GridWearTracker
    {
        public const int MaxDecals = 512;
        const float DedupeRadiusScale = 0.65f;

        struct GridWearEntry
        {
            public bool Active;
            public long GridId;
            public Vector3I BlockCell;
            public Vector3 LocalPos;
            public Vector3 LocalNormal;
            public Vector3 LocalTangent;
            public float RadiusM;
            public float DepthM;
            public GridWearKind Kind;
            public float Opacity;
            public float BaseOpacity;
            public Vector3D WorldPreviewPos;
            public float InitialHeat01;
            public float CooldownSec;
            public double BirthTimeSec;
            public float Seed;
            public float ScorchDarkness;
            public float SnowMelt01;
            public float Burial01;
            public bool IsWorldTerrain;
        }

        readonly GridWearEntry[] _entries = new GridWearEntry[MaxDecals];

        public void RecordBlockDamage(
            long gridId,
            Vector3I blockCell,
            Vector3 localPos,
            Vector3 localNormal,
            float damage,
            GridWearKind kind,
            double nowSec)
        {
            if (gridId == 0)
                return;
            damage = Math.Max(0f, damage);
            if (damage <= 1e-4f)
                return;

            float radius = Lerp(0.18f, 0.65f, Clamp01(damage));
            float depth = Lerp(0.04f, 0.22f, Clamp01(damage));
            float heat = Lerp(0.35f, 1f, Clamp01(damage));
            float opacity = Lerp(0.45f, 1f, Clamp01(damage));
            float darkness = Lerp(0.4f, 0.92f, Clamp01(damage));

            int idx = FindReinforceSlot(gridId, blockCell, localPos, radius);
            if (idx >= 0)
            {
                ref GridWearEntry e = ref _entries[idx];
                e.Kind = kind;
                e.CooldownSec = CooldownForKind(kind);
                e.BirthTimeSec = nowSec;
                e.InitialHeat01 = Math.Min(1f, Math.Max(e.InitialHeat01, heat) + 0.12f);
                e.Opacity = Math.Min(1f, Math.Max(e.Opacity, opacity) + 0.08f);
                e.BaseOpacity = Math.Max(e.BaseOpacity, e.Opacity);
                e.ScorchDarkness = Math.Max(e.ScorchDarkness, darkness);
                e.RadiusM = Math.Max(e.RadiusM, radius);
                e.DepthM = Math.Max(e.DepthM, depth);
                return;
            }

            AllocateEntry(
                gridId,
                blockCell,
                localPos,
                localNormal,
                PerpendicularTan(localNormal, localPos),
                radius,
                depth,
                kind,
                opacity,
                heat,
                CooldownForKind(kind),
                nowSec,
                darkness,
                FracSeed(gridId, blockCell, localPos));
        }

        public void RecordBlockIntegrity(long gridId, Vector3I blockCell, float damageRatio)
        {
            damageRatio = Clamp01(damageRatio);
            for (int i = 0; i < MaxDecals; i++)
            {
                if (!_entries[i].Active || _entries[i].GridId != gridId || _entries[i].BlockCell != blockCell)
                    continue;

                if (damageRatio <= 0.02f)
                {
                    if (_entries[i].Kind == GridWearKind.BallisticScorch
                        || _entries[i].Kind == GridWearKind.BlastCrater
                        || _entries[i].Kind == GridWearKind.LaserSear)
                    {
                        _entries[i].Active = false;
                        continue;
                    }
                    if (_entries[i].Kind == GridWearKind.ThrusterPadScorch)
                        _entries[i].Opacity *= 0.35f;
                }
                else if (damageRatio < 0.25f)
                {
                    _entries[i].Opacity = _entries[i].BaseOpacity * (damageRatio / 0.25f);
                    if (_entries[i].Opacity < 0.05f)
                        _entries[i].Active = false;
                }
            }
        }

        public void RecordThrusterPadHit(
            long gridId,
            Vector3I blockCell,
            Vector3 localPos,
            Vector3 localNormal,
            float radiusM,
            float strength01,
            ThrusterPlumeClass plumeClass,
            double nowSec,
            float snowLevel = 0f,
            float dt = 0.05f)
        {
            if (gridId == 0 || plumeClass == ThrusterPlumeClass.Atmospheric)
                return;

            strength01 = Clamp01(strength01);
            float radius = Math.Max(0.25f, radiusM) * Lerp(0.6f, 1.1f, strength01);
            float maxOpacity = Lerp(0.72f, 0.96f, strength01);
            float targetOpacity = maxOpacity * (0.45f + 0.55f * strength01);
            float heat = strength01 * (plumeClass == ThrusterPlumeClass.Prototech ? 0.95f : plumeClass == ThrusterPlumeClass.Hydrogen ? 0.82f : 0.55f);
            float maxHeat = plumeClass == ThrusterPlumeClass.Prototech ? 1f : plumeClass == ThrusterPlumeClass.Hydrogen ? 0.92f : 0.62f;
            float darkness = Lerp(0.55f, 0.9f, strength01);
            float snowMelt = Clamp01(snowLevel * 1.15f);
            float ramp = Clamp01(Math.Max(dt, 0.001f) * 1.45f);

            int idx = FindReinforceSlot(gridId, blockCell, localPos, radius);
            if (idx >= 0)
            {
                ref GridWearEntry e = ref _entries[idx];
                e.Kind = GridWearKind.ThrusterPadScorch;
                e.Opacity = Lerp(e.Opacity, targetOpacity, ramp);
                e.InitialHeat01 = Lerp(e.InitialHeat01, maxHeat * strength01, ramp);
                e.BaseOpacity = Math.Max(e.BaseOpacity, e.Opacity);
                e.ScorchDarkness = Math.Max(e.ScorchDarkness, darkness);
                e.RadiusM = Lerp(e.RadiusM, radius, ramp);
                e.SnowMelt01 = Math.Max(e.SnowMelt01, snowMelt);
                e.CooldownSec = CooldownForKind(GridWearKind.ThrusterPadScorch);
                e.BirthTimeSec = nowSec;
                return;
            }

            float initOpacity = Math.Min(maxOpacity, maxOpacity * Math.Max(0.32f, strength01 * 0.55f));
            AllocateEntry(
                gridId,
                blockCell,
                localPos,
                localNormal,
                PerpendicularTan(localNormal, localPos),
                radius,
                Lerp(0.02f, 0.08f, strength01),
                GridWearKind.ThrusterPadScorch,
                initOpacity,
                heat,
                CooldownForKind(GridWearKind.ThrusterPadScorch),
                nowSec,
                darkness,
                FracSeed(gridId, blockCell, localPos),
                default,
                snowMelt);
        }

        public void RecordThrusterTerrainHit(
            Vector3D worldPos,
            Vector3 worldNormal,
            float radiusM,
            float strength01,
            ThrusterPlumeClass plumeClass,
            float snowLevel,
            bool isSnowyTerrain,
            float dt,
            double nowSec)
        {
            strength01 = Clamp01(strength01);
            float targetRadius = Math.Max(1.65f, radiusM * 1.85f);
            float depth = Math.Max(0.45f, targetRadius * 0.42f);
            float snowMelt = Math.Max(Clamp01(snowLevel * 1.15f), isSnowyTerrain ? 0.92f : 0f);
            GridWearKind kind = plumeClass == ThrusterPlumeClass.Atmospheric
                ? GridWearKind.ThrusterAtmoScour
                : GridWearKind.ThrusterTerrainScorch;

            float maxOpacity;
            float darkness;
            float maxHeat;
            float cooldown;
            switch (plumeClass)
            {
                case ThrusterPlumeClass.Hydrogen:
                    maxOpacity = 0.96f;
                    darkness = 0.96f;
                    maxHeat = 0.98f;
                    cooldown = 22f;
                    break;
                case ThrusterPlumeClass.Prototech:
                    maxOpacity = 0.98f;
                    darkness = 0.94f;
                    maxHeat = 1.00f;
                    cooldown = 26f;
                    break;
                case ThrusterPlumeClass.Ion:
                    maxOpacity = 0.72f;
                    darkness = 0.65f;
                    maxHeat = 0.62f;
                    cooldown = 16f;
                    break;
                default:
                    maxOpacity = 0.78f;
                    darkness = 0.0f;
                    maxHeat = 0.0f;
                    cooldown = 0f;
                    break;
            }

            float targetOpacity = maxOpacity * (0.45f + 0.55f * strength01);
            float ramp = Clamp01(Math.Max(dt, 0.001f) * 1.45f);
            Vector3 n = worldNormal;
            if (n.LengthSquared() < 1e-8f)
                n = Vector3.Up;
            else
                n.Normalize();

            int idx = FindTerrainReinforceSlot(kind, worldPos, targetRadius);
            if (idx >= 0)
            {
                ref GridWearEntry e = ref _entries[idx];
                e.Opacity = Lerp(e.Opacity, targetOpacity, ramp);
                e.InitialHeat01 = Lerp(e.InitialHeat01, maxHeat * strength01, ramp);
                e.Burial01 = Math.Max(0f, e.Burial01 - dt * 1.8f);
                e.RadiusM = Lerp(e.RadiusM, targetRadius, ramp);
                e.DepthM = Math.Max(e.DepthM, depth);
                e.SnowMelt01 = Math.Max(e.SnowMelt01, snowMelt);
                e.BirthTimeSec = nowSec;
                e.BaseOpacity = Math.Max(e.BaseOpacity, e.Opacity);
                e.ScorchDarkness = Math.Max(e.ScorchDarkness, darkness);
                e.CooldownSec = cooldown;
                return;
            }

            float initOpacity = Math.Min(maxOpacity, maxOpacity * Math.Max(0.32f, strength01 * 0.55f));
            AllocateEntry(
                0,
                Vector3I.Zero,
                Vector3.Zero,
                n,
                PerpendicularTan(n, ToVector3(worldPos)),
                targetRadius,
                depth,
                kind,
                initOpacity,
                maxHeat * strength01,
                cooldown,
                nowSec,
                darkness,
                FracSeed(0, Vector3I.Zero, ToVector3(worldPos)),
                worldPos,
                snowMelt);
        }

        public void RecordTerrainExplosion(Vector3D worldPos, Vector3 worldNormal, float radiusM, float snowLevel, double nowSec)
        {
            Vector3 n = worldNormal;
            if (n.LengthSquared() < 1e-8f)
                n = Vector3.Up;
            else
                n.Normalize();
            float r = Math.Max(0.5f, radiusM);
            float depth = Math.Max(0.45f, radiusM * 0.45f);
            AllocateEntry(
                0,
                Vector3I.Zero,
                Vector3.Zero,
                n,
                PerpendicularTan(n, ToVector3(worldPos)),
                r,
                depth,
                GridWearKind.BlastCrater,
                1f,
                1f,
                CooldownForKind(GridWearKind.BlastCrater),
                nowSec,
                0.88f,
                FracSeed(0, Vector3I.Zero, ToVector3(worldPos)),
                worldPos,
                Clamp01(snowLevel));
        }

        public void AdvanceWeatherDecay(float dt, float snowRate01, float rainRate01, float dustRate01, float snowLevel)
        {
            if (dt <= 0f)
                return;

            snowRate01 = Clamp01(snowRate01);
            rainRate01 = Clamp01(rainRate01);
            dustRate01 = Clamp01(dustRate01);

            float burialRate = 1f / 900f;
            if (snowRate01 >= 0.15f)
                burialRate = Math.Max(burialRate, 1f / Lerp(280f, 140f, snowRate01));
            if (dustRate01 >= 0.15f)
                burialRate = Math.Max(burialRate, 1f / Lerp(320f, 180f, dustRate01));
            if (rainRate01 >= 0.15f)
                burialRate = Math.Max(burialRate, 1f / Lerp(480f, 300f, rainRate01));

            if (snowLevel > 0.35f && snowRate01 < 0.15f)
                burialRate *= 1f + Clamp01(snowLevel) * 0.25f;

            float snowCoolAccel = snowRate01 >= 0.15f ? dt * snowRate01 * 1.35f : 0f;
            float rainCoolAccel = rainRate01 >= 0.15f ? dt * rainRate01 : 0f;

            for (int i = 0; i < MaxDecals; i++)
            {
                if (!_entries[i].Active)
                    continue;

                bool weatherAffected = _entries[i].GridId == 0 && _entries[i].IsWorldTerrain;
                if (!weatherAffected && _entries[i].Kind != GridWearKind.ThrusterPadScorch)
                    continue;

                _entries[i].Burial01 = Clamp01(_entries[i].Burial01 + burialRate * dt);
                if (snowCoolAccel > 0f || rainCoolAccel > 0f)
                    _entries[i].BirthTimeSec -= snowCoolAccel + rainCoolAccel;

                if (_entries[i].Burial01 >= 1f)
                    _entries[i].Active = false;
            }
        }

        public void RecordExplosion(
            long gridId,
            Vector3I blockCell,
            Vector3 localPos,
            Vector3 localNormal,
            float radiusM,
            double nowSec)
        {
            float r = Math.Max(0.5f, radiusM);
            AllocateEntry(
                gridId,
                blockCell,
                localPos,
                localNormal,
                PerpendicularTan(localNormal, localPos),
                r,
                Lerp(0.12f, 0.35f, Clamp01(r / 4f)),
                GridWearKind.BlastCrater,
                1f,
                1f,
                CooldownForKind(GridWearKind.BlastCrater),
                nowSec,
                0.88f,
                FracSeed(gridId, blockCell, localPos));
        }

        public void PruneClosedGrid(long gridId)
        {
            for (int i = 0; i < MaxDecals; i++)
            {
                if (_entries[i].Active && _entries[i].GridId == gridId)
                    _entries[i].Active = false;
            }
        }

        public static float ComputeBlackbodyHeat01(float initialHeat, double ageSec, float cooldownSec)
        {
            if (initialHeat <= 0f || cooldownSec <= 1e-4f)
                return 0f;
            float t = (float)(ageSec / cooldownSec);
            if (t >= 1f)
                return 0f;
            float s = 1f - t;
            if (s <= 0f)
                return 0f;
            return initialHeat * (float)Math.Pow(s, 2.2);
        }

        public int PackCameraRelative(
            double nowSec,
            Vector3D camPos,
            double maxDrawDistM,
            GridMatrixResolver gridMatrixLookup,
            GridWearDecalGpu[] dst,
            float strengthScale)
        {
            return PackCameraRelativeCore(nowSec, camPos, maxDrawDistM, gridMatrixLookup, null, dst, strengthScale);
        }

        public int PackCameraRelative(
            double nowSec,
            Vector3D camPos,
            double maxDrawDistM,
            Func<long, MatrixD?> gridMatrixLookup,
            GridWearDecalGpu[] dst,
            float strengthScale)
        {
            return PackCameraRelativeCore(nowSec, camPos, maxDrawDistM, null, gridMatrixLookup, dst, strengthScale);
        }

        int PackCameraRelativeCore(
            double nowSec,
            Vector3D camPos,
            double maxDrawDistM,
            GridMatrixResolver gridMatrixResolver,
            Func<long, MatrixD?> gridMatrixFunc,
            GridWearDecalGpu[] dst,
            float strengthScale)
        {
            if (dst == null)
                return 0;

            int count = 0;
            double maxD2 = maxDrawDistM > 0 ? maxDrawDistM * maxDrawDistM : double.MaxValue;

            for (int i = 0; i < MaxDecals && count < dst.Length; i++)
            {
                if (!_entries[i].Active)
                    continue;

                Vector3D worldCenter;
                Vector3 axisX;
                Vector3 axisY;
                Vector3 axisZ;
                if (_entries[i].GridId == 0)
                {
                    worldCenter = _entries[i].WorldPreviewPos;
                    axisZ = _entries[i].LocalNormal;
                    axisX = _entries[i].LocalTangent;
                }
                else
                {
                    MatrixD worldM = MatrixD.Identity;
                    bool haveMatrix = false;
                    if (gridMatrixResolver != null)
                        haveMatrix = gridMatrixResolver(_entries[i].GridId, out worldM);
                    else if (gridMatrixFunc != null)
                    {
                        MatrixD? worldOpt = gridMatrixFunc(_entries[i].GridId);
                        if (worldOpt.HasValue)
                        {
                            worldM = worldOpt.Value;
                            haveMatrix = true;
                        }
                    }

                    if (!haveMatrix)
                    {
                        _entries[i].Active = false;
                        continue;
                    }

                    worldCenter = Vector3D.Transform(_entries[i].LocalPos, worldM);
                    axisX = Vector3.TransformNormal(_entries[i].LocalTangent, worldM);
                    axisZ = Vector3.TransformNormal(_entries[i].LocalNormal, worldM);
                }

                NormalizeRef(ref axisZ);
                axisY = Vector3.Cross(axisZ, axisX);
                if (axisY.LengthSquared() < 1e-8f)
                    axisY = PerpendicularTan(axisZ, axisZ);
                NormalizeRef(ref axisY);
                axisX = Vector3.Cross(axisY, axisZ);
                NormalizeRef(ref axisX);

                Vector3D centerCamRel = worldCenter - camPos;
                if (centerCamRel.LengthSquared() > maxD2)
                    continue;

                float hx = Math.Max(0.05f, _entries[i].RadiusM);
                float hy = Math.Max(0.05f, _entries[i].RadiusM);
                float hz = Math.Max(0.02f, _entries[i].DepthM);

                float ccx = (float)centerCamRel.X;
                float ccy = (float)centerCamRel.Y;
                float ccz = (float)centerCamRel.Z;

                float inv0x = axisX.X / hx;
                float inv0y = axisX.Y / hx;
                float inv0z = axisX.Z / hx;
                float inv0w = -(inv0x * ccx + inv0y * ccy + inv0z * ccz);

                float inv1x = axisY.X / hy;
                float inv1y = axisY.Y / hy;
                float inv1z = axisY.Z / hy;
                float inv1w = -(inv1x * ccx + inv1y * ccy + inv1z * ccz);

                float inv2x = axisZ.X / hz;
                float inv2y = axisZ.Y / hz;
                float inv2z = axisZ.Z / hz;
                float inv2w = -(inv2x * ccx + inv2y * ccy + inv2z * ccz);

                float age = (float)Math.Max(0.0, nowSec - _entries[i].BirthTimeSec);
                float heat = ComputeBlackbodyHeat01(_entries[i].InitialHeat01, age, _entries[i].CooldownSec);
                float burialFade = 1f - Smoothstep(0.15f, 1.0f, _entries[i].Burial01);
                float opacity = Clamp01(_entries[i].Opacity * strengthScale * burialFade);

                GridWearKind kind = _entries[i].Kind;
                float normalDepth = hz;
                float emissiveIntensity = heat * 1.15f;
                if (kind == GridWearKind.ThrusterTerrainScorch)
                {
                    normalDepth = 0.85f;
                    emissiveIntensity = 1.15f;
                }
                else if (kind == GridWearKind.ThrusterAtmoScour)
                {
                    normalDepth = 0.55f;
                    emissiveIntensity = 0f;
                }

                dst[count++] = new GridWearDecalGpu
                {
                    WorldRow0X = axisX.X * hx,
                    WorldRow0Y = axisY.X * hy,
                    WorldRow0Z = axisZ.X * hz,
                    CenterCamRelX = ccx,
                    WorldRow1X = axisX.Y * hx,
                    WorldRow1Y = axisY.Y * hy,
                    WorldRow1Z = axisZ.Y * hz,
                    CenterCamRelY = ccy,
                    WorldRow2X = axisX.Z * hx,
                    WorldRow2Y = axisY.Z * hy,
                    WorldRow2Z = axisZ.Z * hz,
                    CenterCamRelZ = ccz,
                    InvRow0X = inv0x,
                    InvRow0Y = inv0y,
                    InvRow0Z = inv0z,
                    InvRow0W = inv0w,
                    InvRow1X = inv1x,
                    InvRow1Y = inv1y,
                    InvRow1Z = inv1z,
                    InvRow1W = inv1w,
                    InvRow2X = inv2x,
                    InvRow2Y = inv2y,
                    InvRow2Z = inv2z,
                    InvRow2W = inv2w,
                    Kind = (float)kind,
                    Opacity = opacity,
                    HeatGlow01 = heat,
                    Seed = _entries[i].Seed,
                    ScorchDarkness = _entries[i].ScorchDarkness,
                    NormalDepth = normalDepth,
                    EmissiveIntensity = emissiveIntensity,
                    SnowMelt01 = _entries[i].SnowMelt01,
                };
            }

            return count;
        }

        public void TriggerPreview(Vector3D camPos, Vector3D camForward, Vector3D planetUp, double nowSec)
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
            Vector3 right = Vector3.Cross(up, fwd);
            if (right.LengthSquared() < 1e-8f)
                right = Vector3.Right;
            else
                right.Normalize();

            Vector3D hitWorld = camPos + ToVector3D(fwd) * 8.0 + ToVector3D(up) * 0.2;
            Vector3 normal = -up;

            AllocateEntry(
                0,
                Vector3I.Zero,
                Vector3.Zero,
                normal,
                right,
                1.8f,
                0.28f,
                GridWearKind.BlastCrater,
                1f,
                1f,
                CooldownForKind(GridWearKind.BlastCrater),
                nowSec,
                0.9f,
                0.37f,
                hitWorld);

            AllocateEntry(
                0,
                Vector3I.Zero,
                Vector3.Zero,
                normal,
                fwd,
                1.1f,
                0.06f,
                GridWearKind.ThrusterPadScorch,
                0.85f,
                0.92f,
                CooldownForKind(GridWearKind.ThrusterPadScorch),
                nowSec,
                0.75f,
                0.61f,
                hitWorld + ToVector3D(right) * 1.2);
        }

        public void TriggerPreviewAtSurface(
            Vector3D worldPos,
            Vector3 worldNormal,
            long gridId,
            Vector3I blockCell,
            MatrixD? gridWorldInv,
            double nowSec)
        {
            Vector3 n = worldNormal;
            if (n.LengthSquared() < 1e-8f)
                n = Vector3.Up;
            else
                n.Normalize();
            Vector3 localPos = Vector3.Zero;
            if (gridId != 0 && gridWorldInv.HasValue)
            {
                localPos = (Vector3)Vector3D.Transform(worldPos, gridWorldInv.Value);
                n = Vector3.TransformNormal(n, gridWorldInv.Value);
                if (n.LengthSquared() < 1e-8f)
                    n = Vector3.Up;
                else
                    n.Normalize();
            }
            Vector3 t = PerpendicularTan(n, gridId != 0 ? localPos : ToVector3(worldPos));
            Vector3 fwdTan = PerpendicularTan(n, t);
            AllocateEntry(
                gridId,
                blockCell,
                localPos,
                n,
                t,
                2.4f,
                Math.Max(0.45f, 2.4f * 0.42f),
                GridWearKind.ThrusterTerrainScorch,
                0.92f,
                0.92f,
                22f,
                nowSec,
                0.96f,
                0.55f,
                worldPos,
                0.85f);
            AllocateEntry(
                gridId,
                blockCell,
                localPos,
                n,
                fwdTan,
                1.6f,
                Math.Max(0.45f, 1.6f * 0.45f),
                GridWearKind.BlastCrater,
                0.95f,
                0.88f,
                CooldownForKind(GridWearKind.BlastCrater),
                nowSec,
                0.88f,
                0.42f,
                worldPos + ToVector3D(fwdTan) * 2.2,
                0.75f);
        }

        public void Clear()
        {
            for (int i = 0; i < MaxDecals; i++)
                _entries[i].Active = false;
        }

        int FindTerrainReinforceSlot(GridWearKind kind, Vector3D worldPos, float targetRadius)
        {
            float dedupe = 0.55f * targetRadius;
            double dedupeSq = (double)dedupe * dedupe;
            for (int i = 0; i < MaxDecals; i++)
            {
                if (!_entries[i].Active || _entries[i].GridId != 0 || _entries[i].Kind != kind)
                    continue;
                double dx = _entries[i].WorldPreviewPos.X - worldPos.X;
                double dy = _entries[i].WorldPreviewPos.Y - worldPos.Y;
                double dz = _entries[i].WorldPreviewPos.Z - worldPos.Z;
                double distSq = dx * dx + dy * dy + dz * dz;
                float mergeR = Math.Max(_entries[i].RadiusM, targetRadius);
                double mergeSq = (double)(0.55f * mergeR) * (0.55f * mergeR);
                if (distSq <= mergeSq || distSq <= dedupeSq)
                    return i;
            }
            return -1;
        }

        int FindReinforceSlot(long gridId, Vector3I cell, Vector3 localPos, float radius)
        {
            float dedupe = DedupeRadiusScale * radius;
            float dedupeSq = dedupe * dedupe;
            for (int i = 0; i < MaxDecals; i++)
            {
                if (!_entries[i].Active || _entries[i].GridId != gridId || _entries[i].BlockCell != cell)
                    continue;
                Vector3 d = _entries[i].LocalPos - localPos;
                if (d.LengthSquared() <= dedupeSq)
                    return i;
            }
            return -1;
        }

        void AllocateEntry(
            long gridId,
            Vector3I blockCell,
            Vector3 localPos,
            Vector3 localNormal,
            Vector3 localTangent,
            float radiusM,
            float depthM,
            GridWearKind kind,
            float opacity,
            float heat01,
            float cooldownSec,
            double nowSec,
            float scorchDarkness,
            float seed,
            Vector3D worldPreviewPos = default,
            float snowMelt01 = 0f)
        {
            int idx = -1;
            int oldest = 0;
            double oldestBirth = double.MaxValue;
            for (int i = 0; i < MaxDecals; i++)
            {
                if (!_entries[i].Active)
                {
                    idx = i;
                    break;
                }
                if (_entries[i].BirthTimeSec < oldestBirth)
                {
                    oldestBirth = _entries[i].BirthTimeSec;
                    oldest = i;
                }
            }
            if (idx < 0)
                idx = oldest;

            Vector3 n = localNormal;
            if (n.LengthSquared() < 1e-8f)
                n = Vector3.Up;
            else
                n.Normalize();

            _entries[idx] = new GridWearEntry
            {
                Active = true,
                GridId = gridId,
                BlockCell = blockCell,
                LocalPos = localPos,
                LocalNormal = n,
                LocalTangent = localTangent,
                RadiusM = radiusM,
                DepthM = depthM,
                Kind = kind,
                Opacity = Clamp01(opacity),
                BaseOpacity = Clamp01(opacity),
                WorldPreviewPos = gridId == 0 ? worldPreviewPos : Vector3D.Zero,
                InitialHeat01 = Clamp01(heat01),
                CooldownSec = cooldownSec,
                BirthTimeSec = nowSec,
                Seed = seed,
                ScorchDarkness = scorchDarkness,
                SnowMelt01 = Clamp01(snowMelt01),
                Burial01 = 0f,
                IsWorldTerrain = gridId == 0,
            };
        }

        static float CooldownForKind(GridWearKind kind)
        {
            switch (kind)
            {
                case GridWearKind.BallisticScorch: return 10f;
                case GridWearKind.BlastCrater: return 22f;
                case GridWearKind.LaserSear: return 16f;
                case GridWearKind.ThrusterPadScorch: return 14f;
                case GridWearKind.ThrusterTerrainScorch: return 22f;
                case GridWearKind.ThrusterAtmoScour: return 0f;
                default: return 12f;
            }
        }

        static Vector3 PerpendicularTan(Vector3 normal, Vector3 hint)
        {
            Vector3 t = Vector3.Cross(normal, hint);
            if (t.LengthSquared() < 1e-8f)
                t = Vector3.Cross(normal, Vector3.Right);
            if (t.LengthSquared() < 1e-8f)
                t = Vector3.Right;
            t.Normalize();
            return t;
        }

        static void NormalizeRef(ref Vector3 v)
        {
            float lenSq = v.LengthSquared();
            if (lenSq > 1e-12f)
                v /= (float)Math.Sqrt(lenSq);
        }

        static float FracSeed(long gridId, Vector3I cell, Vector3 pos)
        {
            uint h = 2166136261u;
            h = (h ^ (uint)gridId) * 16777619u;
            h = (h ^ (uint)cell.X) * 16777619u;
            h = (h ^ (uint)cell.Y) * 16777619u;
            h = (h ^ (uint)cell.Z) * 16777619u;
            h = (h ^ (uint)(pos.X * 1000f)) * 16777619u;
            return (h & 0xFFFFu) / 65535f;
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

        static float Smoothstep(float edge0, float edge1, float x)
        {
            float t = Clamp01((x - edge0) / Math.Max(edge1 - edge0, 1e-6f));
            return t * t * (3f - 2f * t);
        }
    }
}