using System;

#if !WEATHER_NO_GAME
using System.IO;
using System.Threading;
using RevRenderBus;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Layer 5a (World Glass Weather): Patches SE's Geometry/Materials/Glass/Pixel.hlsl
    /// via RevRenderBus ShaderPatcher to render photorealistic 3D gravity-aligned refracting
    /// raindrops, coalesced organic blobs, sinuous meandering rivulets, cockpit airspeed sweep,
    /// crystalline frost, and desert/ash dust strictly on exterior glass panes while interior
    /// glass partitions stay 100% dry via dual-probe RoomMask + RoofHeightmap masking.
    /// </summary>
    public sealed class WorldGlassPatch
#if !WEATHER_NO_GAME
        : IDisposable
#endif
    {
        public const string ShaderPatchId = "RevaleWeather.WorldGlass";
        public const string TargetShaderRelPath = "Geometry/Materials/Glass/Pixel.hlsl";
        const string MarkerToken = "RevaleApplyWorldGlassWeather";

        /// <summary>
        /// Pure idempotent HLSL transformer injecting WorldGlassWeather.hlsli into live
        /// GameContent/Shaders/Geometry/Materials/Glass/Pixel.hlsl while keeping DEPTH_ONLY
        /// and hologram (pixel.custom_alpha.y &lt; 0) paths 100% untouched.
        /// Compiled in both WEATHER_NO_GAME tests and the live Pulsar plugin.
        /// </summary>
        public static string TransformGlassPixelShader(string source, string snippetHlsl)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(snippetHlsl))
                return source;

            // Idempotency check
            if (source.IndexOf(MarkerToken, StringComparison.Ordinal) >= 0)
                return source;

            string norm = source.Replace("\r\n", "\n");
            if (norm.IndexOf("pixel_program(", StringComparison.Ordinal) < 0
                || norm.IndexOf("AmbientSpecular(", StringComparison.Ordinal) < 0
                || norm.IndexOf("MainDirectionalLightT(", StringComparison.Ordinal) < 0)
            {
                return source;
            }

            const string reflAnchor = "if ((fresnel + reflectivity) > 0)";
            const string outputAnchor = "output.base_color = shaded.xyz;";

            int reflIdx = norm.IndexOf(reflAnchor, StringComparison.Ordinal);
            int outputIdx = norm.IndexOf(outputAnchor, StringComparison.Ordinal);
            if (reflIdx < 0 || outputIdx < 0 || outputIdx <= reflIdx)
                return source;

            // 1. Insert self-contained WorldGlassWeather snippet before CalculateFresnel (or pixel_program)
            int insertDeclIdx = norm.IndexOf("float CalculateFresnel(", StringComparison.Ordinal);
            if (insertDeclIdx < 0)
                insertDeclIdx = norm.IndexOf("void pixel_program(", StringComparison.Ordinal);
            if (insertDeclIdx < 0)
                return source;

            string cleanSnippet = snippetHlsl.Replace("\r\n", "\n").TrimEnd() + "\n\n";
            string withDecl = norm.Substring(0, insertDeclIdx) + cleanSnippet + norm.Substring(insertDeclIdx);

            // Re-locate anchors after declaration insertion
            reflIdx = withDecl.IndexOf(reflAnchor, StringComparison.Ordinal);
            outputIdx = withDecl.IndexOf(outputAnchor, StringComparison.Ordinal);
            if (reflIdx < 0 || outputIdx < 0 || outputIdx <= reflIdx)
                return source;

            // 2. Patch lighting/reflection block [reflIdx .. outputIdx) to use rwgGlassNormal & rwgGlossAdd
            string prefix = withDecl.Substring(0, reflIdx);
            string lightingBlock = withDecl.Substring(reflIdx, outputIdx - reflIdx);
            string suffix = withDecl.Substring(outputIdx);

            lightingBlock = lightingBlock.Replace("pixel.custom.normal", "rwgGlassNormal");
            lightingBlock = lightingBlock.Replace(
                "saturate(textureNGSample.w + glossTextureAdd)",
                "saturate(textureNGSample.w + glossTextureAdd + rwgGlossAdd)");
            lightingBlock = lightingBlock.Replace(
                "MainDirectionalLightT(color, color * specularColorFactor * shadow + reflectionColor * reflectivity, gloss,",
                "MainDirectionalLightT(color, color * specularColorFactor * shadow + reflectionColor * reflectivity, saturate(gloss + rwgGlossAdd),");

            const string preCall =
                "    float3 rwgGlassNormal = pixel.custom.normal;\n" +
                "    float rwgGlossAdd = 0.0;\n" +
                "    float3 rwgDropRgb = float3(0.0, 0.0, 0.0);\n" +
                "    float rwgDropMask = 0.0;\n" +
                "    float3 rwgOverlayRgb = float3(0.0, 0.0, 0.0);\n" +
                "    float rwgOverlayA = 0.0;\n" +
                "    bool rwgDebugActive = false;\n" +
                "    if (pixel.custom_alpha.y >= 0.0)\n" +
                "    {\n" +
                "        RevaleApplyWorldGlassWeather(pixel.custom.positionw, pixel.screen_position, pixel.custom.texcoord0.xy, viewVector, rwgGlassNormal, rwgGlossAdd, rwgDropRgb, rwgDropMask, rwgOverlayRgb, rwgOverlayA, rwgDebugActive);\n" +
                "    }\n" +
                "    ";

            const string postBlend =
                "    if (rwgDebugActive)\n" +
                "    {\n" +
                "        shaded.rgb = rwgOverlayRgb * rwgOverlayA;\n" +
                "        shaded.a = rwgOverlayA;\n" +
                "    }\n" +
                "    else\n" +
                "    {\n" +
                "        if (rwgDropMask > 1e-4)\n" +
                "        {\n" +
                "            float3 rwgDropLit = rwgDropRgb + shaded.rgb * 0.65;\n" +
                "            float rwgM = saturate(rwgDropMask);\n" +
                "            shaded.rgb = (1.0 - rwgM) * shaded.rgb + rwgM * (rwgDropLit * 0.96);\n" +
                "            shaded.a = lerp(shaded.a, 0.96, rwgM);\n" +
                "        }\n" +
                "        if (rwgOverlayA > 1e-4)\n" +
                "        {\n" +
                "            shaded.rgb = shaded.rgb * (1.0 - rwgOverlayA) + rwgOverlayRgb * rwgOverlayA;\n" +
                "            shaded.a = saturate(shaded.a + rwgOverlayA * (1.0 - shaded.a));\n" +
                "        }\n" +
                "    }\n" +
                "    ";

            return prefix + preCall + lightingBlock + postBlend + suffix;
        }

#if !WEATHER_NO_GAME
        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _beforeGlassPassId;
        readonly string _meshPassId;

        string _snippetHlsl;
        bool _registered;
        bool _initFailed;
        bool _faulted;
        string _initError;

        long _activeDraws;
        long _idleSkips;

        public bool IsHealthy
        {
            get
            {
                return _registered
                    && !_initFailed
                    && !_faulted
                    && _shared != null
                    && !_shared.InitFailed;
            }
        }

        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long ActiveDraws { get { return Volatile.Read(ref _activeDraws); } }
        public long IdleSkips { get { return Volatile.Read(ref _idleSkips); } }

        public WorldGlassPatch(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _beforeGlassPassId = _owner + ".BeforeTransparentGlass.WorldGlassBind";
            _meshPassId = _owner + ".MeshPassBegin.WorldGlassBind";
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
                string snippetPath = Path.Combine(_shared.ShadersRoot, "WorldGlassWeather.hlsli");
                if (!File.Exists(snippetPath))
                    throw new FileNotFoundException("WorldGlassWeather.hlsli not found", snippetPath);

                _snippetHlsl = File.ReadAllText(snippetPath);
                if (string.IsNullOrWhiteSpace(_snippetHlsl))
                    throw new InvalidOperationException("WorldGlassWeather.hlsli is empty");

                _shared.ReserveSharedSlots(_owner);
                _shared.RegisterRenderThreadTick(_owner);

                RenderBus.RegisterShaderPatch(
                    id: ShaderPatchId,
                    owner: _owner,
                    order: 50,
                    stages: ShaderStageFilter.Pixel,
                    targetRelPath: TargetShaderRelPath,
                    transform: (relPath, src) => TransformGlassPixelShader(src, _snippetHlsl));

                RenderBus.RegisterPass(
                    id: _beforeGlassPassId,
                    owner: _owner,
                    stage: RenderStage.BeforeTransparentGlass,
                    order: 10,
                    needs: PassNeeds.None,
                    callback: BindForGlass,
                    maxFaults: 3);

                RenderBus.RegisterPass(
                    id: _meshPassId,
                    owner: _owner,
                    stage: RenderStage.MeshPassBegin,
                    order: 10,
                    needs: PassNeeds.None,
                    callback: BindForGlass,
                    maxFaults: 3);

                _registered = true;
                _initError = null;
                Log("WorldGlassPatch registered on RevRenderBus (ShaderPatch='" + ShaderPatchId + "', BeforeTransparentGlass hooked=" + RenderBus.IsStageHooked(RenderStage.BeforeTransparentGlass) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "WorldGlassPatch registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
        }

        void BindForGlass(StageContext sc)
        {
            if (sc.Stage == RenderStage.MeshPassBegin)
            {
                // Strictly filter MeshPassBegin to transparent passes so opaque/shadow/foliage and
                // immediate-context MyHighlightPass never receive lingering glass resource bindings.
                if (sc.Payload == null || sc.Payload.GetType().Name.IndexOf("Transparent", StringComparison.Ordinal) < 0)
                    return;
            }

            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;

            if (!IsHealthy
                || !_shared.GpuReady
                || !_shared.HasUploadedOnce
                || cfg == null
                || !cfg.EnableWorldGlass
                || snap == null)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            bool wantGlass = snap.DebugMode == DebugOverlayMode.Glass
                || (snap.HasPlanet && (snap.HasLocalCoatingAtCamera || snap.HasActivePrecipitation));
            if (!wantGlass)
            {
                Interlocked.Increment(ref _idleSkips);
                return;
            }

            var ctx = sc.DeviceContext;
            if (ctx == null)
                return;

            try
            {
                // Do not unbind here: SE's transparent/instanced glass draw immediately follows on this context.
                _shared.BindSharedPixelResources(ctx);

                // Bind live HDR LBuffer (t65) for real world refraction through every water droplet,
                // plus non-MSAA read-only depth (t66) for foreground tool/strut anti-ghosting.
                // During SE's OIT pass, RTVs are Accum+Coverage (NOT LBuffer) and DSV is DsvRoDepth.
                var h = RenderBus.Handles;
                if (h != null)
                {
                    object gb = h.GetGBufferMain();
                    object lbuffer = sc.LBuffer ?? h.GetLiveLBuffer(gb);
                    var lbufSrv = h.GetRawSrv(lbuffer);
                    if (lbufSrv != null)
                        ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotSceneOrGb0, lbufSrv);

                    if (!sc.Msaa)
                    {
                        object depthObj = sc.DepthStencil ?? h.GetLiveDepth(gb);
                        var depthSrv = h.GetLiveDepthRawSrv(depthObj);
                        if (depthSrv != null)
                            ctx.PixelShader.SetShaderResource(SharedGpuSlotMap.SlotDepth, depthSrv);
                    }
                }

                if (sc.Stage == RenderStage.BeforeTransparentGlass)
                    Interlocked.Increment(ref _activeDraws);
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("WorldGlassPatch bind fault (layer disabled): " + ex);
            }
        }

        public void Dispose()
        {
            if (_registered)
            {
                try { RenderBus.UnregisterPass(_beforeGlassPassId); } catch { }
                try { RenderBus.UnregisterPass(_meshPassId); } catch { }
                try { RenderBus.UnregisterShaderPatch(ShaderPatchId); } catch { }
                _registered = false;
            }
        }

        void Log(string msg)
        {
            if (_log != null) _log(msg);
        }
#endif
    }
}
