using System;

namespace Revale.Weather
{
    public static class EnvironmentalTemperatureCore
    {
        static float Clamp01(float x) { return !(x > 0f) ? 0f : (x > 1f ? 1f : x); }

        static float Smoothstep(float lo, float hi, float x)
        {
            float t = Clamp01((x - lo) / (hi - lo));
            return t * t * (3f - 2f * t);
        }

        public static float ComputeAdjustedTemperature(float vanillaTemp, float altitudeAboveSeaM,
            float maxHillHeightM, float airDensity01, float absLatitude01, bool isSnowOrIceSurface,
            float submergedDepthM, bool enabled)
        {
            if (!enabled || float.IsNaN(vanillaTemp) || float.IsInfinity(vanillaTemp) || vanillaTemp <= 0f)
                return vanillaTemp;
            if (float.IsNaN(airDensity01) || float.IsInfinity(airDensity01)) airDensity01 = 0f;
            float atmoFactor = Smoothstep(0.01f, 0.08f, airDensity01);
            float ceiling = Math.Max(2400f, maxHillHeightM * 0.5f);
            float dAlt = -0.24f * atmoFactor * Smoothstep(500f, ceiling, altitudeAboveSeaM);
            float dSnow = isSnowOrIceSurface ? -0.15f : 0f;
            float dLat = -0.10f * Smoothstep(0.62f, 0.90f, absLatitude01);
            float depthWeight = Smoothstep(0.25f, 1.5f, submergedDepthM);
            float dWater = depthWeight * (-0.14f - 0.08f * Smoothstep(0.45f, 0.85f, absLatitude01));
            float adjusted = vanillaTemp + dAlt + dSnow + dLat + dWater;
            return Math.Min(vanillaTemp, Math.Max(0.02f, adjusted));
        }

        public static bool IsSnowOrIceMaterialName(string subtypeName)
        {
            return !string.IsNullOrEmpty(subtypeName)
                && (subtypeName.IndexOf("Snow", StringComparison.OrdinalIgnoreCase) >= 0
                    || subtypeName.IndexOf("Ice", StringComparison.OrdinalIgnoreCase) >= 0
                    || subtypeName.IndexOf("Frost", StringComparison.OrdinalIgnoreCase) >= 0
                    || subtypeName.IndexOf("Glacier", StringComparison.OrdinalIgnoreCase) >= 0
                    || subtypeName.IndexOf("Permafrost", StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }
}
