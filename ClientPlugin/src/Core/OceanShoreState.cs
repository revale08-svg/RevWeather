using System;

namespace Revale.Weather
{
    /// <summary>
    /// Pure (server-safe, no game types) contract helpers for Tidewright's shared shoreline wetness:
    /// the consumed "Tidewright/OceanShoreState" row (primary; falls back to "RevaleTidewright/OceanShoreState"
    /// for compatibility with older local builds), the published "RevaleWeather/ShoreCoatState" row,
    /// and the packed shore code carried in WeatherSharedCB.ws_planetCtr.w.
    ///
    /// OceanShoreState float[7] meta:
    ///   [0] planetId bits 0..21, [1] bits 22..43, [2] stillSeaRadiusM (> 100), [3] ampProxyM (0.05..2),
    ///   [4] seaState01, [5] validFlag (> 0.5), [6] planetId bits 44..63.
    /// ShoreCoatState float[2] meta: [0] 1 = shore wetness ran with the stencil tag active this frame, [1] strength.
    ///
    /// Shore code: WeatherSharedCB and WeatherDynamicCB have no spare scalar (LightningLightsCol[1..3].w carry the glass
    /// rain / cockpit / glass-snow channels), and both CB sizes are test-locked. ws_planetCtr.w (HasPlanet) is only ever
    /// compared against 0.5, so it carries 1 + code (code <= 8191, exact in a float): bit0 = stencil tag active,
    /// bits 1..6 = ampProxy quantised over 0.05..2.0 m, bits 7..12 = seaState quantised over 0..1.
    /// </summary>
    public static class OceanShoreState
    {
        public const string BusKey = "Tidewright/OceanShoreState";
        public const string ShoreCoatKey = "RevaleWeather/ShoreCoatState";
        public const int MetaLength = 7;        // 7-float row: backward-compat producer minimum.
        public const int SwashMetaLength = 9;   // 9-float row: adds [7] swashPhase01, [8] swashOmega (v0.5.24).
        public const int ShoreCoatMetaLength = 2;

        public const float MinSeaRadiusM = 100f;
        public const float MinAmpProxyM = 0.05f;
        public const float MaxAmpProxyM = 2.0f;

        public const float ShoreDrawRangeM = 220f;
        public const float MaxWetBandM = 4.5f;

        /// <summary>How long the last good row stands in for a late one (s).</summary>
        public const double ShoreHoldSeconds = 2.0;

        /// <summary>Game-free: the swash phase dt seconds after a held row (0..1).</summary>
        public static float AdvancePhase01(float phase01, float omega, double dtSec)
        {
            double p = phase01 + omega * dtSec / (2.0 * Math.PI);
            return (float)(p - Math.Floor(p));
        }

        const int AmpSteps = 63;
        const int SeaSteps = 63;
        const int PhaseSteps = 63;

        /// <summary>
        /// Render-bus reader installed by the client plugin: copies the live OceanShoreState float[] into the supplied
        /// array and returns false when the row is absent, stale or torn. Null on servers and in tests.
        /// </summary>
        public static volatile Func<float[], bool> MetaReader;

        public static void EncodePlanetId(long planetId, float[] meta)
        {
            ulong u = unchecked((ulong)planetId);
            meta[0] = (float)(uint)(u & 0x3FFFFFUL);
            meta[1] = (float)(uint)((u >> 22) & 0x3FFFFFUL);
            meta[6] = (float)(uint)((u >> 44) & 0xFFFFFUL);
        }

        static bool IsChunk(float v, float limit)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v) && v >= 0f && v < limit && v == (float)Math.Floor(v);
        }

        /// <summary>
        /// Live "terrain stencil tagger fully active" probe, installed by TerrainStencilTagHooks (client only). Null on
        /// servers and in tests => fail-closed (false).
        /// </summary>
        public static volatile Func<bool> StencilActiveProvider;

        public static bool IsStencilActive()
        {
            Func<bool> p = StencilActiveProvider;
            if (p == null) return false;
            try { return p(); }
            catch { return false; }
        }

        public static bool TryDecodePlanetId(float[] meta, out long planetId)
        {
            planetId = 0L;
            if (meta == null || meta.Length < MetaLength) return false;
            if (!IsChunk(meta[0], 4194304f) || !IsChunk(meta[1], 4194304f) || !IsChunk(meta[6], 1048576f)) return false;
            ulong u = ((ulong)(uint)meta[0] & 0x3FFFFFUL)
                | (((ulong)(uint)meta[1] & 0x3FFFFFUL) << 22)
                | (((ulong)(uint)meta[6] & 0xFFFFFUL) << 44);
            planetId = unchecked((long)u);
            return true;
        }

        /// <summary>
        /// Validates a row for <paramref name="expectedPlanetId"/>. 7-float backward-compat overload; delegates to the
        /// 7-out overload and discards the extended swash fields.
        /// </summary>
        public static bool TryValidate(float[] meta, long expectedPlanetId, out float stillSeaRadiusM, out float ampProxyM, out float seaState01)
        {
            float swashPhase01;
            bool hasSwashPhase;
            return TryValidate(meta, expectedPlanetId, out stillSeaRadiusM, out ampProxyM, out seaState01, out swashPhase01, out hasSwashPhase);
        }

        /// <summary>
        /// Validates a row for <paramref name="expectedPlanetId"/>. Accepts both 7-float and 9-float producers.
        /// <c>hasSwashPhase</c> is true only when [7] and [8] are present, finite, and [8] &gt; 0.1.
        /// </summary>
        public static bool TryValidate(float[] meta, long expectedPlanetId, out float stillSeaRadiusM, out float ampProxyM, out float seaState01, out float swashPhase01, out bool hasSwashPhase)
        {
            stillSeaRadiusM = 0f;
            ampProxyM = MinAmpProxyM;
            seaState01 = 0f;
            swashPhase01 = 0f;
            hasSwashPhase = false;
            long id;
            if (expectedPlanetId == 0L || !TryDecodePlanetId(meta, out id) || id != expectedPlanetId) return false;
            if (IsBad(meta[2]) || IsBad(meta[3]) || IsBad(meta[4]) || IsBad(meta[5])) return false;
            if (!(meta[5] > 0.5f)) return false;
            if (!(meta[2] > MinSeaRadiusM)) return false;
            stillSeaRadiusM = meta[2];
            ampProxyM = Clamp(meta[3], MinAmpProxyM, MaxAmpProxyM);
            seaState01 = Clamp(meta[4], 0f, 1f);
            // Extended swash phase (Tidewright v0.2.12+): only when both fields are present and omega is live.
            if (meta.Length >= SwashMetaLength && !IsBad(meta[7]) && !IsBad(meta[8]) && meta[8] > 0.1f)
            {
                hasSwashPhase = true;
                swashPhase01 = meta[7] - (float)Math.Floor(meta[7]);
            }
            return true;
        }

        /// <summary>Game-thread read (7-float compat): scratch must be a caller-owned float[7] (0 B steady state).</summary>
        public static bool TryRead(long expectedPlanetId, float[] scratch, out float stillSeaRadiusM, out float ampProxyM, out float seaState01)
        {
            stillSeaRadiusM = 0f;
            ampProxyM = MinAmpProxyM;
            seaState01 = 0f;
            Func<float[], bool> reader = MetaReader;
            if (reader == null || scratch == null || scratch.Length < MetaLength) return false;
            try
            {
                if (!reader(scratch)) return false;
            }
            catch
            {
                return false;
            }
            return TryValidate(scratch, expectedPlanetId, out stillSeaRadiusM, out ampProxyM, out seaState01);
        }

        /// <summary>
        /// Game-thread read with swash phase: scratch must be a caller-owned float[9]. Zero-cleared tail from a 7-float
        /// producer by ReadOceanShoreBus ensures stale phase never leaks when switching planets or falling back.
        /// </summary>
        public static bool TryRead(long expectedPlanetId, float[] scratch, out float stillSeaRadiusM, out float ampProxyM, out float seaState01, out float swashPhase01, out bool hasSwashPhase)
        {
            stillSeaRadiusM = 0f;
            ampProxyM = MinAmpProxyM;
            seaState01 = 0f;
            swashPhase01 = 0f;
            hasSwashPhase = false;
            Func<float[], bool> reader = MetaReader;
            if (reader == null || scratch == null || scratch.Length < SwashMetaLength) return false;
            try
            {
                if (!reader(scratch)) return false;
            }
            catch
            {
                return false;
            }
            return TryValidate(scratch, expectedPlanetId, out stillSeaRadiusM, out ampProxyM, out seaState01, out swashPhase01, out hasSwashPhase);
        }

        /// <summary>Bus-absent fallback: wind-derived significant-wave proxy (amp ~ 0.0125 U^2, clamped) and sea state.</summary>
        public static void FallbackFromWind(float windSpeedMps, out float ampProxyM, out float seaState01)
        {
            float u = IsBad(windSpeedMps) ? 0f : Clamp(windSpeedMps, 0f, 30f);
            ampProxyM = Clamp(0.0125f * u * u, MinAmpProxyM, MaxAmpProxyM);
            seaState01 = Clamp(u / 22f, 0f, 1f);
        }

        /// <summary>
        /// 3-param overload (backward-compat, bit-identical to pre-v0.5.24): packs bits 0..12 only.
        /// ws_planetCtr.w = HasPlanet(1) + code (13-bit, 0..8191, exact float32).
        /// </summary>
        public static float PackShoreCode(float ampProxyM, float seaState01, bool stencilActive)
        {
            float a = IsBad(ampProxyM) ? MinAmpProxyM : Clamp(ampProxyM, MinAmpProxyM, MaxAmpProxyM);
            float s = IsBad(seaState01) ? 0f : Clamp(seaState01, 0f, 1f);
            int aq = (int)Math.Round((a - MinAmpProxyM) / (MaxAmpProxyM - MinAmpProxyM) * AmpSteps);
            int sq = (int)Math.Round(s * SeaSteps);
            int code = (stencilActive ? 1 : 0) | (aq << 1) | (sq << 7);
            return (float)code;
        }

        /// <summary>
        /// 5-param overload (v0.5.24): packs the full 20-bit shore code.
        /// ws_planetCtr.w = HasPlanet(1) + code (20-bit, 0..1,048,575, exact float32).
        ///   bit 0        : stencilActive
        ///   bits  1.. 6  : ampProxy quantised 0.05..2.0 m (63 steps)
        ///   bits  7..12  : seaState01 quantised 0..1 (63 steps)
        ///   bit 13       : hasSwashPhase
        ///   bits 14..19  : swashPhase01 quantised 0..1 (63 steps)
        /// When <paramref name="hasSwashPhase"/> is false, bits 13-19 are zero — code is identical to the 3-param overload.
        /// </summary>
        public static float PackShoreCode(float ampProxyM, float seaState01, bool stencilActive, float swashPhase01, bool hasSwashPhase)
        {
            float a = IsBad(ampProxyM) ? MinAmpProxyM : Clamp(ampProxyM, MinAmpProxyM, MaxAmpProxyM);
            float s = IsBad(seaState01) ? 0f : Clamp(seaState01, 0f, 1f);
            int aq = (int)Math.Round((a - MinAmpProxyM) / (MaxAmpProxyM - MinAmpProxyM) * AmpSteps);
            int sq = (int)Math.Round(s * SeaSteps);
            bool validPhase = hasSwashPhase && !IsBad(swashPhase01);
            int pq = validPhase ? (int)Math.Round(Clamp(swashPhase01, 0f, 1f) * PhaseSteps) : 0;
            int code = (stencilActive ? 1 : 0) | (aq << 1) | (sq << 7)
                | (validPhase ? (1 << 13) : 0)
                | (pq << 14);
            return (float)code;
        }

        /// <summary>Mirror of DecodeShoreParams in WeatherCoat.hlsl — 4-param backward-compat overload.</summary>
        public static void UnpackShoreCode(float planetCtrW, out float ampProxyM, out float seaState01, out bool stencilActive)
        {
            float swashPhase01;
            bool hasSwashPhase;
            UnpackShoreCode(planetCtrW, out ampProxyM, out seaState01, out stencilActive, out swashPhase01, out hasSwashPhase);
        }

        /// <summary>Mirror of DecodeShoreParamsEx in WeatherCoat.hlsl — full 20-bit 6-param overload (v0.5.24).</summary>
        public static void UnpackShoreCode(float planetCtrW, out float ampProxyM, out float seaState01, out bool stencilActive, out float swashPhase01, out bool hasSwashPhase)
        {
            float c = planetCtrW - 1f;
            int code = c > 0f ? (int)(c + 0.5f) : 0;
            stencilActive = (code & 1) != 0;
            ampProxyM = MinAmpProxyM + (MaxAmpProxyM - MinAmpProxyM) * (((code >> 1) & 63) / (float)AmpSteps);
            seaState01 = ((code >> 7) & 63) / (float)SeaSteps;
            hasSwashPhase = (code & (1 << 13)) != 0;
            swashPhase01 = ((code >> 14) & 63) / (float)PhaseSteps;
        }

        static bool IsBad(float v)
        {
            return float.IsNaN(v) || float.IsInfinity(v);
        }

        static float Clamp(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
