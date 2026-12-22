using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Revale.Weather
{
    /// <summary>
    /// Per-block physically based lighting optics parameters persisted in MyModStorageComponent
    /// and synchronized between Torch server and Pulsar clients.
    /// </summary>
    public struct LightOpticsSettings
    {
        public float Distance;
        public float BeamAngleDeg;
        public float Penumbra;
        public float EmitterRadius;
        public float SpotFalloff;
        public bool HasCustomOptics;
    }

    /// <summary>
    /// Pure physically based lighting optics model, constant-volume wide-cone guardrails,
    /// Frostbite angular penumbra math, storage codec, and little-endian multiplayer packet codec.
    /// Compiles cleanly under WEATHER_NO_GAME with zero SharpDX/Render11/Sandbox/Harmony dependencies.
    /// </summary>
    public static class LightOpticsModel
    {
        public const float MinBeamAngleDeg = 16f;
        public const float MaxBeamAngleDeg = 120f;
        public const float DefaultPenumbra = 0.35f;

        public const float DefaultLargeSpotEmitterRadius = 0.45f;
        public const float DefaultSmallSpotEmitterRadius = 0.18f;
        public const float DefaultLargeInteriorEmitterRadius = 0.15f;
        public const float DefaultSmallInteriorEmitterRadius = 0.06f;
        public const float MaxSpotEmitterRadius = 1.50f;
        public const float MaxInteriorEmitterRadius = 1.00f;

        public const float MinSpotFalloff = 0.5f;
        public const float MaxSpotFalloff = 3.0f;
        public const float DefaultSpotFalloff = 1.5f;

        public const float MinConeBaseRadius = 60f;
        public const float MaxConeBaseRadius = 220f;
        public const float MinOpticalDistance = 120f;
        public const float MaxOpticalDistance = 400f;
        public const float MinLargeInteriorRadius = 20f;
        public const float MaxLargeInteriorRadius = 60f;

        public const float DefaultMaxConeBaseRadius = 115f;
        public const float DefaultMaxOpticalDistance = 300f;
        public const int DefaultMaxVisibleSpotlights = 128;
        public const int DefaultMaxShadowedSpotlights = 16;
        public const float DefaultMaxLargeInteriorRadius = 40f;
        public const int MaxBatchPacketEntries = 128;

        public static readonly Guid StorageGuid = new Guid("7E4C9A12-3B85-4F2D-9C61-8A0D5E3F21B4");
        public const ushort NetChannelId = 48721;
        public const uint PacketMagic = 0x52574C31u; // "RWL1"
        public const byte MsgUpdateBlock = 0x01;
        public const byte MsgRequestSync = 0x02;
        public const byte MsgBatchSync = 0x03;
        public const byte MsgServerLimits = 0x04;

        private const float DefaultSpotConeDeg = 52f;
        private const int UpdatePacketLength = 33;       // 4B magic + 1B type + 8B entityId + 5*4B floats
        private const int BatchHeaderLength = 7;         // 4B magic + 1B type + 2B count
        private const int BatchEntryLength = 28;         // 8B entityId + 5*4B floats
        private const int SyncReqHeaderLength = 7;       // 4B magic + 1B type + 2B count
        private const int ServerLimitsPacketLength = 18; // 4B magic + 1B type + 1B enableFlag + 3*4B floats
        private const NumberStyles StrictFloatStyle =
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatUIntUnion
        {
            [FieldOffset(0)] public float FloatValue;
            [FieldOffset(0)] public uint UIntValue;
        }

        public static LightOpticsSettings CreateDefault(
            bool isReflector,
            bool isLargeGrid,
            float defRadiusDefault,
            float defConeDeg,
            float defFalloffDefault)
        {
            float dist = (IsFinite(defRadiusDefault) && defRadiusDefault > 0f)
                ? defRadiusDefault
                : (isReflector ? 120f : 3.6f);

            float cone = (IsFinite(defConeDeg) && defConeDeg > 0f)
                ? Clamp(defConeDeg, MinBeamAngleDeg, MaxBeamAngleDeg)
                : DefaultSpotConeDeg;

            float emitter = isReflector
                ? (isLargeGrid ? DefaultLargeSpotEmitterRadius : DefaultSmallSpotEmitterRadius)
                : (isLargeGrid ? DefaultLargeInteriorEmitterRadius : DefaultSmallInteriorEmitterRadius);

            float falloff = (IsFinite(defFalloffDefault) && defFalloffDefault > 0f)
                ? Clamp(defFalloffDefault, MinSpotFalloff, MaxSpotFalloff)
                : DefaultSpotFalloff;

            return new LightOpticsSettings
            {
                Distance = dist,
                BeamAngleDeg = cone,
                Penumbra = DefaultPenumbra,
                EmitterRadius = emitter,
                SpotFalloff = falloff,
                HasCustomOptics = false,
            };
        }

        public static float ComputeSliderMaxDistance(float defMax, float maxOpticalDist)
        {
            float safeDefMax = (IsFinite(defMax) && defMax > 0f) ? defMax : 120f;
            float safeCap = (IsFinite(maxOpticalDist) && maxOpticalDist > 0f) ? maxOpticalDist : DefaultMaxOpticalDistance;
            float expanded = Math.Min(safeDefMax * 1.5f, safeCap);
            return Math.Max(safeDefMax, expanded);
        }

        public static float ComputeEffectiveRange(
            float requestedDist,
            float beamAngleDeg,
            float defMin,
            float sliderMax,
            float maxConeBaseRadius)
        {
            float safeMin = (IsFinite(defMin) && defMin >= 0.1f) ? defMin : 0.1f;
            float safeMax = (IsFinite(sliderMax) && sliderMax >= safeMin) ? sliderMax : safeMin;
            float safeReq = IsFinite(requestedDist) ? requestedDist : safeMin;
            float safeAngle = IsFinite(beamAngleDeg)
                ? Clamp(beamAngleDeg, MinBeamAngleDeg, MaxBeamAngleDeg)
                : DefaultSpotConeDeg;
            float safeBaseMax = (IsFinite(maxConeBaseRadius) && maxConeBaseRadius > 0f)
                ? maxConeBaseRadius
                : DefaultMaxConeBaseRadius;

            double halfRad = (double)safeAngle * (0.5 * Math.PI / 180.0);
            double tanHalf = Math.Tan(halfRad);
            float rCap = (float)(safeBaseMax / Math.Max(tanHalf, 1e-4));

            float capped = Math.Min(safeReq, rCap);
            return Clamp(capped, safeMin, safeMax);
        }

        public static float ComputeInteriorRadiusMax(bool isLargeGrid, float defMax, float maxLargeInteriorRadius)
        {
            float safeDefMax = (IsFinite(defMax) && defMax > 0f) ? defMax : 20f;
            if (!isLargeGrid)
                return safeDefMax;

            float safeCap = IsFinite(maxLargeInteriorRadius)
                ? Clamp(maxLargeInteriorRadius, 20f, 60f)
                : DefaultMaxLargeInteriorRadius;
            return Math.Max(safeDefMax, safeCap);
        }

        public static float ComputeInnerApertureCos(float beamAngleDeg, float penumbra)
        {
            float safeAngle = IsFinite(beamAngleDeg)
                ? Clamp(beamAngleDeg, MinBeamAngleDeg, MaxBeamAngleDeg)
                : DefaultSpotConeDeg;
            float safeP = IsFinite(penumbra) ? Clamp(penumbra, 0f, 1f) : DefaultPenumbra;

            double thetaOuter = (double)safeAngle * (0.5 * Math.PI / 180.0);
            double thetaInner = thetaOuter * (1.0 - 0.92 * (double)safeP);
            float cosOuter = (float)Math.Cos(thetaOuter);
            float cosInner = (float)Math.Cos(thetaInner);

            const float hi = 0.9999f;
            float lo = Math.Min(cosOuter + 0.002f, hi);
            return Clamp(cosInner, lo, hi);
        }

        public static float MapSpotFalloffToRender(float spotFalloff)
        {
            float safeFalloff = IsFinite(spotFalloff) ? spotFalloff : DefaultSpotFalloff;
            return Clamp(safeFalloff / 3.0f, 0.20f, 2.50f);
        }

        public static float ComputeHousingSpillRadius(float emitterRadius, float beamAngleDeg)
        {
            float safeEmit = IsFinite(emitterRadius)
                ? Clamp(emitterRadius, 0f, MaxSpotEmitterRadius)
                : 0f;
            float safeAngle = IsFinite(beamAngleDeg)
                ? Clamp(beamAngleDeg, MinBeamAngleDeg, MaxBeamAngleDeg)
                : DefaultSpotConeDeg;

            float sinHalf = (float)Math.Sin((double)safeAngle * (0.5 * Math.PI / 180.0));
            float raw = (1.6f + 3.0f * safeEmit) * (0.55f + 0.45f * sinHalf);
            return Clamp(raw, 1.2f, 6.0f);
        }

        public static LightOpticsSettings ClampSettings(
            LightOpticsSettings s,
            bool isReflector,
            bool isLargeGrid,
            float defMin,
            float defMax,
            float maxOpticalDist,
            float maxLargeInteriorRadius)
        {
            return ClampSettings(
                s, isReflector, isLargeGrid, defMin, defMax, maxOpticalDist, maxLargeInteriorRadius, opticsEnabled: true);
        }

        public static LightOpticsSettings ClampSettings(
            LightOpticsSettings s,
            bool isReflector,
            bool isLargeGrid,
            float defMin,
            float defMax,
            float maxOpticalDist,
            float maxLargeInteriorRadius,
            bool opticsEnabled)
        {
            float safeMin = (IsFinite(defMin) && defMin >= 0.1f) ? defMin : 0.1f;
            float safeDefMax = (IsFinite(defMax) && defMax >= safeMin)
                ? defMax
                : Math.Max(safeMin, isReflector ? 120f : 20f);
            float distMax = opticsEnabled
                ? (isReflector
                    ? ComputeSliderMaxDistance(safeDefMax, maxOpticalDist)
                    : ComputeInteriorRadiusMax(isLargeGrid, safeDefMax, maxLargeInteriorRadius))
                : safeDefMax;
            if (distMax < safeMin)
                distMax = safeMin;

            float maxEmit = isReflector ? MaxSpotEmitterRadius : MaxInteriorEmitterRadius;
            float defaultEmit = isReflector
                ? (isLargeGrid ? DefaultLargeSpotEmitterRadius : DefaultSmallSpotEmitterRadius)
                : (isLargeGrid ? DefaultLargeInteriorEmitterRadius : DefaultSmallInteriorEmitterRadius);

            s.Distance = IsFinite(s.Distance)
                ? Clamp(s.Distance, safeMin, distMax)
                : Clamp(safeDefMax, safeMin, distMax);
            s.BeamAngleDeg = IsFinite(s.BeamAngleDeg)
                ? Clamp(s.BeamAngleDeg, MinBeamAngleDeg, MaxBeamAngleDeg)
                : DefaultSpotConeDeg;
            s.Penumbra = IsFinite(s.Penumbra)
                ? Clamp(s.Penumbra, 0f, 1f)
                : DefaultPenumbra;
            s.EmitterRadius = IsFinite(s.EmitterRadius)
                ? Clamp(s.EmitterRadius, 0f, maxEmit)
                : defaultEmit;
            s.SpotFalloff = IsFinite(s.SpotFalloff)
                ? Clamp(s.SpotFalloff, MinSpotFalloff, MaxSpotFalloff)
                : DefaultSpotFalloff;

            return s;
        }

        public static void SanitizeServerLimits(
            ref float maxConeBaseRadius,
            ref float maxSpotDistance,
            ref float maxLargeInteriorRadius)
        {
            maxConeBaseRadius = IsFinite(maxConeBaseRadius)
                ? Clamp(maxConeBaseRadius, MinConeBaseRadius, MaxConeBaseRadius)
                : DefaultMaxConeBaseRadius;
            maxSpotDistance = IsFinite(maxSpotDistance)
                ? Clamp(maxSpotDistance, MinOpticalDistance, MaxOpticalDistance)
                : DefaultMaxOpticalDistance;
            maxLargeInteriorRadius = IsFinite(maxLargeInteriorRadius)
                ? Clamp(maxLargeInteriorRadius, MinLargeInteriorRadius, MaxLargeInteriorRadius)
                : DefaultMaxLargeInteriorRadius;
        }

        public static string FormatStorage(LightOpticsSettings s)
        {
            float d = IsFinite(s.Distance) ? s.Distance : 120f;
            float a = IsFinite(s.BeamAngleDeg) ? s.BeamAngleDeg : DefaultSpotConeDeg;
            float p = IsFinite(s.Penumbra) ? s.Penumbra : DefaultPenumbra;
            float e = IsFinite(s.EmitterRadius) ? s.EmitterRadius : 0f;
            float f = IsFinite(s.SpotFalloff) ? s.SpotFalloff : DefaultSpotFalloff;

            var ci = CultureInfo.InvariantCulture;
            return "v1|d=" + d.ToString("0.####", ci)
                + "|a=" + a.ToString("0.####", ci)
                + "|p=" + p.ToString("0.####", ci)
                + "|e=" + e.ToString("0.####", ci)
                + "|f=" + f.ToString("0.####", ci);
        }

        public static bool TryParseStorage(string raw, out LightOpticsSettings s)
        {
            s = default(LightOpticsSettings);
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string trimmed = raw.Trim();
            string[] tokens = trimmed.Split('|');
            if (tokens.Length != 6 || !string.Equals(tokens[0], "v1", StringComparison.Ordinal))
                return false;

            bool hasD = false, hasA = false, hasP = false, hasE = false, hasF = false;
            float d = 0f, a = 0f, p = 0f, e = 0f, f = 0f;

            for (int i = 1; i < tokens.Length; i++)
            {
                string tok = tokens[i];
                if (string.IsNullOrEmpty(tok))
                    return false;

                int eq = tok.IndexOf('=');
                if (eq <= 0 || eq >= tok.Length - 1)
                    return false;

                string key = tok.Substring(0, eq);
                string valStr = tok.Substring(eq + 1);

                float v;
                if (!float.TryParse(valStr, StrictFloatStyle, CultureInfo.InvariantCulture, out v) || !IsFinite(v))
                    return false;

                switch (key)
                {
                    case "d":
                        if (hasD) return false;
                        d = v;
                        hasD = true;
                        break;
                    case "a":
                        if (hasA) return false;
                        a = v;
                        hasA = true;
                        break;
                    case "p":
                        if (hasP) return false;
                        p = v;
                        hasP = true;
                        break;
                    case "e":
                        if (hasE) return false;
                        e = v;
                        hasE = true;
                        break;
                    case "f":
                        if (hasF) return false;
                        f = v;
                        hasF = true;
                        break;
                    default:
                        return false;
                }
            }

            if (!hasD || !hasA || !hasP || !hasE || !hasF)
                return false;

            s = new LightOpticsSettings
            {
                Distance = d,
                BeamAngleDeg = a,
                Penumbra = p,
                EmitterRadius = e,
                SpotFalloff = f,
                HasCustomOptics = true,
            };
            return true;
        }

        public static byte[] EncodeUpdatePacket(long entityId, LightOpticsSettings s)
        {
            var buf = new byte[UpdatePacketLength];
            WriteUInt32LE(buf, 0, PacketMagic);
            buf[4] = MsgUpdateBlock;
            WriteInt64LE(buf, 5, entityId);
            WriteSingleLE(buf, 13, IsFinite(s.Distance) ? s.Distance : 120f);
            WriteSingleLE(buf, 17, IsFinite(s.BeamAngleDeg) ? s.BeamAngleDeg : DefaultSpotConeDeg);
            WriteSingleLE(buf, 21, IsFinite(s.Penumbra) ? s.Penumbra : DefaultPenumbra);
            WriteSingleLE(buf, 25, IsFinite(s.EmitterRadius) ? s.EmitterRadius : 0f);
            WriteSingleLE(buf, 29, IsFinite(s.SpotFalloff) ? s.SpotFalloff : DefaultSpotFalloff);
            return buf;
        }

        public static bool TryDecodeUpdatePacket(byte[] data, out long entityId, out LightOpticsSettings s)
        {
            entityId = 0L;
            s = default(LightOpticsSettings);

            if (data == null || data.Length != UpdatePacketLength)
                return false;
            if (ReadUInt32LE(data, 0) != PacketMagic || data[4] != MsgUpdateBlock)
                return false;

            long id = ReadInt64LE(data, 5);
            float d = ReadSingleLE(data, 13);
            float a = ReadSingleLE(data, 17);
            float p = ReadSingleLE(data, 21);
            float e = ReadSingleLE(data, 25);
            float f = ReadSingleLE(data, 29);

            if (!IsFinite(d) || !IsFinite(a) || !IsFinite(p) || !IsFinite(e) || !IsFinite(f))
                return false;

            entityId = id;
            s = new LightOpticsSettings
            {
                Distance = d,
                BeamAngleDeg = a,
                Penumbra = p,
                EmitterRadius = e,
                SpotFalloff = f,
                HasCustomOptics = true,
            };
            return true;
        }

        public static byte[] EncodeBatchPacket(
            IReadOnlyList<KeyValuePair<long, LightOpticsSettings>> items,
            int offset,
            int count)
        {
            int actualCount = 0;
            if (items != null && count > 0 && offset >= 0 && offset < items.Count)
            {
                int remaining = items.Count - offset;
                actualCount = Math.Min(Math.Min(count, remaining), MaxBatchPacketEntries);
            }

            var buf = new byte[BatchHeaderLength + actualCount * BatchEntryLength];
            WriteUInt32LE(buf, 0, PacketMagic);
            buf[4] = MsgBatchSync;
            WriteUInt16LE(buf, 5, (ushort)actualCount);

            int pos = BatchHeaderLength;
            for (int i = 0; i < actualCount; i++)
            {
                KeyValuePair<long, LightOpticsSettings> item = items[offset + i];
                LightOpticsSettings s = item.Value;
                WriteInt64LE(buf, pos, item.Key);
                WriteSingleLE(buf, pos + 8, IsFinite(s.Distance) ? s.Distance : 120f);
                WriteSingleLE(buf, pos + 12, IsFinite(s.BeamAngleDeg) ? s.BeamAngleDeg : DefaultSpotConeDeg);
                WriteSingleLE(buf, pos + 16, IsFinite(s.Penumbra) ? s.Penumbra : DefaultPenumbra);
                WriteSingleLE(buf, pos + 20, IsFinite(s.EmitterRadius) ? s.EmitterRadius : 0f);
                WriteSingleLE(buf, pos + 24, IsFinite(s.SpotFalloff) ? s.SpotFalloff : DefaultSpotFalloff);
                pos += BatchEntryLength;
            }
            return buf;
        }

        public static bool TryDecodeBatchPacket(byte[] data, List<KeyValuePair<long, LightOpticsSettings>> dst)
        {
            if (data == null || dst == null || data.Length < BatchHeaderLength)
                return false;
            if (ReadUInt32LE(data, 0) != PacketMagic || data[4] != MsgBatchSync)
                return false;

            int entryCount = ReadUInt16LE(data, 5);
            if (entryCount > MaxBatchPacketEntries)
                return false;

            int expectedLen = BatchHeaderLength + entryCount * BatchEntryLength;
            if (data.Length != expectedLen)
                return false;

            // Validate all entries before mutating dst so failed packets never leave partial state
            int pos = BatchHeaderLength;
            for (int i = 0; i < entryCount; i++)
            {
                if (!IsFinite(ReadSingleLE(data, pos + 8))
                    || !IsFinite(ReadSingleLE(data, pos + 12))
                    || !IsFinite(ReadSingleLE(data, pos + 16))
                    || !IsFinite(ReadSingleLE(data, pos + 20))
                    || !IsFinite(ReadSingleLE(data, pos + 24)))
                {
                    return false;
                }
                pos += BatchEntryLength;
            }

            dst.Clear();
            pos = BatchHeaderLength;
            for (int i = 0; i < entryCount; i++)
            {
                long id = ReadInt64LE(data, pos);
                var s = new LightOpticsSettings
                {
                    Distance = ReadSingleLE(data, pos + 8),
                    BeamAngleDeg = ReadSingleLE(data, pos + 12),
                    Penumbra = ReadSingleLE(data, pos + 16),
                    EmitterRadius = ReadSingleLE(data, pos + 20),
                    SpotFalloff = ReadSingleLE(data, pos + 24),
                    HasCustomOptics = true,
                };
                dst.Add(new KeyValuePair<long, LightOpticsSettings>(id, s));
                pos += BatchEntryLength;
            }
            return true;
        }

        public static byte[] EncodeSyncRequestPacket(IReadOnlyList<long> entityIds)
        {
            int actualCount = 0;
            if (entityIds != null && entityIds.Count > 0)
                actualCount = Math.Min(entityIds.Count, MaxBatchPacketEntries);

            var buf = new byte[SyncReqHeaderLength + actualCount * 8];
            WriteUInt32LE(buf, 0, PacketMagic);
            buf[4] = MsgRequestSync;
            WriteUInt16LE(buf, 5, (ushort)actualCount);

            int pos = SyncReqHeaderLength;
            for (int i = 0; i < actualCount; i++)
            {
                WriteInt64LE(buf, pos, entityIds[i]);
                pos += 8;
            }
            return buf;
        }

        public static bool TryDecodeSyncRequestPacket(byte[] data, List<long> dst)
        {
            if (data == null || dst == null || data.Length < SyncReqHeaderLength)
                return false;
            if (ReadUInt32LE(data, 0) != PacketMagic || data[4] != MsgRequestSync)
                return false;

            int idCount = ReadUInt16LE(data, 5);
            if (idCount > MaxBatchPacketEntries)
                return false;

            int expectedLen = SyncReqHeaderLength + idCount * 8;
            if (data.Length != expectedLen)
                return false;

            dst.Clear();
            int pos = SyncReqHeaderLength;
            for (int i = 0; i < idCount; i++)
            {
                dst.Add(ReadInt64LE(data, pos));
                pos += 8;
            }
            return true;
        }

        public static byte[] EncodeServerLimitsPacket(
            bool enableOptics,
            float maxConeBaseRadius,
            float maxSpotDistance,
            float maxLargeInteriorRadius)
        {
            SanitizeServerLimits(ref maxConeBaseRadius, ref maxSpotDistance, ref maxLargeInteriorRadius);

            var buf = new byte[ServerLimitsPacketLength];
            WriteUInt32LE(buf, 0, PacketMagic);
            buf[4] = MsgServerLimits;
            buf[5] = enableOptics ? (byte)1 : (byte)0;
            WriteSingleLE(buf, 6, maxConeBaseRadius);
            WriteSingleLE(buf, 10, maxSpotDistance);
            WriteSingleLE(buf, 14, maxLargeInteriorRadius);
            return buf;
        }

        public static bool TryDecodeServerLimitsPacket(
            byte[] payload,
            out bool enableOptics,
            out float maxConeBaseRadius,
            out float maxSpotDistance,
            out float maxLargeInteriorRadius)
        {
            enableOptics = false;
            maxConeBaseRadius = 0f;
            maxSpotDistance = 0f;
            maxLargeInteriorRadius = 0f;

            if (payload == null || payload.Length != ServerLimitsPacketLength)
                return false;
            if (ReadUInt32LE(payload, 0) != PacketMagic || payload[4] != MsgServerLimits)
                return false;

            byte flag = payload[5];
            if (flag != 0 && flag != 1)
                return false;

            float cone = ReadSingleLE(payload, 6);
            float dist = ReadSingleLE(payload, 10);
            float interior = ReadSingleLE(payload, 14);

            if (!IsFinite(cone) || cone < MinConeBaseRadius || cone > MaxConeBaseRadius)
                return false;
            if (!IsFinite(dist) || dist < MinOpticalDistance || dist > MaxOpticalDistance)
                return false;
            if (!IsFinite(interior) || interior < MinLargeInteriorRadius || interior > MaxLargeInteriorRadius)
                return false;

            enableOptics = flag == 1;
            maxConeBaseRadius = cone;
            maxSpotDistance = dist;
            maxLargeInteriorRadius = interior;
            return true;
        }

        private static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }

        private static float Clamp(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        private static void WriteUInt16LE(byte[] buf, int offset, ushort v)
        {
            buf[offset] = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)((v >> 8) & 0xFF);
        }

        private static ushort ReadUInt16LE(byte[] buf, int offset)
        {
            return (ushort)(buf[offset] | (buf[offset + 1] << 8));
        }

        private static void WriteUInt32LE(byte[] buf, int offset, uint v)
        {
            buf[offset] = (byte)(v & 0xFFu);
            buf[offset + 1] = (byte)((v >> 8) & 0xFFu);
            buf[offset + 2] = (byte)((v >> 16) & 0xFFu);
            buf[offset + 3] = (byte)((v >> 24) & 0xFFu);
        }

        private static uint ReadUInt32LE(byte[] buf, int offset)
        {
            return (uint)buf[offset]
                | ((uint)buf[offset + 1] << 8)
                | ((uint)buf[offset + 2] << 16)
                | ((uint)buf[offset + 3] << 24);
        }

        private static void WriteInt64LE(byte[] buf, int offset, long v)
        {
            ulong u = unchecked((ulong)v);
            buf[offset] = (byte)(u & 0xFFul);
            buf[offset + 1] = (byte)((u >> 8) & 0xFFul);
            buf[offset + 2] = (byte)((u >> 16) & 0xFFul);
            buf[offset + 3] = (byte)((u >> 24) & 0xFFul);
            buf[offset + 4] = (byte)((u >> 32) & 0xFFul);
            buf[offset + 5] = (byte)((u >> 40) & 0xFFul);
            buf[offset + 6] = (byte)((u >> 48) & 0xFFul);
            buf[offset + 7] = (byte)((u >> 56) & 0xFFul);
        }

        private static long ReadInt64LE(byte[] buf, int offset)
        {
            ulong u = (ulong)buf[offset]
                | ((ulong)buf[offset + 1] << 8)
                | ((ulong)buf[offset + 2] << 16)
                | ((ulong)buf[offset + 3] << 24)
                | ((ulong)buf[offset + 4] << 32)
                | ((ulong)buf[offset + 5] << 40)
                | ((ulong)buf[offset + 6] << 48)
                | ((ulong)buf[offset + 7] << 56);
            return unchecked((long)u);
        }

        private static void WriteSingleLE(byte[] buf, int offset, float v)
        {
            var u = new FloatUIntUnion { FloatValue = v };
            WriteUInt32LE(buf, offset, u.UIntValue);
        }

        private static float ReadSingleLE(byte[] buf, int offset)
        {
            var u = new FloatUIntUnion { UIntValue = ReadUInt32LE(buf, offset) };
            return u.FloatValue;
        }
    }
}
