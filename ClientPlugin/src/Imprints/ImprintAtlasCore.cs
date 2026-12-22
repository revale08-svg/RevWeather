using System;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Hardware-toroidal surface-imprint atlas state (CPU side). Zero heap allocations in
    /// BeginFrame / Record* / Build*; stamps queued for GPU CsApplyStamps (max 128/frame).
    /// </summary>
    public sealed class ImprintAtlasCore
    {
        public const int MaxStampsPerFrame = 128;
        public const int DecaySlices = 16;
        public const float EmptyAltSentinel = -1e9f;
        public const int AtlasSizeHigh = 1024;
        public const float TexelSizeHigh = 0.10f;
        public const int AtlasSizeLow = 512;
        public const float TexelSizeLow = 0.15f;
        public const int MaxWheelSlots = 64;
        const float WheelTimeoutSec = 1.5f;
        const float MaxSegmentLenM = 4.5f;
        const float MaxSegmentDtSec = 0.75f;
        const float TreadPeriodM = 0.42f;
        const float CurvatureClearDot = 0.996f;

        struct WheelSlot
        {
            public long EntityId;
            public bool Active;
            public double LastTimeSec;
            public double PrevU;
            public double PrevV;
            public float PrevAltRelM;
            public float TreadPhase;
        }

        readonly ImprintStampGpu[] _pendingStamps = new ImprintStampGpu[MaxStampsPerFrame];
        readonly WheelSlot[] _wheels = new WheelSlot[MaxWheelSlots];
        int _pendingStampCount;

        public Vector3D AnchorPos { get; private set; }
        public Vector3D AtlasUp { get; private set; }
        public Vector3D AtlasE1 { get; private set; }
        public Vector3D AtlasE2 { get; private set; }
        public long PlanetId { get; private set; }
        public Vector3D PlanetCenter { get; private set; }
        public double PlanetRefRadius { get; private set; }

        public int CenterCellU { get; private set; }
        public int CenterCellV { get; private set; }
        public int OldCenterCellU { get; private set; }
        public int OldCenterCellV { get; private set; }
        public int AtlasSize { get; private set; }
        public float TexelSize { get; private set; }

        public bool HasActiveContent { get; private set; }
        public float ActiveContentTimerSec { get; private set; }
        public int DecaySliceCursor { get; private set; }

        public bool NeedsFullClear { get; private set; }
        public bool NeedsStripClear { get; private set; }

        public float RutDecayDelta { get; private set; }
        public float ScorchDecayDelta { get; private set; }
        public float MeltDecayDelta { get; private set; }
        public float WeatherSnowHealFactor { get; private set; }

        public int PendingStampCount => _pendingStampCount;

        float _timeSec;
        bool _initialized;
        bool _clearRequested;
        float _snowRate01;
        float _dustRate01;
        float _rainRate01;
        float _strengthScale = 1f;

        public static void GetResolution(QualityPreset q, out int size, out float texelSize)
        {
            if (q == QualityPreset.Low)
            {
                size = AtlasSizeLow;
                texelSize = TexelSizeLow;
            }
            else
            {
                size = AtlasSizeHigh;
                texelSize = TexelSizeHigh;
            }
        }

        public void BeginFrame(
            double dt,
            bool enabled,
            bool hasPlanet,
            long planetId,
            Vector3D planetCenter,
            double planetRefRadius,
            Vector3D camPos,
            Vector3D planetUp,
            Vector3D planetE1,
            Vector3D planetE2,
            QualityPreset quality,
            float snowRate01,
            float dustRate01,
            float rainRate01)
        {
            float dtF = (float)Math.Max(0.0, dt);
            _timeSec += dtF;
            _snowRate01 = Clamp01(snowRate01);
            _dustRate01 = Clamp01(dustRate01);
            _rainRate01 = Clamp01(rainRate01);

            NeedsFullClear = _clearRequested;
            _clearRequested = false;
            NeedsStripClear = false;

            if (!enabled || !hasPlanet)
            {
                if (_initialized)
                {
                    HasActiveContent = false;
                    ActiveContentTimerSec = 0f;
                }
                return;
            }

            int newSize;
            float newTexel;
            GetResolution(quality, out newSize, out newTexel);

            Vector3D up = NormalizeSafe(planetUp, Vector3D.Up);
            Vector3D e1 = NormalizeSafe(planetE1, Vector3D.Right);
            Vector3D e2 = NormalizeSafe(planetE2, Vector3D.Backward);
            if (Math.Abs(Vector3D.Dot(e1, up)) > 0.9)
                BuildTangentBasis(up, out e1, out e2);

            bool planetSwitch = _initialized && planetId != PlanetId;
            bool resize = _initialized && (newSize != AtlasSize || Math.Abs(newTexel - TexelSize) > 1e-6f);
            bool curvatureDrift = _initialized && Vector3D.Dot(AtlasUp, up) < CurvatureClearDot;
            bool precisionReanchor = _initialized && (camPos - AnchorPos).LengthSquared() > 2048.0 * 2048.0;

            if (!_initialized || planetSwitch || resize || curvatureDrift || precisionReanchor)
            {
                Reanchor(camPos, up, e1, e2, planetCenter, planetRefRadius, planetId, newSize, newTexel);
                NeedsFullClear = true;
                ClearWheelSlots();
                ComputeDecayRates(dtF);
                TickActiveTimer(dtF);
                return;
            }

            Vector3D rel = camPos - AnchorPos;
            double camU = Vector3D.Dot(rel, AtlasE1);
            double camV = Vector3D.Dot(rel, AtlasE2);
            int newCenterU = (int)Math.Floor(camU / TexelSize);
            int newCenterV = (int)Math.Floor(camV / TexelSize);

            int dU = newCenterU - CenterCellU;
            int dV = newCenterV - CenterCellV;
            int half = AtlasSize / 2;
            if (Math.Abs(dU) >= half || Math.Abs(dV) >= half)
            {
                Reanchor(camPos, up, e1, e2, planetCenter, planetRefRadius, planetId, AtlasSize, TexelSize);
                NeedsFullClear = true;
                ClearWheelSlots();
                ComputeDecayRates(dtF);
                TickActiveTimer(dtF);
                return;
            }

            OldCenterCellU = CenterCellU;
            OldCenterCellV = CenterCellV;
            if (newCenterU != CenterCellU || newCenterV != CenterCellV)
            {
                CenterCellU = newCenterU;
                CenterCellV = newCenterV;
                NeedsStripClear = true;
            }

            PlanetCenter = planetCenter;
            PlanetRefRadius = planetRefRadius;

            ComputeDecayRates(dtF);
            if (HasActiveContent)
                DecaySliceCursor = (DecaySliceCursor + 1) % DecaySlices;

            ExpireWheelSlots(_timeSec);
            TickActiveTimer(dtF);
        }

        void Reanchor(
            Vector3D camPos,
            Vector3D up,
            Vector3D e1,
            Vector3D e2,
            Vector3D planetCenter,
            double planetRefRadius,
            long planetId,
            int atlasSize,
            float texelSize)
        {
            AnchorPos = camPos;
            AtlasUp = up;
            AtlasE1 = e1;
            AtlasE2 = e2;
            PlanetCenter = planetCenter;
            PlanetRefRadius = planetRefRadius;
            PlanetId = planetId;
            AtlasSize = atlasSize;
            TexelSize = texelSize;
            CenterCellU = 0;
            CenterCellV = 0;
            OldCenterCellU = 0;
            OldCenterCellV = 0;
            _initialized = true;
        }

        void ComputeDecayRates(float dt)
        {
            float sliceScale = DecaySlices * Math.Max(dt, 1e-4f);
            float rutLife = 720f;
            float scorchLife = 1200f;
            float meltHotLife = 24f;

            WeatherSnowHealFactor = 0f;
            if (_snowRate01 >= 0.35f)
            {
                rutLife = Lerp(240f, 120f, _snowRate01);
                WeatherSnowHealFactor = Lerp(0.15f, 0.42f, _snowRate01) * sliceScale;
            }
            else if (_dustRate01 >= 0.35f)
            {
                rutLife = Lerp(300f, 180f, _dustRate01);
                WeatherSnowHealFactor = Lerp(0.08f, 0.22f, _dustRate01) * sliceScale;
            }

            RutDecayDelta = sliceScale / Math.Max(rutLife, 1f);
            ScorchDecayDelta = sliceScale / Math.Max(scorchLife, 1f);
            if (_rainRate01 >= 0.2f)
                ScorchDecayDelta *= 1f + _rainRate01 * (1200f / 300f);

            MeltDecayDelta = sliceScale / Math.Max(meltHotLife, 1f);
        }

        void TickActiveTimer(float dt)
        {
            if (!HasActiveContent)
            {
                ActiveContentTimerSec = 0f;
                return;
            }

            ActiveContentTimerSec -= dt;
            float maxLife = _snowRate01 >= 0.35f || _dustRate01 >= 0.35f ? 240f : 900f;
            if (ActiveContentTimerSec <= 0f)
            {
                HasActiveContent = false;
                ActiveContentTimerSec = 0f;
            }
            else if (ActiveContentTimerSec > maxLife)
                ActiveContentTimerSec = maxLife;
        }

        void TouchActiveContent()
        {
            HasActiveContent = true;
            float maxLife = _snowRate01 >= 0.35f || _dustRate01 >= 0.35f ? 240f : 900f;
            if (ActiveContentTimerSec < maxLife)
                ActiveContentTimerSec = maxLife;
        }

        public void RecordWheelContact(
            long wheelEntityId,
            Vector3D worldPos,
            Vector3D normal,
            Vector3D forward,
            float halfWidthM,
            float speedMps,
            float slip01,
            SurfaceMaterialInfo mat,
            bool isTerrain,
            double nowSec)
        {
            if (!_initialized)
                return;

            bool allowStamp = isTerrain || mat.IsSnowy || mat.Softness01 >= 0.35f;
            if (!allowStamp)
                return;

            double u;
            double v;
            float altRel;
            WorldToAtlas(worldPos, out u, out v, out altRel);

            int slotIdx = FindOrAllocWheelSlot(wheelEntityId);
            ref WheelSlot slot = ref _wheels[slotIdx];
            float dtSeg = (float)Math.Max(0.0, nowSec - slot.LastTimeSec);

            if (slot.Active && slot.EntityId == wheelEntityId)
            {
                double du = u - slot.PrevU;
                double dv = v - slot.PrevV;
                double dist = Math.Sqrt(du * du + dv * dv);
                if (dist < MaxSegmentLenM && dtSeg < MaxSegmentDtSec && dist > 0.02)
                {
                    float rut = ComputeRutStrength(mat, speedMps, slip01, isTerrain);
                    if (rut > 0.01f)
                    {
                        float segAltRelM = (slot.PrevAltRelM + altRel) * 0.5f;
                        QueueCapsuleStamp(
                            slot.PrevU,
                            slot.PrevV,
                            u,
                            v,
                            segAltRelM,
                            halfWidthM,
                            rut,
                            0f,
                            0f,
                            mat.Softness01,
                            ImprintStampKind.TireRut,
                            isTerrain,
                            hasTread: true,
                            isLeftFoot: false,
                            slot.TreadPhase,
                            (float)mat.MaterialClass,
                            0f);

                        float segLen = (float)dist;
                        slot.TreadPhase += segLen / TreadPeriodM;
                        if (slot.TreadPhase > 1000f)
                            slot.TreadPhase -= 1000f;
                    }
                }
            }

            slot.EntityId = wheelEntityId;
            slot.Active = true;
            slot.LastTimeSec = nowSec;
            slot.PrevU = u;
            slot.PrevV = v;
            slot.PrevAltRelM = altRel;
        }

        public void RecordFootstep(
            Vector3D worldPos,
            Vector3D forward,
            bool isLeftFoot,
            bool isRunning,
            SurfaceMaterialInfo mat,
            bool isTerrain)
        {
            if (!_initialized)
                return;
            if (!isTerrain && !mat.IsSnowy && mat.Softness01 < 0.35f)
                return;

            double u;
            double v;
            float altRel;
            WorldToAtlas(worldPos, out u, out v, out altRel);

            Vector3 fwd = forward;
            if (fwd.LengthSquared() < 1e-8f)
                fwd = Vector3.Forward;
            else
                fwd.Normalize();

            Vector3 atE1 = ToVector3(AtlasE1);
            Vector3 atE2 = ToVector3(AtlasE2);
            float fx = Vector3.Dot(fwd, atE1);
            float fy = Vector3.Dot(fwd, atE2);
            float fl = (float)Math.Sqrt(fx * fx + fy * fy);
            if (fl < 1e-5f)
            {
                fx = 1f;
                fy = 0f;
                fl = 1f;
            }
            fx /= fl;
            fy /= fl;

            float halfLen = isRunning ? 0.21f : 0.18f;
            float rut = Lerp(0.45f, 0.78f, mat.Softness01) * (isRunning ? 1.15f : 1f);

            double su = u - fx * halfLen;
            double sv = v - fy * halfLen;
            double eu = u + fx * halfLen;
            double ev = v + fy * halfLen;

            QueueCapsuleStamp(
                su,
                sv,
                eu,
                ev,
                altRel,
                0.11f,
                rut,
                0f,
                0f,
                mat.Softness01,
                ImprintStampKind.Footprint,
                isTerrain,
                hasTread: false,
                isLeftFoot: isLeftFoot,
                0f,
                (float)ImprintMaterialClass.BootPrint,
                0f);
        }

        public void RecordThrusterHit(
            Vector3D worldPos,
            float radiusM,
            float strength01,
            ThrusterPlumeClass plumeClass,
            bool isTerrain,
            double dt)
        {
            if (!_initialized)
                return;

            float frameBoost = (float)Math.Min(1.0, Math.Max(0.0, dt) * 60.0);
            strength01 *= frameBoost;
            if (strength01 <= 1e-4f)
                return;

            double u;
            double v;
            float altRel;
            WorldToAtlas(worldPos, out u, out v, out altRel);

            float rut = 0f;
            float scorch = 0f;
            float melt = 0f;
            float heat = 0f;
            var kind = ImprintStampKind.ThrusterScorch;

            strength01 = Clamp01(strength01);
            switch (plumeClass)
            {
                case ThrusterPlumeClass.Hydrogen:
                    scorch = 0.92f * strength01;
                    melt = 0.92f * strength01;
                    heat = 0.95f * strength01;
                    break;
                case ThrusterPlumeClass.Atmospheric:
                    rut = 0.35f * strength01;
                    melt = 0.45f * strength01;
                    break;
                case ThrusterPlumeClass.Ion:
                    scorch = 0.38f * strength01;
                    melt = 0.72f * strength01;
                    heat = 0.65f * strength01;
                    break;
                case ThrusterPlumeClass.Prototech:
                    scorch = 0.80f * strength01;
                    melt = 0.98f * strength01;
                    heat = 1f * strength01;
                    break;
            }

            float r = Math.Max(0.35f, radiusM);
            QueueRadialStamp(u, v, altRel, r, rut, scorch, melt, 0.35f, kind, isTerrain, (float)ImprintMaterialClass.Rock, heat);
        }

        public void RecordExplosionGround(Vector3D worldPos, float radiusM, bool isTerrain)
        {
            if (!_initialized)
                return;

            double u;
            double v;
            float altRel;
            WorldToAtlas(worldPos, out u, out v, out altRel);

            float r = Math.Max(1f, radiusM);
            QueueRadialStamp(u, v, altRel, r, 0.75f, 0.92f, 0.55f, 0.5f, ImprintStampKind.BlastScorch, isTerrain, (float)ImprintMaterialClass.Dirt, 0.85f);
        }

        public void TriggerPreview(Vector3D camPos, Vector3 camForward, Vector3 planetUp, double planetRefRadius, Vector3D planetCenter)
        {
            Vector3 up = planetUp;
            if (up.LengthSquared() < 1e-8f)
                up = Vector3.Up;
            else
                up.Normalize();

            Vector3 fwd = camForward;
            if (fwd.LengthSquared() < 1e-8f)
                fwd = Vector3.Forward;
            else
                fwd.Normalize();
            fwd -= up * Vector3.Dot(fwd, up);
            if (fwd.LengthSquared() < 1e-8f)
                fwd = Vector3.Cross(up, Vector3.Right);
            if (fwd.LengthSquared() < 1e-8f)
                fwd = Vector3.Cross(up, Vector3.Forward);
            fwd.Normalize();

            Vector3D groundCenter = camPos + ToVector3D(fwd) * 12.0;
            TriggerPreviewAtGround(groundCenter, fwd, up, planetRefRadius, planetCenter);
        }

        public void TriggerPreviewAtGround(Vector3D groundCenter, Vector3 fwdHoriz, Vector3 planetUp, double planetRefRadius, Vector3D planetCenter)
        {
            if (!_initialized)
            {
                int sz;
                float ts;
                GetResolution(QualityPreset.Balanced, out sz, out ts);
                Vector3D initUp = NormalizeSafe(ToVector3D(planetUp), Vector3D.Up);
                Vector3D e1 = Vector3D.Right;
                Vector3D e2 = Vector3D.Backward;
                BuildTangentBasis(initUp, out e1, out e2);
                Reanchor(groundCenter, initUp, e1, e2, planetCenter, planetRefRadius, 1L, sz, ts);
            }

            Vector3 fwd = fwdHoriz;
            if (fwd.LengthSquared() < 1e-8f)
                fwd = Vector3.Forward;
            else
                fwd.Normalize();
            Vector3 up = planetUp;
            if (up.LengthSquared() < 1e-8f)
                up = Vector3.Up;
            else
                up.Normalize();
            Vector3 right = Vector3.Cross(up, fwd);
            if (right.LengthSquared() < 1e-8f)
                right = Vector3.Right;
            else
                right.Normalize();

            Vector3D center = groundCenter;
            Vector3D leftStart = center - ToVector3D(right) * 1.2 + ToVector3D(fwd) * 2.0;
            Vector3D leftEnd = center - ToVector3D(right) * 1.2 + ToVector3D(fwd) * 14.0;
            Vector3D rightStart = center + ToVector3D(right) * 1.2 + ToVector3D(fwd) * 2.0;
            Vector3D rightEnd = center + ToVector3D(right) * 1.2 + ToVector3D(fwd) * 14.0;

            var sand = SurfaceMaterialClassifier.Classify("Soil", "Dirt", 0f, 0f, true);
            RecordWheelContact(1001, leftStart, up, fwd, 0.38f, 8f, 0.1f, sand, true, _timeSec);
            RecordWheelContact(1002, rightStart, up, fwd, 0.38f, 8f, 0.1f, sand, true, _timeSec + 0.001);
            for (int s = 0; s < 6; s++)
            {
                double t = s / 5.0;
                Vector3D a = Vector3D.Lerp(leftStart, leftEnd, t);
                Vector3D b = Vector3D.Lerp(rightStart, rightEnd, t);
                RecordWheelContact(1001, a, up, fwd, 0.38f, 8f, 0.05f, sand, true, _timeSec + 0.01 * (s + 1));
                RecordWheelContact(1002, b, up, fwd, 0.38f, 8f, 0.05f, sand, true, _timeSec + 0.01 * (s + 1) + 0.0005);
            }

            for (int f = 0; f < 8; f++)
            {
                Vector3D footPos = center + ToVector3D(fwd) * (2f + f * 1.1f) + ToVector3D(right) * ((f & 1) == 0 ? -0.28f : 0.28f);
                RecordFootstep(footPos, fwd, (f & 1) == 0, f >= 4, sand, true);
            }

            Vector3D thrusterPos = center + ToVector3D(fwd) * 3.5;
            RecordThrusterHit(thrusterPos, 2.8f, 1f, ThrusterPlumeClass.Hydrogen, true, 0.016);

            PlanetCenter = planetCenter;
            PlanetRefRadius = planetRefRadius;
        }

        public ImprintAtlasCbData BuildAtlasCb(
            Vector3D camPos,
            bool enabled,
            bool stencilOn,
            bool hasPlanet,
            bool debugOverlay,
            float strengthScale,
            float timeSec)
        {
            _strengthScale = Math.Max(0f, strengthScale);
            Vector3D rel = camPos - AnchorPos;
            float camOffU = (float)Vector3D.Dot(rel, AtlasE1);
            float camOffV = (float)Vector3D.Dot(rel, AtlasE2);
            float halfSpan = 0.5f * AtlasSize * TexelSize;
            float camAlt = ComputeAltRelM(camPos);

            float fadeStart = halfSpan * 0.82f;
            float fadeWidth = Math.Max(halfSpan - fadeStart, 0.01f);

            float flags = PackFlags(enabled, stencilOn, hasPlanet, debugOverlay);

            return new ImprintAtlasCbData
            {
                CamOffU = camOffU,
                CamOffV = camOffV,
                InvTexelSize = TexelSize > 1e-6f ? 1f / TexelSize : 0f,
                AtlasSizeF = AtlasSize,
                CenterWorldU = CenterCellU * TexelSize,
                CenterWorldV = CenterCellV * TexelSize,
                HalfSpanMeters = halfSpan,
                EnabledFlags = flags,
                AtlasE1X = (float)AtlasE1.X,
                AtlasE1Y = (float)AtlasE1.Y,
                AtlasE1Z = (float)AtlasE1.Z,
                CamAltRelAtlas = camAlt,
                AtlasE2X = (float)AtlasE2.X,
                AtlasE2Y = (float)AtlasE2.Y,
                AtlasE2Z = (float)AtlasE2.Z,
                FadeStartRadius = fadeStart,
                AtlasUpX = (float)AtlasUp.X,
                AtlasUpY = (float)AtlasUp.Y,
                AtlasUpZ = (float)AtlasUp.Z,
                InvFadeWidth = 1f / fadeWidth,
                RutIntensityScale = _strengthScale,
                ScorchIntensityScale = _strengthScale,
                MeltIntensityScale = _strengthScale,
                TimeSeconds = timeSec,
                MaxDrawDist = halfSpan * 1.05f,
                EmissiveGlowScale = 1f,
                PuddleRutBoost = 0.52f,
            };
        }

        public ImprintUpdateCbData BuildUpdateCb(int mode, float timeSec)
        {
            int mask = AtlasSize > 0 ? AtlasSize - 1 : 0;
            int rowsPerSlice = AtlasSize > 0 ? AtlasSize / DecaySlices : 0;
            float halfSpan = 0.5f * AtlasSize * TexelSize;

            return new ImprintUpdateCbData
            {
                AtlasSize = AtlasSize,
                AtlasMask = mask,
                StampCount = _pendingStampCount,
                Mode = mode,
                OldCenterU = OldCenterCellU,
                OldCenterV = OldCenterCellV,
                NewCenterU = CenterCellU,
                NewCenterV = CenterCellV,
                TexelSizeM = TexelSize,
                InvTexelSizeM = TexelSize > 1e-6f ? 1f / TexelSize : 0f,
                DecaySliceStartRow = DecaySliceCursor * rowsPerSlice,
                DecaySliceRowCount = rowsPerSlice,
                RutDecayDelta = RutDecayDelta,
                ScorchDecayDelta = ScorchDecayDelta,
                MeltDecayDelta = MeltDecayDelta,
                WeatherSnowHealFactor = WeatherSnowHealFactor,
                CenterWorldU = CenterCellU * TexelSize,
                CenterWorldV = CenterCellV * TexelSize,
                HalfSpanM = halfSpan,
                TimeSeconds = timeSec,
            };
        }

        public void Clear()
        {
            _pendingStampCount = 0;
            ClearWheelSlots();
            HasActiveContent = false;
            ActiveContentTimerSec = 0f;
            _clearRequested = true;
            NeedsStripClear = false;
        }

        public int ConsumePendingStamps(ImprintStampGpu[] dst)
        {
            int n = _pendingStampCount;
            if (dst != null && n > 0)
            {
                int copy = Math.Min(n, dst.Length);
                Array.Copy(_pendingStamps, 0, dst, 0, copy);
                n = copy;
            }
            _pendingStampCount = 0;
            return n;
        }

        void WorldToAtlas(Vector3D worldPos, out double u, out double v, out float altRelM)
        {
            Vector3D rel = worldPos - AnchorPos;
            u = Vector3D.Dot(rel, AtlasE1);
            v = Vector3D.Dot(rel, AtlasE2);
            altRelM = ComputeAltRelM(worldPos);
        }

        float ComputeAltRelM(Vector3D worldPos)
        {
            if (PlanetRefRadius > 1.0)
                return (float)((worldPos - PlanetCenter).Length() - PlanetRefRadius);
            return (float)Vector3D.Dot(worldPos - AnchorPos, AtlasUp);
        }

        float ComputeRutStrength(SurfaceMaterialInfo mat, float speedMps, float slip01, bool isTerrain)
        {
            float baseSoft = Lerp(0.12f, 0.95f, mat.Softness01);
            if (!isTerrain)
                baseSoft *= 0.85f;
            float speedGate = Clamp01((speedMps - 0.4f) / 8f);
            float slipBoost = 1f + slip01 * 0.65f;
            return Clamp01(baseSoft * speedGate * slipBoost * _strengthScale);
        }

        void QueueCapsuleStamp(
            double su,
            double sv,
            double eu,
            double ev,
            float altRel,
            float halfWidth,
            float rut,
            float scorch,
            float melt,
            float softness,
            ImprintStampKind kind,
            bool isTerrain,
            bool hasTread,
            bool isLeftFoot,
            float treadPhase,
            float matClass,
            float heatBoost)
        {
            if (_pendingStampCount >= MaxStampsPerFrame)
                return;

            float flags = PackStampFlags(isTerrain, hasTread, isLeftFoot);
            _pendingStamps[_pendingStampCount++] = new ImprintStampGpu
            {
                StartU = (float)su,
                StartV = (float)sv,
                EndU = (float)eu,
                EndV = (float)ev,
                HalfWidthM = halfWidth,
                AltRelM = altRel,
                Kind = (float)kind,
                Softness01 = Clamp01(softness),
                RutStrength = Clamp01(rut),
                ScorchStrength = Clamp01(scorch),
                MeltStrength = Clamp01(melt),
                Flags = flags,
                TreadPhaseStart = treadPhase,
                TreadFreq = 1f / TreadPeriodM,
                MaterialClass = matClass,
                HeatBoost = Clamp01(heatBoost),
            };
            TouchActiveContent();
        }

        void QueueRadialStamp(
            double u,
            double v,
            float altRel,
            float radiusM,
            float rut,
            float scorch,
            float melt,
            float softness,
            ImprintStampKind kind,
            bool isTerrain,
            float matClass,
            float heatBoost)
        {
            QueueCapsuleStamp(u, v, u, v, altRel, radiusM, rut, scorch, melt, softness, kind, isTerrain, false, false, 0f, matClass, heatBoost);
        }

        int FindOrAllocWheelSlot(long entityId)
        {
            int freeIdx = -1;
            int oldestIdx = 0;
            double oldestTime = double.MaxValue;
            for (int i = 0; i < MaxWheelSlots; i++)
            {
                if (_wheels[i].Active && _wheels[i].EntityId == entityId)
                    return i;
                if (!_wheels[i].Active && freeIdx < 0)
                    freeIdx = i;
                if (_wheels[i].LastTimeSec < oldestTime)
                {
                    oldestTime = _wheels[i].LastTimeSec;
                    oldestIdx = i;
                }
            }
            return freeIdx >= 0 ? freeIdx : oldestIdx;
        }

        void ExpireWheelSlots(double nowSec)
        {
            for (int i = 0; i < MaxWheelSlots; i++)
            {
                if (_wheels[i].Active && nowSec - _wheels[i].LastTimeSec > WheelTimeoutSec)
                    _wheels[i].Active = false;
            }
        }

        void ClearWheelSlots()
        {
            for (int i = 0; i < MaxWheelSlots; i++)
                _wheels[i].Active = false;
        }

        static float PackFlags(bool active, bool stencilOn, bool hasPlanet, bool debugOverlay)
        {
            int f = (active ? 1 : 0) | (stencilOn ? 2 : 0) | (hasPlanet ? 4 : 0) | (debugOverlay ? 8 : 0);
            return f;
        }

        static float PackStampFlags(bool isTerrain, bool hasTread, bool isLeftFoot)
        {
            int f = (isTerrain ? 1 : 0) | (hasTread ? 2 : 0) | (isLeftFoot ? 4 : 0);
            return f;
        }

        static Vector3D NormalizeSafe(Vector3D v, Vector3D fallback)
        {
            double lenSq = v.LengthSquared();
            if (lenSq < 1e-12)
                return fallback;
            return v / Math.Sqrt(lenSq);
        }

        static void BuildTangentBasis(Vector3D up, out Vector3D e1, out Vector3D e2)
        {
            Vector3D refAxis = Math.Abs(up.Y) < 0.99 ? Vector3D.Up : Vector3D.Right;
            e1 = Vector3D.Normalize(Vector3D.Cross(refAxis, up));
            e2 = Vector3D.Normalize(Vector3D.Cross(up, e1));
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
    }
}