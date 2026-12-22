using System;
using VRageMath;

#if !WEATHER_NO_GAME
using Sandbox.Engine.Voxels.Planet;
using Sandbox.Game.Entities;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Immutable per-planet orographic elevation cube consumed by the volumetric cloud pass (t80).
    /// Texels are R16_UNORM in D3D11 TextureCube face order (+X, -X, +Y, -Y, +Z, -Z), each face
    /// row-major (v rows, u columns). Surface radius = InnerRadius + (texel / 65535) * HeightRange.
    /// </summary>
    public sealed class OrographicTerrainData
    {
        public const int FaceSize = 128;
        public const int FaceTexels = FaceSize * FaceSize;
        public const int TotalTexels = 6 * FaceTexels;

        public readonly long PlanetEntityId;
        public readonly ushort[] Texels;
        public readonly float InnerRadius;
        public readonly float HeightRange;
        public readonly bool FromPruningTree;

        public OrographicTerrainData(long planetEntityId, ushort[] texels, float innerRadius, float heightRange, bool fromPruningTree)
        {
            if (texels == null || texels.Length != TotalTexels)
                throw new ArgumentException("texels must hold 6 x 128 x 128 R16 values", "texels");
            PlanetEntityId = planetEntityId;
            Texels = texels;
            InnerRadius = innerRadius;
            HeightRange = heightRange;
            FromPruningTree = fromPruningTree;
        }
    }

    /// <summary>
    /// Pure cube-face math shared by the extractor, the HLSL weather-map pass, and offline tests.
    /// SE heightmap faces (MyCubemapHelpers): 0=Front(-Z) 1=Back(+Z) 2=Left(+X) 3=Right(-X) 4=Up(+Y) 5=Down(-Y).
    /// D3D11 TextureCube faces: 0=+X 1=-X 2=+Y 3=-Y 4=+Z 5=-Z.
    /// Every face maps 1:1 except D3D +Y, which equals SE Up rotated 180 degrees (u,v) -> (1-u, 1-v).
    /// </summary>
    public static class OrographicTerrainMath
    {
        static readonly int[] D3DToSeFaceTable = { 2, 3, 4, 5, 1, 0 };

        public static int SeFaceForD3DFace(int d3dFace)
        {
            return D3DToSeFaceTable[d3dFace < 0 ? 0 : (d3dFace > 5 ? 5 : d3dFace)];
        }

        /// <summary>True when the D3D face stores the SE face rotated by 180 degrees.</summary>
        public static bool D3DFaceFlipsBoth(int d3dFace)
        {
            return d3dFace == 2;
        }

        /// <summary>D3D11 cube direction (unnormalized) for face + texture coordinate in [0, 1].</summary>
        public static Vector3 D3DCubeDirection(int face, float u, float v)
        {
            float s = 2f * u - 1f;
            float t = 2f * v - 1f;
            switch (face)
            {
                case 0: return new Vector3(1f, -t, -s);
                case 1: return new Vector3(-1f, -t, s);
                case 2: return new Vector3(s, 1f, t);
                case 3: return new Vector3(s, -1f, -t);
                case 4: return new Vector3(s, -t, 1f);
                default: return new Vector3(-s, -t, -1f);
            }
        }

        /// <summary>D3D11 cube face selection and texture coordinate for a direction.</summary>
        public static void D3DFaceUvFromDirection(Vector3 dir, out int face, out float u, out float v)
        {
            float ax = Math.Abs(dir.X), ay = Math.Abs(dir.Y), az = Math.Abs(dir.Z);
            float sc, tc, ma;
            if (ax >= ay && ax >= az)
            {
                ma = ax;
                if (dir.X > 0f) { face = 0; sc = -dir.Z; tc = -dir.Y; }
                else { face = 1; sc = dir.Z; tc = -dir.Y; }
            }
            else if (ay >= az)
            {
                ma = ay;
                if (dir.Y > 0f) { face = 2; sc = dir.X; tc = dir.Z; }
                else { face = 3; sc = dir.X; tc = -dir.Z; }
            }
            else
            {
                ma = az;
                if (dir.Z > 0f) { face = 4; sc = dir.X; tc = -dir.Y; }
                else { face = 5; sc = -dir.X; tc = -dir.Y; }
            }
            float inv = ma > 1e-12f ? 1f / ma : 0f;
            u = 0.5f * (sc * inv + 1f);
            v = 0.5f * (tc * inv + 1f);
        }

        /// <summary>
        /// Verbatim port of SE 1.211 MyCubemapHelpers.CalculateSampleTexcoord (Sandbox.Engine.Voxels.Planet).
        /// </summary>
        public static void SeFaceUvFromDirection(Vector3 localPos, out int face, out float u, out float v)
        {
            Vector3 a = Vector3.Abs(localPos);
            float tx, ty;
            if (a.X > a.Y)
            {
                if (a.X > a.Z)
                {
                    float num = 1f / a.X;
                    ty = -localPos.Y * num;
                    if (localPos.X > 0f) { tx = -localPos.Z * num; face = 2; }
                    else { tx = localPos.Z * num; face = 3; }
                }
                else
                {
                    float num2 = 1f / a.Z;
                    ty = -localPos.Y * num2;
                    if (localPos.Z > 0f) { tx = localPos.X * num2; face = 1; }
                    else { tx = -localPos.X * num2; face = 0; }
                }
            }
            else if (a.Y > a.Z)
            {
                float num3 = 1f / a.Y;
                ty = -localPos.Z * num3;
                if (localPos.Y > 0f) { tx = -localPos.X * num3; face = 4; }
                else { tx = localPos.X * num3; face = 5; }
            }
            else
            {
                float num4 = 1f / a.Z;
                ty = -localPos.Y * num4;
                if (localPos.Z > 0f) { tx = localPos.X * num4; face = 1; }
                else { tx = -localPos.X * num4; face = 0; }
            }
            u = (tx + 1f) * 0.5f;
            v = (ty + 1f) * 0.5f;
            if (u == 1f) u = 0.999999f;
            if (v == 1f) v = 0.999999f;
        }

        /// <summary>
        /// Max-downsamples one SE face of normalized [0, 1] heights (row-major, srcRes x srcRes) into the
        /// matching D3D face slice of <paramref name="dst"/> (R16 UNORM), applying the D3D orientation.
        /// Each destination texel takes the max over its covering source window (2x2 for 256 -> 128),
        /// so ridges are never under-represented; srcRes smaller than dstRes replicates (nearest).
        /// </summary>
        public static void DownsampleMaxToD3DFace(float[] srcMax, int srcRes, int d3dFace, ushort[] dst, int dstRes)
        {
            if (srcMax == null || dst == null || srcRes <= 0 || dstRes <= 0)
                return;
            int faceOffset = d3dFace * dstRes * dstRes;
            bool flip = D3DFaceFlipsBoth(d3dFace);
            for (int y = 0; y < dstRes; y++)
            {
                int sy0 = (y * srcRes) / dstRes;
                int sy1 = Math.Max(sy0 + 1, ((y + 1) * srcRes) / dstRes);
                for (int x = 0; x < dstRes; x++)
                {
                    int sx0 = (x * srcRes) / dstRes;
                    int sx1 = Math.Max(sx0 + 1, ((x + 1) * srcRes) / dstRes);
                    float m = 0f;
                    for (int sy = sy0; sy < sy1 && sy < srcRes; sy++)
                    {
                        int row = sy * srcRes;
                        for (int sx = sx0; sx < sx1 && sx < srcRes; sx++)
                        {
                            float h = srcMax[row + sx];
                            if (h > m) m = h;
                        }
                    }
                    int dx = flip ? (dstRes - 1 - x) : x;
                    int dy = flip ? (dstRes - 1 - y) : y;
                    dst[faceOffset + dy * dstRes + dx] = ToUnorm16(m);
                }
            }
        }

        internal static bool IsPruningLeafLayout(int faceResolution, int leafSize, uint leafResolution, int nodeCount)
        {
            return leafResolution > 0 && leafResolution <= 1024
                && faceResolution % leafSize == 0 && leafResolution == faceResolution / leafSize
                && nodeCount == (int)(leafResolution * leafResolution);
        }

        internal static void SampleFallbackFace(Func<int, int, float> sampleHeight, int resolution, float[] dst, int dstRes)
        {
            // Take the max over a 3x3 sub-grid of each cell, even for non-power-of-two faces.
            double stride = (double)resolution / dstRes;
            for (int y = 0; y < dstRes; y++)
                for (int x = 0; x < dstRes; x++)
                {
                    float max = 0f;
                    for (int sy = 0; sy < 3; sy++)
                    {
                        int py = Math.Min(resolution - 1, (int)((y + (sy + 0.5) / 3.0) * stride));
                        for (int sx = 0; sx < 3; sx++)
                        {
                            int px = Math.Min(resolution - 1, (int)((x + (sx + 0.5) / 3.0) * stride));
                            max = Math.Max(max, sampleHeight(px, py));
                        }
                    }
                    dst[y * dstRes + x] = max;
                }
        }

        public static ushort ToUnorm16(float h)
        {
            if (float.IsNaN(h) || h <= 0f) return 0;
            if (h >= 1f) return 65535;
            return (ushort)(h * 65535f + 0.5f);
        }
    }

#if !WEATHER_NO_GAME
    /// <summary>
    /// Extracts the orographic elevation cube ONCE per cloud-planet EntityId change on the game thread via
    /// the public SE 1.211 chain MyPlanet.Provider -> MyPlanetStorageProvider.Shape -> MyPlanetShapeProvider
    /// .Heightmap (MyHeightCubemap) -> Faces[0..5] -> MyHeightmapFace.PruningTree[0].Nodes (leaf max per 8x8
    /// block). Falls back to stride-sampled MyHeightmapFace.GetValuef when leaf data is missing or malformed.
    /// Keeps NO reference to the planet, shape, or heightmap.
    /// </summary>
    public sealed class OrographicTerrainMap
    {
        long _planetId;
        bool _attempted;
        float[] _faceScratch;
        volatile OrographicTerrainData _current;

        public OrographicTerrainData Current { get { return _current; } }

        public void Reset()
        {
            _planetId = 0L;
            _attempted = false;
            _current = null;
        }

        /// <summary>Game thread only. No-op unless the cloud planet changed.</summary>
        public void Update(MyPlanet planet, Action<string> log)
        {
            if (planet == null || !planet.InScene || planet.Closed || planet.MarkedForClose)
                return;
            long id = planet.EntityId;
            if (_attempted && id == _planetId)
                return;

            _planetId = id;
            _attempted = true;
            _current = null;
            try
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                OrographicTerrainData data = Extract(planet, id);
                _current = data;
                if (log != null)
                {
                    log(data != null
                        ? ("OrographicTerrainMap: planet " + id + " elevation cube ready (" + (data.FromPruningTree ? "PruningTree" : "GetValuef fallback")
                            + ", inner=" + data.InnerRadius.ToString("0") + " m, range=" + data.HeightRange.ToString("0") + " m, "
                            + ((System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).ToString("0.00") + " ms)")
                        : ("OrographicTerrainMap: planet " + id + " has no heightmap (flat fallback)"));
                }
            }
            catch (Exception ex)
            {
                _current = null;
                if (log != null)
                    log("OrographicTerrainMap: extraction failed (flat fallback): " + ex.Message);
            }
        }

        OrographicTerrainData Extract(MyPlanet planet, long id)
        {
            MyPlanetStorageProvider provider = planet.Provider;
            MyPlanetShapeProvider shape = provider != null ? provider.Shape : null;
            if (shape == null || shape.Closed)
                return null;
            MyHeightCubemap cubemap = shape.Heightmap;
            if (cubemap == null || cubemap.Faces == null || cubemap.Faces.Length < 6)
                return null;
            // Keen GetHeight scales normalized samples by MaxHillHeight - MinHillHeight and adds InnerRadius.
            float range = shape.HeightRatio;
            if (!(range > 1f))
                return null;

            var texels = new ushort[OrographicTerrainData.TotalTexels];
            bool allPruning = true;
            for (int d3dFace = 0; d3dFace < 6; d3dFace++)
            {
                MyHeightmapFace face = cubemap.Faces[OrographicTerrainMath.SeFaceForD3DFace(d3dFace)];
                if (face == null || shape.Closed)
                    return null;

                int res = face.Resolution;
                if (res <= 0)
                    return null;
                int srcRes;
                MyHeightmapFace.HeightmapLevel[] tree = face.PruningTree;
                var leaf = tree != null && tree.Length > 0 ? tree[0] : default(MyHeightmapFace.HeightmapLevel);
                var nodes = leaf.Nodes;
                if (nodes != null && OrographicTerrainMath.IsPruningLeafLayout(
                    res, MyHeightmapFace.HeightmapNode.HEIGHTMAP_LEAF_SIZE, leaf.Res, nodes.Length))
                {
                    srcRes = (int)leaf.Res;
                    EnsureScratch(srcRes);
                    for (int i = 0; i < srcRes * srcRes; i++)
                        _faceScratch[i] = nodes[i].Max;
                }
                else
                {
                    allPruning = false;
                    srcRes = Math.Min(OrographicTerrainData.FaceSize * 2, res);
                    EnsureScratch(srcRes);
                    OrographicTerrainMath.SampleFallbackFace(face.GetValuef, res, _faceScratch, srcRes);
                }

                OrographicTerrainMath.DownsampleMaxToD3DFace(_faceScratch, srcRes, d3dFace, texels, OrographicTerrainData.FaceSize);
            }

            if (shape.Closed)
                return null;
            return new OrographicTerrainData(id, texels, shape.InnerRadius, range, allPruning);
        }

        void EnsureScratch(int srcRes)
        {
            int n = srcRes * srcRes;
            if (_faceScratch == null || _faceScratch.Length < n)
                _faceScratch = new float[n];
        }
    }
#endif
}
