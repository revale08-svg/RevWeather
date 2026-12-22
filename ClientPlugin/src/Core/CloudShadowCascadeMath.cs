using System;
using System.Runtime.InteropServices;
using VRageMath;

namespace Revale.Weather
{
    [StructLayout(LayoutKind.Sequential)]
    public struct CloudShadowCascadeCbData
    {
        public const int CbByteSize = 96;
        public CbFloat4 CSNear, CSFar, CSSun, CSBasisE1, CSBasisE2, CSPlanetCtr;
    }

    public sealed class CloudShadowBasisLatch
    {
        long _planetId;
        bool _valid;
        public Vector3 Up { get; private set; }
        public Vector3 E1 { get; private set; }
        public Vector3 E2 { get; private set; }

        public void Update(long planetId, Vector3D cameraFromCenter)
        {
            double length = cameraFromCenter.Length();
            Vector3 up = length > 1.0 && !double.IsInfinity(length)
                ? new Vector3((float)(cameraFromCenter.X / length), (float)(cameraFromCenter.Y / length), (float)(cameraFromCenter.Z / length))
                : Vector3.Up;
            if (_valid && _planetId == planetId && Vector3.Dot(up, Up) >= 0.9962f)
                return;

            _planetId = planetId;
            _valid = true;
            Up = up;
            E1 = Vector3.Normalize(Vector3.Cross(Math.Abs(up.Y) < 0.92f ? Vector3.Up : Vector3.Right, up));
            E2 = Vector3.Cross(up, E1);
        }

        public void Reset() { _valid = false; }
    }

    public struct CloudShadowCascadeFrame
    {
        public CloudShadowCascadeCbData Constants;
        public double NearOriginWorldU, NearOriginWorldV, FarOriginWorldU, FarOriginWorldV;
    }

    public static class CloudShadowCascadeMath
    {
        public const int ShadowSize = 128;
        public const int SliceCount = 2;
        public const float NearHalfSpanMeters = 2400f;
        public const float FarHalfSpanMeters = 24000f;
        public const float NearTexelMeters = 37.5f;
        public const float FarTexelMeters = 375f;
        public const int MetadataFloatCount = 24;

        public static CloudShadowCascadeFrame ComputeCascade(CloudShadowBasisLatch basis, long planetId,
            Vector3D camPos, Vector3D planetCenter, Vector3 sunDir, float rBase, float[] metadata)
        {
            Vector3D camP = camPos - planetCenter;
            basis.Update(planetId, camP);
            Vector3 e1 = basis.E1, e2 = basis.E2;
            double u = camP.X * e1.X + camP.Y * e1.Y + camP.Z * e1.Z;
            double v = camP.X * e2.X + camP.Y * e2.Y + camP.Z * e2.Z;
            var result = new CloudShadowCascadeFrame
            {
                NearOriginWorldU = Snap(u, NearTexelMeters), NearOriginWorldV = Snap(v, NearTexelMeters),
                FarOriginWorldU = Snap(u, FarTexelMeters), FarOriginWorldV = Snap(v, FarTexelMeters),
            };
            sunDir = SkyCloudOctaMath.SafeNormal(sunDir, basis.Up);
            float fade = SkyCloudOctaMath.SmoothStep(-0.08f, 0.04f, Vector3.Dot(sunDir, basis.Up));
            var cb = new CloudShadowCascadeCbData
            {
                CSNear = new CbFloat4((float)(result.NearOriginWorldU - u), (float)(result.NearOriginWorldV - v), NearHalfSpanMeters, NearTexelMeters),
                CSFar = new CbFloat4((float)(result.FarOriginWorldU - u), (float)(result.FarOriginWorldV - v), FarHalfSpanMeters, FarTexelMeters),
                CSSun = new CbFloat4(sunDir.X, sunDir.Y, sunDir.Z, rBase),
                CSBasisE1 = new CbFloat4(e1.X, e1.Y, e1.Z, 1f),
                CSBasisE2 = new CbFloat4(e2.X, e2.Y, e2.Z, fade),
                CSPlanetCtr = new CbFloat4((float)-camP.X, (float)-camP.Y, (float)-camP.Z, (float)(camP.Length() - rBase)),
            };
            result.Constants = cb;
            Write(metadata, 0, cb.CSNear);
            Write(metadata, 4, cb.CSFar);
            Write(metadata, 8, cb.CSSun);
            Write(metadata, 12, cb.CSBasisE1);
            Write(metadata, 16, cb.CSBasisE2);
            Write(metadata, 20, cb.CSPlanetCtr);
            return result;
        }

        static double Snap(double value, double texel) { return Math.Floor(value / texel + 0.5) * texel; }

        static void Write(float[] metadata, int offset, CbFloat4 v)
        {
            metadata[offset] = v.X;
            metadata[offset + 1] = v.Y;
            metadata[offset + 2] = v.Z;
            metadata[offset + 3] = v.W;
        }
    }
}
