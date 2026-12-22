using System;
using System.Runtime.InteropServices;
using VRageMath;

namespace Revale.Weather
{
    public delegate bool GridMatrixResolver(long gridId, out MatrixD worldMatrix);

    public enum ImprintStampKind
    {
        TireRut = 0,
        Footprint = 1,
        ThrusterScorch = 2,
        BlastScorch = 3,
        SnowMeltOnly = 4,
    }

    public enum ImprintMaterialClass
    {
        Dirt = 0,
        Snow = 1,
        Sand = 2,
        Grass = 3,
        Rock = 4,
        GridPad = 5,
        TreadRut = 6,
        BootPrint = 7,
    }

    public enum GridWearKind
    {
        BallisticScorch = 0,
        BlastCrater = 1,
        LaserSear = 2,
        ThrusterPadScorch = 3,
        ThrusterTerrainScorch = 4,
        ThrusterAtmoScour = 5,
    }

    public enum KickParticleKind
    {
        FineDust = 0,
        SnowPlume = 1,
        WetSpray = 2,
        GritFleck = 3,
        DownwashRing = 4,
    }

    public enum ThrusterPlumeClass
    {
        Hydrogen = 0,
        Atmospheric = 1,
        Ion = 2,
        Prototech = 3,
    }

    /// <summary>Matches ImprintCommon.hlsli ImprintAtlasCB / cbuffer ImprintAtlasCB : register(b10) — 112 bytes (7 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ImprintAtlasCbData
    {
        public const int CbByteSize = 112;

        public float CamOffU, CamOffV, InvTexelSize, AtlasSizeF;
        public float CenterWorldU, CenterWorldV, HalfSpanMeters, EnabledFlags;
        public float AtlasE1X, AtlasE1Y, AtlasE1Z, CamAltRelAtlas;
        public float AtlasE2X, AtlasE2Y, AtlasE2Z, FadeStartRadius;
        public float AtlasUpX, AtlasUpY, AtlasUpZ, InvFadeWidth;
        public float RutIntensityScale, ScorchIntensityScale, MeltIntensityScale, TimeSeconds;
        public float MaxDrawDist, EmissiveGlowScale, PuddleRutBoost, Pad0;
    }

    /// <summary>Matches ImprintCommon.hlsli ImprintStampGpu — 64 bytes (4 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ImprintStampGpu
    {
        public const int GpuByteSize = 64;

        public float StartU, StartV, EndU, EndV;
        public float HalfWidthM, AltRelM, Kind, Softness01;
        public float RutStrength, ScorchStrength, MeltStrength, Flags;
        public float TreadPhaseStart, TreadFreq, MaterialClass, HeatBoost;
    }

    /// <summary>Matches ImprintUpdate.hlsl ImprintUpdateCB : register(b0) — 96 bytes (6 float4/int4 rows).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ImprintUpdateCbData
    {
        public const int CbByteSize = 96;

        public int AtlasSize, AtlasMask, StampCount, Mode;
        public int OldCenterU, OldCenterV, NewCenterU, NewCenterV;
        public float TexelSizeM, InvTexelSizeM, DecaySliceStartRow, DecaySliceRowCount;
        public float RutDecayDelta, ScorchDecayDelta, MeltDecayDelta, WeatherSnowHealFactor;
        public float CenterWorldU, CenterWorldV, HalfSpanM, TimeSeconds;
        public int DirtyMinU, DirtyMinV, DirtySpanU, DirtySpanV;
    }

    /// <summary>Matches GridWearDecal.hlsl StructuredBuffer entry — 128 bytes (8 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GridWearDecalGpu
    {
        public const int GpuByteSize = 128;

        public float WorldRow0X, WorldRow0Y, WorldRow0Z, CenterCamRelX;
        public float WorldRow1X, WorldRow1Y, WorldRow1Z, CenterCamRelY;
        public float WorldRow2X, WorldRow2Y, WorldRow2Z, CenterCamRelZ;
        public float InvRow0X, InvRow0Y, InvRow0Z, InvRow0W;
        public float InvRow1X, InvRow1Y, InvRow1Z, InvRow1W;
        public float InvRow2X, InvRow2Y, InvRow2Z, InvRow2W;
        public float Kind, Opacity, HeatGlow01, Seed;
        public float ScorchDarkness, NormalDepth, EmissiveIntensity, SnowMelt01;
    }

    /// <summary>Matches GridWearDecal.hlsl cbuffer GridWearCB — 48 bytes (3 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct GridWearCbData
    {
        public const int CbByteSize = 48;

        public float ActiveCount, TimeSeconds, QualityLevel, StrengthScale;
        public float MaxDrawDist, EmissiveScale, Pad0, Pad1;
        public float Pad2, Pad3, Pad4, Pad5;
    }

    /// <summary>Matches ImprintKick.hlsl StructuredBuffer entry — 64 bytes (4 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct KickParticleGpu
    {
        public const int GpuByteSize = 64;

        public float PosX, PosY, PosZ, HalfRadiusM;
        public float VelX, VelY, VelZ, AgeNorm01;
        public float ColorR, ColorG, ColorB, PeakOpacity;
        public float Kind, Seed, SpinAngleRad, StretchFactor;
    }

    /// <summary>Matches ImprintKick.hlsl cbuffer KickPassCB — 48 bytes (3 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct KickPassCbData
    {
        public const int CbByteSize = 48;

        public float ActiveCount, IntensityScale, SoftDepthRangeM, NearFadeStartM;
        public float NearFadeEndM, MaxDrawDistM, QualityLevel, CloudShadowValid;
        public float TimeSeconds, Pad0, Pad1, Pad2;
    }

    public struct SurfaceMaterialInfo
    {
        public ImprintMaterialClass MaterialClass;
        public float Softness01;
        public Vector3 DustTint;
        public float DustYield01;
        public bool IsSnowy;
        public bool IsHardSurface;
    }

    /// <summary>CPU-side toroidal atlas texel packing — must match ImprintCommon.hlsli UnpackImprintTexel bit layout.</summary>
    public static class ImprintPack
    {
        public static uint PackTexel(float rut, float scorch, float melt, float softness, int matClass, bool isTerrain)
        {
            int r = ToByte255(rut);
            int s = ToByte255(scorch);
            int m = ToByte255(melt);
            int soft = ToNibble15(softness);
            int mat = matClass & 7;
            uint v = (uint)r;
            v |= (uint)(s << 8);
            v |= (uint)(m << 16);
            v |= (uint)(soft << 24);
            v |= (uint)(mat << 28);
            if (isTerrain)
                v |= 1u << 31;
            return v;
        }

        public static void UnpackTexel(uint packed, out float rut, out float scorch, out float melt, out float softness, out int matClass, out bool isTerrain)
        {
            rut = (packed & 0xFFu) / 255f;
            scorch = ((packed >> 8) & 0xFFu) / 255f;
            melt = ((packed >> 16) & 0xFFu) / 255f;
            softness = ((packed >> 24) & 0xFu) / 15f;
            matClass = (int)((packed >> 28) & 7u);
            isTerrain = (packed & 0x80000000u) != 0;
        }

        static int ToByte255(float v)
        {
            if (v <= 0f) return 0;
            if (v >= 1f) return 255;
            return (int)(v * 255f + 0.5f);
        }

        static int ToNibble15(float v)
        {
            if (v <= 0f) return 0;
            if (v >= 1f) return 15;
            return (int)(v * 15f + 0.5f);
        }
    }

    /// <summary>Allocation-free voxel / physical material name classifier for imprint softness and kick-dust yield.</summary>
    public static class SurfaceMaterialClassifier
    {
        public static SurfaceMaterialInfo Classify(
            string voxelMaterial,
            string physicalMaterial,
            float snowCover01,
            float wetLevel01,
            bool isTerrain)
        {
            string v = voxelMaterial ?? string.Empty;
            string p = physicalMaterial ?? string.Empty;

            ImprintMaterialClass cls = ImprintMaterialClass.Dirt;
            float softness = 0.42f;
            Vector3 tint = new Vector3(0.55f, 0.48f, 0.40f);
            float yield = 0.35f;
            bool snowy = false;
            bool hard = false;

            if (ContainsAny(v, p, "snow", "ice", "frost"))
            {
                cls = ImprintMaterialClass.Snow;
                softness = 0.88f;
                tint = new Vector3(0.82f, 0.86f, 0.92f);
                yield = 0.55f;
                snowy = true;
            }
            else if (ContainsAny(v, p, "sand", "desert", "mars", "aliensand", "dust", "regolith"))
            {
                cls = ImprintMaterialClass.Sand;
                softness = 0.78f;
                tint = new Vector3(0.72f, 0.64f, 0.48f);
                yield = 0.62f;
            }
            else if (ContainsAny(v, p, "soil", "dirt", "mud", "clay", "loam", "peat"))
            {
                cls = ImprintMaterialClass.Dirt;
                softness = 0.72f;
                tint = new Vector3(0.48f, 0.40f, 0.32f);
                yield = 0.48f;
            }
            else if (ContainsAny(v, p, "grass", "moss", "wood", "woods", "forest", "foliage", "meadow"))
            {
                cls = ImprintMaterialClass.Grass;
                softness = 0.65f;
                tint = new Vector3(0.42f, 0.50f, 0.32f);
                yield = 0.40f;
            }
            else if (ContainsAny(v, p, "rock", "stone", "basalt", "stoneore", "granite", "slate", "concrete"))
            {
                cls = ImprintMaterialClass.Rock;
                softness = 0.12f;
                tint = new Vector3(0.55f, 0.52f, 0.50f);
                yield = 0.08f;
                hard = true;
            }
            else if (ContainsAny(v, p, "metal", "armor", "steel", "grid", "deformable"))
            {
                cls = isTerrain ? ImprintMaterialClass.Rock : ImprintMaterialClass.GridPad;
                softness = isTerrain ? 0.10f : 0.18f;
                tint = new Vector3(0.50f, 0.50f, 0.52f);
                yield = 0.05f;
                hard = true;
            }

            if (!isTerrain && cls == ImprintMaterialClass.Dirt)
                cls = ImprintMaterialClass.GridPad;

            if (snowCover01 >= 0.25f)
            {
                snowy = true;
                softness = Math.Max(softness, 0.55f + snowCover01 * 0.35f);
                tint = Vector3.Lerp(tint, new Vector3(0.84f, 0.88f, 0.94f), Math.Min(1f, snowCover01 * 1.2f));
                yield = Math.Max(yield, 0.22f + snowCover01 * 0.35f);
                if (cls == ImprintMaterialClass.Rock || cls == ImprintMaterialClass.GridPad)
                    cls = snowCover01 >= 0.55f ? ImprintMaterialClass.Snow : cls;
            }

            if (wetLevel01 >= 0.25f)
            {
                softness = Math.Min(1f, softness + wetLevel01 * 0.18f);
                yield = Math.Max(yield, wetLevel01 * 0.25f);
            }

            return new SurfaceMaterialInfo
            {
                MaterialClass = cls,
                Softness01 = Clamp01(softness),
                DustTint = tint,
                DustYield01 = Clamp01(yield),
                IsSnowy = snowy,
                IsHardSurface = hard && snowCover01 < 0.25f,
            };
        }

        public static ThrusterPlumeClass ClassifyThruster(string subtypeId, string thrusterTypeName)
        {
            string a = subtypeId ?? string.Empty;
            string b = thrusterTypeName ?? string.Empty;
            if (ContainsAny(a, b, "prototech"))
                return ThrusterPlumeClass.Prototech;
            if (ContainsAny(a, b, "hydrogen", "h2"))
                return ThrusterPlumeClass.Hydrogen;
            if (ContainsAny(a, b, "atmospheric", "atmo", "planetary"))
                return ThrusterPlumeClass.Atmospheric;
            if (ContainsAny(a, b, "ion", "electric"))
                return ThrusterPlumeClass.Ion;
            if (ContainsAny(a, b, "large", "small"))
                return ThrusterPlumeClass.Ion;
            return ThrusterPlumeClass.Hydrogen;
        }

        static bool ContainsKey(string a, string b, string key)
        {
            return a.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0
                || b.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool ContainsAny(string a, string b, string k0)
        {
            return ContainsKey(a, b, k0);
        }

        static bool ContainsAny(string a, string b, string k0, string k1)
        {
            return ContainsKey(a, b, k0) || ContainsKey(a, b, k1);
        }

        static bool ContainsAny(string a, string b, string k0, string k1, string k2)
        {
            return ContainsKey(a, b, k0) || ContainsKey(a, b, k1) || ContainsKey(a, b, k2);
        }

        static bool ContainsAny(string a, string b, string k0, string k1, string k2, string k3)
        {
            return ContainsKey(a, b, k0) || ContainsKey(a, b, k1) || ContainsKey(a, b, k2) || ContainsKey(a, b, k3);
        }

        static bool ContainsAny(string a, string b, string k0, string k1, string k2, string k3, string k4)
        {
            return ContainsKey(a, b, k0) || ContainsKey(a, b, k1) || ContainsKey(a, b, k2)
                || ContainsKey(a, b, k3) || ContainsKey(a, b, k4);
        }

        static bool ContainsAny(string a, string b, string k0, string k1, string k2, string k3, string k4, string k5)
        {
            return ContainsKey(a, b, k0) || ContainsKey(a, b, k1) || ContainsKey(a, b, k2)
                || ContainsKey(a, b, k3) || ContainsKey(a, b, k4) || ContainsKey(a, b, k5);
        }

        static bool ContainsAny(string a, string b, string k0, string k1, string k2, string k3, string k4, string k5, string k6)
        {
            return ContainsKey(a, b, k0) || ContainsKey(a, b, k1) || ContainsKey(a, b, k2)
                || ContainsKey(a, b, k3) || ContainsKey(a, b, k4) || ContainsKey(a, b, k5) || ContainsKey(a, b, k6);
        }

        static bool ContainsAny(string a, string b, string k0, string k1, string k2, string k3, string k4, string k5, string k6, string k7)
        {
            return ContainsKey(a, b, k0) || ContainsKey(a, b, k1) || ContainsKey(a, b, k2)
                || ContainsKey(a, b, k3) || ContainsKey(a, b, k4) || ContainsKey(a, b, k5)
                || ContainsKey(a, b, k6) || ContainsKey(a, b, k7);
        }

        static float Clamp01(float v)
        {
            if (v <= 0f) return 0f;
            if (v >= 1f) return 1f;
            return v;
        }
    }
}