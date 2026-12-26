using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using VRageMath;

#if !WEATHER_NO_GAME
using System.Diagnostics;
using RevRenderBus;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
using Vector4 = VRageMath.Vector4;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Reserved shader register slots shared across all RevaleWeather passes.
    /// Compiled in both offline tests and the live plugin for a single slot table.
    /// </summary>
    public static class SharedGpuSlotMap
    {
        public const int SlotSharedCb = 8;
        public const int SlotDynamicCb = 9;
        public const int SlotCloudPassCb = 10;
        public const int SlotVisorPassCb = 10; // Safe reuse: Clouds run in AfterAtmosphere, Visor in AfterTransparent (both unbind b10 in finally)
        public const int SlotCloudEnvCb = 11;
        public const int SlotSpotlightCb = 11; // Safe reuse: Clouds run in AfterAtmosphere, Spotlights in BeforeLighting/AfterTransparent (both unbind b11 in finally; avoids HopelessWater b12/b13)

        public const int SlotSceneOrGb0 = 65;
        public const int SlotDepth = 66;
        public const int SlotGb1 = 67;
        public const int SlotRoomMask = 68;
        public const int SlotRoofHeight = 69;
        public const int SlotMacroLut = 70;
        public const int SlotRippleLut = 71;
        public const int SlotGb2 = 72;
        public const int SlotCoverLut = 73;
        public const int SlotCloudShape = 74;
        public const int SlotCloudDetail = 75;
        public const int SlotCloudHistory = 76;
        public const int SlotCloudShadow = 77; // Retired; retained for the legacy slot ABI test only.
        public const int SlotWaterSurfaceMap = SlotCloudShadow; // Stage-scoped 256x128 R32_Float multi-body water height atlas (t77); unbound in finally
        public const int SlotWaterMapCb = SlotCloudEnvCb; // Stage-scoped 96 B WaterSurfaceMapCB (b11); unbound in finally
        public const int SlotLightningSegments = 78;
        public const int SlotCloudAuxHistory = 79;
        public const int SlotVolLightBuffer = 80;
        public const int SlotCloudBlueNoise = 85; // AfterAtmosphere cloud-only R8 blue-noise tile; unbound in VolumetricCloudPass finally
        public const int SlotSpotLightBuffer = 81;
        public const int SlotPointLightBuffer = 82;
        public const int SlotSpotShadowBase = 83;
        public const int SlotSpotShadowCount = 16;
        public const int SlotSpotShadow0 = 83;
        public const int SlotSpotShadow1 = 84;
        public const int SlotSpotShadow2 = 85;
        public const int SlotSpotShadow3 = 86;
        // BT-3 stage-scoped reuse (BeforeLighting / GridWear); never ReserveSlot — inside Weather b10 and t83..t98 band.
        public const int SlotImprintCb = 10;
        public const int SlotImprintData = 85;
        public const int SlotImprintAlt = 86;
        public const int SlotSpotShadow4 = 87;
        public const int SlotSpotShadow5 = 88;
        public const int SlotSpotShadow6 = 89;
        public const int SlotSpotShadow7 = 90;
        public const int SlotSpotShadow8 = 91;
        public const int SlotSpotShadow9 = 92;
        public const int SlotSpotShadow10 = 93;
        public const int SlotSpotShadow11 = 94;
        public const int SlotSpotShadow12 = 95;
        public const int SlotSpotShadow13 = 96;
        public const int SlotSpotShadow14 = 97;
        public const int SlotSpotShadow15 = 98;

        // Wave 1 (Phase 1.5 Track A) AfterAtmosphere stage-shared SRVs inside Weather's existing t65..t98 band.
        // Spotlights bind t80..t98 only in BeforeLighting / AfterTransparent; the cloud pass binds these only
        // during AfterAtmosphere and unbinds them in finally, so NO extra RevRenderBus reservation is issued.
        public const int SlotTerrainLut = 80;   // TextureCube 6x128x128 R16_UNORM orographic elevation (Clouds order 10)
        public const int SlotAuroraNoise = SlotTerrainLut; // Stage-scoped reuse: AuroraPass (AfterAtmosphere order 5) binds 512x512 RGBA8 Perlin noise and unbinds in finally before Clouds order 10
        public const int SlotWeatherMap = 81;   // TextureCube 6x64x64 RGBA8 coverage/genus/cirrus/orographic lift (1 Hz)
        public const int SlotAuroraRamp = SlotWeatherMap; // Stage-scoped reuse: AuroraPass (AfterAtmosphere order 5) binds 256x1 RGBA8 ColorRamp LUT and unbinds in finally before Clouds order 10
        public const int SlotCloudSkyHalf = 82; // Half-res RGBA16F analytical cirrus (rgb premult, a)
        public const int SlotOctaAuroraRamp = SlotCloudSkyHalf; // 82 — AfterAtmosphere order 20 stage-scoped reuse by SkyCloudOctaPass (t81 is SlotWeatherMap there); unbound in finally
        public const int SlotCloudGodray = 83;  // Half-res R16F crepuscular shaft visibility (E5)
        public const int SlotSkyCloudOcta = 100; // RevRenderBus.Shared, never reserved by Weather
        public const int SlotCloudShadowCascade = 102;
        public const int SlotSkyboxEnvCube = 84; // AfterAtmosphere only; reuses the spotlight slot

        public const int SlotShadowCmpSampler = 9; // Free of SE s0..s5/s13..s15, HopelessWater s12/s15, and RevaleWeather s10..s11
        public const int SlotWrapSampler = 10;
        public const int SlotClampSampler = 11;
    }

    /// <summary>
    /// Matches LightningRibbon.hlsl StructuredBuffer&lt;LightningSegmentGpu&gt; : register(t78)
    /// byte-for-byte (48 bytes = 3 float4s, 16-byte aligned).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LightningSegmentGpu
    {
        public float StartX, StartY, StartZ, Width;
        public float EndX, EndY, EndZ, Brightness;
        public float ColorR, ColorG, ColorB, ColorA;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CbFloat4
    {
        public float X;
        public float Y;
        public float Z;
        public float W;

        public CbFloat4(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }
    }

    /// <summary>
    /// Matches WeatherCommon.hlsli cbuffer WeatherSharedCB : register(b8) byte-for-byte
    /// (16 float4s = 256 bytes, 16-byte aligned).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WeatherSharedCbData
    {
        public float Wetness, PuddleLevel, RippleIntensity, WallStreakIntensity;
        public float SnowLevel, DustLevel, AshLevel, TimeSeconds;
        public float PlanetUpX, PlanetUpY, PlanetUpZ, CamAltRel;
        public float PlanetE1X, PlanetE1Y, PlanetE1Z, RoofSpanInv;
        public float PlanetE2X, PlanetE2Y, PlanetE2Z, RoomGridCount;
        public float WindX, WindY, WindZ, DebugMode;
        public float AnchorOffU, AnchorOffV, RoofCamOffU, RoofCamOffV;
        public float DetailFadeStart, DetailFadeEnd, ShelterFadeStart, ShelterFadeEnd;
        public float FarFadeStart, MaxDistance, RoofValid, WindGust;
        public float RoofUpX, RoofUpY, RoofUpZ, RoofCamAltRel;
        public float RoofE1X, RoofE1Y, RoofE1Z, PlanetRefRadius;
        public float RoofE2X, RoofE2Y, RoofE2Z, PlanetAtmoRadius;
        public float PlanetCenterX, PlanetCenterY, PlanetCenterZ, HasPlanet;
        public float CamFromAnchorX, CamFromAnchorY, CamFromAnchorZ, SmoothedIntensity;
        public float SunDirX, SunDirY, SunDirZ, LightningFlashIntensity;
        public float FogColorR, FogColorG, FogColorB, FogDensity;
    }

    /// <summary>
    /// One inline HLSL float4[8]; blittable, with no managed array or per-upload allocation.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CoatingZoneCbArray
    {
        public CbFloat4 V0, V1, V2, V3, V4, V5, V6, V7;

        public void Set(int index, CbFloat4 value)
        {
            switch (index)
            {
                case 0: V0 = value; break;
                case 1: V1 = value; break;
                case 2: V2 = value; break;
                case 3: V3 = value; break;
                case 4: V4 = value; break;
                case 5: V5 = value; break;
                case 6: V6 = value; break;
                case 7: V7 = value; break;
            }
        }
    }

    /// <summary>
    /// Matches WeatherCommon.hlsli cbuffer WeatherDynamicCB : register(b9) byte-for-byte
    /// (58 float4s = 928 bytes; original 528 bytes unchanged).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WeatherDynamicCbData
    {
        public CbFloat4 StormSpherePosRad0;
        public CbFloat4 StormSpherePosRad1;
        public CbFloat4 StormSpherePosRad2;
        public CbFloat4 StormSpherePosRad3;
        public CbFloat4 StormSpherePosRad4;
        public CbFloat4 StormSpherePosRad5;
        public CbFloat4 StormSpherePosRad6;
        public CbFloat4 StormSpherePosRad7;

        public CbFloat4 StormSphereTintDens0;
        public CbFloat4 StormSphereTintDens1;
        public CbFloat4 StormSphereTintDens2;
        public CbFloat4 StormSphereTintDens3;
        public CbFloat4 StormSphereTintDens4;
        public CbFloat4 StormSphereTintDens5;
        public CbFloat4 StormSphereTintDens6;
        public CbFloat4 StormSphereTintDens7;

        public CbFloat4 LightningLightPosInt0;
        public CbFloat4 LightningLightPosInt1;
        public CbFloat4 LightningLightPosInt2;
        public CbFloat4 LightningLightPosInt3;

        public CbFloat4 LightningLightCol0;
        public CbFloat4 LightningLightCol1;
        public CbFloat4 LightningLightCol2;
        public CbFloat4 LightningLightCol3;

        public CbFloat4 FogParams0;
        public CbFloat4 FogParams1;
        public CbFloat4 PrecipParams0;
        public CbFloat4 PrecipParams1;
        public CbFloat4 CameraVelAndMeta;
        public CbFloat4 WindDispParams;
        public CbFloat4 CockpitFwdValid;
        public CbFloat4 CockpitUpPad;
        public CbFloat4 CockpitEyeCamRel;

        public CoatingZoneCbArray CoatingZonesPosRad;
        public CoatingZoneCbArray CoatingZonesStrength;
        public CoatingZoneCbArray CoatingZonesAux;
        public CbFloat4 CoatingZoneMeta;

        public void SetStormSphere(int index, CbFloat4 posRad, CbFloat4 tintDens)
        {
            switch (index)
            {
                case 0: StormSpherePosRad0 = posRad; StormSphereTintDens0 = tintDens; break;
                case 1: StormSpherePosRad1 = posRad; StormSphereTintDens1 = tintDens; break;
                case 2: StormSpherePosRad2 = posRad; StormSphereTintDens2 = tintDens; break;
                case 3: StormSpherePosRad3 = posRad; StormSphereTintDens3 = tintDens; break;
                case 4: StormSpherePosRad4 = posRad; StormSphereTintDens4 = tintDens; break;
                case 5: StormSpherePosRad5 = posRad; StormSphereTintDens5 = tintDens; break;
                case 6: StormSpherePosRad6 = posRad; StormSphereTintDens6 = tintDens; break;
                case 7: StormSpherePosRad7 = posRad; StormSphereTintDens7 = tintDens; break;
            }
        }

        public void SetLightningLight(int index, CbFloat4 posInt, CbFloat4 col)
        {
            switch (index)
            {
                case 0: LightningLightPosInt0 = posInt; LightningLightCol0 = col; break;
                case 1: LightningLightPosInt1 = posInt; LightningLightCol1 = col; break;
                case 2: LightningLightPosInt2 = posInt; LightningLightCol2 = col; break;
                case 3: LightningLightPosInt3 = posInt; LightningLightCol3 = col; break;
            }
        }
    }

    /// <summary>
    /// Shared GPU resources, constant-buffer packing, and per-frame RenderThreadTick upload
    /// consumed by Coating (Layer 1), Fog (Layer 3), Precipitation/Lightning (Layer 4),
    /// Clouds (M2), and World Glass/Visor (M3).
    /// </summary>
    public sealed class SharedGpuResources
#if !WEATHER_NO_GAME
        : IDisposable
#endif
    {
        public const string Owner = "RevaleWeather";

        public const int SlotSharedCb = SharedGpuSlotMap.SlotSharedCb;
        public const int SlotDynamicCb = SharedGpuSlotMap.SlotDynamicCb;
        public const int SlotCloudPassCb = SharedGpuSlotMap.SlotCloudPassCb;
        public const int SlotCloudEnvCb = SharedGpuSlotMap.SlotCloudEnvCb;
        public const int SlotSpotlightCb = SharedGpuSlotMap.SlotSpotlightCb;
        public const int SlotSceneOrGb0 = SharedGpuSlotMap.SlotSceneOrGb0;
        public const int SlotDepth = SharedGpuSlotMap.SlotDepth;
        public const int SlotGb1 = SharedGpuSlotMap.SlotGb1;
        public const int SlotRoomMask = SharedGpuSlotMap.SlotRoomMask;
        public const int SlotRoofHeight = SharedGpuSlotMap.SlotRoofHeight;
        public const int SlotMacroLut = SharedGpuSlotMap.SlotMacroLut;
        public const int SlotRippleLut = SharedGpuSlotMap.SlotRippleLut;
        public const int SlotGb2 = SharedGpuSlotMap.SlotGb2;
        public const int SlotCoverLut = SharedGpuSlotMap.SlotCoverLut;
        public const int SlotCloudShape = SharedGpuSlotMap.SlotCloudShape;
        public const int SlotCloudDetail = SharedGpuSlotMap.SlotCloudDetail;
        public const int SlotCloudHistory = SharedGpuSlotMap.SlotCloudHistory;
        public const int SlotLightningSegments = SharedGpuSlotMap.SlotLightningSegments;
        public const int SlotCloudAuxHistory = SharedGpuSlotMap.SlotCloudAuxHistory;
        public const int SlotVolLightBuffer = SharedGpuSlotMap.SlotVolLightBuffer;
        public const int SlotSpotLightBuffer = SharedGpuSlotMap.SlotSpotLightBuffer;
        public const int SlotPointLightBuffer = SharedGpuSlotMap.SlotPointLightBuffer;
        public const int SlotSpotShadowBase = SharedGpuSlotMap.SlotSpotShadowBase;
        public const int SlotSpotShadowCount = SharedGpuSlotMap.SlotSpotShadowCount;
        public const int SlotSpotShadow0 = SharedGpuSlotMap.SlotSpotShadow0;
        public const int SlotSpotShadow1 = SharedGpuSlotMap.SlotSpotShadow1;
        public const int SlotSpotShadow2 = SharedGpuSlotMap.SlotSpotShadow2;
        public const int SlotSpotShadow3 = SharedGpuSlotMap.SlotSpotShadow3;
        public const int SlotSpotShadow15 = SharedGpuSlotMap.SlotSpotShadow15;
        public const int SlotWrapSampler = SharedGpuSlotMap.SlotWrapSampler;
        public const int SlotClampSampler = SharedGpuSlotMap.SlotClampSampler;
        public const int SlotShadowCmpSampler = SharedGpuSlotMap.SlotShadowCmpSampler;

        /// <summary>
        /// Clear-day coast: the shore-only coating pass needs fresh WeatherSharedCB/DynamicCB (planet centre, sea radius, wind,
        /// time) even though no weather is active. Pure CB upload demand - never wakes room/roof scanners (they key off
        /// HasActiveCoating etc.), and clear inland / orbit / submerged frames still skip.
        /// </summary>
        public static bool WantsShoreUpload(WeatherFrameSnapshot snap, WeatherConfig cfg, bool hasWaterSurfaceMap = false)
        {
            return CoatingPassPolicy.HasVisibleShoreCoating(cfg == null || cfg.EnableCoating, snap, OceanShoreState.IsStencilActive(), hasWaterSurfaceMap);
        }

#if !WEATHER_NO_GAME
        /// <summary>Zero-alloc read-only probe: valid Tidewright WaterSurfaceMap bag for this device/planet/frame.</summary>
        public bool HasValidWaterSurfaceMap(DxDevice frameDev, long frameGen, long expectedPlanetId)
        {
            if (frameDev == null || frameDev.NativePointer == IntPtr.Zero || !RenderBus.SupportsSharedResources)
                return false;
            try
            {
                long minGen = frameGen > 0L ? frameGen - 1L : 0L;
                object[] bag = RenderBus.TryAcquireSharedResource(WaterSurfaceMapContract.BusKey, minGen)
                    ?? RenderBus.TryAcquireSharedResource("RevaleTidewright/WaterSurfaceMap", minGen);
                if (bag == null || bag.Length < SharedResourceBag.Length)
                    return false;
                var srv = bag[SharedResourceBag.IdxSrvObject] as ShaderResourceView;
                object devPtrObj = bag[SharedResourceBag.IdxDevicePtr];
                IntPtr bagDevPtr = devPtrObj is IntPtr ? (IntPtr)devPtrObj : IntPtr.Zero;
                var meta = bag[SharedResourceBag.IdxMetadata] as float[];
                WaterSurfaceMapCbData unused;
                return srv != null && !srv.IsDisposed && srv.NativePointer != IntPtr.Zero
                    && bagDevPtr == frameDev.NativePointer
                    && WaterSurfaceMapContract.TryUnpackMeta(meta, expectedPlanetId, out unused);
            }
            catch
            {
                return false;
            }
        }
#endif

        public static WeatherSharedCbData PackSharedCb(WeatherFrameSnapshot snap, RoofHeightSnapshot roof, int roomGridCount, bool shoreStencilActive = false, Vector3D? renderCamera = null)
        {
            if (snap == null)
                return default(WeatherSharedCbData);

            // The passes rebuild each pixel's place from the depth buffer, which belongs to the RENDER camera. The snapshot's is the simulation's:
            // it trails by a frame while the view moves, and on a flat beach a few centimetres of that is metres of shoreline (the wet sand
            // jumped as the player zoomed). A cut or a teleport (over 60 m) keeps the snapshot's own.
            Vector3D cam = snap.CameraPos;
            if (renderCamera.HasValue && (renderCamera.Value - snap.CameraPos).LengthSquared() < 3600.0)
                cam = renderCamera.Value;
            float camAltRel = snap.CamAltRel;
            if (snap.HasPlanet && renderCamera.HasValue)
            {
                // all in double: the snapshot's went through a float up vector, which is 3 mm out at 52 km
                double alt = (cam - snap.PlanetCenter).Length() - snap.PlanetRefRadius;
                if (Math.Abs(alt - snap.CamAltRel) < 60.0)
                    camAltRel = (float)alt;
            }

            bool roofValid = roof != null && roof.Valid && roof.Heights != null && roof.Heights.Length >= RoofGridState.TotalCells;

            Vector3D camFromAnchor = cam - snap.WorldAnchor;
            Vector3D e1D = new Vector3D(snap.PlanetE1.X, snap.PlanetE1.Y, snap.PlanetE1.Z);
            Vector3D e2D = new Vector3D(snap.PlanetE2.X, snap.PlanetE2.Y, snap.PlanetE2.Z);
            float anchorOffU = SanitizeFinite((float)Vector3D.Dot(camFromAnchor, e1D), 0f);
            float anchorOffV = SanitizeFinite((float)Vector3D.Dot(camFromAnchor, e2D), 0f);
            Vector3D planetCenterCamRel = snap.PlanetCenter - cam;

            float roofCamOffU = 0f;
            float roofCamOffV = 0f;
            float roofCamAltRel = camAltRel;
            if (roofValid)
            {
                if (roof.HasWorldFrame)
                {
                    Vector3D roofE1D = new Vector3D(roof.RoofE1.X, roof.RoofE1.Y, roof.RoofE1.Z);
                    Vector3D roofE2D = new Vector3D(roof.RoofE2.X, roof.RoofE2.Y, roof.RoofE2.Z);
                    Vector3D roofUpD = new Vector3D(roof.RoofUp.X, roof.RoofUp.Y, roof.RoofUp.Z);
                    Vector3D fromRoofCtr = cam - roof.PlanetCenter;
                    double camU = Vector3D.Dot(fromRoofCtr, roofE1D);
                    double camV = Vector3D.Dot(fromRoofCtr, roofE2D);
                    double originU = roof.CenterU - RoofGridState.WorldSpan * 0.5;
                    double originV = roof.CenterV - RoofGridState.WorldSpan * 0.5;
                    roofCamOffU = SanitizeFinite((float)(camU - originU), roof.CamOffsetU);
                    roofCamOffV = SanitizeFinite((float)(camV - originV), roof.CamOffsetV);
                    roofCamAltRel = SanitizeFinite((float)(Vector3D.Dot(fromRoofCtr, roofUpD) - roof.RefRadius), roof.CamAltRel);
                }
                else
                {
                    roofCamOffU = SanitizeFinite(roof.CamOffsetU, 0f);
                    roofCamOffV = SanitizeFinite(roof.CamOffsetV, 0f);
                    roofCamAltRel = SanitizeFinite(roof.CamAltRel, snap.CamAltRel);
                }
            }

            return new WeatherSharedCbData
            {
                Wetness = snap.Wetness,
                PuddleLevel = snap.PuddleLevel,
                RippleIntensity = snap.RippleIntensity,
                WallStreakIntensity = snap.WallStreakIntensity,

                SnowLevel = snap.SnowLevel,
                DustLevel = snap.DustLevel,
                AshLevel = snap.AshLevel,
                TimeSeconds = snap.TimeSeconds,

                PlanetUpX = snap.PlanetUp.X,
                PlanetUpY = snap.PlanetUp.Y,
                PlanetUpZ = snap.PlanetUp.Z,
                CamAltRel = camAltRel,

                PlanetE1X = snap.PlanetE1.X,
                PlanetE1Y = snap.PlanetE1.Y,
                PlanetE1Z = snap.PlanetE1.Z,
                RoofSpanInv = 1.0f / RoofGridState.WorldSpan,

                PlanetE2X = snap.PlanetE2.X,
                PlanetE2Y = snap.PlanetE2.Y,
                PlanetE2Z = snap.PlanetE2.Z,
                RoomGridCount = roomGridCount > 0 ? roomGridCount : 0f,

                WindX = snap.WindDir.X,
                WindY = snap.WindDir.Y,
                WindZ = snap.WindDir.Z,
                DebugMode = (float)(int)snap.DebugMode,

                AnchorOffU = anchorOffU,
                AnchorOffV = anchorOffV,
                RoofCamOffU = roofCamOffU,
                RoofCamOffV = roofCamOffV,

                DetailFadeStart = snap.DetailFadeStart,
                DetailFadeEnd = snap.DetailFadeEnd,
                ShelterFadeStart = snap.ShelterFadeStart,
                ShelterFadeEnd = snap.ShelterFadeEnd,

                FarFadeStart = snap.FarFadeStart,
                MaxDistance = snap.MaxDistance,
                RoofValid = roofValid ? 1f : 0f,
                WindGust = snap.WindGust,

                RoofUpX = roofValid ? roof.RoofUp.X : snap.PlanetUp.X,
                RoofUpY = roofValid ? roof.RoofUp.Y : snap.PlanetUp.Y,
                RoofUpZ = roofValid ? roof.RoofUp.Z : snap.PlanetUp.Z,
                RoofCamAltRel = roofCamAltRel,

                RoofE1X = roofValid ? roof.RoofE1.X : snap.PlanetE1.X,
                RoofE1Y = roofValid ? roof.RoofE1.Y : snap.PlanetE1.Y,
                RoofE1Z = roofValid ? roof.RoofE1.Z : snap.PlanetE1.Z,
                PlanetRefRadius = SanitizeFinite((float)snap.PlanetRefRadius, 0f),

                RoofE2X = roofValid ? roof.RoofE2.X : snap.PlanetE2.X,
                RoofE2Y = roofValid ? roof.RoofE2.Y : snap.PlanetE2.Y,
                RoofE2Z = roofValid ? roof.RoofE2.Z : snap.PlanetE2.Z,
                PlanetAtmoRadius = SanitizeFinite((float)snap.PlanetAtmoRadius, 0f),

                PlanetCenterX = SanitizeFinite((float)planetCenterCamRel.X, 0f),
                PlanetCenterY = SanitizeFinite((float)planetCenterCamRel.Y, 0f),
                PlanetCenterZ = SanitizeFinite((float)planetCenterCamRel.Z, 0f),
                // HasPlanet is only ever compared against 0.5 in HLSL, so it also carries the packed shore code (see OceanShoreState).
                HasPlanet = snap.HasPlanet
                    ? 1f + OceanShoreState.PackShoreCode(snap.ShoreAmpProxyM, snap.ShoreSeaState01, shoreStencilActive,
                        snap.ShoreSwashPhase01, snap.HasShoreSwashPhase)
                    : 0f,

                CamFromAnchorX = SanitizeFinite((float)camFromAnchor.X, 0f),
                CamFromAnchorY = SanitizeFinite((float)camFromAnchor.Y, 0f),
                CamFromAnchorZ = SanitizeFinite((float)camFromAnchor.Z, 0f),
                SmoothedIntensity = snap.SmoothedIntensity,

                SunDirX = snap.SunDirection.X,
                SunDirY = snap.SunDirection.Y,
                SunDirZ = snap.SunDirection.Z,
                LightningFlashIntensity = snap.LightningFlashIntensity,

                FogColorR = snap.FogColor.X,
                FogColorG = snap.FogColor.Y,
                FogColorB = snap.FogColor.Z,
                FogDensity = snap.FogDensity,
            };
        }

        public struct PackedCameraBasis
        {
            public bool Valid;
            public bool HasPlanet;
            public Vector3D SimCameraPos;
            public float SimCamAltRel;
            public Vector3D PlanetCenter;
            public double PlanetRefRadius;
            public Vector3D WorldAnchor;
            public Vector3D PlanetE1;
            public Vector3D PlanetE2;
            public bool RoofValid;
            public bool RoofHasWorldFrame;
            public Vector3D RoofPlanetCenter;
            public Vector3D RoofE1;
            public Vector3D RoofE2;
            public Vector3D RoofUp;
            public double RoofCenterU;
            public double RoofCenterV;
            public double RoofRefRadius;
            public float RoofFallbackCamOffU;
            public float RoofFallbackCamOffV;
            public float RoofFallbackCamAltRel;
            public float ShoreAmpProxyM;
            public float ShoreSeaState01;
            public float ShoreSwashPhase01;
            public bool HasShoreSwashPhase;
        }

        public static PackedCameraBasis CaptureCameraBasis(WeatherFrameSnapshot snap, RoofHeightSnapshot roof)
        {
            var b = default(PackedCameraBasis);
            if (snap == null) return b;
            b.Valid = true;
            b.HasPlanet = snap.HasPlanet;
            b.SimCameraPos = snap.CameraPos;
            b.SimCamAltRel = snap.CamAltRel;
            b.PlanetCenter = snap.PlanetCenter;
            b.PlanetRefRadius = snap.PlanetRefRadius;
            b.WorldAnchor = snap.WorldAnchor;
            b.PlanetE1 = new Vector3D(snap.PlanetE1.X, snap.PlanetE1.Y, snap.PlanetE1.Z);
            b.PlanetE2 = new Vector3D(snap.PlanetE2.X, snap.PlanetE2.Y, snap.PlanetE2.Z);
            b.ShoreAmpProxyM = snap.ShoreAmpProxyM;
            b.ShoreSeaState01 = snap.ShoreSeaState01;
            b.ShoreSwashPhase01 = snap.ShoreSwashPhase01;
            b.HasShoreSwashPhase = snap.HasShoreSwashPhase;
            bool roofValid = roof != null && roof.Valid && roof.Heights != null && roof.Heights.Length >= RoofGridState.TotalCells;
            b.RoofValid = roofValid;
            if (roofValid)
            {
                b.RoofHasWorldFrame = roof.HasWorldFrame;
                b.RoofPlanetCenter = roof.PlanetCenter;
                b.RoofE1 = new Vector3D(roof.RoofE1.X, roof.RoofE1.Y, roof.RoofE1.Z);
                b.RoofE2 = new Vector3D(roof.RoofE2.X, roof.RoofE2.Y, roof.RoofE2.Z);
                b.RoofUp = new Vector3D(roof.RoofUp.X, roof.RoofUp.Y, roof.RoofUp.Z);
                b.RoofCenterU = roof.CenterU;
                b.RoofCenterV = roof.CenterV;
                b.RoofRefRadius = roof.RefRadius;
                b.RoofFallbackCamOffU = roof.CamOffsetU;
                b.RoofFallbackCamOffV = roof.CamOffsetV;
                b.RoofFallbackCamAltRel = roof.CamAltRel;
            }
            return b;
        }

        public static void ApplyRenderCamera(ref WeatherSharedCbData cb, ref PackedCameraBasis basis, Vector3D eye, bool shoreStencilActive)
        {
            if (!basis.Valid) return;
            Vector3D cam = (eye - basis.SimCameraPos).LengthSquared() < 3600.0 ? eye : basis.SimCameraPos;
            float camAltRel = basis.SimCamAltRel;
            if (basis.HasPlanet)
            {
                double alt = (cam - basis.PlanetCenter).Length() - basis.PlanetRefRadius;
                if (Math.Abs(alt - basis.SimCamAltRel) < 60.0)
                    camAltRel = (float)alt;
            }

            Vector3D camFromAnchor = cam - basis.WorldAnchor;
            Vector3D planetCenterCamRel = basis.PlanetCenter - cam;
            cb.CamAltRel = camAltRel;
            cb.AnchorOffU = SanitizeFinite((float)Vector3D.Dot(camFromAnchor, basis.PlanetE1), 0f);
            cb.AnchorOffV = SanitizeFinite((float)Vector3D.Dot(camFromAnchor, basis.PlanetE2), 0f);
            cb.PlanetCenterX = SanitizeFinite((float)planetCenterCamRel.X, 0f);
            cb.PlanetCenterY = SanitizeFinite((float)planetCenterCamRel.Y, 0f);
            cb.PlanetCenterZ = SanitizeFinite((float)planetCenterCamRel.Z, 0f);
            cb.CamFromAnchorX = SanitizeFinite((float)camFromAnchor.X, 0f);
            cb.CamFromAnchorY = SanitizeFinite((float)camFromAnchor.Y, 0f);
            cb.CamFromAnchorZ = SanitizeFinite((float)camFromAnchor.Z, 0f);
            cb.HasPlanet = basis.HasPlanet
                ? 1f + OceanShoreState.PackShoreCode(basis.ShoreAmpProxyM, basis.ShoreSeaState01, shoreStencilActive,
                    basis.ShoreSwashPhase01, basis.HasShoreSwashPhase)
                : 0f;

            if (basis.RoofValid)
            {
                if (basis.RoofHasWorldFrame)
                {
                    Vector3D fromRoofCtr = cam - basis.RoofPlanetCenter;
                    double camU = Vector3D.Dot(fromRoofCtr, basis.RoofE1);
                    double camV = Vector3D.Dot(fromRoofCtr, basis.RoofE2);
                    double originU = basis.RoofCenterU - RoofGridState.WorldSpan * 0.5;
                    double originV = basis.RoofCenterV - RoofGridState.WorldSpan * 0.5;
                    cb.RoofCamOffU = SanitizeFinite((float)(camU - originU), basis.RoofFallbackCamOffU);
                    cb.RoofCamOffV = SanitizeFinite((float)(camV - originV), basis.RoofFallbackCamOffV);
                    cb.RoofCamAltRel = SanitizeFinite((float)(Vector3D.Dot(fromRoofCtr, basis.RoofUp) - basis.RoofRefRadius), basis.RoofFallbackCamAltRel);
                }
                else
                {
                    cb.RoofCamOffU = SanitizeFinite(basis.RoofFallbackCamOffU, 0f);
                    cb.RoofCamOffV = SanitizeFinite(basis.RoofFallbackCamOffV, 0f);
                    cb.RoofCamAltRel = SanitizeFinite(basis.RoofFallbackCamAltRel, basis.SimCamAltRel);
                }
            }
            else
            {
                cb.RoofCamOffU = 0f;
                cb.RoofCamOffV = 0f;
                cb.RoofCamAltRel = camAltRel;
            }
        }

        public static WeatherDynamicCbData PackDynamicCb(WeatherFrameSnapshot snap, WeatherConfig cfg = null, bool cloudShadowValid = false)
        {
            var cb = default(WeatherDynamicCbData);
            if (snap == null)
                return cb;

            // Smooth waterline handoff: fog, storm spheres and precipitation fade by (1 - UnderwaterFactor).
            float dryFade = snap.DryFade;

            int sphereCount = 0;
            if (snap.StormSpheres != null && snap.StormSphereCount > 0)
            {
                int limit = Math.Min(8, Math.Min(snap.StormSphereCount, snap.StormSpheres.Length));
                for (int i = 0; i < limit; i++)
                {
                    StormSphereData sp = snap.StormSpheres[i];
                    Vector3D rel = sp.Center - snap.CameraPos;
                    float rad = SanitizeFinite(sp.Radius, 0f);
                    float effDens = SanitizeFinite(sp.FogDensity * sp.Intensity, 0f) * dryFade;
                    cb.SetStormSphere(
                        i,
                        new CbFloat4(SanitizeFinite((float)rel.X, 0f), SanitizeFinite((float)rel.Y, 0f), SanitizeFinite((float)rel.Z, 0f), rad),
                        new CbFloat4(SanitizeFinite(sp.FogColor.X, 0f), SanitizeFinite(sp.FogColor.Y, 0f), SanitizeFinite(sp.FogColor.Z, 0f), effDens));
                    sphereCount++;
                }
            }

            int lightCount = 0;
            if (snap.LightningLights != null && snap.LightningLightCount > 0)
            {
                int limit = Math.Min(4, Math.Min(snap.LightningLightCount, snap.LightningLights.Length));
                for (int i = 0; i < limit; i++)
                {
                    LightningLightData ld = snap.LightningLights[i];
                    cb.SetLightningLight(
                        i,
                        new CbFloat4(SanitizeFinite(ld.PosLocal.X, 0f), SanitizeFinite(ld.PosLocal.Y, 0f), SanitizeFinite(ld.PosLocal.Z, 0f), SanitizeFinite(ld.Intensity, 0f)),
                        new CbFloat4(SanitizeFinite(ld.Color.X, 0f), SanitizeFinite(ld.Color.Y, 0f), SanitizeFinite(ld.Color.Z, 0f), 0f));
                    lightCount++;
                }
            }

            cb.LightningLightCol0 = new CbFloat4(
                cb.LightningLightCol0.X,
                cb.LightningLightCol0.Y,
                cb.LightningLightCol0.Z,
                cloudShadowValid ? 1f : 0f);
            // Pack dedicated ~5s glass rain drying level into unused LightningLightCol1.W, InClosedCockpit into Col2.W,
            // and dedicated fast glass frost build/defrost level into Col3.W (exact 480 B CB unchanged!)
            cb.LightningLightCol1 = new CbFloat4(
                cb.LightningLightCol1.X,
                cb.LightningLightCol1.Y,
                cb.LightningLightCol1.Z,
                SanitizeFinite(snap.GlassRainLevel, 0f));
            cb.LightningLightCol2 = new CbFloat4(
                cb.LightningLightCol2.X,
                cb.LightningLightCol2.Y,
                cb.LightningLightCol2.Z,
                snap.InClosedCockpit ? 1f : 0f);
            cb.LightningLightCol3 = new CbFloat4(
                cb.LightningLightCol3.X,
                cb.LightningLightCol3.Y,
                cb.LightningLightCol3.Z,
                SanitizeFinite(snap.GlassSnowLevel, 0f));

            float fogDensityScale = cfg != null ? cfg.FogDensityScale : snap.FogDensityScale;
            float precipScale = cfg != null ? cfg.PrecipIntensityScale : snap.PrecipIntensityScale;
            float cloudBias = cfg != null ? cfg.CloudCoverageBias : snap.CloudCoverageBias;
            float visorInt = (cfg == null || cfg.EnableVisor)
                ? (cfg != null ? cfg.VisorIntensity : snap.VisorIntensity)
                : 0f;
            float glassInt = (cfg == null || cfg.EnableWorldGlass)
                ? (cfg != null ? cfg.WorldGlassIntensity : snap.WorldGlassIntensity)
                : 0f;
            int quality = (int)(cfg != null ? cfg.Quality : snap.Quality);
            bool allowFog = snap.HasActiveFog && (cfg == null || cfg.EnableFog);
            bool allowPrecip = snap.HasActivePrecipitation && (cfg == null || cfg.EnablePrecipitation);

            cb.FogParams0 = new CbFloat4(
                SanitizeFinite(snap.SunColor.X, 1f),
                SanitizeFinite(snap.SunColor.Y, 1f),
                SanitizeFinite(snap.SunColor.Z, 1f),
                SanitizeFinite(snap.FogMultiplier, 0f));
            cb.FogParams1 = new CbFloat4(
                SanitizeFinite(fogDensityScale, 1f) * dryFade,
                sphereCount,
                lightCount,
                (float)(int)snap.EffectiveArchetype);
            cb.PrecipParams0 = new CbFloat4(
                SanitizeFinite(precipScale, 1f) * dryFade,
                quality,
                SanitizeFinite((float)(snap.SyncedWorldTimeSec % 3600.0), 0f),
                SanitizeFinite(cloudBias, 0f));
            cb.PrecipParams1 = new CbFloat4(
                SanitizeFinite(visorInt, 1f),
                SanitizeFinite(glassInt, 1f),
                (float)(int)snap.ShelterState,
                allowPrecip ? 1f : 0f);
            cb.CameraVelAndMeta = new CbFloat4(
                SanitizeFinite(snap.CameraVelocity.X, 0f),
                SanitizeFinite(snap.CameraVelocity.Y, 0f),
                SanitizeFinite(snap.CameraVelocity.Z, 0f),
                allowFog ? 1f : 0f);
            // PlanetSeaRadius stays populated underwater: IntersectPlanetSeaSphere returns -1 inside the sphere and
            // WeatherCoat.hlsl uses it to keep coatings off submerged pixels.
            float seaRadius = (snap.HasPlanet && snap.PlanetSeaRadius > 1.0f)
                ? SanitizeFinite(snap.PlanetSeaRadius, 0f)
                : 0f;
            cb.WindDispParams = new CbFloat4(
                SanitizeFinite(snap.WindDispE1, 0f),
                SanitizeFinite(snap.WindDispE2, 0f),
                SanitizeFinite(snap.ExtraDownFallMeters, 0f),
                seaRadius);
            cb.CockpitFwdValid = new CbFloat4(
                SanitizeFinite(snap.CockpitForward.X, 0f),
                SanitizeFinite(snap.CockpitForward.Y, 0f),
                SanitizeFinite(snap.CockpitForward.Z, -1f),
                snap.HasCockpitFrame ? 1f : 0f);
            cb.CockpitUpPad = new CbFloat4(
                SanitizeFinite(snap.CockpitUp.X, 0f),
                SanitizeFinite(snap.CockpitUp.Y, 1f),
                SanitizeFinite(snap.CockpitUp.Z, 0f),
                SanitizeFinite(snap.UnderwaterFactor, 0f)); // w = immersion: AtmosphericFog final premultiplied fade
            cb.CockpitEyeCamRel = new CbFloat4(
                SanitizeFinite(snap.CockpitEyeCamRel.X, 0f),
                SanitizeFinite(snap.CockpitEyeCamRel.Y, 0f),
                SanitizeFinite(snap.CockpitEyeCamRel.Z, 0f),
                SanitizeFinite(snap.RainbowMoisture, 0f)); // w = rainbowMoisture (0..1)
            // Camera-local inland lake surface radius for GPU-side bolt clip within 2.5 km (CoatingZoneMeta.z confirmed unused
            // by all other shaders; global seaRadius stays in WindDispParams.w and clips planet-wide).
            float localLakeWaterR = (snap.HasPlanet && snap.LocalWaterSurfaceRadius > 100f
                && (seaRadius <= 1f || snap.UnderwaterFactor > 0.01f))
                ? SanitizeFinite(snap.LocalWaterSurfaceRadius, 0f) : 0f;
            if (float.IsNaN(localLakeWaterR) || float.IsInfinity(localLakeWaterR) || localLakeWaterR < 0f)
                localLakeWaterR = 0f;


            if (snap.LocalizedCoatingActive)
            {
                int count = Math.Min(8, Math.Min(snap.CoatingZoneCount, snap.CoatingZones.Length));
                int packed = 0;
                for (int i = 0; i < count; i++)
                {
                    ref readonly CoatingZoneData zone = ref snap.CoatingZones[i];
                    Vector3D relative = zone.Center - snap.CameraPos;
                    float x = (float)relative.X, y = (float)relative.Y, z = (float)relative.Z;
                    if (!(zone.Radius > 1f) || float.IsInfinity(zone.Radius)
                        || float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y)
                        || float.IsNaN(z) || float.IsInfinity(z))
                        continue;
                    cb.CoatingZonesPosRad.Set(packed, new CbFloat4(x, y, z, SanitizeFinite(zone.Radius, 0f)));
                    cb.CoatingZonesStrength.Set(packed, new CbFloat4(SanitizeFinite(zone.Wet, 0f),
                        SanitizeFinite(zone.Snow, 0f), SanitizeFinite(zone.Dust, 0f), SanitizeFinite(zone.Ash, 0f)));
                    cb.CoatingZonesAux.Set(packed, new CbFloat4(SanitizeFinite(zone.Puddle, 0f),
                        SanitizeFinite(zone.Ripple, 0f), SanitizeFinite(zone.Wall, 0f), 0f));
                    packed++;
                }
                cb.CoatingZoneMeta = new CbFloat4(packed, 1f, localLakeWaterR, 0f);
            }
            else
            {
                cb.CoatingZoneMeta = new CbFloat4(0f, 0f, localLakeWaterR, 0f);
            }

            return cb;
        }

        /// <summary>
        /// Pure policy deciding whether weather or active planetary aurora requires RoomMask on the GPU.
        /// </summary>
        public static bool NeedsWeatherRoomMask(WeatherFrameSnapshot snap, WeatherConfig cfg)
        {
            if (snap == null)
                return false;
            bool wantAuroraShelter = AuroraCore.NeedsGroundShelter(
                snap,
                cfg == null || cfg.EnableAurora,
                cfg != null ? cfg.AuroraOverride : -1f,
                cfg != null && cfg.AuroraLocalPreview);
            return snap.HasLocalCoatingAtCamera
                || snap.HasActiveFog || snap.StormSphereCount > 0
                || snap.HasActivePrecipitation || snap.HasActiveLightning || snap.HasActiveVisor
                || snap.DebugMode == DebugOverlayMode.Glass || snap.DebugMode == DebugOverlayMode.Lights
                || wantAuroraShelter
                || (snap.HasPlanet && (cfg == null || cfg.EnableSpotlights) && snap.SmoothedIntensity > 0.01f);
        }

        public static bool ShouldUploadRoomMask(
            bool needWeatherRoomMask,
            bool externalRoomMaskDemand,
            int lastRoomGridCount,
            RoomMaskSnapshot rooms,
            out RoomMaskSnapshot effectiveRooms)
        {
            bool needRoomMask = needWeatherRoomMask || externalRoomMaskDemand;
            if (!needRoomMask && lastRoomGridCount == 0)
            {
                effectiveRooms = null;
                return false;
            }
            effectiveRooms = needRoomMask ? rooms : null;
            return true;
        }

        static float SanitizeFinite(float v, float fallback)
        {
            return (float.IsNaN(v) || float.IsInfinity(v)) ? fallback : v;
        }

        readonly Action _runQueuedImmediateSyncAction;
        readonly Func<Action, bool> _enqueueOverride;
#if !WEATHER_NO_GAME
        object _enqueueHandles;
        Action<Action> _enqueueFast;
#endif
        readonly Action _syncBodyOverride;
        int _syncQueued;
        int _disposed;

        public bool IsSyncQueued { get { return Volatile.Read(ref _syncQueued) != 0; } }
        public bool IsDisposed { get { return Volatile.Read(ref _disposed) != 0; } }

        internal SharedGpuResources(Func<Action, bool> enqueueOverride, Action syncBodyOverride)
        {
            _enqueueOverride = enqueueOverride;
            _syncBodyOverride = syncBodyOverride;
            _runQueuedImmediateSyncAction = RunQueuedImmediateSync;
        }

        /// <summary>
        /// Coalesces immediate-context GPU sync requests into at most one pending
        /// MyRender11.EnqueueUpdate(Action) callback so all D3D11 immediate-context
        /// resource creation, Map(WriteDiscard) uploads, and timestamp query polling run
        /// exclusively on the main Render Thread inside MyRender11.ProcessUpdates().
        /// </summary>
        public bool RequestImmediateSync()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;
            if (Interlocked.CompareExchange(ref _syncQueued, 1, 0) != 0)
                return false;

            if (Volatile.Read(ref _disposed) != 0)
            {
                Volatile.Write(ref _syncQueued, 0);
                return false;
            }

            bool queued = false;
            try
            {
                queued = EnqueueImmediateAction(_runQueuedImmediateSyncAction);
            }
            catch
            {
                queued = false;
            }

            if (!queued)
                Volatile.Write(ref _syncQueued, 0);

            return queued;
        }

        public void MarkDisposed()
        {
            Interlocked.Exchange(ref _disposed, 1);
            Volatile.Write(ref _syncQueued, 0);
#if !WEATHER_NO_GAME
            ExtraImmediateUpload = null;
            ExtraImmediateCloudPrepare = null;
            ClearCloudShadowBinding();
            lock (_gpuSyncLock) RevokeRoomMask();
#endif
        }

        bool EnqueueImmediateAction(Action action)
        {
            if (action == null)
                return false;
            if (_enqueueOverride != null)
                return _enqueueOverride(action);
#if !WEATHER_NO_GAME
            if (!RenderBus.Ready)
                return false;
            var handles = RenderBus.Handles;
            if (handles == null)
                return false;
            // Typed delegate over the static render-thread enqueue method: no object[] per frame.
            if (!ReferenceEquals(handles, _enqueueHandles))
            {
                _enqueueHandles = handles;
                _enqueueFast = ReflectionFastPaths.StaticActionSink(handles.EnqueueUpdateMethod);
            }
            Action<Action> fast = _enqueueFast;
            if (fast != null)
            {
                fast(action);
                return true;
            }
            return handles.EnqueueRenderUpdate(action);
#else
            return false;
#endif
        }

        void RunQueuedImmediateSync()
        {
            // Clear coalescing gate first so concurrent snapshot publications can enqueue
            // a follow-up update and exceptions can never leave _syncQueued permanently stuck.
            Volatile.Write(ref _syncQueued, 0);
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var body = _syncBodyOverride;
            if (body != null)
            {
                body();
                return;
            }

#if !WEATHER_NO_GAME
            RunImmediateSyncBody();
#endif
        }

        /// <summary>
        /// Pure, offline-testable game-shader-root resolver: for each non-empty probe root,
        /// checks the directory itself, root\Shaders, root\Content\Shaders, and root\..\Content\Shaders
        /// for the presence of Frame.hlsli. Returns the first match, or null if none found.
        /// Safe against null, empty, and invalid path strings.
        /// </summary>
        public static string ResolveGameShadersRoot(IEnumerable<string> probeRoots)
        {
            if (probeRoots == null) return null;
            foreach (string root in probeRoots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                try
                {
                    // 1. root itself (e.g. a path that IS already Content\Shaders)
                    if (ShadersRootContainsFrameHlsli(root)) return root;
                    // 2. root\Shaders
                    string sub1 = Path.Combine(root, "Shaders");
                    if (ShadersRootContainsFrameHlsli(sub1)) return sub1;
                    // 3. root\Content\Shaders
                    string sub2 = Path.Combine(root, "Content", "Shaders");
                    if (ShadersRootContainsFrameHlsli(sub2)) return sub2;
                    // 4. root\GameContent\Shaders (workspace / offline WARP layout)
                    string subGame = Path.Combine(root, "GameContent", "Shaders");
                    if (ShadersRootContainsFrameHlsli(subGame)) return subGame;
                    // 5. root\..\Content\Shaders (SE layout: Bin64 -> ..\Content\Shaders)
                    string sub3 = Path.GetFullPath(Path.Combine(root, "..", "Content", "Shaders"));
                    if (ShadersRootContainsFrameHlsli(sub3)) return sub3;
                }
                catch { }
            }
            return null;
        }

        static bool ShadersRootContainsFrameHlsli(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            try { return Directory.Exists(dir) && File.Exists(Path.Combine(dir, "Frame.hlsli")); }
            catch { return false; }
        }

#if !WEATHER_NO_GAME
        sealed class ShaderIncludeHandler : Include
        {
            readonly string _gameShadersRoot;
            readonly string _pluginShadersRoot;
            public IDisposable Shadow { get; set; }

            public ShaderIncludeHandler(string gameShadersRoot, string pluginShadersRoot)
            {
                _gameShadersRoot = gameShadersRoot;
                _pluginShadersRoot = pluginShadersRoot;
            }

            public Stream Open(IncludeType type, string fileName, Stream parentStream)
            {
                string norm = fileName.Replace('/', '\\');
                if (type == IncludeType.Local)
                {
                    var fs = parentStream as FileStream;
                    if (fs != null)
                    {
                        string parentDir = Path.GetDirectoryName(fs.Name);
                        if (!string.IsNullOrEmpty(parentDir))
                        {
                            string pParent = Path.Combine(parentDir, norm);
                            if (File.Exists(pParent)) return File.OpenRead(pParent);
                        }
                    }
                    if (!string.IsNullOrEmpty(_pluginShadersRoot))
                    {
                        string pLocal = Path.Combine(_pluginShadersRoot, norm);
                        if (File.Exists(pLocal)) return File.OpenRead(pLocal);
                    }
                }

                if (!string.IsNullOrEmpty(_gameShadersRoot))
                {
                    string pGame = Path.Combine(_gameShadersRoot, norm);
                    if (File.Exists(pGame)) return File.OpenRead(pGame);
                }

                if (!string.IsNullOrEmpty(_pluginShadersRoot))
                {
                    string pPlugin = Path.Combine(_pluginShadersRoot, norm);
                    if (File.Exists(pPlugin)) return File.OpenRead(pPlugin);
                }

                throw new FileNotFoundException("Shader include not found: " + fileName);
            }

            public void Close(Stream stream)
            {
                if (stream != null) stream.Dispose();
            }

            public void Dispose() { }
        }

        readonly string _assetRoot;
        readonly string _shadersRoot;
        readonly ShaderDiskCache _shaderDiskCache;
        readonly string _macroLutPath;
        readonly string _rippleLutPath;
        readonly string _coverLutPath;
        readonly Action<string> _log;
        readonly GpuTimer _timer = new GpuTimer();
        readonly Vector4[] _roomUploadScratch = new Vector4[ShelterData.BufferFloat4Count];
        readonly object _gpuSyncLock = new object();

        public volatile WeatherFrameSnapshot PendingSnapshot;
        public volatile RoomMaskSnapshot PendingRooms = RoomMaskSnapshot.Empty;
        public volatile bool PendingExternalRoomMaskDemand;
        public volatile bool PendingAeroActive;
        public volatile bool PendingImprintsActive;
        public volatile RoofHeightSnapshot PendingRoof;
        public volatile WeatherConfig PendingConfig = WeatherConfig.CreateDefault();
        /// <summary>
        /// Latest per-planet orographic elevation cube (extracted once per cloud-planet change on the game
        /// thread; uploaded by VolumetricCloudPass on the immediate context). Null = flat fallback.
        /// </summary>
        public volatile OrographicTerrainData PendingTerrain;
        public Action<DxDevice, DxDeviceContext, WeatherFrameSnapshot, WeatherConfig> ExtraImmediateUpload;
        public Action<DxDevice, DxDeviceContext> ExtraImmediateCloudPrepare;
        readonly object _shadowBindLock = new object();
        DxDevice _cloudShadowDevice;
        ShaderResourceView _cloudShadowSrv;
        DxBuffer _cloudShadowMetaCb;
        CloudShadowCascadeCbData _latestCloudShadowMeta;
        long _cloudShadowFrameGen;
        long _cloudShadowTicks;

        public ShaderResourceView CloudShadowSrv { get { lock (_shadowBindLock) return _cloudShadowSrv; } }
        public DxBuffer CloudShadowMetaCb { get { lock (_shadowBindLock) return _cloudShadowMetaCb; } }
        public CloudShadowCascadeCbData LatestCloudShadowMeta { get { lock (_shadowBindLock) return _latestCloudShadowMeta; } }
        public long CloudShadowFrameGen { get { lock (_shadowBindLock) return _cloudShadowFrameGen; } }

        internal void SetCloudShadowBinding(DxDevice dev, ShaderResourceView srv, DxBuffer metaCb, CloudShadowCascadeCbData meta, long frameGen)
        {
            long now = Stopwatch.GetTimestamp();
            lock (_shadowBindLock)
            {
                _cloudShadowDevice = dev;
                _cloudShadowSrv = srv;
                _cloudShadowMetaCb = metaCb;
                _latestCloudShadowMeta = meta;
                _cloudShadowFrameGen = frameGen;
                _cloudShadowTicks = now;
            }
        }

        internal void ClearCloudShadowBinding()
        {
            lock (_shadowBindLock)
            {
                _cloudShadowDevice = null;
                _cloudShadowSrv = null;
                _cloudShadowMetaCb = null;
                _latestCloudShadowMeta = default(CloudShadowCascadeCbData);
                _cloudShadowFrameGen = -1;
                _cloudShadowTicks = 0;
            }
        }

        internal bool TryGetCloudShadowBinding(DxDevice expectedDevice, long expectedFrameGen, out ShaderResourceView srv, out DxBuffer metaCb)
        {
            srv = null;
            metaCb = null;
            if (expectedDevice == null) return false;
            lock (_shadowBindLock)
            {
                if (_cloudShadowSrv == null || _cloudShadowMetaCb == null)
                    return false;
                if (!SameDevice(expectedDevice, _cloudShadowDevice))
                    return false;
                if (_cloudShadowSrv.IsDisposed || _cloudShadowSrv.NativePointer == IntPtr.Zero
                    || _cloudShadowMetaCb.IsDisposed || _cloudShadowMetaCb.NativePointer == IntPtr.Zero)
                    return false;
                if (expectedFrameGen > 0)
                {
                    if (_cloudShadowFrameGen != expectedFrameGen)
                        return false;
                }
                else
                {
                    // v0.3.1 wire fallback (CurrentFrameGen == 0): require a bake within the last 200 ms.
                    if (_cloudShadowTicks <= 0 || Stopwatch.GetTimestamp() - _cloudShadowTicks > Stopwatch.Frequency / 5)
                        return false;
                }
                srv = _cloudShadowSrv;
                metaCb = _cloudShadowMetaCb;
                return true;
            }
        }

        DxDevice _device;
        volatile bool _gpuReady;
        volatile bool _initFailed;
        string _initError;
        int _initCount;
        bool _slotsReserved;
        bool _tickRegistered;
        string _tickPassId;
        string _roomPublishPassId;
        string _owner = Owner;
        readonly object[] _roomSharedBag = new object[SharedResourceBag.Length];
        readonly float[] _roomSharedMeta = new float[4];

        DxBuffer _sharedCb;
        DxBuffer _dynamicCb;
        DxBuffer _roomBuf;
        ShaderResourceView _roomSrv;
        Texture2D _roofTex;
        ShaderResourceView _roofSrv;
        Texture2D _macroTex, _rippleTex, _coverTex;
        ShaderResourceView _macroSrv, _rippleSrv, _coverSrv;
        Texture2D _whiteShadow1x1Tex;
        ShaderResourceView _whiteShadow1x1Srv;
        DxBuffer _disabledCloudShadowMetaCb;
        Texture2D _dryWaterMap1x1Tex;
        ShaderResourceView _dryWaterMap1x1Srv;
        DxBuffer _waterMapCb;
        DxBuffer _disabledWaterMapCb;
        SamplerState _wrapSampler;
        SamplerState _clampSampler;
        SamplerState _shadowCmpSampler;

        int _lastRoofVersion = -1;
        float[] _lastRoofHeights;
        int _lastRoomGridCount = -1;
        volatile bool _hasUploadedOnce;
        WeatherFrameSnapshot _lastTickSnap;
        long _lastTickSnapSeq = -1;
        RoomMaskSnapshot _lastTickRooms;
        long _lastTickRoomsVer = -1;
        RoofHeightSnapshot _lastTickRoof;
        int _lastTickRoofVer = -1;
        WeatherConfig _lastTickCfg;
        bool _lastTickExternalDemand;
        bool _lastUploadedStencilActive;
        long _lastTimerPollTicks;

        // Route 7A RoomMask split: topology payload is rebuilt only when topology changes. Pose headers are a
        // same-thread pair: render actor + render camera, else sim WorldMatrix + CaptureCameraPos. Never mix.
        readonly int[] _roomPackedSourceIndex = new int[ShelterData.MaxGrids];
        readonly MatrixD[] _roomPoseWorld = new MatrixD[ShelterData.MaxGrids];
        readonly Vector3D[] _roomPoseCam = new Vector3D[ShelterData.MaxGrids];
        long _lastBuiltRoomTopologyVersion = -1;
        int _lastRoomTotalCells;
        Vector3D _lastRoomPoseCamPos;
        bool _hasRoomPoseCamPos;
        int _lastRenderPairedGrids = -1;
        bool _renderActorMissLogged;
        long _roomTopologyBuildCount;
        long _roomPoseRefreshCount;

        /// <summary>DBG-05 telemetry: full topology repacks of the t68 RoomMask payload.</summary>
        public long RoomTopologyBuildCount { get { return Interlocked.Read(ref _roomTopologyBuildCount); } }
        /// <summary>DBG-05 telemetry: cheap per-grid pose-header refreshes (no cell repack).</summary>
        public long RoomPoseRefreshCount { get { return Interlocked.Read(ref _roomPoseRefreshCount); } }

        /// <summary>
        /// Fills per-input-grid pose pairs. A grid uses <c>(renderGridWorld, renderCam)</c> only when both succeed;
        /// otherwise <c>(gi.WorldMatrix, rooms.CaptureCameraPos)</c>. Zero allocations after the one-time binder.
        /// </summary>
        void FillPairedRoomPoses(RoomMaskSnapshot rooms, out Vector3D renderCam, out Vector3D simCam, out int renderPaired)
        {
            renderCam = Vector3D.Zero;
            simCam = rooms != null ? rooms.CaptureCameraPos : Vector3D.Zero;
            renderPaired = 0;
            bool hasRenderCam = ImprintSuppressionHooks.TryGetRenderCameraPosition(out renderCam);
            if (!hasRenderCam)
                renderCam = Vector3D.Zero;

            if (rooms == null || rooms.Grids == null || rooms.ActiveGridCount <= 0)
                return;

            int n = rooms.ActiveGridCount;
            if (n > rooms.Grids.Length)
                n = rooms.Grids.Length;
            if (n > ShelterData.MaxGrids)
                n = ShelterData.MaxGrids;

            for (int i = 0; i < n; i++)
            {
                RoomGridInput gi = rooms.Grids[i];
                MatrixD renderWorld = MatrixD.Identity;
                bool hasRenderGrid = hasRenderCam
                    && gi.RenderObjectId != uint.MaxValue
                    && ReflectionFastPaths.TryGetRenderActorWorldMatrix(gi.RenderObjectId, out renderWorld);
                MatrixD pairedWorld;
                Vector3D pairedCam;
                ShelterData.SelectPairedRoomPose(
                    hasRenderCam, renderCam, hasRenderGrid, renderWorld,
                    gi.WorldMatrix, simCam, out pairedWorld, out pairedCam);
                _roomPoseWorld[i] = pairedWorld;
                _roomPoseCam[i] = pairedCam;
                if (hasRenderCam && hasRenderGrid)
                    renderPaired++;
            }

            if (hasRenderCam && !_renderActorMissLogged && ReflectionFastPaths.RenderActorBindFailed)
            {
                _renderActorMissLogged = true;
                Log("RoomMask render-actor pose bind failed; using sim-thread grid/camera pairs");
            }
        }

        internal DxDevice Device { get { return _device; } }
        public string AssetRoot { get { return _assetRoot; } }
        public string ShadersRoot { get { return _shadersRoot; } }
        public bool GpuReady { get { return _gpuReady; } }
        public bool InitFailed { get { return _initFailed; } }
        public string InitError { get { return _initError; } }
        public int InitCount { get { return _initCount; } }
        public bool HasUploadedOnce { get { return _hasUploadedOnce; } }
        public int LastRoomGridCount { get { return _lastRoomGridCount < 0 ? 0 : _lastRoomGridCount; } }
        public GpuTimer Timer { get { return _timer; } }

        /// <summary>
        /// Compares two SharpDX D3D11 Device managed wrappers by their underlying native
        /// ID3D11Device* pointer rather than ReferenceEquals (ctx.Device and RenderBus.GetDevice()
        /// return distinct managed wrappers for the same native COM device).
        /// </summary>
        public static bool SameDevice(DxDevice a, DxDevice b)
        {
            return a != null && b != null && a.NativePointer != IntPtr.Zero && a.NativePointer == b.NativePointer;
        }

        public DxBuffer SharedCb { get { return _sharedCb; } }
        public DxBuffer DynamicCb { get { return _dynamicCb; } }
        public ShaderResourceView RoomMaskSrv { get { return _roomSrv; } }
        public ShaderResourceView RoofHeightSrv { get { return _roofSrv; } }
        public ShaderResourceView MacroLutSrv { get { return _macroSrv; } }
        public ShaderResourceView RippleLutSrv { get { return _rippleSrv; } }
        public ShaderResourceView CoverLutSrv { get { return _coverSrv; } }
        public ShaderResourceView WhiteShadowFallbackSrv { get { return _whiteShadow1x1Srv; } }
        public DxBuffer DisabledCloudShadowMetaCb { get { return _disabledCloudShadowMetaCb; } }
        public ShaderResourceView DryWaterMapFallbackSrv { get { return _dryWaterMap1x1Srv; } }
        public DxBuffer DisabledWaterMapCb { get { return _disabledWaterMapCb; } }
        public SamplerState LinearWrap { get { return _wrapSampler; } }
        public SamplerState LinearClamp { get { return _clampSampler; } }
        public SamplerState ShadowCmpSampler { get { return _shadowCmpSampler; } }

        public SharedGpuResources(string assetRoot, Action<string> log)
            : this(assetRoot, log, null)
        {
        }

        internal SharedGpuResources(string assetRoot, Action<string> log, string shaderCacheDirectory)
        {
            _assetRoot = assetRoot ?? string.Empty;
            _shadersRoot = Path.Combine(_assetRoot, "shaders");
            if (!string.IsNullOrEmpty(shaderCacheDirectory))
                _shaderDiskCache = new ShaderDiskCache(shaderCacheDirectory);
            _macroLutPath = Path.Combine(_assetRoot, "assets", "WeatherMacroLUT.bin");
            _rippleLutPath = Path.Combine(_assetRoot, "assets", "WeatherRippleLUT.bin");
            _coverLutPath = Path.Combine(_assetRoot, "assets", "WeatherCoverLUT.bin");
            _log = log;
            _runQueuedImmediateSyncAction = RunQueuedImmediateSync;
        }

        public void ReserveSharedSlots(string owner = Owner)
        {
            if (_slotsReserved) return;
            string own = string.IsNullOrEmpty(owner) ? Owner : owner;

            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Cb, SlotSharedCb, "WeatherSharedCB");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Cb, SlotDynamicCb, "WeatherDynamicCB");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Cb, SlotCloudPassCb, "CloudPassCB");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Cb, SlotCloudEnvCb, "CloudEnvCB / SpotlightVolCB / WaterSurfaceMapCB");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotSceneOrGb0, "Scene / GBuffer0 copy");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotDepth, "Depth SRV");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotGb1, "GBuffer1 copy");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotRoomMask, "Airtight RoomMask buffer");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotRoofHeight, "Overhead RoofHeightmap");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotMacroLut, "WeatherMacroLUT");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotRippleLut, "WeatherRippleLUT");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotGb2, "GBuffer2 copy");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotCoverLut, "WeatherCoverLUT");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotCloudShape, "CloudShape128 3D");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotCloudDetail, "CloudDetail32 3D");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotCloudHistory, "CloudHistory half-res");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SharedGpuSlotMap.SlotWaterSurfaceMap, "WaterSurfaceMap 2-cascade atlas");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotCloudAuxHistory, "CloudAuxHistory half-res");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotVolLightBuffer, "VolumetricLight half-res scatter");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotSpotLightBuffer, "VolumetricSpotlights buffer");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotPointLightBuffer, "VolumetricPointLights buffer");
            for (int s = 0; s < SlotSpotShadowCount; s++)
                RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Srv, SlotSpotShadowBase + s, "Spotlight shadow map " + s);
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Sampler, SlotWrapSampler, "Weather LinearWrap sampler");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Sampler, SlotClampSampler, "Weather LinearClamp sampler");
            RenderBus.ReserveSlot(own, SlotStage.Pixel, SlotKind.Sampler, SlotShadowCmpSampler, "Spotlight ShadowCmpSampler");

            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Cb, SlotSharedCb, "WeatherSharedCB VS");
            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Cb, SlotDynamicCb, "WeatherDynamicCB VS");
            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Cb, SharedGpuSlotMap.SlotWaterMapCb, "WaterSurfaceMapCB VS");
            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Srv, SlotRoomMask, "Airtight RoomMask VS");
            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Srv, SlotRoofHeight, "Overhead RoofHeightmap VS");
            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Srv, SlotMacroLut, "WeatherMacroLUT VS");
            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Srv, SharedGpuSlotMap.SlotWaterSurfaceMap, "WaterSurfaceMap VS");
            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Srv, SlotLightningSegments, "Lightning segments VS");
            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Sampler, SlotWrapSampler, "Weather LinearWrap VS");
            RenderBus.ReserveSlot(own, SlotStage.Vertex, SlotKind.Sampler, SlotClampSampler, "Weather LinearClamp VS");

            _slotsReserved = true;
        }

        public void RegisterRenderThreadTick(string owner = Owner)
        {
            if (_tickRegistered) return;
            string own = string.IsNullOrEmpty(owner) ? Owner : owner;
            _owner = own;
            _tickPassId = own + ".SharedUploadAndTimerPoll";
            RenderBus.RegisterPass(
                id: _tickPassId,
                owner: own,
                stage: RenderStage.RenderThreadTick,
                order: 50,
                needs: PassNeeds.None,
                callback: OnRenderThreadTick,
                maxFaults: 3);
            _tickRegistered = true;
            string roomPublishPassId = own + ".BeforeLighting.PublishRoomMask";
            RenderBus.RegisterPass(roomPublishPassId, own, RenderStage.BeforeLighting, 5, PassNeeds.None, RefreshRoomMask, 3);
            _roomPublishPassId = roomPublishPassId;
        }

        internal static bool HasExternalRoomMaskDemand()
        {
            return RenderBus.SupportsSharedResources
                && RenderBus.TryAcquireSharedResource("RevRenderEngine/RoomMaskDemand", Math.Max(0L, RenderBus.CurrentFrameGen - 2L)) != null;
        }

        void RefreshRoomMask(StageContext sc)
        {
            SyncRenderCamera(sc.DeviceContext);
            PublishRoomMaskSharedResource();
        }

        public void PublishRoomMaskSharedResource()
        {
            lock (_gpuSyncLock)
            {
                if (Volatile.Read(ref _disposed) == 0 && _gpuReady && _hasUploadedOnce && _roomSrv != null
                    && PendingSnapshot != null && _roomSharedMeta[2] == 1f)
                    RenderBus.PublishSharedResource(_owner, SharedResourceKeys.RoomMask, _roomSharedBag);
            }
        }

        public void RevokeRoomMask()
        {
            lock (_gpuSyncLock)
            {
                RenderBus.RevokeSharedResource(_owner, SharedResourceKeys.RoomMask);
                _roomSharedMeta[2] = 0f;
                _lastRoomGridCount = -1;
                _lastBuiltRoomTopologyVersion = -1;
                _lastRoomTotalCells = 0;
                _hasRoomPoseCamPos = false;
                _lastRenderPairedGrids = -1;
            }
        }

        void OnRenderThreadTick(StageContext sc)
        {
            // Never touch dev.ImmediateContext directly here: ProcessMessageInternal can run
            // off the render thread during deferred state changes. Schedule a coalesced update
            // onto MyRender11.ProcessUpdates() when uploads or pending GPU timer queries need work.
            if (Volatile.Read(ref _disposed) != 0)
                return;

            WeatherFrameSnapshot snap = PendingSnapshot;
            WeatherConfig cfg = PendingConfig;
            bool wantCloudsOrSun = snap != null
                && ((snap.HasCloudPlanet && (cfg == null || cfg.EnableClouds))
                    || (cfg == null || cfg.EnableSun));
            bool wantSpotlights = snap != null
                && snap.HasPlanet
                && (cfg == null || cfg.EnableSpotlights);
            bool wantSkyOcta = SkyCloudOctaPass.WantsEnvironment(snap, cfg);
            bool wantAurora = AuroraCore.ShouldDraw(snap, cfg == null || cfg.EnableAurora, cfg != null ? cfg.AuroraOverride : -1f, cfg != null && cfg.AuroraLocalPreview);
            bool wantAero = PendingAeroActive && (cfg == null || cfg.EnableSonicBooms || cfg.EnableReentryPlasma);
            DxDevice tickDev = RenderBus.GetDevice() ?? _device;
            bool shoreWaterMap = snap != null && snap.HasPlanet && !snap.CameraUnderwater
                && HasValidWaterSurfaceMap(tickDev, RenderBus.CurrentFrameGen, snap.PlanetEntityId);
            bool needUpload = snap != null
                && (PendingExternalRoomMaskDemand || snap.HasAnyActiveWeather || wantCloudsOrSun || wantSpotlights || wantSkyOcta || wantAurora || wantAero || PendingImprintsActive || VisorPassCbData.ResolveCockpitPlasma01(snap, cfg) > 0f || WantsShoreUpload(snap, cfg, shoreWaterMap) || _hasUploadedOnce)
                && (!_hasUploadedOnce || HasPendingChange(snap, PendingRooms, PendingRoof, cfg));

            bool needTimerPoll = _gpuReady && _timer.HasPending;

            if (needUpload || needTimerPoll)
                RequestImmediateSync();
        }

        /// <summary>
        /// Snapshot/rooms/roof objects are ring-reused in place (G2/G10/G11), so reference equality alone
        /// would miss a reused slot; compare publish sequence / version as well.
        /// </summary>
        bool HasPendingChange(WeatherFrameSnapshot snap, RoomMaskSnapshot rooms, RoofHeightSnapshot roof, WeatherConfig cfg)
        {
            Vector3D renderEye;
            bool renderCamMoved = _hasUploadedOnce && _packedBasis.Valid
                && ImprintSuppressionHooks.TryGetRenderCameraPosition(out renderEye)
                && Vector3D.DistanceSquared(renderEye, _packedCam) >= 1e-8;
            return !ReferenceEquals(snap, _lastTickSnap)
                || (snap != null && snap.Sequence != _lastTickSnapSeq)
                || !ReferenceEquals(rooms, _lastTickRooms)
                || (rooms != null && rooms.Version != _lastTickRoomsVer)
                || !ReferenceEquals(roof, _lastTickRoof)
                || (roof != null && roof.Version != _lastTickRoofVer)
                || !ReferenceEquals(cfg, _lastTickCfg)
                || PendingExternalRoomMaskDemand != _lastTickExternalDemand
                || OceanShoreState.IsStencilActive() != _lastUploadedStencilActive
                || renderCamMoved
                || RoomMaskPoseIsStale(snap);
        }

        /// <summary>
        /// The published RoomMask is camera-relative. Stale when the same-thread pose camera moved, or when a grid
        /// flipped between the render pair and the sim pair. A render-camera delta never refreshes a sim-only pair.
        /// </summary>
        bool RoomMaskPoseIsStale(WeatherFrameSnapshot snap)
        {
            if (!_hasRoomPoseCamPos || _lastRoomGridCount <= 0 || snap == null)
                return false;
            Vector3D renderCam;
            Vector3D simCam;
            int renderPaired;
            FillPairedRoomPoses(PendingRooms, out renderCam, out simCam, out renderPaired);
            if (renderPaired != _lastRenderPairedGrids)
                return true;
            Vector3D cam = renderPaired > 0 ? renderCam : simCam;
            return Vector3D.DistanceSquared(cam, _lastRoomPoseCamPos) > 1e-4;
        }

        void RunImmediateSyncBody()
        {
            try
            {
                lock (_gpuSyncLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                        return;
                    if (!RenderBus.Ready)
                        return;
                    var handles = RenderBus.Handles;
                    if (handles == null || handles.IsDeferringStateChanges())
                        return;

                    DxDevice dev = RenderBus.GetDevice() ?? _device;
                    if (dev == null) return;
                    DxDeviceContext immediateCtx = dev.ImmediateContext;
                    if (immediateCtx == null) return;

                    WeatherFrameSnapshot snap = PendingSnapshot;
                    RoomMaskSnapshot rooms = PendingRooms;
                    RoofHeightSnapshot roof = PendingRoof;
                    WeatherConfig cfg = PendingConfig;

                    bool wantCloudsOrSun = snap != null
                        && ((snap.HasCloudPlanet && (cfg == null || cfg.EnableClouds))
                            || (cfg == null || cfg.EnableSun));
                    bool wantSpotlights = snap != null
                        && snap.HasPlanet
                        && (cfg == null || cfg.EnableSpotlights);
                    bool wantSkyOcta = SkyCloudOctaPass.WantsEnvironment(snap, cfg);
                    bool wantAurora = AuroraCore.ShouldDraw(snap, cfg == null || cfg.EnableAurora, cfg != null ? cfg.AuroraOverride : -1f, cfg != null && cfg.AuroraLocalPreview);
                    bool wantAero = PendingAeroActive && (cfg == null || cfg.EnableSonicBooms || cfg.EnableReentryPlasma);
                    bool shoreWaterMap = snap != null && snap.HasPlanet && !snap.CameraUnderwater
                        && HasValidWaterSurfaceMap(dev, RenderBus.CurrentFrameGen, snap.PlanetEntityId);
                    bool wantUpload = snap != null && (PendingExternalRoomMaskDemand || snap.HasAnyActiveWeather
                        || wantCloudsOrSun || wantSpotlights || wantSkyOcta || wantAurora || wantAero || PendingImprintsActive || VisorPassCbData.ResolveCockpitPlasma01(snap, cfg) > 0f || WantsShoreUpload(snap, cfg, shoreWaterMap) || _hasUploadedOnce);
                    bool changed = !_hasUploadedOnce || !SameDevice(dev, _device) || HasPendingChange(snap, rooms, roof, cfg);

                    if (wantUpload && changed)
                    {
                        if (EnsureInitialized(dev))
                        {
                            UploadFrame(immediateCtx, snap, rooms, roof, cfg);
                            _lastTickSnap = snap;
                            _lastTickSnapSeq = snap.Sequence;
                            _lastTickRooms = rooms;
                            _lastTickRoomsVer = rooms != null ? rooms.Version : -1;
                            _lastTickRoof = roof;
                            _lastTickRoofVer = roof != null ? roof.Version : -1;
                            _lastTickCfg = cfg;
                            _lastTickExternalDemand = PendingExternalRoomMaskDemand;
                            _lastUploadedStencilActive = OceanShoreState.IsStencilActive();
                        }
                    }

                    if (_gpuReady)
                    {
                        var extraCloud = ExtraImmediateCloudPrepare;
                        if (extraCloud != null)
                        {
                            try
                            {
                                extraCloud(dev, immediateCtx);
                            }
                            catch (Exception ex)
                            {
                                Log("ExtraImmediateCloudPrepare error: " + ex.Message);
                            }
                        }

                        var extra = ExtraImmediateUpload;
                        if (extra != null)
                        {
                            try
                            {
                                extra(dev, immediateCtx, snap, cfg);
                            }
                            catch (Exception ex)
                            {
                                Log("ExtraImmediateUpload error: " + ex.Message);
                            }
                        }

                        if (_timer.HasPending || (snap != null && (snap.HasAnyActiveWeather || wantCloudsOrSun || wantSpotlights || wantSkyOcta)))
                        {
                            long now = Stopwatch.GetTimestamp();
                            long minInterval = Stopwatch.Frequency / 60;
                            if (now - _lastTimerPollTicks >= minInterval)
                            {
                                _lastTimerPollTicks = now;
                                _timer.PollOnImmediate(immediateCtx, cfg, _log);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("SharedGpuResources immediate sync error: " + ex.Message);
            }
        }

        public bool EnsureInitialized(DxDevice explicitDevice = null)
        {
            if (_initFailed) return false;
            DxDevice dev = explicitDevice ?? (RenderBus.Ready ? RenderBus.GetDevice() : null) ?? _device;
            if (dev == null) return false;
            if (_gpuReady && SameDevice(dev, _device)) return true;

            DisposeGpuOnly();
            _device = dev;

            try
            {
                int sharedBytes = ((Marshal.SizeOf(typeof(WeatherSharedCbData)) + 15) / 16) * 16;
                _sharedCb = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = sharedBytes,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });

                int dynamicBytes = ((Marshal.SizeOf(typeof(WeatherDynamicCbData)) + 15) / 16) * 16;
                _dynamicCb = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = dynamicBytes,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });

                _roomBuf = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = ShelterData.BufferFloat4Count * 16,
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                    OptionFlags = ResourceOptionFlags.BufferStructured,
                    StructureByteStride = 16,
                });
                _roomSrv = new ShaderResourceView(dev, _roomBuf);
                SharedResourceBag.UpdateInPlace(_roomSharedBag, _owner, SharedResourceKind.StructuredBuffer,
                    dev.NativePointer, _roomSrv.NativePointer, _roomSrv, ShelterData.BufferFloat4Count, 1, 1,
                    (int)Format.Unknown, 0, 0, ShelterData.BufferFloat4Count, 1, _roomSharedMeta);

                _roofTex = new Texture2D(dev, new Texture2DDescription
                {
                    Width = RoofGridState.GridSize,
                    Height = RoofGridState.GridSize,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R32_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });
                _roofSrv = new ShaderResourceView(dev, _roofTex);

                _macroSrv = LutLoader.LoadRlutSrv(dev, _macroLutPath, out _macroTex);
                _rippleSrv = LutLoader.LoadRlutSrv(dev, _rippleLutPath, out _rippleTex);
                _coverSrv = LutLoader.LoadRlutSrv(dev, _coverLutPath, out _coverTex);

                float[] whiteDepth = new float[] { 1.0f };
                var whiteHandle = GCHandle.Alloc(whiteDepth, GCHandleType.Pinned);
                try
                {
                    var whiteBox = new DataBox(whiteHandle.AddrOfPinnedObject(), 4, 4);
                    _whiteShadow1x1Tex = new Texture2D(dev, new Texture2DDescription
                    {
                        Width = 1,
                        Height = 1,
                        MipLevels = 1,
                        ArraySize = CloudShadowCascadeMath.SliceCount,
                        Format = Format.R32_Float,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Immutable,
                        BindFlags = BindFlags.ShaderResource,
                        CpuAccessFlags = CpuAccessFlags.None,
                    }, new[] { whiteBox, whiteBox });
                }
                finally
                {
                    whiteHandle.Free();
                }
                _whiteShadow1x1Srv = VolumetricCloudPass.CreateShadowArrayView(dev, _whiteShadow1x1Tex, Format.R32_Float);
                _disabledCloudShadowMetaCb = VolumetricCloudPass.CreateDynamicCb(dev, CloudShadowCascadeCbData.CbByteSize);
                var disabledShadow = default(CloudShadowCascadeCbData);
                VolumetricCloudPass.UploadDynamicCb(dev.ImmediateContext, _disabledCloudShadowMetaCb, ref disabledShadow);

                float[] dryWater = new float[] { WaterSurfaceMapContract.DrySentinel };
                var dryWaterHandle = GCHandle.Alloc(dryWater, GCHandleType.Pinned);
                try
                {
                    var dryBox = new DataBox(dryWaterHandle.AddrOfPinnedObject(), 4, 4);
                    _dryWaterMap1x1Tex = new Texture2D(dev, new Texture2DDescription
                    {
                        Width = 1,
                        Height = 1,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.R32_Float,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Immutable,
                        BindFlags = BindFlags.ShaderResource,
                        CpuAccessFlags = CpuAccessFlags.None,
                    }, new[] { dryBox });
                }
                finally
                {
                    dryWaterHandle.Free();
                }
                _dryWaterMap1x1Srv = new ShaderResourceView(dev, _dryWaterMap1x1Tex);
                _waterMapCb = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = Marshal.SizeOf(typeof(WaterSurfaceMapCbData)),
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });
                _disabledWaterMapCb = new DxBuffer(dev, new BufferDescription
                {
                    SizeInBytes = Marshal.SizeOf(typeof(WaterSurfaceMapCbData)),
                    Usage = ResourceUsage.Dynamic,
                    BindFlags = BindFlags.ConstantBuffer,
                    CpuAccessFlags = CpuAccessFlags.Write,
                });
                var disabledWater = WaterSurfaceMapContract.CreateDisabled();
                UploadConstantBuffer(dev.ImmediateContext, _disabledWaterMapCb, ref disabledWater);

                _wrapSampler = new SamplerState(dev, new SamplerStateDescription
                {
                    Filter = Filter.MinMagMipLinear,
                    AddressU = TextureAddressMode.Wrap,
                    AddressV = TextureAddressMode.Wrap,
                    AddressW = TextureAddressMode.Wrap,
                    MaximumLod = float.MaxValue,
                });

                _clampSampler = new SamplerState(dev, new SamplerStateDescription
                {
                    Filter = Filter.MinMagMipLinear,
                    AddressU = TextureAddressMode.Clamp,
                    AddressV = TextureAddressMode.Clamp,
                    AddressW = TextureAddressMode.Clamp,
                    MaximumLod = float.MaxValue,
                });

                _shadowCmpSampler = new SamplerState(dev, new SamplerStateDescription
                {
                    Filter = Filter.ComparisonMinMagMipLinear,
                    AddressU = TextureAddressMode.Clamp,
                    AddressV = TextureAddressMode.Clamp,
                    AddressW = TextureAddressMode.Clamp,
                    ComparisonFunction = Comparison.LessEqual,
                    MaximumLod = float.MaxValue,
                });

                _timer.Init(dev);
                _lastRoofVersion = -1;
                _lastRoofHeights = null;
                _lastRoomGridCount = -1;
                _lastBuiltRoomTopologyVersion = -1;
                _lastRoomTotalCells = 0;
                _hasRoomPoseCamPos = false;
                _lastRenderPairedGrids = -1;
                _hasUploadedOnce = false;
                _gpuReady = true;
                _initError = null;
                _initCount++;
                Log("SharedGpuResources initialized (b8/b9, RoomMask, RoofHeightmap, Macro/Ripple/Cover LUTs, s9/s10/s11)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("SharedGpuResources init FAILED: " + ex);
                DisposeGpuOnly();
                return false;
            }
        }

        public void UploadFrame(
            DxDeviceContext immediateCtx,
            WeatherFrameSnapshot snap,
            RoomMaskSnapshot rooms,
            RoofHeightSnapshot roof,
            WeatherConfig cfg)
        {
            if (immediateCtx == null || snap == null)
                return;

            if (!_gpuReady && !EnsureInitialized(_device))
                return;

            int roomGridCount = 0;
            int totalRoomCells = 0;
            RoomMaskSnapshot effectiveRooms;
            bool needWeatherRoomMask = NeedsWeatherRoomMask(snap, cfg);
            bool externalRoomMaskDemand = PendingExternalRoomMaskDemand;
            if (ShouldUploadRoomMask(needWeatherRoomMask, externalRoomMaskDemand, _lastRoomGridCount, rooms, out effectiveRooms))
            {
                // Same-thread pairs only. Mixing P_grid(T_sim) with P_cam(T_render) shifts a co-moving
                // 0.5 m cockpit by 2.69 m (5.4 cells) at 161 m/s.
                Vector3D renderCam;
                Vector3D simCam;
                int renderPaired;
                FillPairedRoomPoses(effectiveRooms, out renderCam, out simCam, out renderPaired);
                long topologyVersion = effectiveRooms != null ? effectiveRooms.TopologyVersion : 0L;
                bool topologyChanged = effectiveRooms == null
                    || _lastRoomGridCount < 0
                    || topologyVersion != _lastBuiltRoomTopologyVersion;

                if (!topologyChanged)
                {
                    roomGridCount = _lastRoomGridCount;
                    totalRoomCells = _lastRoomTotalCells;
                    if (ShelterData.RefreshRoomBufferPose(
                            effectiveRooms.Grids, roomGridCount, _roomPackedSourceIndex, simCam, _roomUploadScratch,
                            _roomPoseWorld, _roomPoseCam))
                    {
                        // DBG-05: count a pose refresh only when at least one grid header was rewritten.
                        if (roomGridCount > 0)
                            Interlocked.Increment(ref _roomPoseRefreshCount);
                    }
                    else
                    {
                        topologyChanged = true;
                    }
                }

                if (topologyChanged)
                {
                    ShelterData.BuildRoomBuffer(
                        effectiveRooms, simCam, _roomUploadScratch, _roomPackedSourceIndex,
                        _roomPoseWorld, _roomPoseCam, out roomGridCount, out totalRoomCells);
                    _lastBuiltRoomTopologyVersion = topologyVersion;
                    _lastRoomTotalCells = totalRoomCells;
                    Interlocked.Increment(ref _roomTopologyBuildCount);
                }

                if (roomGridCount > 0 || _lastRoomGridCount != 0)
                {
                    UploadRoomBuffer(immediateCtx, roomGridCount, totalRoomCells);
                    _lastRoomGridCount = roomGridCount;
                    _lastRoomTotalCells = totalRoomCells;
                }
                _lastRoomPoseCamPos = renderPaired > 0 ? renderCam : simCam;
                _lastRenderPairedGrids = renderPaired;
                _hasRoomPoseCamPos = roomGridCount > 0;

                if (effectiveRooms != null)
                {
                    _roomSharedMeta[0] = roomGridCount;
                    _roomSharedMeta[1] = roomGridCount == 0 ? 1 : ShelterData.CellsOffset + totalRoomCells;
                    _roomSharedMeta[2] = 1f;
                    _roomSharedMeta[3] = effectiveRooms.Version;
                }
                else
                {
                    _roomSharedMeta[0] = 0f;
                    _roomSharedMeta[1] = 1f;
                    _roomSharedMeta[2] = 0f;
                    _roomSharedMeta[3] = -1f;
                    _hasRoomPoseCamPos = false;
                    _lastRenderPairedGrids = -1;
                    RenderBus.RevokeSharedResource(_owner, SharedResourceKeys.RoomMask);
                }
            }
            else if (_roomSharedMeta[2] != 0f)
            {
                _roomSharedMeta[2] = 0f;
                _hasRoomPoseCamPos = false;
                _lastRenderPairedGrids = -1;
                RenderBus.RevokeSharedResource(_owner, SharedResourceKeys.RoomMask);
            }

            if (roof != null && roof.Valid && roof.Heights != null &&
                roof.Heights.Length >= RoofGridState.TotalCells &&
                (roof.Version != _lastRoofVersion || !ReferenceEquals(roof.Heights, _lastRoofHeights)))
            {
                UploadRoofTexture(immediateCtx, roof.Heights);
                _lastRoofVersion = roof.Version;
                _lastRoofHeights = roof.Heights;
            }

            Vector3D renderEye;
            bool hasRenderEye = ImprintSuppressionHooks.TryGetRenderCameraPosition(out renderEye);
            bool stencilActive = OceanShoreState.IsStencilActive();
            WeatherSharedCbData sharedData = PackSharedCb(snap, roof, roomGridCount, stencilActive, hasRenderEye ? renderEye : (Vector3D?)null);
            UploadConstantBuffer(immediateCtx, _sharedCb, ref sharedData);
            _packedSharedCb = sharedData;
            _packedBasis = CaptureCameraBasis(snap, roof);
            _packedStencilActive = stencilActive;
            _packedCam = hasRenderEye ? renderEye : snap.CameraPos;

            bool shadowValid = CloudShadowSrv != null
                && snap.HasCloudPlanet
                && !snap.SkipWhenSubmerged
                && (cfg == null || cfg.EnableClouds);
            WeatherDynamicCbData dynData = PackDynamicCb(snap, cfg, shadowValid);
            UploadConstantBuffer(immediateCtx, _dynamicCb, ref dynData);

            _hasUploadedOnce = true;
            PublishRoomMaskSharedResource();
        }

        public void BindSharedPixelResources(DxDeviceContext ctx)
        {
            if (ctx == null || !_gpuReady) return;
            var ps = ctx.PixelShader;
            ps.SetConstantBuffer(SlotSharedCb, _sharedCb);
            ps.SetConstantBuffer(SlotDynamicCb, _dynamicCb);
            ps.SetSampler(SlotWrapSampler, _wrapSampler);
            ps.SetSampler(SlotClampSampler, _clampSampler);
            ps.SetShaderResource(SlotRoomMask, _roomSrv);
            ps.SetShaderResource(SlotRoofHeight, _roofSrv);
            ps.SetShaderResource(SlotMacroLut, _macroSrv);
            ps.SetShaderResource(SlotRippleLut, _rippleSrv);
            ps.SetShaderResource(SlotCoverLut, _coverSrv);
        }

        public void UnbindSharedPixelResources(DxDeviceContext ctx)
        {
            if (ctx == null) return;
            var ps = ctx.PixelShader;
            ps.SetConstantBuffer(SlotSharedCb, null);
            ps.SetConstantBuffer(SlotDynamicCb, null);
            ps.SetSampler(SlotWrapSampler, null);
            ps.SetSampler(SlotClampSampler, null);
            ps.SetShaderResource(SlotRoomMask, null);
            ps.SetShaderResource(SlotRoofHeight, null);
            ps.SetShaderResource(SlotMacroLut, null);
            ps.SetShaderResource(SlotRippleLut, null);
            ps.SetShaderResource(SlotCoverLut, null);
        }

        /// <summary>
        /// Scoped cleanup (PUL-75): nulls the slots this layer bound, then replays Keen's tracked wrap/clamp samplers
        /// (raw sets never touch Keen's m_samplers cache) so the next vanilla pass sees its own bindings.
        /// </summary>
        public void UnbindSharedPixelResources(DxDeviceContext ctx, SamplerState[] trackedSamplers)
        {
            UnbindSharedPixelResources(ctx);
            if (ctx == null || trackedSamplers == null) return;
            RestoreTrackedPixelSampler(ctx, trackedSamplers, SlotWrapSampler);
            RestoreTrackedPixelSampler(ctx, trackedSamplers, SlotClampSampler);
        }

        public static void RestoreTrackedPixelSampler(DxDeviceContext ctx, SamplerState[] trackedSamplers, int slot)
        {
            if (ctx == null || trackedSamplers == null || slot < 0 || slot >= trackedSamplers.Length) return;
            ctx.PixelShader.SetSampler(slot, trackedSamplers[slot]);
        }

        public void BindSharedVertexResources(DxDeviceContext ctx)
        {
            if (ctx == null || !_gpuReady) return;
            var vs = ctx.VertexShader;
            vs.SetConstantBuffer(SlotSharedCb, _sharedCb);
            vs.SetConstantBuffer(SlotDynamicCb, _dynamicCb);
            vs.SetSampler(SlotWrapSampler, _wrapSampler);
            vs.SetSampler(SlotClampSampler, _clampSampler);
            vs.SetShaderResource(SlotRoomMask, _roomSrv);
            vs.SetShaderResource(SlotRoofHeight, _roofSrv);
            vs.SetShaderResource(SlotMacroLut, _macroSrv);
        }

        public void UnbindSharedVertexResources(DxDeviceContext ctx, SamplerState[] trackedVertexSamplers)
        {
            UnbindSharedVertexResources(ctx);
            if (ctx == null || trackedVertexSamplers == null) return;
            RestoreTrackedVertexSampler(ctx, trackedVertexSamplers, SlotWrapSampler);
            RestoreTrackedVertexSampler(ctx, trackedVertexSamplers, SlotClampSampler);
        }

        public static void RestoreTrackedVertexSampler(DxDeviceContext ctx, SamplerState[] trackedSamplers, int slot)
        {
            if (ctx == null || trackedSamplers == null || slot < 0 || slot >= trackedSamplers.Length) return;
            ctx.VertexShader.SetSampler(slot, trackedSamplers[slot]);
        }

        public void UnbindSharedVertexResources(DxDeviceContext ctx)
        {
            if (ctx == null) return;
            var vs = ctx.VertexShader;
            vs.SetConstantBuffer(SlotSharedCb, null);
            vs.SetConstantBuffer(SlotDynamicCb, null);
            vs.SetSampler(SlotWrapSampler, null);
            vs.SetSampler(SlotClampSampler, null);
            vs.SetShaderResource(SlotRoomMask, null);
            vs.SetShaderResource(SlotRoofHeight, null);
            vs.SetShaderResource(SlotMacroLut, null);
        }

        /// <summary>
        /// Acquires RevaleTidewright's shared 2-cascade planet-center-relative WaterSurfaceMap ("RevaleTidewright/WaterSurfaceMap")
        /// and binds it to stage-scoped t77 + b11 (falling back to a 1x1 dry sentinel texture + disabled CB when absent,
        /// mismatched device/planet, or invalid). Zero steady-state allocations; deferred-context safe (WriteDiscard).
        /// Always pair with <see cref="UnbindWaterSurfaceMap"/> in finally.
        /// </summary>
        public bool BindWaterSurfaceMap(DxDeviceContext ctx, DxDevice frameDev, long frameGen, long expectedPlanetId, bool bindVs = false)
        {
            if (ctx == null || !_gpuReady)
                return false;

            ShaderResourceView bindSrv = _dryWaterMap1x1Srv;
            DxBuffer bindCb = _disabledWaterMapCb;
            bool active = false;

            try
            {
                DxDevice targetDev = frameDev ?? _device;
                if (targetDev != null && targetDev.NativePointer != IntPtr.Zero && RenderBus.SupportsSharedResources)
                {
                    long minGen = frameGen > 0L ? frameGen - 1L : 0L;
                    object[] bag = RenderBus.TryAcquireSharedResource(WaterSurfaceMapContract.BusKey, minGen)
                        ?? RenderBus.TryAcquireSharedResource("RevaleTidewright/WaterSurfaceMap", minGen);
                    if (bag != null && bag.Length >= SharedResourceBag.Length)
                    {
                        var srv = bag[SharedResourceBag.IdxSrvObject] as ShaderResourceView;
                        object devPtrObj = bag[SharedResourceBag.IdxDevicePtr];
                        IntPtr bagDevPtr = devPtrObj is IntPtr ? (IntPtr)devPtrObj : IntPtr.Zero;
                        var meta = bag[SharedResourceBag.IdxMetadata] as float[];
                        WaterSurfaceMapCbData cb;
                        if (srv != null && !srv.IsDisposed && srv.NativePointer != IntPtr.Zero
                            && bagDevPtr == targetDev.NativePointer
                            && WaterSurfaceMapContract.TryUnpackMeta(meta, expectedPlanetId, out cb))
                        {
                            UploadConstantBuffer(ctx, _waterMapCb, ref cb);
                            bindSrv = srv;
                            bindCb = _waterMapCb;
                            active = true;
                        }
                    }
                }
            }
            catch
            {
                bindSrv = _dryWaterMap1x1Srv;
                bindCb = _disabledWaterMapCb;
                active = false;
            }

            ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotWaterSurfaceMap, bindSrv);
            ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotWaterMapCb, bindCb);
            if (bindVs)
            {
                ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotWaterSurfaceMap, bindSrv);
                ctx.VertexShader.SetConstantBuffer(SharedGpuSlotMap.SlotWaterMapCb, bindCb);
            }
            return active;
        }

        public void UnbindWaterSurfaceMap(DxDeviceContext ctx, bool unbindVs = false)
        {
            if (ctx == null) return;
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotWaterSurfaceMap, null); } catch { }
            try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotWaterMapCb, null); } catch { }
            if (unbindVs)
            {
                try { ctx.VertexShader.SetShaderResource(SharedGpuSlotMap.SlotWaterSurfaceMap, null); } catch { }
                try { ctx.VertexShader.SetConstantBuffer(SharedGpuSlotMap.SlotWaterMapCb, null); } catch { }
            }
        }

        public byte[] CompileShader(string shaderRelPath, string entryPoint, string profile, out string error)
        {
            return CompileShader(shaderRelPath, entryPoint, profile, null, out error);
        }

        public bool HasCachedShader(string shaderRelPath, string entryPoint, string profile, ShaderMacro[] macros = null)
        {
            if (_shaderDiskCache == null || string.IsNullOrEmpty(shaderRelPath))
                return false;
            string fullPath = Path.IsPathRooted(shaderRelPath)
                ? shaderRelPath
                : Path.Combine(_shadersRoot, shaderRelPath);
            if (!File.Exists(fullPath))
                return false;
            ShaderStageFilter stage;
            string defaultEntry;
            bool useEngineCompiler = ParseProfile(profile, out stage, out defaultEntry)
                && RenderBus.Ready
                && (string.IsNullOrEmpty(entryPoint) || string.Equals(entryPoint, defaultEntry, StringComparison.Ordinal));
            string useEntry = string.IsNullOrEmpty(entryPoint) ? defaultEntry : entryPoint;
            string gameShaders, compiler;
            KeyValuePair<string, string>[] keyMacros;
            string cacheKey = TryComputeShaderCacheKey(fullPath, useEntry, profile, macros, useEngineCompiler,
                out gameShaders, out compiler, out keyMacros);
            return cacheKey != null && _shaderDiskCache.ContainsKey(cacheKey);
        }

        string TryComputeShaderCacheKey(string fullPath, string useEntry, string profile, ShaderMacro[] macros, bool useEngineCompiler,
            out string gameShaders, out string compiler, out KeyValuePair<string, string>[] keyMacros)
        {
            const ShaderFlags standaloneFlags = ShaderFlags.OptimizationLevel3 | ShaderFlags.WarningsAreErrors;
            // SE 1.211 MyShaderCompiler.Compile(11), optimize=true, plus its reflection/debug strip.
            const ShaderFlags engineFlags = ShaderFlags.OptimizationLevel3 | ShaderFlags.Debug;
            gameShaders = useEngineCompiler ? null : FindGameShadersRoot();
            compiler = null;
            keyMacros = null;
            if (_shaderDiskCache == null)
                return null;
            compiler = typeof(ShaderBytecode).Module.ModuleVersionId.ToString("N");
            if (useEngineCompiler)
            {
                // The active host chooses the global include root. Don't substitute the
                // offline Content probe: the engine can override its ShadersBasePath.
                var type = RenderBus.Handles?.CompilerType;
                try
                {
                    var path = type?.GetProperty("ShadersPath", BindingFlags.Public | BindingFlags.Static);
                    gameShaders = path?.GetValue(null) as string;
                    var target = type?.GetProperty("Target", BindingFlags.Public | BindingFlags.Static);
                    var platform = target?.GetValue(null)?.ToString();
                    if (platform != null && platform != "PS4" && platform != "PS5" && platform != "XB1")
                        compiler += "/engine/" + type.Module.ModuleVersionId.ToString("N") + "/" + platform;
                    else
                        compiler = null;
                }
                catch { compiler = null; }
            }
            if (compiler == null || string.IsNullOrEmpty(gameShaders))
                return null;
            if (macros != null && macros.Length > 0)
            {
                keyMacros = new KeyValuePair<string, string>[macros.Length];
                for (int i = 0; i < macros.Length; i++)
                    keyMacros[i] = new KeyValuePair<string, string>(macros[i].Name, macros[i].Definition);
            }
            return ShaderDiskCache.ComputeKey(fullPath, gameShaders, useEntry, profile, compiler,
                (int)(useEngineCompiler ? engineFlags : standaloneFlags), keyMacros, useEngineCompiler);
        }

        public byte[] CompileShader(string shaderRelPath, string entryPoint, string profile, ShaderMacro[] macros, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(shaderRelPath))
            {
                error = "shaderRelPath is null or empty";
                return null;
            }

            string fullPath = Path.IsPathRooted(shaderRelPath)
                ? shaderRelPath
                : Path.Combine(_shadersRoot, shaderRelPath);

            if (!File.Exists(fullPath))
            {
                error = "Shader file not found: " + fullPath;
                return null;
            }

            ShaderStageFilter stage;
            string defaultEntry;
            bool useEngineCompiler = ParseProfile(profile, out stage, out defaultEntry)
                && RenderBus.Ready
                && (string.IsNullOrEmpty(entryPoint) || string.Equals(entryPoint, defaultEntry, StringComparison.Ordinal));
            string useEntry = string.IsNullOrEmpty(entryPoint) ? defaultEntry : entryPoint;
            const ShaderFlags standaloneFlags = ShaderFlags.OptimizationLevel3 | ShaderFlags.WarningsAreErrors;
            // SE 1.211 MyShaderCompiler.Compile(11), optimize=true, plus its reflection/debug strip.
            const ShaderFlags engineFlags = ShaderFlags.OptimizationLevel3 | ShaderFlags.Debug;
            string gameShaders, compiler;
            KeyValuePair<string, string>[] keyMacros;
            string cacheKey = TryComputeShaderCacheKey(fullPath, useEntry, profile, macros, useEngineCompiler,
                out gameShaders, out compiler, out keyMacros);
            if (!useEngineCompiler && string.IsNullOrEmpty(gameShaders))
                gameShaders = FindGameShadersRoot();
            if (cacheKey != null)
            {
                byte[] cached = _shaderDiskCache.Read(cacheKey);
                if (cached != null) return cached;
            }

            long start = Stopwatch.GetTimestamp();
            byte[] bytes;
            if (useEngineCompiler)
            {
                string descriptor = "RevaleWeather/" + Path.GetFileName(fullPath);
                bytes = RenderBus.CompileShader(fullPath, macros, stage, descriptor, out error, invalidateCache: true);
            }
            else
            {
                bytes = CompileStandalone(fullPath, gameShaders, useEntry, profile, macros, standaloneFlags, out error);
            }
            if (bytes != null && _shaderDiskCache != null)
            {
                // Don't record a compile under a stale key if a source was edited during FXC.
                if (cacheKey != null && cacheKey == ShaderDiskCache.ComputeKey(fullPath, gameShaders, useEntry, profile, compiler,
                    (int)(useEngineCompiler ? engineFlags : standaloneFlags), keyMacros, useEngineCompiler))
                    _shaderDiskCache.Write(cacheKey, bytes);
                Log("Shader compile " + Path.GetFileName(fullPath) + "/" + useEntry + ": " +
                    ((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency).ToString("F2") + " ms");
            }
            return bytes;
        }

        static byte[] CompileStandalone(string fullPath, string gameShaders, string useEntry, string profile,
            ShaderMacro[] macros, ShaderFlags flags, out string error)
        {
            if (string.IsNullOrEmpty(gameShaders))
            {
                error = "Could not locate GameContent/Shaders for standalone HLSL compile";
                return null;
            }

            error = null;
            using (var inc = new ShaderIncludeHandler(gameShaders, Path.GetDirectoryName(fullPath)))
            {
                try
                {
                    var res = ShaderBytecode.CompileFromFile(
                        fullPath,
                        useEntry,
                        profile,
                        flags,
                        EffectFlags.None,
                        macros,
                        inc);
                    using (var bytecode = res.Bytecode)
                    {
                        error = res.Message;
                        if (bytecode == null || !string.IsNullOrEmpty(error))
                        {
                            if (string.IsNullOrEmpty(error)) error = "Shader compile failed with empty message";
                            return null;
                        }
                        return bytecode.Data;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return null;
                }
            }
        }

        static bool ParseProfile(string profile, out ShaderStageFilter stage, out string defaultEntry)
        {
            string p = (profile ?? string.Empty).Trim().ToLowerInvariant();
            if (p.StartsWith("vs")) { stage = ShaderStageFilter.Vertex; defaultEntry = "__vertex_shader"; return true; }
            if (p.StartsWith("ps")) { stage = ShaderStageFilter.Pixel; defaultEntry = "__pixel_shader"; return true; }
            if (p.StartsWith("gs")) { stage = ShaderStageFilter.Geometry; defaultEntry = "__geometry_shader"; return true; }
            if (p.StartsWith("cs")) { stage = ShaderStageFilter.Compute; defaultEntry = "__compute_shader"; return true; }
            stage = ShaderStageFilter.None;
            defaultEntry = "__pixel_shader";
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static string TryReadVrageContentPath()
        {
            return VRage.FileSystem.MyFileSystem.ContentPath;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static string TryReadVrageRenderDir()
        {
            string renderLoc = typeof(VRageRender.MyRenderProxy).Assembly.Location;
            return string.IsNullOrEmpty(renderLoc) ? null : Path.GetDirectoryName(renderLoc);
        }

        static string FindGameShadersRoot()
        {
            var probes = new List<string>(8);

            // Priority 1 (live SE, any drive): authoritative Content folder reported by VRage.FileSystem.
            // Isolated in NoInlining helpers so offline harnesses (e.g. ShaderWarpGate without VRage.Library/VRage.Render)
            // catch FileNotFoundException cleanly instead of failing JIT of FindGameShadersRoot().
            try
            {
                string cp = TryReadVrageContentPath();
                if (!string.IsNullOrEmpty(cp)) probes.Add(cp);
            }
            catch { }

            // Priority 2: SE sets CWD to Bin64, so Environment.CurrentDirectory is Bin64;
            // ResolveGameShadersRoot will find ..\Content\Shaders (or workspace GameContent\Shaders) from that.
            string cwd = Environment.CurrentDirectory;
            if (!string.IsNullOrEmpty(cwd)) probes.Add(cwd);

            // Priority 3: entry assembly location (Pulsar host / SE exe / test runner Bin64 dir).
            Assembly entryAsm = Assembly.GetEntryAssembly();
            if (entryAsm != null && !string.IsNullOrEmpty(entryAsm.Location))
            {
                string dir = Path.GetDirectoryName(entryAsm.Location);
                if (!string.IsNullOrEmpty(dir)) probes.Add(dir);
            }
            // Also add VRageRender assembly location (Bin64) for reliability.
            try
            {
                string dir = TryReadVrageRenderDir();
                if (!string.IsNullOrEmpty(dir)) probes.Add(dir);
            }
            catch { }

            // Priority 4: AppDomain BaseDirectory (may be Pulsar folder or test output dir).
            string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? string.Empty;
            if (!string.IsNullOrEmpty(baseDir)) probes.Add(baseDir);

            string found = ResolveGameShadersRoot(probes);
            if (found != null) return found;

            // Ancestor walk: for offline ShaderWarpGate / dev runs where the test binary lives
            // inside the workspace that has a GameContent junction (workspace\GameContent\Shaders\Frame.hlsli).
            // Walk up to 8 parent directories from BaseDirectory.
            string ancestor = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(ancestor); i++)
            {
                try
                {
                    string candidate = Path.Combine(ancestor, "GameContent", "Shaders");
                    if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "Frame.hlsli")))
                        return candidate;
                }
                catch { }
                string parent = Path.GetDirectoryName(ancestor);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, ancestor, StringComparison.OrdinalIgnoreCase))
                    break;
                ancestor = parent;
            }

            return null;
        }

        WeatherSharedCbData _packedSharedCb;
        PackedCameraBasis _packedBasis;
        bool _packedStencilActive;
        Vector3D _packedCam;

        /// <summary>
        /// Refreshes camera-relative shared CB fields for the live render camera from an immutable value-type basis
        /// (zero allocation, zero read of ring-reused simulation snapshots). Invoked at BeforeLighting order 5 before
        /// all weather passes so Coating, Fog, Clouds, Precipitation, and Water see one consistent render camera.
        /// </summary>
        internal void SyncRenderCamera(DxDeviceContext ctx)
        {
            Vector3D eye;
            if (ctx == null || !ImprintSuppressionHooks.TryGetRenderCameraPosition(out eye))
                return;
            bool stencilActive = OceanShoreState.IsStencilActive();
            WeatherSharedCbData data;
            lock (_gpuSyncLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || !_gpuReady || _sharedCb == null || !_packedBasis.Valid)
                    return;
                if (Vector3D.DistanceSquared(eye, _packedCam) < 1e-8 && stencilActive == _packedStencilActive)
                    return;
                data = _packedSharedCb;
                PackedCameraBasis basis = _packedBasis;
                ApplyRenderCamera(ref data, ref basis, eye, stencilActive);
                UploadConstantBuffer(ctx, _sharedCb, ref data);
                _packedSharedCb = data;
                _packedCam = eye;
                _packedStencilActive = stencilActive;
            }
        }

        static void UploadConstantBuffer<T>(DxDeviceContext ctx, DxBuffer buf, ref T data) where T : struct
        {
            var box = ctx.MapSubresource(buf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                Utilities.Write(box.DataPointer, ref data);
            }
            finally
            {
                ctx.UnmapSubresource(buf, 0);
            }
        }

        void UploadRoomBuffer(DxDeviceContext ctx, int gridCount, int totalCells)
        {
            int count = gridCount <= 0 ? 1 : (ShelterData.CellsOffset + totalCells);
            var box = ctx.MapSubresource(_roomBuf, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                Utilities.Write(box.DataPointer, _roomUploadScratch, 0, count);
            }
            finally
            {
                ctx.UnmapSubresource(_roomBuf, 0);
            }
        }

        void UploadRoofTexture(DxDeviceContext ctx, float[] heights)
        {
            var box = ctx.MapSubresource(_roofTex, 0, MapMode.WriteDiscard, SharpDX.Direct3D11.MapFlags.None);
            try
            {
                int w = RoofGridState.GridSize;
                for (int y = 0; y < w; y++)
                {
                    IntPtr rowPtr = IntPtr.Add(box.DataPointer, y * box.RowPitch);
                    Marshal.Copy(heights, y * w, rowPtr, w);
                }
            }
            finally
            {
                ctx.UnmapSubresource(_roofTex, 0);
            }
        }

        public void ResetSafety()
        {
            _timer.ResetAll();
        }

        void DisposeGpuOnly()
        {
            _gpuReady = false;
            _hasUploadedOnce = false;
            _packedBasis = default(PackedCameraBasis);
            _packedStencilActive = false;
            ClearCloudShadowBinding();
            RevokeRoomMask();
            Array.Clear(_roomSharedBag, 0, _roomSharedBag.Length);
            DisposeObj(ref _disabledCloudShadowMetaCb);
            DisposeObj(ref _disabledWaterMapCb);
            DisposeObj(ref _waterMapCb);
            _timer.Dispose();
            DisposeObj(ref _dryWaterMap1x1Srv);
            DisposeObj(ref _dryWaterMap1x1Tex);
            DisposeObj(ref _whiteShadow1x1Srv);
            DisposeObj(ref _whiteShadow1x1Tex);
            DisposeObj(ref _shadowCmpSampler);
            DisposeObj(ref _clampSampler);
            DisposeObj(ref _wrapSampler);
            DisposeObj(ref _macroSrv);
            DisposeObj(ref _macroTex);
            DisposeObj(ref _rippleSrv);
            DisposeObj(ref _rippleTex);
            DisposeObj(ref _coverSrv);
            DisposeObj(ref _coverTex);
            DisposeObj(ref _roofSrv);
            DisposeObj(ref _roofTex);
            DisposeObj(ref _roomSrv);
            DisposeObj(ref _roomBuf);
            DisposeObj(ref _dynamicCb);
            DisposeObj(ref _sharedCb);
            _device = null;
        }

        public void Dispose()
        {
            MarkDisposed();
            if (_tickRegistered && !string.IsNullOrEmpty(_tickPassId))
            {
                try { RenderBus.UnregisterPass(_tickPassId); } catch { }
                _tickRegistered = false;
            }
            if (_roomPublishPassId != null)
            {
                try { RenderBus.UnregisterPass(_roomPublishPassId); } catch { }
                _roomPublishPassId = null;
            }
            lock (_gpuSyncLock)
            {
                DisposeGpuOnly();
            }
        }

        static void DisposeObj<T>(ref T obj) where T : class, IDisposable
        {
            if (obj == null) return;
            try { obj.Dispose(); } catch { }
            obj = null;
        }

        void Log(string msg)
        {
            if (_log != null) _log(msg);
        }
#endif
    }
}
