using System;

namespace Revale.Weather
{
    /// <summary>Deterministic periodic gradient noise, generated once per D3D device.</summary>
    public static class AuroraNoiseGenerator
    {
        public const int Size = 512;
        public const int RampSize = 256;

        // Ported from viktor-ferenczi/se-aurora (MIT License), AuroraTextures.CreateRamp.
        public static byte[] GenerateColorRamp256()
        {
            var pixels = new byte[RampSize * 4];
            var alpha = new float[RampSize];
            float peak = 0f;
            for (int i = 0; i < RampSize; i++)
            {
                float h = (float)i / (RampSize - 1);
                float rise = Smooth01((h - 0.02f) / 0.08f);
                alpha[i] = rise * (float)Math.Exp(-3.0 * h);
                if (alpha[i] > peak) peak = alpha[i];
            }
            const float bottomGreen = 1f, bottomBlue = 0.40f;
            const float topGreen = 0.27f, topBlue = 1f;
            for (int i = 0; i < RampSize; i++)
            {
                float h = (float)i / (RampSize - 1);
                float blend = Smooth01((h - 0.05f) / 0.80f);
                pixels[i * 4 + 0] = 0;
                pixels[i * 4 + 1] = (byte)ClampByte((bottomGreen + (topGreen - bottomGreen) * blend) * 255f);
                pixels[i * 4 + 2] = (byte)ClampByte((bottomBlue + (topBlue - bottomBlue) * blend) * 255f);
                pixels[i * 4 + 3] = (byte)ClampByte(alpha[i] / peak * 255f);
            }
            return pixels;
        }

        static float ClampByte(float v) { return Math.Max(0f, Math.Min(255f, v)); }
        static float Smooth01(float v)
        {
            float t = Math.Max(0f, Math.Min(1f, v));
            return t * t * (3f - 2f * t);
        }

        public static byte[] GenerateRgba512()
        {
            var pixels = new byte[Size * Size * 4];
            Fill(pixels, 0, 8, 4, 12345);
            Fill(pixels, 1, 8, 4, 54321);
            Fill(pixels, 2, 4, 3, 98765);
            Fill(pixels, 3, 4, 3, 56789);
            return pixels;
        }

        static void Fill(byte[] pixels, int channel, int basePeriod, int octaves, int seed)
        {
            var values = new float[Size * Size];
            float amplitude = 1f;
            int period = basePeriod;
            for (int octave = 0; octave < octaves; octave++)
            {
                int octSeed = seed + octave * 7919;
                var gx = new float[period * period];
                var gy = new float[period * period];
                BuildLattice(gx, gy, period, octSeed);
                float scalePerPx = (float)period / Size;
                for (int y = 0; y < Size; y++)
                {
                    float fyFull = y * scalePerPx;
                    int iy = (int)Math.Floor(fyFull);
                    float fy = fyFull - iy;
                    float sy = fy * fy * fy * (fy * (fy * 6f - 15f) + 10f);
                    int y0 = (iy % period + period) % period;
                    int y1 = (y0 + 1) % period;
                    int row0 = y0 * period;
                    int row1 = y1 * period;
                    int outRow = y * Size;
                    for (int x = 0; x < Size; x++)
                    {
                        float fxFull = x * scalePerPx;
                        int ix = (int)Math.Floor(fxFull);
                        float fx = fxFull - ix;
                        float sx = fx * fx * fx * (fx * (fx * 6f - 15f) + 10f);
                        int x0 = (ix % period + period) % period;
                        int x1 = (x0 + 1) % period;
                        int i00 = row0 + x0;
                        int i10 = row0 + x1;
                        int i01 = row1 + x0;
                        int i11 = row1 + x1;
                        float a = fx * gx[i00] + fy * gy[i00];
                        float b = (fx - 1f) * gx[i10] + fy * gy[i10];
                        float c = fx * gx[i01] + (fy - 1f) * gy[i01];
                        float d = (fx - 1f) * gx[i11] + (fy - 1f) * gy[i11];
                        values[outRow + x] += amplitude * ((a + sx * (b - a)) * (1f - sy) + (c + sx * (d - c)) * sy);
                    }
                }
                amplitude *= 0.5f;
                period *= 2;
            }
            float min = float.MaxValue, max = float.MinValue;
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] < min) min = values[i];
                if (values[i] > max) max = values[i];
            }
            float scale = max > min ? 255f / (max - min) : 0f;
            for (int i = 0; i < values.Length; i++)
                pixels[i * 4 + channel] = (byte)Math.Round((values[i] - min) * scale);
        }

        static void BuildLattice(float[] gx, float[] gy, int period, int seed)
        {
            for (int y = 0; y < period; y++)
            {
                int row = y * period;
                for (int x = 0; x < period; x++)
                {
                    uint hash;
                    unchecked
                    {
                        hash = (uint)(x * 374761393 + y * 668265263 + seed * 1274126177);
                        hash = (hash ^ (hash >> 13)) * 1274126177u;
                        hash ^= hash >> 16;
                    }
                    double angle = hash * (2.0 * Math.PI / uint.MaxValue);
                    gx[row + x] = (float)Math.Cos(angle);
                    gy[row + x] = (float)Math.Sin(angle);
                }
            }
        }
    }
}
