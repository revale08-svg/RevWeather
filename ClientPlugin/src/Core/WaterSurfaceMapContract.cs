using System;
using System.Runtime.InteropServices;

namespace Revale.Weather
{
    /// <summary>
    /// Matches WeatherCommon.hlsli cbuffer WaterSurfaceMapCB : register(b11) byte-for-byte
    /// (6 float4s = 96 bytes, 16-byte aligned).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WaterSurfaceMapCbData
    {
        public CbFloat4 WM_Near;    // xy = planet-rel (u0, v0), z = 1 / (2 * nearHalfSpan), w = nearHalfSpan (256)
        public CbFloat4 WM_Far;     // xy = planet-rel (u0, v0), z = 1 / (2 * farHalfSpan),  w = farHalfSpan (2048)
        public CbFloat4 WM_BasisE1; // xyz = tangent E1 (unit), w = refRadiusM
        public CbFloat4 WM_BasisE2; // xyz = tangent E2 (unit), w = validFlag (> 0.5 active)
        public CbFloat4 WM_UpRef;   // xyz = anchor planet Up (unit, hemisphere guard), w = nearTexelSize (4)
        public CbFloat4 WM_Meta;    // x = pidLo, y = pidMid, z = pidHi, w = farTexelSize (32)
    }

    /// <summary>
    /// Pure (server- and test-safe) contract helpers for Tidewright's shared
    /// 2-cascade planet-center-relative WaterSurfaceMap ("Tidewright/WaterSurfaceMap" primary,
    /// falls back to "RevaleTidewright/WaterSurfaceMap" for compatibility with older local builds;
    /// 256x128 R32_Float Texture2D atlas: left 128x128 near ±256 m, right 128x128 far ±2048 m).
    public static class WaterSurfaceMapContract
    {
        public const string BusKey = "Tidewright/WaterSurfaceMap";
        public const int AtlasWidth = 256;
        public const int AtlasHeight = 128;
        public const int MetaLength = 24;
        public const float DrySentinel = -1e9f;
        public const float WetThreshold = -1e8f;

        public static WaterSurfaceMapCbData CreateDisabled()
        {
            return default(WaterSurfaceMapCbData);
        }

        public static void EncodePlanetId(long planetId, float[] meta, int offset)
        {
            if (meta == null || offset < 0 || offset + 2 >= meta.Length)
                return;
            ulong u = unchecked((ulong)planetId);
            meta[offset + 0] = (float)(uint)(u & 0x3FFFFFUL);
            meta[offset + 1] = (float)(uint)((u >> 22) & 0x3FFFFFUL);
            meta[offset + 2] = (float)(uint)((u >> 44) & 0xFFFFFUL);
        }

        static bool IsChunk(float v, float limit)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v) && v >= 0f && v < limit && v == (float)Math.Floor(v);
        }

        public static bool TryDecodePlanetId(float[] meta, int offset, out long planetId)
        {
            planetId = 0L;
            if (meta == null || offset < 0 || offset + 2 >= meta.Length)
                return false;
            float lo = meta[offset + 0];
            float mid = meta[offset + 1];
            float hi = meta[offset + 2];
            if (!IsChunk(lo, 4194304f) || !IsChunk(mid, 4194304f) || !IsChunk(hi, 1048576f))
                return false;
            ulong u = ((ulong)(uint)lo & 0x3FFFFFUL)
                | (((ulong)(uint)mid & 0x3FFFFFUL) << 22)
                | (((ulong)(uint)hi & 0xFFFFFUL) << 44);
            planetId = unchecked((long)u);
            return true;
        }

        static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }

        /// <summary>
        /// Validates and unpacks the 24-float metadata bag published by RevaleTidewright.
        /// Rejects null/short arrays, NaN/Inf, disabled flag, degenerate basis vectors, or planet mismatch.
        /// </summary>
        public static bool TryUnpackMeta(float[] meta, long expectedPlanetId, out WaterSurfaceMapCbData cb)
        {
            cb = default(WaterSurfaceMapCbData);
            if (meta == null || meta.Length < MetaLength)
                return false;

            for (int i = 0; i < MetaLength; i++)
            {
                if (!IsFinite(meta[i]))
                    return false;
            }

            if (!(meta[15] > 0.5f))
                return false;

            long bagPlanetId;
            if (!TryDecodePlanetId(meta, 20, out bagPlanetId))
                return false;
            if (expectedPlanetId != 0L && bagPlanetId != 0L && bagPlanetId != expectedPlanetId)
                return false;

            if (!(meta[2] > 1e-6f) || !(meta[3] > 1f) || !(meta[6] > 1e-6f) || !(meta[7] > 1f))
                return false;
            if (!(meta[11] > 100f))
                return false;

            float e1LenSq = meta[8] * meta[8] + meta[9] * meta[9] + meta[10] * meta[10];
            float e2LenSq = meta[12] * meta[12] + meta[13] * meta[13] + meta[14] * meta[14];
            float upLenSq = meta[16] * meta[16] + meta[17] * meta[17] + meta[18] * meta[18];
            if (e1LenSq < 0.5f || e1LenSq > 1.5f || e2LenSq < 0.5f || e2LenSq > 1.5f || upLenSq < 0.5f || upLenSq > 1.5f)
                return false;

            cb.WM_Near = new CbFloat4(meta[0], meta[1], meta[2], meta[3]);
            cb.WM_Far = new CbFloat4(meta[4], meta[5], meta[6], meta[7]);
            cb.WM_BasisE1 = new CbFloat4(meta[8], meta[9], meta[10], meta[11]);
            cb.WM_BasisE2 = new CbFloat4(meta[12], meta[13], meta[14], 1f);
            cb.WM_UpRef = new CbFloat4(meta[16], meta[17], meta[18], meta[19]);
            cb.WM_Meta = new CbFloat4(meta[20], meta[21], meta[22], meta[23]);
            return true;
        }
    }
}
