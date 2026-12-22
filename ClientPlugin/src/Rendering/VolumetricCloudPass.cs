using System;
using System.Runtime.InteropServices;
using VRageMath;

#if !WEATHER_NO_GAME
using System.IO;
using System.Reflection;
using System.Diagnostics;
using System.Threading;
using RevRenderBus;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;
using DxBuffer = SharpDX.Direct3D11.Buffer;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Matches CloudCommon.hlsli cbuffer CloudPassCB : register(b10) byte-for-byte
    /// (10 float4s = 160 bytes + 1 float4x4 = 64 bytes -> 224 bytes, 16-byte aligned).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CloudPassCbData
    {
        public CbFloat4 CloudShellParams;   // x=baseRadius, y=topRadius, z=anvilTopRadius, w=orbitFade
        public CbFloat4 CloudLookParams;    // x=baseCoverage, y=coverageBias, z=densityScale, w=qualityPreset
        public CbFloat4 CloudTintParams;    // rgb=planetCloudTint, w=cloudShadowEnabled (0/1)
        public CbFloat4 CloudJitterParams;  // x=checkerX (0..1), y=checkerY (0..1), z=historyBlend, w=debugMode
        public CbFloat4 CloudTexSizeParams; // x=fullW, y=fullH, z=halfW, w=halfH
        public CbFloat4 CloudCameraDelta;   // xyz=curCamPos - prevCamPos, w=drift angle theta (rad, mod 10*PI)
        public CbFloat4 CloudPlanetCtr;     // xyz=cloudPlanetCenterCamRel, w=hasCloudPlanet
        public CbFloat4 CloudBasisUp;       // xyz=cloudPlanetUp, w=camDistFromCloudCtr
        public CbFloat4 CloudBasisE1;       // xyz=cloudPlanetE1, w=frame deltaTheta (shadow: half-span)
        public CbFloat4 CloudBasisE2;       // xyz=cloudPlanetE2, w=sunEnabled (0/1)
        public Matrix CloudPrevViewProj;    // Transposed prev ViewProjAt0 (mul(float4(pos,1), matrix))

        public static int CbByteSize
        {
            get { return Marshal.SizeOf(typeof(CloudPassCbData)); }
        }

        public const float SteadyHistoryBlend = 0.86f;

        public static CloudPassCbData PackForShadowSlice(CloudPassCbData baseCb, Vector3 bUp, Vector3 bE1, Vector3 bE2,
            float halfSpan, int sliceIndex, double originWorldU, double originWorldV, float originRelU, float originRelV)
        {
            baseCb.CloudBasisUp = new CbFloat4(bUp.X, bUp.Y, bUp.Z, baseCb.CloudBasisUp.W);
            baseCb.CloudBasisE1 = new CbFloat4(bE1.X, bE1.Y, bE1.Z, halfSpan);
            baseCb.CloudBasisE2 = new CbFloat4(bE2.X, bE2.Y, bE2.Z, sliceIndex);
            baseCb.CloudJitterParams = new CbFloat4((float)originWorldU, (float)originWorldV, originRelU, originRelV);
            return baseCb;
        }

        /// <summary>
        /// Pure packer building CloudPassCB for both live rendering and offline unit/WARP tests.
        /// Handles surface, in-cloud, and low-orbit camera bases cleanly (even when HasPlanet == false).
        /// </summary>
        public static CloudPassCbData Pack(
            WeatherFrameSnapshot snap,
            WeatherConfig cfg,
            CloudTemporalFrame temporal,
            int fullW,
            int fullH,
            int halfW,
            int halfH,
            bool shadowEnabled,
            Vector3D? renderCamPos = null,
            bool? cloudsEnabledOverride = null,
            bool? sunEnabledOverride = null)
        {
            var cb = default(CloudPassCbData);
            if (snap == null)
                return cb;

            Vector3D effectiveCamPos = (renderCamPos.HasValue && CloudField.IsFiniteVec3D(renderCamPos.Value))
                ? renderCamPos.Value
                : snap.CameraPos;

            Vector3D planetCtrRel = snap.CloudPlanetCenter - effectiveCamPos;
            double camDist = planetCtrRel.Length();
            if (double.IsNaN(camDist) || double.IsInfinity(camDist))
                camDist = 0.0;

            Vector3 up;
            Vector3 e1;
            Vector3 e2;
            if (snap.HasPlanet && snap.PlanetEntityId == snap.CloudPlanetEntityId && snap.PlanetUp.LengthSquared() > 0.25f)
            {
                up = snap.PlanetUp;
                e1 = snap.PlanetE1;
                e2 = snap.PlanetE2;
            }
            else
            {
                // Orbital or secondary cloud-planet tangent basis derived directly from radial vector
                Vector3D radial = effectiveCamPos - snap.CloudPlanetCenter;
                double rLen = radial.Length();
                if (!double.IsNaN(rLen) && !double.IsInfinity(rLen) && rLen > 1.0)
                {
                    up = new Vector3((float)(radial.X / rLen), (float)(radial.Y / rLen), (float)(radial.Z / rLen));
                }
                else
                {
                    up = Vector3.Up;
                }
                Vector3 refAxis = Math.Abs(up.Y) < 0.92f ? Vector3.Up : Vector3.Right;
                e1 = Vector3.Cross(refAxis, up);
                float e1Len = e1.Length();
                e1 = e1Len > 1e-4f ? (e1 / e1Len) : Vector3.Right;
                e2 = Vector3.Cross(up, e1);
                float e2Len = e2.Length();
                e2 = e2Len > 1e-4f ? (e2 / e2Len) : Vector3.Backward;
            }

            float covBias = cfg != null ? cfg.CloudCoverageBias : snap.CloudCoverageBias;
            int quality = (int)(cfg != null ? cfg.Quality : snap.Quality);
            float historyBlend = temporal.ResetHistory ? 0f : SteadyHistoryBlend;
            float debugMode = snap.DebugMode == DebugOverlayMode.Clouds ? 7f : 0f;
            // Wind-coupled closed-form drift angle (MP-safe: pure function of synced time + cloud base radius)
            double driftRadius = snap.CloudBaseRadius;
            float theta = SanitizeFinite((float)CloudField.ComputeDriftTheta(snap.SyncedWorldTimeSec, driftRadius), 0f);
            float deltaTheta = temporal.HasPrevTime
                ? CloudField.ComputeDeltaTheta(temporal.PrevSyncedTimeSec, snap.SyncedWorldTimeSec, driftRadius)
                : 0f;

            Matrix prevVp = CloudField.IsFiniteMatrix(temporal.PrevViewProj)
                ? Matrix.Transpose(temporal.PrevViewProj)
                : Matrix.Identity;

            cb.CloudShellParams = new CbFloat4(
                SanitizeFinite(snap.CloudBaseRadius, 0f),
                SanitizeFinite(snap.CloudTopRadius, 0f),
                SanitizeFinite(snap.CloudAnvilTopRadius, 0f),
                SanitizeFinite(snap.CloudOrbitFade, 0f) * snap.DryFade); // opacity fades smoothly with immersion
            cb.CloudLookParams = new CbFloat4(
                SanitizeFinite(snap.CloudBaseCoverage, 0.36f),
                SanitizeFinite(covBias, 0f),
                1.0f,
                quality);
            cb.CloudTintParams = new CbFloat4(
                SanitizeFinite(snap.CloudTint.X, CloudField.DefaultCloudTint.X),
                SanitizeFinite(snap.CloudTint.Y, CloudField.DefaultCloudTint.Y),
                SanitizeFinite(snap.CloudTint.Z, CloudField.DefaultCloudTint.Z),
                shadowEnabled ? 1f : 0f);
            cb.CloudJitterParams = new CbFloat4(
                temporal.JitterX,
                temporal.JitterY,
                historyBlend,
                debugMode);
            cb.CloudTexSizeParams = new CbFloat4(
                Math.Max(1, fullW),
                Math.Max(1, fullH),
                Math.Max(1, halfW),
                Math.Max(1, halfH));
            cb.CloudCameraDelta = new CbFloat4(
                SanitizeFinite(temporal.CameraDelta.X, 0f),
                SanitizeFinite(temporal.CameraDelta.Y, 0f),
                SanitizeFinite(temporal.CameraDelta.Z, 0f),
                theta);
            bool cloudsEnabled = cloudsEnabledOverride.HasValue
                ? cloudsEnabledOverride.Value
                : (cfg == null || cfg.EnableClouds);
            bool sunEnabled = sunEnabledOverride.HasValue
                ? sunEnabledOverride.Value
                : (cfg == null || cfg.EnableSun);
            // E1: provably empty deck -> CloudPlanetCtr.w = 0 (skips shadow, raymarch, half-res cirrus & bilateral composite)
            bool deckEmpty = IsCloudDeckEmpty(snap, covBias);

            cb.CloudPlanetCtr = new CbFloat4(
                SanitizeFinite((float)planetCtrRel.X, 0f),
                SanitizeFinite((float)planetCtrRel.Y, 0f),
                SanitizeFinite((float)planetCtrRel.Z, 0f),
                (snap.HasCloudPlanet && cloudsEnabled && !deckEmpty) ? 1f : 0f);
            cb.CloudBasisUp = new CbFloat4(up.X, up.Y, up.Z, SanitizeFinite((float)camDist, 0f));
            cb.CloudBasisE1 = new CbFloat4(e1.X, e1.Y, e1.Z, deltaTheta);
            cb.CloudBasisE2 = new CbFloat4(e2.X, e2.Y, e2.Z, sunEnabled ? 1f : 0f);
            cb.CloudPrevViewProj = prevVp;
            return cb;
        }

        /// <summary>
        /// E1 CPU whole-pass early-out: true when the conservative fair-weather coverage bound is &lt;= 0.02
        /// (CloudField.ComputeCoverageUpperBound, Clear-regime damped) and no storm sphere, distant front or
        /// storm formation can raise coverage. High cirrus needs base coverage &gt; 0.05, so it is off too.
        /// </summary>
        public static bool IsCloudDeckEmpty(WeatherFrameSnapshot snap, float coverageBias)
        {
            if (snap == null)
                return true;
            if (snap.StormSphereCount > 0 || snap.CloudFrontCount > 0)
                return false;
            bool stormFormation = snap.CloudFormationKind != CloudFormationKind.CumulusFair
                && snap.CloudFormationKind != CloudFormationKind.LenticularWind
                && snap.CloudFormationStrength > 0.01f;
            if (stormFormation)
                return false;
            float baseCoverage = SanitizeFinite(snap.CloudBaseCoverage, 0.36f);
            float bound = CloudField.ComputeCoverageUpperBound(baseCoverage, coverageBias, snap.CloudRegimeClearWeight);
            return bound <= 0.02f;
        }

        static float SanitizeFinite(float v, float fallback)
        {
            return (float.IsNaN(v) || float.IsInfinity(v)) ? fallback : v;
        }
    }

    /// <summary>
    /// Matches CloudCommon.hlsli cbuffer CloudEnvCB : register(b11) byte-for-byte
    /// (2 + 8 + 8 + 8 = 26 float4s = 416 bytes, 16-byte aligned).
    /// Carries temporal golden-ratio phase, weather formation parameters,
    /// and up to 8 distant approaching weather fronts (45 km).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CloudEnvCbData
    {
        public CbFloat4 CloudFormationParams; // x=kind (0..7), y=strength (0..1), z=1+synoptic regime blend (0=legacy), w=frontCount (0..8)
        public CbFloat4 CloudFormationExtra;  // x=framePhase (0..1), y=windShear, z=virgaBoost, w=orographic params (PackOrographicParams, 0=none)

        public CbFloat4 CloudFrontPosRad0, CloudFrontPosRad1, CloudFrontPosRad2, CloudFrontPosRad3;
        public CbFloat4 CloudFrontPosRad4, CloudFrontPosRad5, CloudFrontPosRad6, CloudFrontPosRad7;

        public CbFloat4 CloudFrontTintInt0, CloudFrontTintInt1, CloudFrontTintInt2, CloudFrontTintInt3;
        public CbFloat4 CloudFrontTintInt4, CloudFrontTintInt5, CloudFrontTintInt6, CloudFrontTintInt7;

        public CbFloat4 CloudFrontMeta0, CloudFrontMeta1, CloudFrontMeta2, CloudFrontMeta3;
        public CbFloat4 CloudFrontMeta4, CloudFrontMeta5, CloudFrontMeta6, CloudFrontMeta7;

        public static int CbByteSize
        {
            get { return Marshal.SizeOf(typeof(CloudEnvCbData)); }
        }

        public void SetFront(int index, CbFloat4 posRad, CbFloat4 tintInt, CbFloat4 meta)
        {
            switch (index)
            {
                case 0: CloudFrontPosRad0 = posRad; CloudFrontTintInt0 = tintInt; CloudFrontMeta0 = meta; break;
                case 1: CloudFrontPosRad1 = posRad; CloudFrontTintInt1 = tintInt; CloudFrontMeta1 = meta; break;
                case 2: CloudFrontPosRad2 = posRad; CloudFrontTintInt2 = tintInt; CloudFrontMeta2 = meta; break;
                case 3: CloudFrontPosRad3 = posRad; CloudFrontTintInt3 = tintInt; CloudFrontMeta3 = meta; break;
                case 4: CloudFrontPosRad4 = posRad; CloudFrontTintInt4 = tintInt; CloudFrontMeta4 = meta; break;
                case 5: CloudFrontPosRad5 = posRad; CloudFrontTintInt5 = tintInt; CloudFrontMeta5 = meta; break;
                case 6: CloudFrontPosRad6 = posRad; CloudFrontTintInt6 = tintInt; CloudFrontMeta6 = meta; break;
                case 7: CloudFrontPosRad7 = posRad; CloudFrontTintInt7 = tintInt; CloudFrontMeta7 = meta; break;
            }
        }

        /// <summary>
        /// Packs the orographic terrain mapping into one exactly-representable float (8 m units):
        /// 1 + aQ * 2048 + bQ with aQ = (rBase - innerRadius) / 8 and bQ = heightRange / 8 (both 0..2047).
        /// Returns 0 (no terrain) for invalid input.
        /// </summary>
        public static float PackOrographicParams(float innerRadius, float heightRange, float cloudBaseRadius)
        {
            if (float.IsNaN(innerRadius) || float.IsNaN(heightRange) || float.IsNaN(cloudBaseRadius)
                || float.IsInfinity(innerRadius) || float.IsInfinity(heightRange) || float.IsInfinity(cloudBaseRadius)
                || heightRange < 8f || cloudBaseRadius <= 100f)
                return 0f;
            int aQ = (int)Math.Round(Math.Max(0.0, (double)cloudBaseRadius - innerRadius) / 8.0);
            int bQ = (int)Math.Round(heightRange / 8.0);
            aQ = Math.Min(2047, Math.Max(0, aQ));
            bQ = Math.Min(2047, Math.Max(1, bQ));
            return 1f + aQ * 2048f + bQ;
        }

        /// <summary>Exact inverse of <see cref="PackOrographicParams"/> (mirrors CloudCommon.hlsli CloudDecodeOrographic).</summary>
        public static bool UnpackOrographicParams(float packed, out float innerOffsetFromBase, out float heightRange)
        {
            innerOffsetFromBase = 0f;
            heightRange = 0f;
            if (!(packed >= 0.5f))
                return false;
            float v = packed - 1f;
            float aQ = (float)Math.Floor(v / 2048f);
            float bQ = v - aQ * 2048f;
            innerOffsetFromBase = -aQ * 8f;
            heightRange = bQ * 8f;
            return heightRange > 0.5f;
        }

        public static CloudEnvCbData Pack(
            WeatherFrameSnapshot snap,
            CloudTemporalFrame temporal,
            Vector3D? renderCamPos = null,
            OrographicTerrainData terrain = null)
        {
            var cb = default(CloudEnvCbData);
            float phase = SanitizeFinite(temporal.FramePhase, 0f);
            if (phase < 0f || phase >= 1f) phase = phase - (float)Math.Floor(phase);

            if (snap == null)
            {
                cb.CloudFormationExtra = new CbFloat4(phase, 0.35f, 0f, 0f);
                return cb;
            }

            Vector3D camPos = (renderCamPos.HasValue && CloudField.IsFiniteVec3D(renderCamPos.Value))
                ? renderCamPos.Value
                : snap.CameraPos;

            int frontCount = 0;
            if (snap.CloudFronts != null && snap.CloudFrontCount > 0)
            {
                int limit = Math.Min(8, Math.Min(snap.CloudFrontCount, snap.CloudFronts.Length));
                for (int i = 0; i < limit; i++)
                {
                    CloudFrontData f = snap.CloudFronts[i];
                    if (f.Radius <= 1.0f || f.Intensity <= 1e-4f)
                        continue;
                    Vector3D relC = f.Center - camPos;
                    float anvilScale, shelfStr, virgaStr, windShear;
                    CloudField.GetFormationProfile(f.FormationKind, f.Intensity, out anvilScale, out shelfStr, out virgaStr, out windShear);
                    Vector3 tint = CloudField.SanitizeCloudTint(f.Tint);
                    cb.SetFront(
                        frontCount,
                        new CbFloat4(SanitizeFinite((float)relC.X, 0f), SanitizeFinite((float)relC.Y, 0f), SanitizeFinite((float)relC.Z, 0f), SanitizeFinite(f.Radius, 0f)),
                        new CbFloat4(SanitizeFinite(tint.X, 0.8f), SanitizeFinite(tint.Y, 0.8f), SanitizeFinite(tint.Z, 0.85f), SanitizeFinite(f.Intensity, 0f)),
                        new CbFloat4((float)(int)f.FormationKind, SanitizeFinite(anvilScale, 0f), SanitizeFinite(shelfStr, 0f), SanitizeFinite(virgaStr, 0f)));
                    frontCount++;
                }
            }

            cb.CloudFormationParams = new CbFloat4(
                (float)(int)snap.CloudFormationKind,
                SanitizeFinite(snap.CloudFormationStrength, 0f),
                snap.CloudRegimeBlend >= 0f ? 1f + Math.Min(3f, SanitizeFinite(snap.CloudRegimeBlend, 0f)) : 0f,
                frontCount);
            float oroParams = (terrain != null && snap.HasCloudPlanet && terrain.PlanetEntityId == snap.CloudPlanetEntityId)
                ? PackOrographicParams(terrain.InnerRadius, terrain.HeightRange, snap.CloudBaseRadius)
                : 0f;
            cb.CloudFormationExtra = new CbFloat4(
                phase,
                SanitizeFinite(snap.CloudWindShear, 0.35f),
                SanitizeFinite(snap.CloudVirgaBoost, 0f),
                oroParams);

            return cb;
        }

        static float SanitizeFinite(float v, float fallback)
        {
            return (float.IsNaN(v) || float.IsInfinity(v)) ? fallback : v;
        }
    }

#if !WEATHER_NO_GAME
    /// <summary>
    /// Wave 1 GPU resource helpers (orographic terrain cube t80, 1 Hz weather map t81) shared by the live pass and
    /// the offline WARP gate. Every call runs on the D3D11 immediate context (resource creation / atlas copy).
    /// </summary>
    public static class CloudWave1Gpu
    {
        public const int WeatherMapFace = 64;

        static ShaderResourceViewDescription CubeSrvDesc(Format fmt)
        {
            return new ShaderResourceViewDescription
            {
                Format = fmt,
                Dimension = ShaderResourceViewDimension.TextureCube,
                TextureCube = new ShaderResourceViewDescription.TextureCubeResource { MipLevels = 1, MostDetailedMip = 0 },
            };
        }

        /// <summary>Immutable R16_UNORM TextureCube (6 x faceSize^2, D3D face order) from packed elevation texels.</summary>
        public static void CreateTerrainCube(DxDevice dev, ushort[] texels, int faceSize, out Texture2D tex, out ShaderResourceView srv)
        {
            int faceTexels = faceSize * faceSize;
            if (dev == null || texels == null || faceSize <= 0 || texels.Length < 6 * faceTexels)
                throw new ArgumentException("terrain cube needs 6 x faceSize^2 texels");
            GCHandle handle = GCHandle.Alloc(texels, GCHandleType.Pinned);
            try
            {
                IntPtr basePtr = handle.AddrOfPinnedObject();
                var boxes = new DataBox[6];
                for (int f = 0; f < 6; f++)
                    boxes[f] = new DataBox(IntPtr.Add(basePtr, f * faceTexels * 2), faceSize * 2, faceTexels * 2);
                tex = new Texture2D(dev, new Texture2DDescription
                {
                    Width = faceSize,
                    Height = faceSize,
                    MipLevels = 1,
                    ArraySize = 6,
                    Format = Format.R16_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                    OptionFlags = ResourceOptionFlags.TextureCube,
                }, boxes);
            }
            finally
            {
                handle.Free();
            }
            srv = new ShaderResourceView(dev, tex, CubeSrvDesc(Format.R16_UNorm));
        }

        /// <summary>1x1 flat neutral terrain cube (bound when no planet heightmap is available).</summary>
        public static void CreateTerrainFallback(DxDevice dev, out Texture2D tex, out ShaderResourceView srv)
        {
            CreateTerrainCube(dev, new ushort[6], 1, out tex, out srv);
        }

        /// <summary>1x1 neutral weather-map cube: R=1 (never early-out), G=0.5 genus, B=0 cirrus, A=128/255 (no orographic delta).</summary>
        public static void CreateWeatherMapFallback(DxDevice dev, out Texture2D tex, out ShaderResourceView srv)
        {
            uint[] texels = new uint[6];
            for (int i = 0; i < 6; i++)
                texels[i] = 0x800080FFu; // little-endian RGBA8 = (255, 128, 0, 128)
            GCHandle handle = GCHandle.Alloc(texels, GCHandleType.Pinned);
            try
            {
                IntPtr basePtr = handle.AddrOfPinnedObject();
                var boxes = new DataBox[6];
                for (int f = 0; f < 6; f++)
                    boxes[f] = new DataBox(IntPtr.Add(basePtr, f * 4), 4, 4);
                tex = new Texture2D(dev, new Texture2DDescription
                {
                    Width = 1,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 6,
                    Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                    OptionFlags = ResourceOptionFlags.TextureCube,
                }, boxes);
            }
            finally
            {
                handle.Free();
            }
            srv = new ShaderResourceView(dev, tex, CubeSrvDesc(Format.R8G8B8A8_UNorm));

        }
        /// <summary>Immutable 64x64 R8 toroidal cloud dither texture.</summary>
        public static void CreateCloudBlueNoise(DxDevice dev, out Texture2D tex, out ShaderResourceView srv)
        {
            if (dev == null)
                throw new ArgumentNullException("dev");
            byte[] pixels = CloudBlueNoise64.CopyTable();
            GCHandle handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                tex = new Texture2D(dev, new Texture2DDescription
                {
                    Width = CloudBlueNoise64.Size,
                    Height = CloudBlueNoise64.Size,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                }, new DataRectangle(handle.AddrOfPinnedObject(), CloudBlueNoise64.Size));
            }
            finally
            {
                handle.Free();
            }
            srv = new ShaderResourceView(dev, tex);
        }

        /// <summary>64 x 384 RGBA8 bake atlas (6 stacked faces) + the 6 x 64^2 RGBA8 TextureCube it is copied into.</summary>
        public static void CreateWeatherMapTargets(DxDevice dev, out Texture2D atlasTex, out RenderTargetView atlasRtv, out Texture2D cubeTex, out ShaderResourceView cubeSrv)
        {
            atlasTex = new Texture2D(dev, new Texture2DDescription
            {
                Width = WeatherMapFace,
                Height = WeatherMapFace * 6,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget,
            });
            atlasRtv = new RenderTargetView(dev, atlasTex);
            cubeTex = new Texture2D(dev, new Texture2DDescription
            {
                Width = WeatherMapFace,
                Height = WeatherMapFace,
                MipLevels = 1,
                ArraySize = 6,
                Format = Format.R8G8B8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
                OptionFlags = ResourceOptionFlags.TextureCube,
            });
            cubeSrv = new ShaderResourceView(dev, cubeTex, CubeSrvDesc(Format.R8G8B8A8_UNorm));
        }

        /// <summary>Copies the 6 stacked atlas faces into the cube array slices (zero managed allocations).</summary>
        public static void CopyAtlasToCube(DxDeviceContext ctx, Texture2D atlasTex, Texture2D cubeTex)
        {
            for (int f = 0; f < 6; f++)
            {
                ctx.CopySubresourceRegion(
                    atlasTex, 0,
                    new ResourceRegion(0, f * WeatherMapFace, 0, WeatherMapFace, (f + 1) * WeatherMapFace, 1),
                    cubeTex, f, 0, 0, 0);
            }
        }
    }

    /// <summary>
    /// Layer 2 (AfterAtmosphere, Order 10): Spherical volumetric cloud deck &amp; storm-cell
    /// cumulonimbus pass. Runs inside one GpuLayerId.Clouds timer bracket:
    ///   0) 1 Hz CloudWeatherMap.hlsl -> 6x64x64 RGBA8 weather/genus/cirrus/orographic cube (t81)
    ///   1) 128x128x2 CloudShadow.hlsl -> R16_Float snapped sun transmittance cascades (t102)
    ///   2) W/2 x H/2 VolumetricClouds.hlsl -> ping-pong R16G16B16A16_Float 2x2 checkerboard raymarch
    ///   3) W/2 x H/2 VolumetricCloudsHalf.hlsl -> analytical cirrus (t82) + 8-tap godray visibility (t83)
    ///   4) Fullscreen VolumetricCloudsComposite.hlsl -> depth-aware bilateral blend into LBuffer
    /// E1: a provably empty deck (CloudPassCbData.IsCloudDeckEmpty) skips 0-3 and draws only the HDR sun.
    /// All Texture3D, Texture2D, RTV/SRV, CB, and shader allocations/resizes run strictly on
    /// the immediate context via SharedGpuResources.ExtraImmediateCloudPrepare.
    /// </summary>
    public sealed class VolumetricCloudPass : IDisposable
    {
        public const int ShadowSize = CloudShadowCascadeMath.ShadowSize;
        public const int CloudShapeSize = 128;
        public const int CloudDetailSize = 32;

        static readonly object RenderCamReflectLock = new object();
        static volatile bool _renderCamReflectDone;
        static FieldInfo _envField;
        static PropertyInfo _envProp;
        static FieldInfo _matricesField;
        static PropertyInfo _matricesProp;
        static FieldInfo _vpAt0Field;
        static PropertyInfo _vpAt0Prop;
        static FieldInfo _camPosField;
        static PropertyInfo _camPosProp;

        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        readonly string _shapePath;
        readonly string _detailPath;
        readonly CloudTemporalState _temporal = new CloudTemporalState();
        readonly object _resLock = new object();
        readonly CloudShadowBasisLatch _shadowBasis = new CloudShadowBasisLatch();
        readonly float[] _shadowMeta = new float[CloudShadowCascadeMath.MetadataFloatCount];
        object[] _shadowBag;

        readonly Texture2D[] _histTex = new Texture2D[2];
        readonly RenderTargetView[] _histRtv = new RenderTargetView[2];
        readonly ShaderResourceView[] _histSrv = new ShaderResourceView[2];
        readonly Texture2D[] _auxTex = new Texture2D[2];
        readonly RenderTargetView[] _auxRtv = new RenderTargetView[2];
        readonly ShaderResourceView[] _auxSrv = new ShaderResourceView[2];
        ShaderResourceView _cloudBlueNoiseSrv;
        Texture2D _cloudBlueNoiseTex;
        // R9: preallocated MRT / single RTV binding arrays (no params-array allocation per SetTargets)
        readonly RenderTargetView[] _mrt2 = new RenderTargetView[2];
        readonly RenderTargetView[] _rtv1 = new RenderTargetView[1];

        bool _registered;
        bool _loggedRenderCamSync;
        volatile bool _gpuReady;
        volatile bool _initFailed;
        volatile bool _faulted;
        volatile bool _disposed;
        volatile bool _shadowActive;
        string _initError;
        int _initCount;
        int _pendingTemporalReset;

        DxDevice _device;
        Texture3D _shapeTex;
        ShaderResourceView _shapeSrv;
        Texture3D _detailTex;
        ShaderResourceView _detailSrv;
        Texture2D _shadowTex;
        readonly RenderTargetView[] _shadowSliceRtv = new RenderTargetView[CloudShadowCascadeMath.SliceCount];
        ShaderResourceView _shadowSrv;
        DxBuffer _shadowPassCb;
        DxBuffer _shadowMetaCb;
        DxBuffer _cloudCb;
        DxBuffer _cloudEnvCb;

        // Wave 1: half-res cirrus + godray targets, orographic terrain cube (t80), 1 Hz weather map (t81)
        Texture2D _skyHalfTex;
        RenderTargetView _skyHalfRtv;
        ShaderResourceView _skyHalfSrv;
        Texture2D _godrayHalfTex;
        RenderTargetView _godrayHalfRtv;
        ShaderResourceView _godrayHalfSrv;
        Texture2D _terrainTex;
        ShaderResourceView _terrainSrv;
        OrographicTerrainData _terrainAttempted;
        OrographicTerrainData _terrainUploaded;
        Texture2D _terrainFallbackTex;
        ShaderResourceView _terrainFallbackSrv;
        Texture2D _wmAtlasTex;
        RenderTargetView _wmAtlasRtv;
        Texture2D _wmCubeTex;
        ShaderResourceView _wmCubeSrv;
        Texture2D _wmFallbackTex;
        ShaderResourceView _wmFallbackSrv;
        bool _wmValid;
        long _wmLastBakeTicks;
        long _wmPlanetId;
        CbFloat4 _wmShell;
        float _wmBaseCov;
        float _wmRegimeZ;
        float _wmDriftTime; // drift angle theta (rad) at the last weather-map bake
        public float CurrentCloudDriftTheta { get; private set; }
        public ShaderResourceView WeatherMapSrv { get { return _gpuReady && _wmValid && IsHealthy ? _wmCubeSrv : null; } }
        public ShaderResourceView ShapeSrv { get { return _gpuReady && IsHealthy ? _shapeSrv : null; } }

        internal bool TryGetOctaCloudInputs(DxDevice expectedDevice, out ShaderResourceView shapeSrv, out ShaderResourceView weatherMapSrv, out float driftTheta)
        {
            shapeSrv = null;
            weatherMapSrv = null;
            driftTheta = CurrentCloudDriftTheta;
            if (_disposed || expectedDevice == null)
                return false;
            bool lockTaken = false;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken)
                    return false;
                if (_disposed || !_gpuReady || !IsHealthy || !SharedGpuResources.SameDevice(_device, expectedDevice))
                    return false;
                if (_shapeSrv != null && !_shapeSrv.IsDisposed && _shapeSrv.NativePointer != IntPtr.Zero)
                    shapeSrv = _shapeSrv;
                if (_wmValid && _wmCubeSrv != null && !_wmCubeSrv.IsDisposed && _wmCubeSrv.NativePointer != IntPtr.Zero)
                    weatherMapSrv = _wmCubeSrv;
                driftTheta = CurrentCloudDriftTheta;
                return shapeSrv != null;
            }
            finally
            {
                if (lockTaken) Monitor.Exit(_resLock);
            }
        }
        float _wmOroParams;
        float _wmFormKind;
        float _wmFormStr;
        VertexShader _halfVs;
        PixelShader _halfPs;
        VertexShader _wmVs;
        PixelShader _wmPs;

        VertexShader _shadowVs;
        PixelShader _shadowPs;
        VertexShader _marchVs;
        PixelShader _marchPs;
        VertexShader _compVs;
        PixelShader _compPs;

        int _desiredFullW;
        int _desiredFullH;
        int _rtFullW;
        int _rtFullH;
        int _halfW;
        Action<object, float, float> _setViewport;
        Func<object, SamplerState[]> _getPixelSamplerCache;
        int _halfH;
        int _histWriteIdx;
        bool _historyInterrupted;

        long _activeDraws;
        long _idleSkips;
        int _consecutiveDeviceSkips;
        volatile bool _deviceSkipStalled;
        public bool IsHealthy
        {
            get
            {
                return _registered
                    && !_initFailed
                    && !_faulted
                    && _shared != null
                    && !_shared.InitFailed
                    && !_shared.Timer.IsLayerTripped(GpuLayerId.Clouds)
                    && !_deviceSkipStalled;
            }
        }

        public double AverageGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetLayerAverageMs(GpuLayerId.Clouds) : 0.0; }
        }

        public double LastGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Clouds).LastMs : 0.0; }
        }

        public double PeakGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Clouds).PeakMs : 0.0; }
        }

        public bool SafetyTripped
        {
            get { return _shared != null && _shared.Timer.IsLayerTripped(GpuLayerId.Clouds); }
        }

        public string SafetyReason
        {
            get
            {
                if (_shared == null || !_shared.Timer.CutoffEnabled) return null;
                var b = _shared.Timer.GetBudget(GpuLayerId.Clouds);
                if (b.IsTripped) return b.TripReason;
                if (_shared.Timer.CombinedBudget.IsTripped) return _shared.Timer.CombinedBudget.TripReason;
                return null;
            }
        }

        public ShaderResourceView ShadowSrv
        {
            get { return (_gpuReady && _shadowActive && IsHealthy && !_disposed) ? _shadowSrv : null; }
        }

        public bool GpuReady { get { return _gpuReady && _shared != null && _shared.GpuReady; } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public int InitCount { get { return _initCount; } }
        public long DrawCount { get { return _activeDraws; } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long IdleSkips { get { return _idleSkips; } }

        public VolumetricCloudPass(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".AfterAtmosphere.VolumetricClouds";
            string assetRoot = _shared.AssetRoot ?? string.Empty;
            _shapePath = Path.Combine(assetRoot, "assets", "CloudShape128.bin");
            _detailPath = Path.Combine(assetRoot, "assets", "CloudDetail32.bin");
        }

        public bool InitBus()
        {
            if (_registered) return true;
            if (!RenderBus.Init(_owner, _log))
            {
                _initFailed = true;
                _initError = "RevRenderBus failed to initialize";
                Log(_initError);
                return false;
            }

            try
            {
                var handles = RenderBus.Handles;
                _setViewport = RenderReflectionCache.CreateViewportSetter(handles.RenderContextType);
                _getPixelSamplerCache = RenderReflectionCache.CreatePixelSamplerCacheGetter(handles.GetPs);
                _shared.ReserveSharedSlots(_owner);
                RenderBus.ReserveSlot(_owner, SlotStage.Pixel, SlotKind.Cb, SharedGpuSlotMap.SlotCloudEnvCb, "CloudEnvCB");
                RenderBus.ReserveSlot(_owner, SlotStage.Pixel, SlotKind.Srv, SharedGpuSlotMap.SlotCloudAuxHistory, "CloudAuxHistory half-res");
                _shared.RegisterRenderThreadTick(_owner);

                RenderBus.RegisterPass(
                    id: _passId,
                    owner: _owner,
                    stage: RenderStage.AfterAtmosphere,
                    order: 10,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteLBuffer,
                    callback: DrawAfterAtmosphere,
                    maxFaults: 3);

                _registered = true;
                Log("VolumetricCloudPass registered on RevRenderBus (AfterAtmosphere order=10 hooked=" + RenderBus.IsStageHooked(RenderStage.AfterAtmosphere) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "VolumetricCloudPass registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            _consecutiveDeviceSkips = 0;
            _deviceSkipStalled = false;
            if (_shared != null)
                _shared.Timer.ResetLayer(GpuLayerId.Clouds);
        }
        public void RequestTemporalReset()
        {
            lock (_resLock)
            {
                Volatile.Write(ref _pendingTemporalReset, 1);
                RevokeShadow();
            }
        }

        void RevokeShadow()
        {
            bool published = _shadowActive;
            _shadowActive = false;
            _shared.ClearCloudShadowBinding();
            if (published)
                RenderBus.RevokeSharedResource(_owner, SharedResourceKeys.CloudShadowCascade);
        }

        public static Texture2D CreateShadowTarget(DxDevice dev)
        {
            return new Texture2D(dev, new Texture2DDescription
            {
                Width = ShadowSize, Height = ShadowSize, MipLevels = 1,
                ArraySize = CloudShadowCascadeMath.SliceCount, Format = Format.R16_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            });
        }

        public static RenderTargetView CreateShadowSliceView(DxDevice dev, Texture2D target, int slice)
        {
            return new RenderTargetView(dev, target, new RenderTargetViewDescription
            {
                Format = Format.R16_Float, Dimension = RenderTargetViewDimension.Texture2DArray,
                Texture2DArray = new RenderTargetViewDescription.Texture2DArrayResource
                {
                    MipSlice = 0, FirstArraySlice = slice, ArraySize = 1,
                },
            });
        }

        public static ShaderResourceView CreateShadowArrayView(DxDevice dev, Texture2D target, Format format)
        {
            return new ShaderResourceView(dev, target, new ShaderResourceViewDescription
            {
                Format = format, Dimension = ShaderResourceViewDimension.Texture2DArray,
                Texture2DArray = new ShaderResourceViewDescription.Texture2DArrayResource
                {
                    MostDetailedMip = 0, MipLevels = 1, FirstArraySlice = 0, ArraySize = CloudShadowCascadeMath.SliceCount,
                },
            });
        }

        internal static DxBuffer CreateDynamicCb(DxDevice dev, int bytes)
        {
            return new DxBuffer(dev, new BufferDescription
            {
                SizeInBytes = bytes, Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ConstantBuffer, CpuAccessFlags = CpuAccessFlags.Write,
            });
        }

        /// <summary>
        /// Runs exclusively on the main Render Thread inside MyRender11.ProcessUpdates()
        /// via SharedGpuResources.ExtraImmediateCloudPrepare.
        /// Creates/recreates 3D noise volumes, shaders, shadow cascades, and dynamic constant buffers,
        /// and quarter-res ping-pong history targets on the D3D11 immediate context.
        /// </summary>
        public void PrepareOnImmediate(DxDevice dev, DxDeviceContext immCtx)
        {
            if (_disposed || _initFailed || dev == null || immCtx == null)
                return;

            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;
            bool wantClouds = cfg != null && cfg.EnableClouds && snap != null && snap.HasCloudPlanet && snap.CloudOrbitFade > 1e-4f;
            bool wantSun = cfg != null && cfg.EnableSun && snap != null;
            bool wantRainbow = cfg != null && cfg.EnableRainbow && snap != null && snap.RainbowMoisture > 0.01f && !snap.SkipWhenSubmerged;
            if (!wantClouds && !wantSun && !wantRainbow)
            {
                lock (_resLock)
                {
                    // Never leave stale Device-A SRVs alive across a device reset while clouds/sun are off.
                    if (_gpuReady && !SharedGpuResources.SameDevice(dev, _device))
                        DisposeGpuResourcesLocked();
                    else
                        RevokeShadow();
                }
                return;
            }

            lock (_resLock)
            {
                if (_disposed || _initFailed)
                    return;

                if (!_gpuReady || !SharedGpuResources.SameDevice(dev, _device))
                {
                    DisposeGpuResourcesLocked();
                    _device = dev;
                    try
                    {
                        if (!LutLoader.LoadTexture3D(dev, _shapePath, CloudShapeSize, isDetailFallback: false, _log, out _shapeTex, out _shapeSrv))
                            throw new Exception("Failed to load CloudShape128 3D texture");
                        if (!LutLoader.LoadTexture3D(dev, _detailPath, CloudDetailSize, isDetailFallback: true, _log, out _detailTex, out _detailSrv))
                            throw new Exception("Failed to load CloudDetail32 3D texture");

                        _shadowTex = CreateShadowTarget(dev);
                        for (int i = 0; i < _shadowSliceRtv.Length; ++i)
                            _shadowSliceRtv[i] = CreateShadowSliceView(dev, _shadowTex, i);
                        _shadowSrv = CreateShadowArrayView(dev, _shadowTex, Format.R16_Float);
                        _shadowPassCb = CreateDynamicCb(dev, CloudPassCbData.CbByteSize);
                        _shadowMetaCb = CreateDynamicCb(dev, CloudShadowCascadeCbData.CbByteSize);
                        _shadowBag = SharedResourceBag.Create(_owner, SharedResourceKind.Texture2D,
                            dev.NativePointer, _shadowSrv.NativePointer, _shadowSrv, ShadowSize, ShadowSize,
                            CloudShadowCascadeMath.SliceCount, (int)Format.R16_Float, 0, 0, ShadowSize, ShadowSize, _shadowMeta);

                        int cbBytes = ((CloudPassCbData.CbByteSize + 15) / 16) * 16;
                        _cloudCb = new DxBuffer(dev, new BufferDescription
                        {
                            SizeInBytes = cbBytes,
                            Usage = ResourceUsage.Dynamic,
                            BindFlags = BindFlags.ConstantBuffer,
                            CpuAccessFlags = CpuAccessFlags.Write,
                        });

                        int envCbBytes = ((CloudEnvCbData.CbByteSize + 15) / 16) * 16;
                        _cloudEnvCb = new DxBuffer(dev, new BufferDescription
                        {
                            SizeInBytes = envCbBytes,
                            Usage = ResourceUsage.Dynamic,
                            BindFlags = BindFlags.ConstantBuffer,
                            CpuAccessFlags = CpuAccessFlags.Write,
                        });

                        CompilePair(dev, "CloudShadow.hlsl", out _shadowVs, out _shadowPs);
                        CompilePair(dev, "VolumetricClouds.hlsl", out _marchVs, out _marchPs);
                        CompilePair(dev, "VolumetricCloudsComposite.hlsl", out _compVs, out _compPs);
                        CompilePair(dev, "VolumetricCloudsHalf.hlsl", out _halfVs, out _halfPs);
                        CompilePair(dev, "CloudWeatherMap.hlsl", out _wmVs, out _wmPs);
                        CloudWave1Gpu.CreateTerrainFallback(dev, out _terrainFallbackTex, out _terrainFallbackSrv);
                        CloudWave1Gpu.CreateWeatherMapFallback(dev, out _wmFallbackTex, out _wmFallbackSrv);
                        CloudWave1Gpu.CreateWeatherMapTargets(dev, out _wmAtlasTex, out _wmAtlasRtv, out _wmCubeTex, out _wmCubeSrv);
                        CloudWave1Gpu.CreateCloudBlueNoise(dev, out _cloudBlueNoiseTex, out _cloudBlueNoiseSrv);
                        _wmValid = false;

                        _gpuReady = true;
                        _initError = null;
                        _initCount++;
                        Log("VolumetricCloudPass initialized on immediate context (128x128x2 shadow cascades, 5 shaders)");
                    }
                    catch (Exception ex)
                    {
                        _initFailed = true;
                        _initError = ex.Message;
                        Log("VolumetricCloudPass immediate init FAILED (layer disabled): " + ex);
                        DisposeGpuResourcesLocked();
                        return;
                    }
                }

                int targetW = Volatile.Read(ref _desiredFullW);
                int targetH = Volatile.Read(ref _desiredFullH);
                if (targetW <= 0 || targetH <= 0)
                {
                    TryProbeLiveLBufferSize(out targetW, out targetH);
                    if (targetW > 0 && targetH > 0)
                    {
                        Volatile.Write(ref _desiredFullW, targetW);
                        Volatile.Write(ref _desiredFullH, targetH);
                    }
                }

                if (targetW > 0 && targetH > 0
                    && (targetW != _rtFullW || targetH != _rtFullH
                        || _histTex[0] == null || _histTex[1] == null
                        || _auxTex[0] == null || _auxTex[1] == null))
                {
                    try
                    {
                        AllocateHistoryTargetsLocked(dev, immCtx, targetW, targetH);
                    }
                    catch (Exception ex)
                    {
                        _initFailed = true;
                        _initError = "VolumetricCloudPass history target allocation failed: " + ex.Message;
                        RevokeShadow();
                        Log(_initError);
                        DisposeHistoryTargetsLocked();
                        return;
                    }
                }

                if (Interlocked.Exchange(ref _pendingTemporalReset, 0) != 0)
                {
                    _temporal.Reset();
                    _histWriteIdx = 0;
                    _shadowBasis.Reset();
                    RevokeShadow();
                    if (_histRtv[0] != null) immCtx.ClearRenderTargetView(_histRtv[0], new RawColor4(0f, 0f, 0f, 0f));
                    if (_histRtv[1] != null) immCtx.ClearRenderTargetView(_histRtv[1], new RawColor4(0f, 0f, 0f, 0f));
                    if (_auxRtv[0] != null) immCtx.ClearRenderTargetView(_auxRtv[0], new RawColor4(0f, 0f, 0f, 0f));
                    if (_auxRtv[1] != null) immCtx.ClearRenderTargetView(_auxRtv[1], new RawColor4(0f, 0f, 0f, 0f));
                    _wmValid = false;
                }

                // Orographic terrain cube: (re)upload once per planet elevation snapshot (game thread extracts it)
                OrographicTerrainData terrain = _shared.PendingTerrain;
                if (!ReferenceEquals(terrain, _terrainAttempted))
                {
                    _terrainAttempted = terrain;
                    DisposeObj(ref _terrainSrv);
                    DisposeObj(ref _terrainTex);
                    _terrainUploaded = null;
                    _wmValid = false;
                    if (terrain != null)
                    {
                        try
                        {
                            CloudWave1Gpu.CreateTerrainCube(dev, terrain.Texels, OrographicTerrainData.FaceSize, out _terrainTex, out _terrainSrv);
                            _terrainUploaded = terrain;
                            Log("VolumetricCloudPass orographic terrain cube uploaded (planet " + terrain.PlanetEntityId + ", 6x128x128 R16_UNORM)");
                        }
                        catch (Exception ex)
                        {
                            DisposeObj(ref _terrainSrv);
                            DisposeObj(ref _terrainTex);
                            Log("VolumetricCloudPass terrain cube upload failed (flat fallback): " + ex.Message);
                        }
                    }
                }
            }
        }

        void CompilePair(DxDevice dev, string fileName, out VertexShader vs, out PixelShader ps)
        {
            string err;
            byte[] vsBytes = _shared.CompileShader(fileName, "__vertex_shader", "vs_5_0", out err);
            if (vsBytes == null)
                throw new Exception(fileName + " VS compile failed: " + err);

            byte[] psBytes = _shared.CompileShader(fileName, "__pixel_shader", "ps_5_0", out err);
            if (psBytes == null)
                throw new Exception(fileName + " PS compile failed: " + err);

            vs = new VertexShader(dev, vsBytes);
            ps = new PixelShader(dev, psBytes);
        }

        void AllocateHistoryTargetsLocked(DxDevice dev, DxDeviceContext immCtx, int fullW, int fullH)
        {
            DisposeHistoryTargetsLocked();

            int halfW = Math.Max(1, fullW / 2);
            int halfH = Math.Max(1, fullH / 2);
            var desc = new Texture2DDescription
            {
                Width = halfW,
                Height = halfH,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R16G16B16A16_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            };

            var auxDesc = new Texture2DDescription
            {
                Width = halfW,
                Height = halfH,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.R16G16_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            };

            var clearZero = new RawColor4(0f, 0f, 0f, 0f);
            for (int i = 0; i < 2; i++)
            {
                _histTex[i] = new Texture2D(dev, desc);
                _histRtv[i] = new RenderTargetView(dev, _histTex[i]);
                _histSrv[i] = new ShaderResourceView(dev, _histTex[i]);
                immCtx.ClearRenderTargetView(_histRtv[i], clearZero);

                _auxTex[i] = new Texture2D(dev, auxDesc);
                _auxRtv[i] = new RenderTargetView(dev, _auxTex[i]);
                _auxSrv[i] = new ShaderResourceView(dev, _auxTex[i]);
                immCtx.ClearRenderTargetView(_auxRtv[i], clearZero);
            }

            _skyHalfTex = new Texture2D(dev, desc);
            _skyHalfRtv = new RenderTargetView(dev, _skyHalfTex);
            _skyHalfSrv = new ShaderResourceView(dev, _skyHalfTex);
            immCtx.ClearRenderTargetView(_skyHalfRtv, clearZero);
            var godrayDesc = desc;
            godrayDesc.Format = Format.R16_Float;
            _godrayHalfTex = new Texture2D(dev, godrayDesc);
            _godrayHalfRtv = new RenderTargetView(dev, _godrayHalfTex);
            _godrayHalfSrv = new ShaderResourceView(dev, _godrayHalfTex);
            immCtx.ClearRenderTargetView(_godrayHalfRtv, clearZero);

            _rtFullW = fullW;
            _rtFullH = fullH;
            _halfW = halfW;
            _halfH = halfH;
            _histWriteIdx = 0;
            _temporal.Reset();
            Log("VolumetricCloudPass half-res MRT targets ready (Cloud+Aux, Cirrus+Godray): full=" + fullW + "x" + fullH + " half=" + halfW + "x" + halfH);
        }

        public const float SunSuppressUnderwaterFactor = 0.85f;

        void DrawAfterAtmosphere(StageContext sc)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;

            bool validDeck = cfg != null && cfg.EnableClouds && snap != null && snap.HasCloudPlanet
                && snap.CloudBaseRadius > 100f && snap.CloudTopRadius > snap.CloudBaseRadius + 100f
                && snap.CloudOrbitFade > 1e-4f;
            bool emptyDeck = validDeck && CloudPassCbData.IsCloudDeckEmpty(snap, cfg.CloudCoverageBias);
            bool wantCloudShadow = validDeck && snap.HasPlanet && !emptyDeck;
            bool drawClouds = validDeck && !emptyDeck && !snap.SkipWhenSubmerged;
            bool drawSun = cfg != null
                && cfg.EnableSun
                && snap != null
                && !snap.SkipWhenSubmerged && snap.UnderwaterFactor < SunSuppressUnderwaterFactor;
            bool inPlanetAtmo = snap != null && snap.HasPlanet
                && snap.PlanetAtmoRadius > snap.PlanetRefRadius + 100.0
                && (snap.CameraPos - snap.PlanetCenter).LengthSquared() < snap.PlanetAtmoRadius * snap.PlanetAtmoRadius;
            bool drawRainbow = cfg != null
                && cfg.EnableRainbow
                && snap != null
                && snap.RainbowMoisture > 0.01f
                && inPlanetAtmo
                && !snap.SkipWhenSubmerged;
            bool runHalfPass = drawClouds || (drawSun && inPlanetAtmo);

            bool hardHealthy = !_initFailed && !_faulted && _shared != null && !_shared.InitFailed && !_shared.Timer.IsLayerTripped(GpuLayerId.Clouds);
            if (_disposed
                || (!drawClouds && !drawSun && !drawRainbow && !wantCloudShadow)
                || !hardHealthy
                || !_shared.GpuReady
                || !_shared.HasUploadedOnce)
            {
                _idleSkips++;
                lock (_resLock) RevokeShadow();
                _historyInterrupted = true;
                return;
            }

            var ctx = sc.DeviceContext;
            var h = RenderBus.Handles;
            bool drawScene = drawClouds || drawSun || drawRainbow;
            int fullW = _rtFullW, fullH = _rtFullH;
            object lbuffer = null;
            ShaderResourceView depthSrv = null;
            if (drawScene && h != null)
            {
                object gb = h.GetGBufferMain();
                lbuffer = sc.LBuffer ?? h.GetLiveLBuffer(gb);
                object depthStencil = sc.DepthStencil ?? h.GetLiveDepth(gb);
                depthSrv = h.GetLiveDepthRawSrv(depthStencil);
                if (lbuffer == null || depthSrv == null
                    || !TryGetResourceSize(h, lbuffer, depthStencil, out fullW, out fullH) || fullW <= 0 || fullH <= 0)
                    drawScene = false;
            }
            if (ctx == null || sc.RenderContext == null || h == null || (!drawScene && !wantCloudShadow))
            {
                lock (_resLock) RevokeShadow();
                return;
            }

            bool lockTaken = false;
            bool bindingsTouched = false;
            int timerSlot = -1;
            try
            {
                Monitor.TryEnter(_resLock, ref lockTaken);
                if (!lockTaken)
                {
                    _idleSkips++;
                    return;
                }

                // StageContext exposes the context, not its device. SharpDX owns its cached Device wrapper.
                DxDevice ctxDev = ctx.Device;
                if (ctxDev == null || ctxDev.NativePointer == IntPtr.Zero)
                    ctxDev = RenderBus.GetDevice() ?? _shared.Device;
                bool sameDev = SharedGpuResources.SameDevice(ctxDev, _device);
                if (_disposed || _shared.PendingSnapshot == null || !_gpuReady || ctx.NativePointer == IntPtr.Zero
                    || !sameDev
                    || _shadowSliceRtv[0] == null || _shadowPassCb == null || _shadowMetaCb == null
                    || _cloudCb == null || _cloudEnvCb == null || _shapeSrv == null || _detailSrv == null
                    || _cloudBlueNoiseSrv == null)
                {
                    if (drawScene)
                    {
                        _consecutiveDeviceSkips++;
                        if (_consecutiveDeviceSkips >= 60 && !_deviceSkipStalled)
                        {
                            _deviceSkipStalled = true;
                            Log("VolumetricCloudPass stalled: 60+ consecutive skips while drawClouds||drawSun requested (sameDev="
                                + sameDev + " gpuReady=" + _gpuReady + "); IsHealthy=false to force vanilla rollback");
                        }
                    }
                    Volatile.Write(ref _desiredFullW, fullW);
                    Volatile.Write(ref _desiredFullH, fullH);
                    RevokeShadow();
                    _shared.RequestImmediateSync();
                    _idleSkips++;
                    return;
                }
                // draw success path clears watchdog
                _consecutiveDeviceSkips = 0;
                _deviceSkipStalled = false;

                if (drawScene && (_histTex[0] == null || _histTex[1] == null || _auxTex[0] == null || _auxTex[1] == null
                    || _rtFullW != fullW || _rtFullH != fullH))
                {
                    Volatile.Write(ref _desiredFullW, fullW);
                    Volatile.Write(ref _desiredFullH, fullH);
                    _shared.RequestImmediateSync();
                    drawScene = false;
                }
                if (!wantCloudShadow) RevokeShadow();
                if (!drawScene && !wantCloudShadow) return;

                if (Interlocked.Exchange(ref _pendingTemporalReset, 0) != 0)
                {
                    _shadowBasis.Reset();
                    _wmValid = false;
                    _historyInterrupted = true;
                }
                if (snap.HasCloudPlanet && snap.CloudPlanetEntityId != _wmPlanetId)
                    _wmValid = false;
                if (_historyInterrupted && drawScene)
                {
                    _temporal.Reset();
                    _historyInterrupted = false;
                }

                Vector3D camPos;
                Matrix viewProjAt0;
                bool renderCamActive = TryReadRenderThreadCamera(h, out camPos, out viewProjAt0);
                if (!_loggedRenderCamSync)
                {
                    _loggedRenderCamSync = true;
                    Log("VolumetricCloudPass Render-thread camera sync active=" + renderCamActive);
                }
                if (!renderCamActive)
                {
                    camPos = snap.CameraPos;
                    viewProjAt0 = snap.CameraViewProjAt0;
                }

                CloudTemporalFrame temporal;
                if (drawClouds && drawScene)
                {
                    double altAboveShell = Math.Max(0.0, (camPos - snap.CloudPlanetCenter).Length() - snap.CloudAnvilTopRadius);
                    temporal = _temporal.Advance(
                        camPos,
                        viewProjAt0,
                        snap.CameraFovRad,
                        snap.CloudPlanetEntityId,
                        fullW,
                        fullH,
                        snap.SyncedWorldTimeSec,
                        snap.CloudBaseRadius,
                        altAboveShell);
                }
                else
                {
                    _temporal.Reset();
                    temporal = new CloudTemporalFrame
                    {
                        PrevViewProj = viewProjAt0,
                        ResetHistory = true,
                    };
                }

                if (!drawScene) _historyInterrupted = true;
                CloudPassCbData cbData = CloudPassCbData.Pack(
                    snap, cfg, temporal, fullW, fullH, _halfW, _halfH, wantCloudShadow, camPos,
                    cloudsEnabledOverride: drawClouds,
                    sunEnabledOverride: drawSun);
                UploadDynamicCb(ctx, _cloudCb, ref cbData);
                CurrentCloudDriftTheta = cbData.CloudCameraDelta.W;

                OrographicTerrainData terrainForCb = (_terrainUploaded != null && _terrainSrv != null) ? _terrainUploaded : null;
                CloudEnvCbData envCbData = CloudEnvCbData.Pack(snap, temporal, camPos, terrainForCb);
                UploadDynamicCb(ctx, _cloudEnvCb, ref envCbData);

                timerSlot = _shared.Timer.Begin(GpuLayerId.Clouds, ctx);

                // Clear engine RTV cache before drawing into our private offscreen targets
                bindingsTouched = true;
                h.SetRtvNull(sc.RenderContext);
                if (h.SetBlendState != null)
                    h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);

                _shared.BindSharedPixelResources(ctx);
                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, _cloudCb);
                ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudEnvCb, _cloudEnvCb);
                // Bind stage-scoped 64x64 blue noise for Pass 2 (VolumetricClouds) AND Pass 3 (VolumetricCloudsHalf,
                // which also runs for clear-sky/clouds-off crepuscular godrays); unconditionally unbound in RestoreBindings.
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudBlueNoise, _cloudBlueNoiseSrv);

                int writeIdx = _histWriteIdx & 1;
                int readIdx = writeIdx ^ 1;

                if (drawClouds || wantCloudShadow)
                {
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudShape, _shapeSrv);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudDetail, _detailSrv);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotTerrainLut, terrainForCb != null ? _terrainSrv : _terrainFallbackSrv);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotWeatherMap, null);
                    long now = Stopwatch.GetTimestamp();
                    // Pass 0: 1 Hz spherical weather/genus/cirrus/orographic map (or immediately on any input jump)
                    if (NeedsWeatherMapBake(snap.CloudPlanetEntityId, ref envCbData, ref cbData, now))
                    {
                        _rtv1[0] = _wmAtlasRtv;
                        ctx.OutputMerger.SetTargets((DepthStencilView)null, _rtv1);
                        _setViewport(sc.RenderContext, CloudWave1Gpu.WeatherMapFace, CloudWave1Gpu.WeatherMapFace * 6);
                        h.SetShaders(sc.RenderContext, _wmVs, _wmPs);
                        h.Draw(sc.RenderContext, 3, 0);
                        ctx.OutputMerger.ResetTargets();
                        CloudWave1Gpu.CopyAtlasToCube(ctx, _wmAtlasTex, _wmCubeTex);
                        _wmLastBakeTicks = now;
                        _wmPlanetId = snap.CloudPlanetEntityId;
                        _wmShell = cbData.CloudShellParams;
                        _wmBaseCov = cbData.CloudLookParams.X + cbData.CloudLookParams.Y;
                        _wmRegimeZ = envCbData.CloudFormationParams.Z;
                        _wmDriftTime = cbData.CloudCameraDelta.W;
                        _wmOroParams = envCbData.CloudFormationExtra.W;
                        _wmFormKind = envCbData.CloudFormationParams.X;
                        _wmFormStr = envCbData.CloudFormationParams.Y;
                        _wmValid = true;
                    }
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotWeatherMap, _wmValid ? _wmCubeSrv : _wmFallbackSrv);

                    if (wantCloudShadow)
                    {
                        var cascade = CloudShadowCascadeMath.ComputeCascade(_shadowBasis, snap.CloudPlanetEntityId,
                            camPos, snap.CloudPlanetCenter, snap.SunDirection, snap.CloudBaseRadius, _shadowMeta);
                        var meta = cascade.Constants;
                        var bake = cbData;
                        bake.CloudPlanetCtr.W = 1f;
                        bake.CloudShellParams.W = snap.CloudOrbitFade; // transport is independent of immersion
                        _setViewport(sc.RenderContext, ShadowSize, ShadowSize);
                        h.SetShaders(sc.RenderContext, _shadowVs, _shadowPs);
                        ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, _shadowPassCb);
                        for (int i = 0; i < CloudShadowCascadeMath.SliceCount; ++i)
                        {
                            bool near = i == 0;
                            CbFloat4 c = near ? meta.CSNear : meta.CSFar;
                            var slice = CloudPassCbData.PackForShadowSlice(bake, _shadowBasis.Up, _shadowBasis.E1, _shadowBasis.E2,
                                c.Z, i, near ? cascade.NearOriginWorldU : cascade.FarOriginWorldU,
                                near ? cascade.NearOriginWorldV : cascade.FarOriginWorldV, c.X, c.Y);
                            UploadDynamicCb(ctx, _shadowPassCb, ref slice);
                            _rtv1[0] = _shadowSliceRtv[i];
                            ctx.OutputMerger.SetTargets((DepthStencilView)null, _rtv1);
                            h.Draw(sc.RenderContext, 3, 0);
                        }
                        ctx.OutputMerger.ResetTargets();
                        ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, _cloudCb);
                        UploadDynamicCb(ctx, _shadowMetaCb, ref meta);
                        _shared.SetCloudShadowBinding(_device, _shadowSrv, _shadowMetaCb, meta, RenderBus.CurrentFrameGen);
                        _shadowActive = true;
                        RenderBus.PublishSharedResource(_owner, SharedResourceKeys.CloudShadowCascade, _shadowBag);
                    }
                }

                if (!drawScene)
                {
                    if (wantCloudShadow) _activeDraws++;
                    return; // submerged: only the weather map and transport shadows
                }

                if (drawClouds)
                {

                    // Pass 2: Half-res 2x2 checkerboard volumetric cloud raymarch into MRT ping-pong write targets (Cloud + Aux)
                    _mrt2[0] = _histRtv[writeIdx];
                    _mrt2[1] = _auxRtv[writeIdx];
                    ctx.OutputMerger.SetTargets((DepthStencilView)null, _mrt2);
                    _setViewport(sc.RenderContext, _halfW, _halfH);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotDepth, depthSrv);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudHistory, _histSrv[readIdx]);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudAuxHistory, _auxSrv[readIdx]);
                    h.SetShaders(sc.RenderContext, _marchVs, _marchPs);
                    h.Draw(sc.RenderContext, 3, 0);
                    ctx.OutputMerger.ResetTargets();
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudHistory, null);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudAuxHistory, null);
                }
                if (runHalfPass)
                {
                    // Pass 3 (E5 + A2): analytical cirrus + 8-tap crepuscular godray visibility. (deep-space: skipped, only Pass 4 sun)
                    _mrt2[0] = _skyHalfRtv;
                    _mrt2[1] = _godrayHalfRtv;
                    ctx.OutputMerger.SetTargets((DepthStencilView)null, _mrt2);
                    _setViewport(sc.RenderContext, _halfW, _halfH);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotDepth, depthSrv);
                    ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudHistory, drawClouds ? _histSrv[writeIdx] : null);
                    h.SetShaders(sc.RenderContext, _halfVs, _halfPs);
                    h.Draw(sc.RenderContext, 3, 0);
                    ctx.OutputMerger.ResetTargets();
                }

                // Pass 4: Fullscreen depth-aware bilateral cloud + cirrus + physical HDR sun/aureole/godray composite into LBuffer
                _setViewport(sc.RenderContext, fullW, fullH);
                h.SetRtv(sc.RenderContext, lbuffer);
                h.SetBlendAlphaPremult(sc.RenderContext);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotDepth, depthSrv);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudHistory, drawClouds ? _histSrv[writeIdx] : null);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudAuxHistory, drawClouds ? _auxSrv[writeIdx] : null);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudSkyHalf, drawClouds ? _skyHalfSrv : null);
                ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudGodray, runHalfPass ? _godrayHalfSrv : null);
                h.SetShaders(sc.RenderContext, _compVs, _compPs);
                h.Draw(sc.RenderContext, 3, 0);

                if (drawClouds)
                    _histWriteIdx = readIdx;
                _activeDraws++;
            }
            catch (Exception ex)
            {
                _faulted = true;
                RevokeShadow();
                _initError = ex.Message;
                Log("VolumetricCloudPass runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (bindingsTouched)
                    RestoreBindings(sc, ctx, h, timerSlot);
                if (lockTaken) Monitor.Exit(_resLock);
            }
        }

        void RestoreBindings(StageContext sc, DxDeviceContext ctx, Render11Handles h, int timerSlot)
        {
            try { if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Clouds, ctx, timerSlot); } catch { }
            try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudPassCb, null); } catch { }
            try { ctx.PixelShader.SetConstantBuffer(SharedGpuSlotMap.SlotCloudEnvCb, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotDepth, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudShape, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudDetail, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudHistory, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudAuxHistory, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotTerrainLut, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotWeatherMap, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudBlueNoise, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudSkyHalf, null); } catch { }
            try { ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotCloudGodray, null); } catch { }
            try { ctx.OutputMerger.ResetTargets(); } catch { }
            try { h.SetRtvNull(sc.RenderContext); } catch { }
            try { h.SetScreenViewport(sc.RenderContext); } catch { }
            try
            {
                if (h.SetBlendState != null)
                    h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs);
                if (h.SetDepthStencilState != null)
                    h.SetDepthStencilState.Invoke(sc.RenderContext, RenderReflectionCache.NullDepthStencilArgs);
                if (h.SetRasterizerState != null)
                    h.SetRasterizerState.Invoke(sc.RenderContext, RenderReflectionCache.NullRasterizerArgs);
            }
            catch { }
            try { _shared.UnbindSharedPixelResources(ctx); } catch { }
            // Scoped cleanup: only the slots this pass binds were cleared above. RenderBus.UnbindOwned would also
            // clear the owner's untouched PS s9 (spotlight shadow compare) and VS s10-s11 reservations.
            // UnbindSharedPixelResources nulled the wrap/clamp samplers: replay the tracked values last.
            try
            {
                var samplers = _getPixelSamplerCache(sc.RenderContext);
                ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotWrapSampler, samplers[SharedGpuSlotMap.SlotWrapSampler]);
                ctx.PixelShader.SetSampler(SharedGpuSlotMap.SlotClampSampler, samplers[SharedGpuSlotMap.SlotClampSampler]);
            }
            catch { }
        }

        /// <summary>Re-bake the weather map once the drift angle moved ~0.25 of one 128-texel cube-face texel.</summary>
        const double WeatherMapDriftRebakeRad = 0.003;

        bool NeedsWeatherMapBake(long planetId, ref CloudEnvCbData env, ref CloudPassCbData cloud, long now)
        {
            // Ignore sub-texel changes during the slow synoptic crossfade; jumps invalidate immediately.
            const float coverageStep = 1f / 255f;
            return !_wmValid || now - _wmLastBakeTicks >= Stopwatch.Frequency || planetId != _wmPlanetId
                || cloud.CloudShellParams.X != _wmShell.X || cloud.CloudShellParams.Y != _wmShell.Y
                || Math.Abs(cloud.CloudLookParams.X + cloud.CloudLookParams.Y - _wmBaseCov) >= coverageStep
                || Math.Abs(env.CloudFormationParams.Z - _wmRegimeZ) >= coverageStep
                || env.CloudFormationExtra.W != _wmOroParams
                || env.CloudFormationParams.X != _wmFormKind
                || Math.Abs(env.CloudFormationParams.Y - _wmFormStr) >= coverageStep
                || Math.Abs(CloudField.DriftThetaDistance(cloud.CloudCameraDelta.W, _wmDriftTime)) > WeatherMapDriftRebakeRad;
        }

        internal static void UploadDynamicCb<T>(DxDeviceContext ctx, DxBuffer buf, ref T data) where T : struct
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

        static bool TryProbeLiveLBufferSize(out int w, out int hOut)
        {
            w = 0;
            hOut = 0;
            try
            {
                var h = RenderBus.Handles;
                if (h == null) return false;
                object gb = h.GetGBufferMain();
                object lbuffer = h.GetLiveLBuffer(gb);
                object depth = h.GetLiveDepth(gb);
                return TryGetResourceSize(h, lbuffer, depth, out w, out hOut);
            }
            catch
            {
                return false;
            }
        }

        static bool TryGetResourceSize(Render11Handles h, object primary, object fallback, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (h == null || h.ResourceSize == null)
                return false;

            object target = primary ?? fallback;
            if (target == null)
                return false;

            try
            {
                object raw = h.ResourceSize.Invoke(target, null);
                if (raw is Vector2I)
                {
                    Vector2I sz = (Vector2I)raw;
                    width = sz.X;
                    height = sz.Y;
                    return width > 0 && height > 0;
                }
            }
            catch
            {
            }

            if (fallback != null && !ReferenceEquals(fallback, target))
            {
                try
                {
                    object raw = h.ResourceSize.Invoke(fallback, null);
                    if (raw is Vector2I)
                    {
                        Vector2I sz = (Vector2I)raw;
                        width = sz.X;
                        height = sz.Y;
                        return width > 0 && height > 0;
                    }
                }
                catch
                {
                }
            }

            return false;
        }

        static void EnsureRenderCamReflection(Render11Handles h)
        {
            if (_renderCamReflectDone)
                return;

            lock (RenderCamReflectLock)
            {
                if (_renderCamReflectDone)
                    return;

                try
                {
                    Type render11Type = h != null ? h.Render11Type : null;
                    if (render11Type != null)
                    {
                        const BindingFlags StaticAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                        const BindingFlags InstAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                        _envField = render11Type.GetField("Environment", StaticAll);
                        if (_envField == null)
                            _envProp = render11Type.GetProperty("Environment", StaticAll);

                        Type envType = _envField != null
                            ? _envField.FieldType
                            : (_envProp != null ? _envProp.PropertyType : null);

                        if (envType != null)
                        {
                            _matricesField = envType.GetField("Matrices", InstAll);
                            if (_matricesField == null)
                                _matricesProp = envType.GetProperty("Matrices", InstAll);

                            Type matType = _matricesField != null
                                ? _matricesField.FieldType
                                : (_matricesProp != null ? _matricesProp.PropertyType : null);

                            if (matType != null)
                            {
                                _vpAt0Field = matType.GetField("ViewProjectionAt0", InstAll);
                                if (_vpAt0Field == null)
                                    _vpAt0Prop = matType.GetProperty("ViewProjectionAt0", InstAll);

                                _camPosField = matType.GetField("CameraPosition", InstAll);
                                if (_camPosField == null)
                                    _camPosProp = matType.GetProperty("CameraPosition", InstAll);
                            }
                        }
                    }
                }
                catch
                {
                    _envField = null;
                    _envProp = null;
                    _matricesField = null;
                    _matricesProp = null;
                    _vpAt0Field = null;
                    _vpAt0Prop = null;
                    _camPosField = null;
                    _camPosProp = null;
                }
                finally
                {
                    _renderCamReflectDone = true;
                }
            }
        }

        static bool TryReadRenderThreadCamera(Render11Handles h, out Vector3D camPos, out Matrix viewProjAt0)
        {
            camPos = Vector3D.Zero;
            viewProjAt0 = Matrix.Identity;

            EnsureRenderCamReflection(h);
            if ((_envField == null && _envProp == null)
                || (_matricesField == null && _matricesProp == null)
                || (_vpAt0Field == null && _vpAt0Prop == null)
                || (_camPosField == null && _camPosProp == null))
            {
                return false;
            }

            try
            {
                object env = _envField != null ? _envField.GetValue(null) : _envProp.GetValue(null, null);
                if (env == null)
                    return false;

                object mats = _matricesField != null ? _matricesField.GetValue(env) : _matricesProp.GetValue(env, null);
                if (mats == null)
                    return false;

                object rawPos = _camPosField != null ? _camPosField.GetValue(mats) : _camPosProp.GetValue(mats, null);
                object rawVp = _vpAt0Field != null ? _vpAt0Field.GetValue(mats) : _vpAt0Prop.GetValue(mats, null);
                if (!(rawPos is Vector3D) || !(rawVp is Matrix))
                    return false;

                Vector3D pos = (Vector3D)rawPos;
                Matrix vp = (Matrix)rawVp;
                if (!CloudField.IsFiniteVec3D(pos) || !CloudField.IsFiniteMatrix(vp))
                    return false;

                float normSq = vp.M11 * vp.M11 + vp.M22 * vp.M22 + vp.M33 * vp.M33 + vp.M34 * vp.M34 + vp.M43 * vp.M43 + vp.M44 * vp.M44;
                if (normSq <= 1e-6f)
                    return false;

                camPos = pos;
                viewProjAt0 = vp;
                return true;
            }
            catch
            {
                return false;
            }
        }

        void DisposeHistoryTargetsLocked()
        {
            for (int i = 0; i < 2; i++)
            {
                DisposeObj(ref _auxSrv[i]);
                DisposeObj(ref _auxRtv[i]);
                DisposeObj(ref _auxTex[i]);
                DisposeObj(ref _histSrv[i]);
                DisposeObj(ref _histRtv[i]);
                DisposeObj(ref _histTex[i]);
            }
            DisposeObj(ref _skyHalfSrv);
            DisposeObj(ref _skyHalfRtv);
            DisposeObj(ref _skyHalfTex);
            DisposeObj(ref _godrayHalfSrv);
            DisposeObj(ref _godrayHalfRtv);
            DisposeObj(ref _godrayHalfTex);
            _rtFullW = 0;
            _rtFullH = 0;
            _halfW = 0;
            _halfH = 0;
            _histWriteIdx = 0;
        }

        void DisposeGpuResourcesLocked()
        {
            _gpuReady = false;
            RevokeShadow();
            _shadowBag = null;
            _shadowBasis.Reset();

            DisposeHistoryTargetsLocked();
            DisposeObj(ref _halfPs);
            DisposeObj(ref _halfVs);
            DisposeObj(ref _wmPs);
            DisposeObj(ref _wmVs);
            DisposeObj(ref _wmAtlasRtv);
            DisposeObj(ref _wmAtlasTex);
            DisposeObj(ref _wmCubeSrv);
            DisposeObj(ref _wmCubeTex);
            DisposeObj(ref _wmFallbackSrv);
            DisposeObj(ref _wmFallbackTex);
            DisposeObj(ref _terrainSrv);
            DisposeObj(ref _terrainTex);
            DisposeObj(ref _terrainFallbackSrv);
            DisposeObj(ref _terrainFallbackTex);
            _terrainUploaded = null;
            _terrainAttempted = null;
            DisposeObj(ref _cloudBlueNoiseSrv);
            DisposeObj(ref _cloudBlueNoiseTex);
            _wmValid = false;
            DisposeObj(ref _compPs);
            DisposeObj(ref _compVs);
            DisposeObj(ref _marchPs);
            DisposeObj(ref _marchVs);
            DisposeObj(ref _shadowPs);
            DisposeObj(ref _shadowVs);
            DisposeObj(ref _cloudEnvCb);
            DisposeObj(ref _cloudCb);
            DisposeObj(ref _shadowSrv);
            for (int i = 0; i < _shadowSliceRtv.Length; ++i)
                DisposeObj(ref _shadowSliceRtv[i]);
            DisposeObj(ref _shadowPassCb);
            DisposeObj(ref _shadowMetaCb);
            DisposeObj(ref _shadowTex);
            DisposeObj(ref _detailSrv);
            DisposeObj(ref _detailTex);
            DisposeObj(ref _shapeSrv);
            DisposeObj(ref _shapeTex);
            _device = null;
        }

        static void DisposeObj<T>(ref T obj) where T : class, IDisposable
        {
            if (obj == null) return;
            try { obj.Dispose(); } catch { }
            obj = null;
        }

        public void Dispose()
        {
            _disposed = true;
            if (_registered)
            {
                try { RenderBus.UnregisterPass(_passId); } catch { }
                _registered = false;
            }
            lock (_resLock)
            {
                DisposeGpuResourcesLocked();
            }
        }

        void Log(string msg)
        {
            if (_log != null) _log(msg);
        }
    }
#endif
}
