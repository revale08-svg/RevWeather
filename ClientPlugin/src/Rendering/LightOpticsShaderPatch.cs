using System;

#if !WEATHER_NO_GAME
using System.IO;
using RevRenderBus;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Phase 6 (Physically Based Light Optics): Patches SE 1.211 Lighting/LightSpot.hlsl and
    /// Lighting/LightPoint.hlsl via RevRenderBus.RegisterShaderPatch to evaluate Frostbite
    /// squared angular penumbra, Jimenez IGN-rotated soft PCF shadows, and Karis sphere
    /// representative-point area-light speculars using SE's existing MyLightLayout._pad fields
    /// with zero extra GPU buffers or register slots and bit-exact vanilla passthrough at _pad == 0.
    /// </summary>
    public sealed class LightOpticsShaderPatch
#if !WEATHER_NO_GAME
        : IDisposable
#endif
    {
        public const string SpotPatchId = "RevaleWeather.LightSpot";
        public const string PointPatchId = "RevaleWeather.LightPoint";
        public const string SpotTargetRelPath = "Lighting/LightSpot.hlsl";
        public const string PointTargetRelPath = "Lighting/LightPoint.hlsl";

        const string SpotMarkerToken = "RevaleEvalSpotPenumbraMask";
        const string PointMarkerToken = "RevaleCalcAreaLightRadiance";

        /// <summary>
        /// Pure idempotent HLSL transformer for live GameContent/Shaders/Lighting/LightSpot.hlsl.
        /// Compiled in both WEATHER_NO_GAME unit tests and the live Pulsar plugin.
        /// Returns <paramref name="source"/> unmodified if already patched or if any anchor is missing.
        /// </summary>
        public static string TransformSpotLightShader(string source, string snippetHlsl)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(snippetHlsl))
                return source;

            // Idempotency guard
            if (source.IndexOf(SpotMarkerToken, StringComparison.Ordinal) >= 0)
                return source;

            string norm = source.Replace("\r\n", "\n");

            const string psAnchor = "void __pixel_shader(";
            const string maskAnchor = "float3 mask = ReflectorMask.Sample(TextureSampler, smPos.xy).rrr;";
            const string pcfAnchor = "PCF_SHADOW_SAMPLES[i].xy";
            const string outputAnchor = "output = light_factor * CalculateLight(surface, L, Spotlight.color, 1, Spotlight.glossFactor, Spotlight.diffuseFactor * attenuation.y);";

            int psIdx = norm.IndexOf(psAnchor, StringComparison.Ordinal);
            if (psIdx < 0)
                return source;

            int maskIdx = norm.IndexOf(maskAnchor, psIdx, StringComparison.Ordinal);
            int pcfIdx = norm.IndexOf(pcfAnchor, psIdx, StringComparison.Ordinal);
            int outputIdx = norm.IndexOf(outputAnchor, psIdx, StringComparison.Ordinal);
            if (maskIdx < 0 || pcfIdx < 0 || outputIdx < 0)
                return source;

            string cleanSnippet = snippetHlsl.Replace("\r\n", "\n").TrimEnd() + "\n\n";
            string header = norm.Substring(0, psIdx);
            string body = norm.Substring(psIdx);

            const string maskReplacement =
                "float3 mask = ReflectorMask.Sample(TextureSampler, smPos.xy).rrr;\n" +
                "    mask = RevaleEvalSpotPenumbraMask(ldac, Spotlight.apertureCos, Spotlight._pad2, mask);";

            const string pcfReplacement =
                "RevaleRotatePcfOffset(PCF_SHADOW_SAMPLES[i].xy, svPos.xy, Spotlight._pad3, distance)";

            const string outputReplacement =
                "if (Spotlight._pad3 > 0.0)\n" +
                "        output = light_factor * RevaleCalcAreaLightRadiance(surface.albedo, surface.f0, surface.gloss, surface.N, surface.V, surfaceToLight, distance, Spotlight.color, Spotlight.glossFactor, Spotlight.diffuseFactor * attenuation.y, Spotlight._pad3);\n" +
                "    else\n" +
                "        output = light_factor * CalculateLight(surface, L, Spotlight.color, 1, Spotlight.glossFactor, Spotlight.diffuseFactor * attenuation.y);";

            body = ReplaceFirst(body, maskAnchor, maskReplacement);
            body = ReplaceFirst(body, pcfAnchor, pcfReplacement);
            body = ReplaceFirst(body, outputAnchor, outputReplacement);

            return header + cleanSnippet + body;
        }

        /// <summary>
        /// Pure idempotent HLSL transformer for live GameContent/Shaders/Lighting/LightPoint.hlsl.
        /// Preserves the un-normalized view-space vector <c>light.positionView - input.positionView</c>
        /// as <c>rlo_surfaceToLight</c> before <c>L /= distance;</c> and passes unit lightColor to
        /// <c>RevaleCalcAreaLightRadiance</c> (since <c>light.color</c> is already folded into <c>light_factor</c>).
        /// </summary>
        public static string TransformPointLightShader(string source, string snippetHlsl)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(snippetHlsl))
                return source;

            // Idempotency guard
            if (source.IndexOf(PointMarkerToken, StringComparison.Ordinal) >= 0)
                return source;

            string norm = source.Replace("\r\n", "\n");

            const string psAnchor = "void __pixel_shader(";
            const string surfaceToLightAnchor = "float3 L = light.positionView - input.positionView;";
            const string radianceAnchor = "acc += light_factor * MaterialRadiance(input.albedo, 1, input.f0, input.gloss * light.glossFactor, N, L, V, H, light.diffuseFactor * attenuation.y);";

            int psIdx = norm.IndexOf(psAnchor, StringComparison.Ordinal);
            if (psIdx < 0)
                return source;

            int stlIdx = norm.IndexOf(surfaceToLightAnchor, psIdx, StringComparison.Ordinal);
            int radIdx = norm.IndexOf(radianceAnchor, psIdx, StringComparison.Ordinal);
            if (stlIdx < 0 || radIdx < 0 || radIdx <= stlIdx)
                return source;

            string cleanSnippet = snippetHlsl.Replace("\r\n", "\n").TrimEnd() + "\n\n";
            string header = norm.Substring(0, psIdx);
            string body = norm.Substring(psIdx);

            const string surfaceToLightReplacement =
                "float3 rlo_surfaceToLight = light.positionView - input.positionView;\n" +
                "\t\tfloat3 L = rlo_surfaceToLight;";

            const string radianceReplacement =
                "if (light._pad1 > 0.0)\n" +
                "                    acc += light_factor * RevaleCalcAreaLightRadiance(input.albedo, input.f0, input.gloss, N, V, rlo_surfaceToLight, distance, float3(1.0, 1.0, 1.0), light.glossFactor, light.diffuseFactor * attenuation.y, light._pad1);\n" +
                "                else\n" +
                "                    acc += light_factor * MaterialRadiance(input.albedo, 1, input.f0, input.gloss * light.glossFactor, N, L, V, H, light.diffuseFactor * attenuation.y);";

            body = ReplaceFirst(body, surfaceToLightAnchor, surfaceToLightReplacement);
            body = ReplaceFirst(body, radianceAnchor, radianceReplacement);

            return header + cleanSnippet + body;
        }

        static string ReplaceFirst(string text, string search, string replacement)
        {
            int idx = text.IndexOf(search, StringComparison.Ordinal);
            if (idx < 0)
                return text;
            return text.Substring(0, idx) + replacement + text.Substring(idx + search.Length);
        }

#if !WEATHER_NO_GAME
        readonly string _shadersRoot;
        readonly Action<string> _log;
        readonly string _owner;

        string _snippetHlsl;
        bool _registered;
        bool _initFailed;
        string _initError;

        public bool IsHealthy { get { return _registered && !_initFailed; } }
        public string InitError { get { return _initError; } }

        public LightOpticsShaderPatch(string shadersRoot, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            _shadersRoot = shadersRoot ?? string.Empty;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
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

            bool spotRegistered = false;
            try
            {
                if (string.IsNullOrWhiteSpace(_shadersRoot))
                    throw new InvalidOperationException("Shaders root path is empty");

                string snippetPath = Path.Combine(_shadersRoot, "LightOpticsCommon.hlsli");
                if (!File.Exists(snippetPath))
                    throw new FileNotFoundException("LightOpticsCommon.hlsli not found", snippetPath);

                _snippetHlsl = File.ReadAllText(snippetPath);
                if (string.IsNullOrWhiteSpace(_snippetHlsl))
                    throw new InvalidOperationException("LightOpticsCommon.hlsli is empty");

                RenderBus.RegisterShaderPatch(
                    id: SpotPatchId,
                    owner: _owner,
                    order: 50,
                    stages: ShaderStageFilter.Pixel,
                    targetRelPath: SpotTargetRelPath,
                    transform: (relPath, src) => TransformSpotLightShader(src, _snippetHlsl));
                spotRegistered = true;

                RenderBus.RegisterShaderPatch(
                    id: PointPatchId,
                    owner: _owner,
                    order: 50,
                    stages: ShaderStageFilter.Pixel,
                    targetRelPath: PointTargetRelPath,
                    transform: (relPath, src) => TransformPointLightShader(src, _snippetHlsl));

                _registered = true;
                _initFailed = false;
                _initError = null;
                Log("LightOpticsShaderPatch registered on RevRenderBus (Spot='" + SpotPatchId + "', Point='" + PointPatchId + "')");
                return true;
            }
            catch (Exception ex)
            {
                if (spotRegistered)
                {
                    try { RenderBus.UnregisterShaderPatch(SpotPatchId); } catch { }
                }
                _initFailed = true;
                _initError = "LightOpticsShaderPatch registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void Dispose()
        {
            if (_registered)
            {
                try { RenderBus.UnregisterShaderPatch(PointPatchId); } catch { }
                try { RenderBus.UnregisterShaderPatch(SpotPatchId); } catch { }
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
