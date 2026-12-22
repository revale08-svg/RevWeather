using System;
using System.Collections.Generic;
using VRageMath;

namespace Revale.Weather
{
    public struct RoomGridInput
    {
        public MatrixD WorldMatrix;
        public double GridSize;
        public Vector3I[] Cells;
        /// <summary>Optional per-cell stable room ids (same length as <see cref="Cells"/>); null preserves legacy .W=0 packing.</summary>
        public ushort[] CellRoomIds;
        /// <summary>
        /// Render-thread actor id from <c>grid.Render.GetRenderObjectID()</c>.
        /// <see cref="uint.MaxValue"/> means no render object (sim-pair fallback only).
        /// </summary>
        public uint RenderObjectId;
    }
    /// <summary>
    /// Oriented bounding box (OBB) for an airtight room or enclosed cockpit in world coordinates.
    /// </summary>
    public struct RoomGpuBox
    {
        public Vector3D Center;
        public Vector3 AxisX;
        public Vector3 AxisY;
        public Vector3 AxisZ;
        public Vector3 HalfExtents;

        public static RoomGpuBox FromWorldMatrix(MatrixD worldMatrix, Vector3D localCenter, Vector3 halfExtents)
        {
            Vector3D ax = worldMatrix.Right;
            Vector3D ay = worldMatrix.Up;
            Vector3D az = worldMatrix.Backward;
            ax = ax.LengthSquared() > 1e-12 ? Vector3D.Normalize(ax) : Vector3D.Right;
            ay = ay.LengthSquared() > 1e-12 ? Vector3D.Normalize(ay) : Vector3D.Up;
            az = az.LengthSquared() > 1e-12 ? Vector3D.Normalize(az) : Vector3D.Backward;

            return new RoomGpuBox
            {
                Center = worldMatrix.Translation + ax * localCenter.X + ay * localCenter.Y + az * localCenter.Z,
                AxisX = new Vector3((float)ax.X, (float)ax.Y, (float)ax.Z),
                AxisY = new Vector3((float)ay.X, (float)ay.Y, (float)ay.Z),
                AxisZ = new Vector3((float)az.X, (float)az.Y, (float)az.Z),
                HalfExtents = new Vector3(
                    Math.Abs(halfExtents.X),
                    Math.Abs(halfExtents.Y),
                    Math.Abs(halfExtents.Z)),
            };
        }

        public static RoomGpuBox FromCellBounds(MatrixD worldMatrix, double gridSize, Vector3I minCell, Vector3I maxCell)
        {
            double s = gridSize > 1e-4 ? gridSize : 2.5;
            Vector3D localCenter = new Vector3D(
                0.5 * (minCell.X + maxCell.X) * s,
                0.5 * (minCell.Y + maxCell.Y) * s,
                0.5 * (minCell.Z + maxCell.Z) * s);
            Vector3 halfExtents = new Vector3(
                (float)((0.5 * (maxCell.X - minCell.X) + 0.5) * s),
                (float)((0.5 * (maxCell.Y - minCell.Y) + 0.5) * s),
                (float)((0.5 * (maxCell.Z - minCell.Z) + 0.5) * s));
            return FromWorldMatrix(worldMatrix, localCenter, halfExtents);
        }
    }

    /// <summary>
    /// Snapshot of nearby airtight grids (exact voxel cells for GPU RoomMask) and room OBBs.
    /// Read-only to consumers; AirtightRoomScanner re-initializes ring-paired instances in place (G11),
    /// bumping <see cref="Version"/> on every publish so render-side change detection stays exact.
    /// </summary>
    public sealed class RoomMaskSnapshot
    {
        public static readonly RoomMaskSnapshot Empty =
            new RoomMaskSnapshot(new RoomGridInput[0], 0, 0, new RoomGpuBox[0], 0);

        static long _versionCounter;
        static long _topologyVersionCounter;

        public RoomGridInput[] Grids { get; private set; }
        public int ActiveGridCount { get; private set; }
        public int ActiveCellCount { get; private set; }
        public RoomGpuBox[] RoomBoxes { get; private set; }
        public int RoomBoxCount { get; private set; }
        /// <summary>Bumped on EVERY publish (pose-only refreshes included).</summary>
        public long Version { get; private set; }
        /// <summary>
        /// Route 7A: bumped ONLY when room topology changes (grid set / ordering / cell arrays / grid size).
        /// A grid that merely moved or rotated keeps its topology version, so the GPU room-cell payload is
        /// rebuilt and re-sorted only on real topology edits while the cheap per-grid pose headers refresh
        /// every render frame.
        /// </summary>
        public long TopologyVersion { get; private set; }
        /// <summary>
        /// Camera position captured on the same simulation tick as <see cref="RoomGridInput.WorldMatrix"/>.
        /// The sim-thread fallback pair is <c>(WorldMatrix, CaptureCameraPos)</c>. Never pair this with a render-thread camera.
        /// </summary>
        public Vector3D CaptureCameraPos { get; private set; }

        public RoomMaskSnapshot(
            RoomGridInput[] grids,
            int activeGridCount,
            int activeCellCount,
            RoomGpuBox[] roomBoxes,
            int roomBoxCount)
        {
            Set(grids, activeGridCount, activeCellCount, roomBoxes, roomBoxCount);
        }

        internal void Set(
            RoomGridInput[] grids,
            int activeGridCount,
            int activeCellCount,
            RoomGpuBox[] roomBoxes,
            int roomBoxCount)
        {
            Set(grids, activeGridCount, activeCellCount, roomBoxes, roomBoxCount, 0L);
        }

        /// <summary>
        /// <paramref name="keepTopologyVersion"/> &gt; 0 republishes an unchanged topology (pose-only refresh);
        /// any other value allocates a fresh topology version.
        /// </summary>
        internal void Set(
            RoomGridInput[] grids,
            int activeGridCount,
            int activeCellCount,
            RoomGpuBox[] roomBoxes,
            int roomBoxCount,
            long keepTopologyVersion)
        {
            Set(grids, activeGridCount, activeCellCount, roomBoxes, roomBoxCount, keepTopologyVersion, default(Vector3D));
        }

        /// <summary>
        /// <paramref name="keepTopologyVersion"/> &gt; 0 republishes an unchanged topology (pose-only refresh).
        /// <paramref name="captureCameraPos"/> is the eye on this same simulation tick.
        /// </summary>
        internal void Set(
            RoomGridInput[] grids,
            int activeGridCount,
            int activeCellCount,
            RoomGpuBox[] roomBoxes,
            int roomBoxCount,
            long keepTopologyVersion,
            Vector3D captureCameraPos)
        {
            Grids = grids ?? (Empty != null ? Empty.Grids : new RoomGridInput[0]);
            ActiveGridCount = activeGridCount < 0 ? 0 : activeGridCount;
            ActiveCellCount = activeCellCount < 0 ? 0 : activeCellCount;
            RoomBoxes = roomBoxes ?? (Empty != null ? Empty.RoomBoxes : new RoomGpuBox[0]);
            RoomBoxCount = roomBoxCount < 0 ? 0 : roomBoxCount;
            CaptureCameraPos = captureCameraPos;
            Version = System.Threading.Interlocked.Increment(ref _versionCounter);
            TopologyVersion = keepTopologyVersion > 0L
                ? keepTopologyVersion
                : System.Threading.Interlocked.Increment(ref _topologyVersionCounter);
        }
    }

    /// <summary>
    /// Snapshot of the 128x128 gravity-aligned overhead RoofHeightmap. Read-only to consumers;
    /// RoofHeightScanner re-initializes ring-paired instances in place (G10) with a bumped Version.
    /// </summary>
    public sealed class RoofHeightSnapshot
    {
        public float[] Heights { get; private set; }
        public float CamOffsetU { get; private set; }
        public float CamOffsetV { get; private set; }
        public float CamAltRel { get; private set; }
        public Vector3 RoofUp { get; private set; }
        public Vector3 RoofE1 { get; private set; }
        public Vector3 RoofE2 { get; private set; }
        public Vector3D PlanetCenter { get; private set; }
        public double RefRadius { get; private set; }
        public double CenterU { get; private set; }
        public double CenterV { get; private set; }
        public Vector3D SnapshotCamPos { get; private set; }
        public bool HasWorldFrame { get; private set; }
        public bool Valid { get; private set; }
        public int Version { get; private set; }

        public RoofHeightSnapshot(
            float[] heights,
            float camOffsetU,
            float camOffsetV,
            float camAltRel,
            Vector3 roofUp,
            Vector3 roofE1,
            Vector3 roofE2,
            bool valid,
            int version)
            : this(
                heights, camOffsetU, camOffsetV, camAltRel,
                roofUp, roofE1, roofE2,
                Vector3D.Zero, 0.0, 0.0, 0.0, Vector3D.Zero, false,
                valid, version)
        {
        }

        public RoofHeightSnapshot(
            float[] heights,
            float camOffsetU,
            float camOffsetV,
            float camAltRel,
            Vector3 roofUp,
            Vector3 roofE1,
            Vector3 roofE2,
            Vector3D planetCenter,
            double refRadius,
            double centerU,
            double centerV,
            Vector3D snapshotCamPos,
            bool hasWorldFrame,
            bool valid,
            int version)
        {
            Set(heights, camOffsetU, camOffsetV, camAltRel, roofUp, roofE1, roofE2,
                planetCenter, refRadius, centerU, centerV, snapshotCamPos, hasWorldFrame, valid, version);
        }

        internal void Set(
            float[] heights,
            float camOffsetU,
            float camOffsetV,
            float camAltRel,
            Vector3 roofUp,
            Vector3 roofE1,
            Vector3 roofE2,
            Vector3D planetCenter,
            double refRadius,
            double centerU,
            double centerV,
            Vector3D snapshotCamPos,
            bool hasWorldFrame,
            bool valid,
            int version)
        {
            Heights = heights;
            CamOffsetU = camOffsetU;
            CamOffsetV = camOffsetV;
            CamAltRel = camAltRel;
            RoofUp = roofUp;
            RoofE1 = roofE1;
            RoofE2 = roofE2;
            PlanetCenter = planetCenter;
            RefRadius = refRadius;
            CenterU = centerU;
            CenterV = centerV;
            SnapshotCamPos = snapshotCamPos;
            HasWorldFrame = hasWorldFrame;
            Valid = valid;
            Version = version;
        }

        public static RoofHeightSnapshot FromGridState(
            RoofGridState grid,
            Vector3D cameraPos,
            float camAltRel,
            int version,
            float[] heightsBuffer = null,
            RoofHeightSnapshot reuse = null)
        {
            if (grid == null)
                return null;

            float[] buf = heightsBuffer;
            if (buf == null)
            {
                buf = new float[RoofGridState.TotalCells];
                Buffer.BlockCopy(grid.Heights, 0, buf, 0, RoofGridState.TotalCells * sizeof(float));
            }

            float camOffU, camOffV;
            grid.GetCameraRoofOriginOffset(cameraPos, out camOffU, out camOffV);

            Vector3 up = new Vector3((float)grid.PlanetUp.X, (float)grid.PlanetUp.Y, (float)grid.PlanetUp.Z);
            Vector3 e1 = new Vector3((float)grid.PlanetE1.X, (float)grid.PlanetE1.Y, (float)grid.PlanetE1.Z);
            Vector3 e2 = new Vector3((float)grid.PlanetE2.X, (float)grid.PlanetE2.Y, (float)grid.PlanetE2.Z);
            if (reuse != null)
            {
                reuse.Set(buf, camOffU, camOffV, camAltRel, up, e1, e2,
                    grid.PlanetCenter, grid.RefRadius, grid.CenterU, grid.CenterV, cameraPos,
                    true, grid.Initialized, version);
                return reuse;
            }

            return new RoofHeightSnapshot(
                buf,
                camOffU,
                camOffV,
                camAltRel,
                up,
                e1,
                e2,
                grid.PlanetCenter,
                grid.RefRadius,
                grid.CenterU,
                grid.CenterV,
                cameraPos,
                hasWorldFrame: true,
                valid: grid.Initialized,
                version: version);
        }
    }

    public sealed class CellComparer : IComparer<Vector3I>
    {
        public static readonly CellComparer Instance = new CellComparer();

        public int Compare(Vector3I a, Vector3I b)
        {
            int c = a.X.CompareTo(b.X);
            if (c != 0) return c;
            c = a.Y.CompareTo(b.Y);
            if (c != 0) return c;
            return a.Z.CompareTo(b.Z);
        }
    }

    /// <summary>
    /// Pure GPU-layout packing and CPU verification math for Layer 1 (exact airtight RoomMask).
    /// Layout matches WeatherCommon.hlsli StructuredBuffer&lt;float4&gt; RoomMask : register(t68):
    ///   [0]               = (gridCount, totalCells, 0, 0)
    ///   [1 + g*7 + 0]     = (gridOriginCamRel.xyz, invGridSize)
    ///   [1 + g*7 + 1]     = (axisX.xyz, 0)
    ///   [1 + g*7 + 2]     = (axisY.xyz, 0)
    ///   [1 + g*7 + 3]     = (axisZ.xyz, 0)
    ///   [1 + g*7 + 4]     = (minX, minY, minZ, cellStartIndex)
    ///   [1 + g*7 + 5]     = (maxX, maxY, maxZ, cellCount)
    ///   [1 + g*7 + 6]     = (boundCenterCamRel.xyz, boundRadiusSq)
    ///   [CellsOffset + i] = (cellX, cellY, cellZ, roomIdOr0) sorted lexicographically (X, Y, Z)
    /// </summary>
    public static class ShelterData
    {
        public const int MaxGrids = 16;
        public const int HeaderFloat4s = 7;
        public const int MaxCells = 32768;
        public const int CellsOffset = 1 + MaxGrids * HeaderFloat4s;
        public const int BufferFloat4Count = CellsOffset + MaxCells;
        public const double NormalSurfaceOffsetMeters = 0.25;

        [ThreadStatic]
        static Vector3I[] _sortScratch;

        [ThreadStatic]
        static ushort[] _sortRoomIdsScratch;

        /// <summary>
        /// Deterministic non-zero room id in [1, 65535] from grid id and room min cell (FNV-1a + optional collision probe).
        /// </summary>
        public static ushort ComputeStableRoomId(long gridEntityId, Vector3I minCell, HashSet<ushort> usedInGrid)
        {
            uint h = 2166136261u;
            h = FnvaMix(h, (ulong)gridEntityId);
            h = FnvaMix(h, (uint)minCell.X);
            h = FnvaMix(h, (uint)minCell.Y);
            h = FnvaMix(h, (uint)minCell.Z);

            ushort id = (ushort)((h % 65535u) + 1u);
            if (usedInGrid == null)
                return id;

            for (int probe = 0; probe < 65535; probe++)
            {
                if (!usedInGrid.Contains(id))
                {
                    usedInGrid.Add(id);
                    return id;
                }
                id = (ushort)((id % 65535) + 1);
            }

            usedInGrid.Add(id);
            return id;
        }

        static uint FnvaMix(uint h, ulong v)
        {
            unchecked
            {
                h ^= (uint)(v & 0xFFFFFFFFUL);
                h *= 16777619u;
                h ^= (uint)(v >> 32);
                return h * 16777619u;
            }
        }

        static uint FnvaMix(uint h, uint v)
        {
            unchecked
            {
                h ^= v;
                return h * 16777619u;
            }
        }

        public static void BuildRoomBuffer(IReadOnlyList<RoomGridInput> grids, Vector4[] dest, out int gridCount, out int totalCells)
        {
            BuildRoomBuffer(grids, Vector3D.Zero, dest, out gridCount, out totalCells);
        }

        public static void BuildRoomBuffer(IReadOnlyList<RoomGridInput> grids, Vector3D cameraPos, Vector4[] dest, out int gridCount, out int totalCells)
        {
            int count = grids != null ? grids.Count : 0;
            BuildRoomBufferCore(grids, count, cameraPos, dest, out gridCount, out totalCells);
        }

        public static void BuildRoomBuffer(RoomMaskSnapshot roomMask, Vector3D cameraPos, Vector4[] dest, out int gridCount, out int totalCells)
        {
            BuildRoomBuffer(roomMask, cameraPos, dest, null, out gridCount, out totalCells);
        }

        /// <summary>
        /// Route 7A topology pack. <paramref name="packedSourceIndex"/> (optional, length &gt;= <see cref="MaxGrids"/>)
        /// receives the packed-slot -&gt; input-grid index mapping so <see cref="RefreshRoomBufferPose"/> can rewrite
        /// the pose headers of the very same grids without re-sorting or re-uploading any room cell.
        /// </summary>
        public static void BuildRoomBuffer(
            RoomMaskSnapshot roomMask,
            Vector3D cameraPos,
            Vector4[] dest,
            int[] packedSourceIndex,
            out int gridCount,
            out int totalCells)
        {
            BuildRoomBuffer(roomMask, cameraPos, dest, packedSourceIndex, null, null, out gridCount, out totalCells);
        }

        /// <summary>
        /// Same pack as the overload above. When <paramref name="pairedWorldBySource"/> and
        /// <paramref name="pairedCameraBySource"/> are both non-null, header pose for input index
        /// <c>i</c> uses that already-paired world/camera instead of <c>gi.WorldMatrix</c> and
        /// <paramref name="cameraPos"/>. Callers must never store a mixed-timestamp pair in those arrays.
        /// <paramref name="cameraPos"/> is only the unpaired fallback and must be the sim-tick camera
        /// when the stored world matrices are sim-thread.
        /// </summary>
        public static void BuildRoomBuffer(
            RoomMaskSnapshot roomMask,
            Vector3D cameraPos,
            Vector4[] dest,
            int[] packedSourceIndex,
            MatrixD[] pairedWorldBySource,
            Vector3D[] pairedCameraBySource,
            out int gridCount,
            out int totalCells)
        {
            if (roomMask == null || roomMask.ActiveGridCount <= 0)
            {
                BuildRoomBufferCore(null, 0, cameraPos, dest, packedSourceIndex, pairedWorldBySource, pairedCameraBySource, out gridCount, out totalCells);
                return;
            }
            BuildRoomBufferCore(roomMask.Grids, roomMask.ActiveGridCount, cameraPos, dest, packedSourceIndex, pairedWorldBySource, pairedCameraBySource, out gridCount, out totalCells);
        }

        static void BuildRoomBufferCore(IReadOnlyList<RoomGridInput> grids, int inputGridCount, Vector3D cameraPos, Vector4[] dest, out int gridCount, out int totalCells)
        {
            BuildRoomBufferCore(grids, inputGridCount, cameraPos, dest, null, null, null, out gridCount, out totalCells);
        }

        static void BuildRoomBufferCore(
            IReadOnlyList<RoomGridInput> grids,
            int inputGridCount,
            Vector3D cameraPos,
            Vector4[] dest,
            int[] packedSourceIndex,
            MatrixD[] pairedWorldBySource,
            Vector3D[] pairedCameraBySource,
            out int gridCount,
            out int totalCells)
        {
            gridCount = 0;
            totalCells = 0;
            if (dest == null || dest.Length < BufferFloat4Count)
                throw new ArgumentException("dest must have at least BufferFloat4Count elements", "dest");

            dest[0] = Vector4.Zero;
            if (grids == null || inputGridCount <= 0)
                return;

            int limit = Math.Min(inputGridCount, grids.Count);
            int cellCursor = 0;

            for (int i = 0; i < limit && gridCount < MaxGrids; i++)
            {
                RoomGridInput g = grids[i];
                if (g.Cells == null || g.Cells.Length == 0 || g.GridSize <= 1e-4 || double.IsNaN(g.GridSize) || double.IsInfinity(g.GridSize))
                    continue;
                if (cellCursor + g.Cells.Length > MaxCells)
                    continue;

                bool hasRoomIds = g.CellRoomIds != null && g.CellRoomIds.Length == g.Cells.Length;
                Vector3I[] sortedCells;
                ushort[] sortedRoomIds;
                EnsureSortedCellsAndRoomIds(g.Cells, hasRoomIds ? g.CellRoomIds : null, g.Cells.Length, out sortedCells, out sortedRoomIds);
                int len = g.Cells.Length;

                Vector3I minC = sortedCells[0];
                Vector3I maxC = sortedCells[0];
                for (int k = 1; k < len; k++)
                {
                    Vector3I c = sortedCells[k];
                    if (c.X < minC.X) minC.X = c.X;
                    if (c.Y < minC.Y) minC.Y = c.Y;
                    if (c.Z < minC.Z) minC.Z = c.Z;
                    if (c.X > maxC.X) maxC.X = c.X;
                    if (c.Y > maxC.Y) maxC.Y = c.Y;
                    if (c.Z > maxC.Z) maxC.Z = c.Z;
                }

                MatrixD poseWorld;
                Vector3D poseCam;
                ResolveGridPose(g, i, cameraPos, pairedWorldBySource, pairedCameraBySource, out poseWorld, out poseCam);
                Vector3D originCamRel = poseWorld.Translation - poseCam;
                Vector3D ax = SafeNormalize(poseWorld.Right, Vector3D.Right);
                Vector3D ay = SafeNormalize(poseWorld.Up, Vector3D.Up);
                Vector3D az = SafeNormalize(poseWorld.Backward, Vector3D.Backward);

                Vector3D localMid = new Vector3D(
                    0.5 * (minC.X + maxC.X) * g.GridSize,
                    0.5 * (minC.Y + maxC.Y) * g.GridSize,
                    0.5 * (minC.Z + maxC.Z) * g.GridSize);
                Vector3D boundCenter = originCamRel + ax * localMid.X + ay * localMid.Y + az * localMid.Z;
                double hx = (0.5 * (maxC.X - minC.X) + 1.0) * g.GridSize;
                double hy = (0.5 * (maxC.Y - minC.Y) + 1.0) * g.GridSize;
                double hz = (0.5 * (maxC.Z - minC.Z) + 1.0) * g.GridSize;
                float boundRadiusSq = (float)(hx * hx + hy * hy + hz * hz);

                int hBase = 1 + gridCount * HeaderFloat4s;
                dest[hBase + 0] = new Vector4((float)originCamRel.X, (float)originCamRel.Y, (float)originCamRel.Z, (float)(1.0 / g.GridSize));
                dest[hBase + 1] = new Vector4((float)ax.X, (float)ax.Y, (float)ax.Z, 0f);
                dest[hBase + 2] = new Vector4((float)ay.X, (float)ay.Y, (float)ay.Z, 0f);
                dest[hBase + 3] = new Vector4((float)az.X, (float)az.Y, (float)az.Z, 0f);
                dest[hBase + 4] = new Vector4(minC.X, minC.Y, minC.Z, cellCursor);
                dest[hBase + 5] = new Vector4(maxC.X, maxC.Y, maxC.Z, len);
                dest[hBase + 6] = new Vector4((float)boundCenter.X, (float)boundCenter.Y, (float)boundCenter.Z, boundRadiusSq);

                if (packedSourceIndex != null && gridCount < packedSourceIndex.Length)
                    packedSourceIndex[gridCount] = i;

                for (int k = 0; k < len; k++)
                {
                    float w = sortedRoomIds != null ? (float)sortedRoomIds[k] : 0f;
                    dest[CellsOffset + cellCursor + k] = new Vector4(sortedCells[k].X, sortedCells[k].Y, sortedCells[k].Z, w);
                }

                cellCursor += len;
                gridCount++;
            }

            totalCells = cellCursor;
            dest[0] = new Vector4(gridCount, totalCells, 0f, 0f);
        }

        /// <summary>
        /// Route 7A pose refresh: rewrites ONLY the per-grid pose headers (origin, axes, bound center) of an already
        /// packed <see cref="BuildRoomBuffer"/> payload against a fresh grid/camera pose. Cell indices, min/max cell
        /// bounds, cell start/count and every cell entry are left byte-identical, so the <c>t68</c> RoomMask contract
        /// (shared with <c>RevRenderEngine</c>) is unchanged while high-speed grids stop lagging a frame behind the
        /// render camera. Reads the cached min/max cell bounds straight out of <paramref name="dest"/>, allocates
        /// nothing, and returns false (caller must do a full rebuild) when the packed buffer and the supplied grids
        /// no longer line up.
        /// </summary>
        public static bool RefreshRoomBufferPose(
            IReadOnlyList<RoomGridInput> grids,
            int packedGridCount,
            int[] packedSourceIndex,
            Vector3D cameraPos,
            Vector4[] dest)
        {
            return RefreshRoomBufferPose(grids, packedGridCount, packedSourceIndex, cameraPos, dest, null, null);
        }

        /// <summary>
        /// Pose-header refresh. <paramref name="pairedWorldBySource"/> / <paramref name="pairedCameraBySource"/>
        /// (indexed by input-grid index, not packed slot) override <c>gi.WorldMatrix</c> and
        /// <paramref name="cameraPos"/> when both are non-null. Those arrays must already be same-thread pairs.
        /// </summary>
        public static bool RefreshRoomBufferPose(
            IReadOnlyList<RoomGridInput> grids,
            int packedGridCount,
            int[] packedSourceIndex,
            Vector3D cameraPos,
            Vector4[] dest,
            MatrixD[] pairedWorldBySource,
            Vector3D[] pairedCameraBySource)
        {
            if (dest == null || dest.Length < BufferFloat4Count)
                return false;
            if (packedGridCount <= 0)
                return true;
            if (grids == null || packedGridCount > MaxGrids)
                return false;

            int sourceCount = grids.Count;
            for (int g = 0; g < packedGridCount; g++)
            {
                int src = packedSourceIndex != null && g < packedSourceIndex.Length ? packedSourceIndex[g] : g;
                if (src < 0 || src >= sourceCount)
                    return false;

                RoomGridInput gi = grids[src];
                if (gi.Cells == null || gi.Cells.Length == 0 || gi.GridSize <= 1e-4
                    || double.IsNaN(gi.GridSize) || double.IsInfinity(gi.GridSize))
                    return false;

                int hBase = 1 + g * HeaderFloat4s;
                Vector4 minV = dest[hBase + 4];
                Vector4 maxV = dest[hBase + 5];
                if (maxV.W <= 0f || (int)maxV.W != gi.Cells.Length)
                    return false;

                MatrixD poseWorld;
                Vector3D poseCam;
                ResolveGridPose(gi, src, cameraPos, pairedWorldBySource, pairedCameraBySource, out poseWorld, out poseCam);
                Vector3D originCamRel = poseWorld.Translation - poseCam;
                if (!ShelterEvaluator.IsFiniteVec3D(originCamRel))
                    return false;

                Vector3D ax = SafeNormalize(poseWorld.Right, Vector3D.Right);
                Vector3D ay = SafeNormalize(poseWorld.Up, Vector3D.Up);
                Vector3D az = SafeNormalize(poseWorld.Backward, Vector3D.Backward);

                Vector3D localMid = new Vector3D(
                    0.5 * (minV.X + maxV.X) * gi.GridSize,
                    0.5 * (minV.Y + maxV.Y) * gi.GridSize,
                    0.5 * (minV.Z + maxV.Z) * gi.GridSize);
                Vector3D boundCenter = originCamRel + ax * localMid.X + ay * localMid.Y + az * localMid.Z;

                dest[hBase + 0] = new Vector4((float)originCamRel.X, (float)originCamRel.Y, (float)originCamRel.Z, (float)(1.0 / gi.GridSize));
                dest[hBase + 1] = new Vector4((float)ax.X, (float)ax.Y, (float)ax.Z, 0f);
                dest[hBase + 2] = new Vector4((float)ay.X, (float)ay.Y, (float)ay.Z, 0f);
                dest[hBase + 3] = new Vector4((float)az.X, (float)az.Y, (float)az.Z, 0f);
                // Bound radius depends only on the (unchanged) cell bounds and grid size: keep the packed value.
                dest[hBase + 6] = new Vector4((float)boundCenter.X, (float)boundCenter.Y, (float)boundCenter.Z, dest[hBase + 6].W);
            }

            return true;
        }

        /// <summary>
        /// Same-thread pose pair. Both render inputs must be valid to take the render pair;
        /// otherwise the sim pair is used. Never returns <c>P_grid(T_sim)</c> with <c>P_cam(T_render)</c>
        /// or the reverse mix.
        /// </summary>
        public static void SelectPairedRoomPose(
            bool renderCameraValid,
            Vector3D renderCamera,
            bool renderGridWorldValid,
            MatrixD renderGridWorld,
            MatrixD simGridWorld,
            Vector3D simCaptureCamera,
            out MatrixD pairedWorld,
            out Vector3D pairedCamera)
        {
            if (renderCameraValid && renderGridWorldValid)
            {
                pairedWorld = renderGridWorld;
                pairedCamera = renderCamera;
                return;
            }

            pairedWorld = simGridWorld;
            pairedCamera = simCaptureCamera;
        }

        static void ResolveGridPose(
            RoomGridInput grid,
            int sourceIndex,
            Vector3D fallbackCamera,
            MatrixD[] pairedWorldBySource,
            Vector3D[] pairedCameraBySource,
            out MatrixD world,
            out Vector3D camera)
        {
            if (pairedWorldBySource != null && pairedCameraBySource != null
                && sourceIndex >= 0
                && sourceIndex < pairedWorldBySource.Length
                && sourceIndex < pairedCameraBySource.Length)
            {
                world = pairedWorldBySource[sourceIndex];
                camera = pairedCameraBySource[sourceIndex];
                return;
            }

            world = grid.WorldMatrix;
            camera = fallbackCamera;
        }

        static void EnsureSortedCellsAndRoomIds(
            Vector3I[] cells,
            ushort[] roomIds,
            int count,
            out Vector3I[] sortedCells,
            out ushort[] sortedRoomIds)
        {
            sortedRoomIds = null;
            bool sorted = true;
            for (int k = 1; k < count; k++)
            {
                if (CellComparer.Instance.Compare(cells[k - 1], cells[k]) > 0)
                {
                    sorted = false;
                    break;
                }
            }

            if (sorted)
            {
                sortedCells = cells;
                sortedRoomIds = roomIds;
                return;
            }

            if (_sortScratch == null || _sortScratch.Length < count)
                _sortScratch = new Vector3I[Math.Max(count, 256)];
            Array.Copy(cells, _sortScratch, count);

            if (roomIds != null)
            {
                if (_sortRoomIdsScratch == null || _sortRoomIdsScratch.Length < count)
                    _sortRoomIdsScratch = new ushort[Math.Max(count, 256)];
                Array.Copy(roomIds, _sortRoomIdsScratch, count);
                Array.Sort(_sortScratch, _sortRoomIdsScratch, 0, count, CellComparer.Instance);
                sortedRoomIds = _sortRoomIdsScratch;
            }
            else
            {
                Array.Sort(_sortScratch, 0, count, CellComparer.Instance);
            }

            sortedCells = _sortScratch;
        }

        /// <summary>
        /// Exact CPU twin of WeatherCommon.hlsli SampleRoomMask (binary search + 0.25m surface normal offset).
        /// </summary>
        public static bool IsPointInPackedRooms(Vector3D posCamRel, Vector3D normalWorld, Vector4[] packed, int gridCount)
        {
            if (packed == null || gridCount <= 0) return false;
            Vector3D testPos = posCamRel + normalWorld * NormalSurfaceOffsetMeters;

            for (int g = 0; g < gridCount; g++)
            {
                int hBase = 1 + g * HeaderFloat4s;
                Vector4 h0 = packed[hBase + 0];
                Vector4 h6 = packed[hBase + 6];
                double bdx = testPos.X - h6.X, bdy = testPos.Y - h6.Y, bdz = testPos.Z - h6.Z;
                if (bdx * bdx + bdy * bdy + bdz * bdz > h6.W)
                    continue;

                Vector4 ax = packed[hBase + 1];
                Vector4 ay = packed[hBase + 2];
                Vector4 az = packed[hBase + 3];
                double rx = testPos.X - h0.X, ry = testPos.Y - h0.Y, rz = testPos.Z - h0.Z;
                double invS = h0.W;

                int cx = (int)Math.Floor(rx * ax.X * invS + ry * ax.Y * invS + rz * ax.Z * invS + 0.5);
                int cy = (int)Math.Floor(rx * ay.X * invS + ry * ay.Y * invS + rz * ay.Z * invS + 0.5);
                int cz = (int)Math.Floor(rx * az.X * invS + ry * az.Y * invS + rz * az.Z * invS + 0.5);

                Vector4 minV = packed[hBase + 4];
                Vector4 maxV = packed[hBase + 5];
                if (cx < (int)minV.X || cx > (int)maxV.X ||
                    cy < (int)minV.Y || cy > (int)maxV.Y ||
                    cz < (int)minV.Z || cz > (int)maxV.Z)
                    continue;

                int start = (int)minV.W;
                int count = (int)maxV.W;
                int lo = 0, hi = count - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    Vector4 c = packed[CellsOffset + start + mid];
                    int mx = (int)c.X, my = (int)c.Y, mz = (int)c.Z;
                    int cmp = cx != mx ? (cx < mx ? -1 : 1)
                            : cy != my ? (cy < my ? -1 : 1)
                            : cz != mz ? (cz < mz ? -1 : 1) : 0;
                    if (cmp == 0) return true;
                    if (cmp < 0) hi = mid - 1;
                    else lo = mid + 1;
                }
            }
            return false;
        }

        /// <summary>
        /// CPU twin of HLSL RevSampleRoomId: same hit test as <see cref="IsPointInPackedRooms"/> but returns packed cell .W as room id.
        /// </summary>
        public static ushort LookupRoomIdInPackedRooms(
            Vector3D posCamRel,
            Vector3D normalWorld,
            Vector4[] packed,
            int gridCount,
            double normalOffsetMeters = NormalSurfaceOffsetMeters)
        {
            if (packed == null || gridCount <= 0) return 0;
            Vector3D testPos = posCamRel + normalWorld * normalOffsetMeters;

            for (int g = 0; g < gridCount; g++)
            {
                int hBase = 1 + g * HeaderFloat4s;
                Vector4 h0 = packed[hBase + 0];
                Vector4 h6 = packed[hBase + 6];
                double bdx = testPos.X - h6.X, bdy = testPos.Y - h6.Y, bdz = testPos.Z - h6.Z;
                if (bdx * bdx + bdy * bdy + bdz * bdz > h6.W)
                    continue;

                Vector4 ax = packed[hBase + 1];
                Vector4 ay = packed[hBase + 2];
                Vector4 az = packed[hBase + 3];
                double rx = testPos.X - h0.X, ry = testPos.Y - h0.Y, rz = testPos.Z - h0.Z;
                double invS = h0.W;

                int cx = (int)Math.Floor(rx * ax.X * invS + ry * ax.Y * invS + rz * ax.Z * invS + 0.5);
                int cy = (int)Math.Floor(rx * ay.X * invS + ry * ay.Y * invS + rz * ay.Z * invS + 0.5);
                int cz = (int)Math.Floor(rx * az.X * invS + ry * az.Y * invS + rz * az.Z * invS + 0.5);

                Vector4 minV = packed[hBase + 4];
                Vector4 maxV = packed[hBase + 5];
                if (cx < (int)minV.X || cx > (int)maxV.X ||
                    cy < (int)minV.Y || cy > (int)maxV.Y ||
                    cz < (int)minV.Z || cz > (int)maxV.Z)
                    continue;

                int start = (int)minV.W;
                int count = (int)maxV.W;
                int lo = 0, hi = count - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    Vector4 c = packed[CellsOffset + start + mid];
                    int mx = (int)c.X, my = (int)c.Y, mz = (int)c.Z;
                    int cmp = cx != mx ? (cx < mx ? -1 : 1)
                            : cy != my ? (cy < my ? -1 : 1)
                            : cz != mz ? (cz < mz ? -1 : 1) : 0;
                    if (cmp == 0)
                    {
                        int rounded = (int)Math.Round(c.W);
                        if (rounded < 0) return 0;
                        if (rounded > 65535) return 65535;
                        return (ushort)rounded;
                    }
                    if (cmp < 0) hi = mid - 1;
                    else lo = mid + 1;
                }
            }
            return 0;
        }

        /// <summary>
        /// Zero-allocation exact voxel-cell room check against sorted RoomGridInput entries.
        /// </summary>
        public static bool IsPointInRoomGrids(Vector3D worldPos, RoomGridInput[] grids, int gridCount)
        {
            if (grids == null || gridCount <= 0 || !ShelterEvaluator.IsFiniteVec3D(worldPos))
                return false;

            int limit = Math.Min(gridCount, grids.Length);
            for (int g = 0; g < limit; g++)
            {
                RoomGridInput grid = grids[g];
                if (grid.Cells == null || grid.Cells.Length == 0 || grid.GridSize <= 1e-4)
                    continue;

                Vector3D rel = worldPos - grid.WorldMatrix.Translation;
                Vector3D ax = SafeNormalize(grid.WorldMatrix.Right, Vector3D.Right);
                Vector3D ay = SafeNormalize(grid.WorldMatrix.Up, Vector3D.Up);
                Vector3D az = SafeNormalize(grid.WorldMatrix.Backward, Vector3D.Backward);
                double invS = 1.0 / grid.GridSize;

                int cx = (int)Math.Floor(Vector3D.Dot(rel, ax) * invS + 0.5);
                int cy = (int)Math.Floor(Vector3D.Dot(rel, ay) * invS + 0.5);
                int cz = (int)Math.Floor(Vector3D.Dot(rel, az) * invS + 0.5);

                int lo = 0;
                int hi = grid.Cells.Length - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    Vector3I c = grid.Cells[mid];
                    int cmp = cx != c.X ? (cx < c.X ? -1 : 1)
                            : cy != c.Y ? (cy < c.Y ? -1 : 1)
                            : cz != c.Z ? (cz < c.Z ? -1 : 1) : 0;
                    if (cmp == 0) return true;
                    if (cmp < 0) hi = mid - 1;
                    else lo = mid + 1;
                }
            }
            return false;
        }

        static Vector3D SafeNormalize(Vector3D v, Vector3D fallback)
        {
            if (!ShelterEvaluator.IsFiniteVec3D(v))
                return fallback;
            double lenSq = v.LengthSquared();
            if (lenSq < 1e-12)
                return fallback;
            return v / Math.Sqrt(lenSq);
        }
    }

    /// <summary>
    /// Pure grid-snapping, spiral-priority batch scheduling, and shelter evaluation
    /// for Layer 2 (128x128 gravity-aligned overhead RoofHeightmap).
    /// </summary>
    public sealed class RoofGridState
    {
        public const int GridSize = 128;
        public const int TotalCells = GridSize * GridSize;
        public const float CellSize = 1.25f;
        public const float WorldSpan = GridSize * CellSize; // 160m
        public const float SkySentinel = -1e6f;
        public const double TeleportResetMeters = 500.0;

        static readonly int[] SpiralIndices = BuildSpiralOrder();
        static readonly float[] SpiralRadiusSqMeters = BuildSpiralRadiusSqMeters(SpiralIndices);

        public readonly float[] Heights = new float[TotalCells];
        readonly float[] _gridHeights = new float[TotalCells];
        readonly float[] _voxelHeights = new float[TotalCells];
        readonly float[] _shiftScratch = new float[TotalCells];

        public Vector3D PlanetCenter { get; private set; }
        public double RefRadius { get; private set; }
        public Vector3D PlanetUp { get; private set; }
        public Vector3D PlanetE1 { get; private set; }
        public Vector3D PlanetE2 { get; private set; }

        // Snapped grid center in tangent-plane coordinates relative to PlanetCenter
        public double CenterU { get; private set; }
        public double CenterV { get; private set; }
        public Vector3D LastEyePos { get; private set; }
        public bool Initialized { get; private set; }
        public int ValidRoofCount { get; private set; }

        int _cursor;
        int _innerCursor;
        int _innerGridCursor;

        public RoofGridState()
        {
            ClearHeights();
        }

        public void Reset()
        {
            Initialized = false;
            PlanetCenter = Vector3D.Zero;
            RefRadius = 0.0;
            PlanetUp = Vector3D.Up;
            PlanetE1 = Vector3D.Right;
            PlanetE2 = Vector3D.Backward;
            CenterU = 0.0;
            CenterV = 0.0;
            LastEyePos = Vector3D.Zero;
            ClearHeights();
        }

        public void ClearHeights()
        {
            for (int i = 0; i < TotalCells; i++)
            {
                Heights[i] = SkySentinel;
                _gridHeights[i] = SkySentinel;
                _voxelHeights[i] = SkySentinel;
            }
            ValidRoofCount = 0;
            _cursor = 0;
            _innerCursor = 0;
            _innerGridCursor = 0;
        }

        public bool ResetOrShift(
            Vector3D eyePos,
            Vector3D planetUp,
            Vector3D e1,
            Vector3D e2,
            Vector3D planetCenter,
            double refRadius,
            bool lockInnerGridToCamera = false,
            double innerLockRadiusMeters = 0.0,
            float verticalGridDelta = 0f)
        {
            if (!ShelterEvaluator.IsFiniteVec3D(eyePos)
                || !ShelterEvaluator.IsFiniteVec3D(planetCenter)
                || !ShelterEvaluator.IsFiniteVec3D(planetUp)
                || planetUp.LengthSquared() < 0.25
                || double.IsNaN(refRadius) || double.IsInfinity(refRadius) || refRadius < 0.0)
            {
                Reset();
                return false;
            }

            Vector3D normUp = Vector3D.Normalize(planetUp);
            Vector3D safeE1 = e1;
            Vector3D safeE2 = e2;
            if (!ShelterEvaluator.IsFiniteVec3D(safeE1) || safeE1.LengthSquared() < 0.25
                || !ShelterEvaluator.IsFiniteVec3D(safeE2) || safeE2.LengthSquared() < 0.25)
            {
                ShelterEvaluator.BuildTangentBasis(normUp, out safeE1, out safeE2);
            }
            else
            {
                safeE1 = Vector3D.Normalize(safeE1);
                safeE2 = Vector3D.Normalize(safeE2);
            }

            bool basisChanged = !Initialized
                || Vector3D.Dot(normUp, PlanetUp) < 0.999
                || (planetCenter - PlanetCenter).LengthSquared() > 1.0
                || Math.Abs(refRadius - RefRadius) > 0.5;

            bool teleported = Initialized && (eyePos - LastEyePos).LengthSquared() > TeleportResetMeters * TeleportResetMeters;

            if (basisChanged || teleported)
            {
                PlanetCenter = planetCenter;
                RefRadius = refRadius;
                PlanetUp = normUp;
                PlanetE1 = safeE1;
                PlanetE2 = safeE2;
                LastEyePos = eyePos;

                Vector3D fromCenterNew = eyePos - PlanetCenter;
                CenterU = Math.Floor(Vector3D.Dot(fromCenterNew, PlanetE1) / CellSize) * CellSize;
                CenterV = Math.Floor(Vector3D.Dot(fromCenterNew, PlanetE2) / CellSize) * CellSize;
                Initialized = true;
                ClearHeights();
                return true;
            }

            // Project onto the LATCHED tangent basis (PlanetE1/PlanetE2) so spherical coordinates stay stable.
            LastEyePos = eyePos;
            Vector3D fromCenter = eyePos - PlanetCenter;
            double u = Vector3D.Dot(fromCenter, PlanetE1);
            double v = Vector3D.Dot(fromCenter, PlanetE2);
            double snappedU = Math.Floor(u / CellSize) * CellSize;
            double snappedV = Math.Floor(v / CellSize) * CellSize;

            double du = snappedU - CenterU;
            double dv = snappedV - CenterV;
            if (du * du + dv * dv > TeleportResetMeters * TeleportResetMeters)
            {
                CenterU = snappedU;
                CenterV = snappedV;
                ClearHeights();
                return true;
            }

            int shiftX = (int)Math.Round(du / CellSize);
            int shiftY = (int)Math.Round(dv / CellSize);
            bool applyVertDelta = lockInnerGridToCamera
                && innerLockRadiusMeters > 0.0
                && !float.IsNaN(verticalGridDelta) && !float.IsInfinity(verticalGridDelta)
                && Math.Abs(verticalGridDelta) > 1e-4f;

            if (shiftX != 0 || shiftY != 0)
            {
                // Always shift voxel layer in world space (terrain never moves with a ship).
                ShiftLayerInPlace(_voxelHeights, shiftX, shiftY);

                if (lockInnerGridToCamera && innerLockRadiusMeters > 0.0)
                {
                    // Ship-locked mode: shift outer static grid cells in world space while preserving
                    // camera-relative cells inside innerLockRadiusMeters so a moving ship's roof never
                    // scrolls out the stern while cruising.
                    ShiftOuterKeepInnerGridInPlace(shiftX, shiftY, innerLockRadiusMeters, applyVertDelta ? verticalGridDelta : 0f);
                }
                else
                {
                    ShiftLayerInPlace(_gridHeights, shiftX, shiftY);
                    // Restart inner grid sweep at center whenever moving across static world cells so
                    // newly entered hangars/overhangs shelter immediately instead of waiting for outer sweep.
                    _innerGridCursor = 0;
                }

                RecomputeCompositeHeights();
                CenterU = snappedU;
                CenterV = snappedV;

                if (Math.Abs(shiftX) >= GridSize || Math.Abs(shiftY) >= GridSize)
                {
                    _cursor = 0;
                    _innerCursor = 0;
                    _innerGridCursor = 0;
                }
            }
            else if (applyVertDelta)
            {
                ApplyInnerGridVerticalDelta(innerLockRadiusMeters, verticalGridDelta);
                RecomputeCompositeHeights();
            }
            return false;
        }

        void RecomputeCompositeHeights()
        {
            int valid = 0;
            for (int i = 0; i < TotalCells; i++)
            {
                float gh = _gridHeights[i];
                float vh = _voxelHeights[i];
                float h = gh > vh ? gh : vh;
                Heights[i] = h;
                if (h > -1e5f) valid++;
            }
            ValidRoofCount = valid;
        }

        void ShiftOuterKeepInnerGridInPlace(int shiftX, int shiftY, double innerLockRadiusMeters, float vertDelta)
        {
            double rSqMax = innerLockRadiusMeters * innerLockRadiusMeters;
            double half = GridSize * 0.5 - 0.5;
            for (int y = 0; y < GridSize; y++)
            {
                double dy = (y - half) * CellSize;
                for (int x = 0; x < GridSize; x++)
                {
                    double dx = (x - half) * CellSize;
                    int dstIdx = y * GridSize + x;
                    if (dx * dx + dy * dy <= rSqMax)
                    {
                        float h = _gridHeights[dstIdx];
                        _shiftScratch[dstIdx] = (h > -1e5f) ? (h + vertDelta) : SkySentinel;
                    }
                    else
                    {
                        int srcY = y + shiftY;
                        int srcX = x + shiftX;
                        if (srcY < 0 || srcY >= GridSize || srcX < 0 || srcX >= GridSize)
                            _shiftScratch[dstIdx] = SkySentinel;
                        else
                            _shiftScratch[dstIdx] = _gridHeights[srcY * GridSize + srcX];
                    }
                }
            }
            Buffer.BlockCopy(_shiftScratch, 0, _gridHeights, 0, TotalCells * sizeof(float));
        }

        void ApplyInnerGridVerticalDelta(double innerLockRadiusMeters, float vertDelta)
        {
            double rSqMax = innerLockRadiusMeters * innerLockRadiusMeters;
            double half = GridSize * 0.5 - 0.5;
            for (int y = 0; y < GridSize; y++)
            {
                double dy = (y - half) * CellSize;
                for (int x = 0; x < GridSize; x++)
                {
                    double dx = (x - half) * CellSize;
                    if (dx * dx + dy * dy <= rSqMax)
                    {
                        int idx = y * GridSize + x;
                        float h = _gridHeights[idx];
                        if (h > -1e5f)
                            _gridHeights[idx] = h + vertDelta;
                    }
                }
            }
        }

        void ShiftLayerInPlace(float[] layer, int shiftX, int shiftY)
        {
            for (int i = 0; i < TotalCells; i++)
                _shiftScratch[i] = SkySentinel;

            for (int y = 0; y < GridSize; y++)
            {
                int srcY = y + shiftY;
                if (srcY < 0 || srcY >= GridSize) continue;
                for (int x = 0; x < GridSize; x++)
                {
                    int srcX = x + shiftX;
                    if (srcX < 0 || srcX >= GridSize) continue;
                    _shiftScratch[y * GridSize + x] = layer[srcY * GridSize + srcX];
                }
            }

            Buffer.BlockCopy(_shiftScratch, 0, layer, 0, TotalCells * sizeof(float));
        }

        public static int CountSpiralCellsWithinRadius(double radiusMeters)
        {
            if (double.IsNaN(radiusMeters) || double.IsInfinity(radiusMeters) || radiusMeters < 0.0)
                return 0;
            double rSq = radiusMeters * radiusMeters;
            int lo = 0;
            int hi = SpiralRadiusSqMeters.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if ((double)SpiralRadiusSqMeters[mid] <= rSq)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        public int DequeueNextBatch(int[] outputIndices, int count)
        {
            if (outputIndices == null || count <= 0) return 0;
            int n = Math.Min(count, Math.Min(outputIndices.Length, TotalCells));
            for (int i = 0; i < n; i++)
            {
                outputIndices[i] = SpiralIndices[_cursor];
                _cursor++;
                if (_cursor >= TotalCells) _cursor = 0;
            }
            return n;
        }

        public int DequeueInnerSpiralBatch(int[] outputIndices, int count, int innerCellLimit)
        {
            if (outputIndices == null || count <= 0 || innerCellLimit <= 0) return 0;
            int limit = Math.Min(innerCellLimit, TotalCells);
            int n = Math.Min(count, Math.Min(outputIndices.Length, limit));
            if (_innerCursor >= limit) _innerCursor = 0;
            for (int i = 0; i < n; i++)
            {
                outputIndices[i] = SpiralIndices[_innerCursor];
                _innerCursor++;
                if (_innerCursor >= limit) _innerCursor = 0;
            }
            return n;
        }

        public int DequeueInnerGridBatch(int[] outputIndices, int count, int innerCellLimit)
        {
            if (outputIndices == null || count <= 0 || innerCellLimit <= 0) return 0;
            int limit = Math.Min(innerCellLimit, TotalCells);
            int n = Math.Min(count, Math.Min(outputIndices.Length, limit));
            if (_innerGridCursor >= limit) _innerGridCursor = 0;
            for (int i = 0; i < n; i++)
            {
                outputIndices[i] = SpiralIndices[_innerGridCursor];
                _innerGridCursor++;
                if (_innerGridCursor >= limit) _innerGridCursor = 0;
            }
            return n;
        }

        public int DequeueInnerGridSingle(int innerCellLimit)
        {
            int limit = Math.Max(1, Math.Min(innerCellLimit, TotalCells));
            if (_innerGridCursor >= limit) _innerGridCursor = 0;
            int idx = SpiralIndices[_innerGridCursor];
            _innerGridCursor++;
            if (_innerGridCursor >= limit) _innerGridCursor = 0;
            return idx;
        }

        public int DequeueOuterGridBatch(int[] outputIndices, int offset, int count, int innerCellLimit)
        {
            if (outputIndices == null || count <= 0 || offset < 0 || offset >= outputIndices.Length) return 0;
            int start = Math.Max(0, Math.Min(innerCellLimit, TotalCells - 1));
            int outerSpan = TotalCells - start;
            if (outerSpan <= 0) return 0;
            int n = Math.Min(count, Math.Min(outputIndices.Length - offset, outerSpan));
            if (_cursor < start || _cursor >= TotalCells) _cursor = start;
            for (int i = 0; i < n; i++)
            {
                outputIndices[offset + i] = SpiralIndices[_cursor];
                _cursor++;
                if (_cursor >= TotalCells) _cursor = start;
            }
            return n;
        }

        public void CellToWorldColumn(int cellIndex, out double u, out double v, out Vector3D basePointOnPlanetRef)
        {
            int x = cellIndex % GridSize;
            int y = cellIndex / GridSize;
            u = CenterU + (x - GridSize * 0.5 + 0.5) * CellSize;
            v = CenterV + (y - GridSize * 0.5 + 0.5) * CellSize;
            basePointOnPlanetRef = PlanetCenter + PlanetE1 * u + PlanetE2 * v + PlanetUp * RefRadius;
        }

        public bool TryWorldToCell(Vector3D worldPos, out int cx, out int cy)
        {
            Vector3D fromCenter = worldPos - PlanetCenter;
            double u = Vector3D.Dot(fromCenter, PlanetE1);
            double v = Vector3D.Dot(fromCenter, PlanetE2);
            double fx = (u - CenterU) / CellSize + GridSize * 0.5;
            double fy = (v - CenterV) / CellSize + GridSize * 0.5;
            cx = (int)Math.Floor(fx);
            cy = (int)Math.Floor(fy);
            return cx >= 0 && cx < GridSize && cy >= 0 && cy < GridSize;
        }

        public void SetCellAltitude(int cx, int cy, float altRel)
        {
            if (cx < 0 || cx >= GridSize || cy < 0 || cy >= GridSize) return;
            SetCellAltitudeByIndex(cy * GridSize + cx, altRel);
        }

        public void SetCellAltitudeByIndex(int cellIndex, float altRel)
        {
            if (cellIndex < 0 || cellIndex >= TotalCells) return;
            float cleanAlt = SanitizeAltitude(altRel);
            _gridHeights[cellIndex] = cleanAlt;
            _voxelHeights[cellIndex] = SkySentinel;
            WriteCompositeAltitude(cellIndex, cleanAlt);
        }

        public void SetGridAltitudeByIndex(int cellIndex, float gridAltRel)
        {
            if (cellIndex < 0 || cellIndex >= TotalCells) return;
            float cleanGrid = SanitizeAltitude(gridAltRel);
            _gridHeights[cellIndex] = cleanGrid;
            float vox = _voxelHeights[cellIndex];
            WriteCompositeAltitude(cellIndex, cleanGrid > vox ? cleanGrid : vox);
        }

        public void SetVoxelAltitudeByIndex(int cellIndex, float voxelAltRel)
        {
            if (cellIndex < 0 || cellIndex >= TotalCells) return;
            float cleanVox = SanitizeAltitude(voxelAltRel);
            _voxelHeights[cellIndex] = cleanVox;
            float grid = _gridHeights[cellIndex];
            WriteCompositeAltitude(cellIndex, grid > cleanVox ? grid : cleanVox);
        }

        static float SanitizeAltitude(float altRel)
        {
            return (float.IsNaN(altRel) || float.IsInfinity(altRel)) ? SkySentinel : altRel;
        }

        void WriteCompositeAltitude(int cellIndex, float cleanAlt)
        {
            bool wasValid = Heights[cellIndex] > -1e5f;
            bool nowValid = cleanAlt > -1e5f;
            Heights[cellIndex] = cleanAlt;
            if (!wasValid && nowValid) ValidRoofCount++;
            else if (wasValid && !nowValid && ValidRoofCount > 0) ValidRoofCount--;
        }

        /// <summary>
        /// Exact CPU twin of WeatherCommon.hlsli overhead shelter test.
        /// </summary>
        public float SampleShelter(Vector3D worldPos)
        {
            if (!Initialized || !ShelterEvaluator.IsFiniteVec3D(worldPos)) return 0f;
            int cx, cy;
            if (!TryWorldToCell(worldPos, out cx, out cy)) return 0f;
            float roofAlt = Heights[cy * GridSize + cx];
            if (roofAlt <= -1e5f) return 0f;
            Vector3D fromCenter = worldPos - PlanetCenter;
            float pixelAlt = (float)(Vector3D.Dot(fromCenter, PlanetUp) - RefRadius);
            return Smoothstep(0.45f, 1.45f, roofAlt - pixelAlt);
        }

        /// <summary>
        /// Camera tangent offset from grid origin (so shader computes roof UV strictly from camera-relative position).
        /// </summary>
        public void GetCameraRoofOriginOffset(Vector3D cameraPos, out float camOffsetU, out float camOffsetV)
        {
            Vector3D fromCenter = cameraPos - PlanetCenter;
            double camU = Vector3D.Dot(fromCenter, PlanetE1);
            double camV = Vector3D.Dot(fromCenter, PlanetE2);
            double originU = CenterU - WorldSpan * 0.5;
            double originV = CenterV - WorldSpan * 0.5;
            camOffsetU = (float)(camU - originU);
            camOffsetV = (float)(camV - originV);
        }

        static float Smoothstep(float edge0, float edge1, float x)
        {
            float t = (x - edge0) / (edge1 - edge0);
            if (t < 0f) t = 0f;
            else if (t > 1f) t = 1f;
            return t * t * (3f - 2f * t);
        }

        static int[] BuildSpiralOrder()
        {
            var indices = new int[TotalCells];
            var dists = new float[TotalCells];
            float half = GridSize * 0.5f - 0.5f;
            for (int y = 0; y < GridSize; y++)
            {
                for (int x = 0; x < GridSize; x++)
                {
                    int idx = y * GridSize + x;
                    indices[idx] = idx;
                    float dx = x - half, dy = y - half;
                    dists[idx] = dx * dx + dy * dy;
                }
            }
            Array.Sort(dists, indices);
            return indices;
        }

        static float[] BuildSpiralRadiusSqMeters(int[] spiralIndices)
        {
            var rSq = new float[spiralIndices.Length];
            float half = GridSize * 0.5f - 0.5f;
            for (int i = 0; i < spiralIndices.Length; i++)
            {
                int idx = spiralIndices[i];
                int x = idx % GridSize;
                int y = idx / GridSize;
                float dxm = (x - half) * CellSize;
                float dym = (y - half) * CellSize;
                rSq[i] = dxm * dxm + dym * dym;
            }
            return rSq;
        }
    }

    /// <summary>
    /// Pure C# + VRageMath shelter math shared across Shelter/, Core/, Audio/, and unit tests.
    /// </summary>
    public static class ShelterEvaluator
    {
        public const float MinRoofClearanceMeters = 0.5f;

        public static void BuildTangentBasis(Vector3D planetUp, out Vector3D e1, out Vector3D e2)
        {
            Vector3D up = (IsFiniteVec3D(planetUp) && planetUp.LengthSquared() > 1e-6)
                ? Vector3D.Normalize(planetUp)
                : Vector3D.Up;

            Vector3D refAxis = Math.Abs(up.Y) < 0.92 ? Vector3D.Up : Vector3D.Right;
            e1 = Vector3D.Cross(refAxis, up);
            double e1Len = e1.Length();
            if (e1Len < 1e-6)
                e1 = Vector3D.Right;
            else
                e1 /= e1Len;

            e2 = Vector3D.Normalize(Vector3D.Cross(up, e1));
        }

        public static bool IsPointInObb(Vector3D point, RoomGpuBox box)
        {
            if (!IsFiniteVec3D(point) || !IsFiniteVec3D(box.Center) || !IsFiniteVec3(box.HalfExtents))
                return false;
            if (box.HalfExtents.X <= 0f || box.HalfExtents.Y <= 0f || box.HalfExtents.Z <= 0f)
                return false;

            Vector3D ax = SafeNormalizeF(box.AxisX, Vector3D.Right);
            Vector3D ay = SafeNormalizeF(box.AxisY, Vector3D.Up);
            Vector3D az = SafeNormalizeF(box.AxisZ, Vector3D.Backward);

            Vector3D rel = point - box.Center;
            double dx = Math.Abs(Vector3D.Dot(rel, ax));
            double dy = Math.Abs(Vector3D.Dot(rel, ay));
            double dz = Math.Abs(Vector3D.Dot(rel, az));

            return dx <= box.HalfExtents.X && dy <= box.HalfExtents.Y && dz <= box.HalfExtents.Z;
        }

        public static bool IsPointInAnyRoom(Vector3D point, RoomGpuBox[] rooms, int roomCount)
        {
            if (rooms == null || roomCount <= 0 || !IsFiniteVec3D(point))
                return false;

            int limit = Math.Min(roomCount, rooms.Length);
            for (int i = 0; i < limit; i++)
            {
                if (IsPointInObb(point, rooms[i]))
                    return true;
            }
            return false;
        }

        public static bool TrySampleRoofAltitude(
            Vector3D worldPos,
            RoofHeightSnapshot roof,
            out float roofAltRel,
            out float pointAltRel)
        {
            roofAltRel = RoofGridState.SkySentinel;
            pointAltRel = 0f;

            if (roof == null || !roof.Valid || roof.Heights == null || roof.Heights.Length < RoofGridState.TotalCells)
                return false;
            if (!IsFiniteVec3D(worldPos))
                return false;

            Vector3D e1 = SafeNormalizeF(roof.RoofE1, Vector3D.Right);
            Vector3D e2 = SafeNormalizeF(roof.RoofE2, Vector3D.Backward);
            Vector3D up = SafeNormalizeF(roof.RoofUp, Vector3D.Up);

            int cx, cy;
            if (roof.HasWorldFrame)
            {
                Vector3D fromCenter = worldPos - roof.PlanetCenter;
                double u = Vector3D.Dot(fromCenter, e1);
                double v = Vector3D.Dot(fromCenter, e2);
                double fx = (u - roof.CenterU) / RoofGridState.CellSize + RoofGridState.GridSize * 0.5;
                double fy = (v - roof.CenterV) / RoofGridState.CellSize + RoofGridState.GridSize * 0.5;
                cx = (int)Math.Floor(fx);
                cy = (int)Math.Floor(fy);
                pointAltRel = (float)(Vector3D.Dot(fromCenter, up) - roof.RefRadius);
            }
            else
            {
                // 9-arg local camera-relative snapshot: CamOffsetU/V and CamAltRel are already evaluated at camera position
                cx = (int)Math.Floor(roof.CamOffsetU / RoofGridState.CellSize);
                cy = (int)Math.Floor(roof.CamOffsetV / RoofGridState.CellSize);
                pointAltRel = roof.CamAltRel;
            }

            if (cx < 0 || cx >= RoofGridState.GridSize || cy < 0 || cy >= RoofGridState.GridSize)
                return false;

            float alt = roof.Heights[cy * RoofGridState.GridSize + cx];
            if (float.IsNaN(alt) || float.IsInfinity(alt) || alt <= -1e5f)
                return false;
            if (float.IsNaN(pointAltRel) || float.IsInfinity(pointAltRel))
                return false;

            roofAltRel = alt;
            return true;
        }

        public static bool IsPointUnderRoof(
            Vector3D worldPos,
            RoofHeightSnapshot roof,
            float minClearanceMeters = MinRoofClearanceMeters)
        {
            float roofAltRel, pointAltRel;
            if (!TrySampleRoofAltitude(worldPos, roof, out roofAltRel, out pointAltRel))
                return false;

            return (roofAltRel - pointAltRel) >= minClearanceMeters;
        }

        public static CameraShelterState ClassifyCameraShelter(
            Vector3D camPos,
            Vector3 planetUp,
            bool inClosedCockpit,
            RoomGpuBox[] rooms,
            int roomCount,
            RoofHeightSnapshot roof)
        {
            if (inClosedCockpit)
                return CameraShelterState.ClosedCockpit;

            if (!IsFiniteVec3D(camPos))
                return CameraShelterState.OpenOutdoors;

            if (IsPointInAnyRoom(camPos, rooms, roomCount))
                return CameraShelterState.SealedInterior;

            if (IsPointUnderRoof(camPos, roof, MinRoofClearanceMeters))
                return CameraShelterState.UnderRoof;

            return CameraShelterState.OpenOutdoors;
        }

        public static CameraShelterState ClassifyCameraShelter(
            Vector3D camPos,
            Vector3 planetUp,
            bool inClosedCockpit,
            RoomMaskSnapshot roomMask,
            RoofHeightSnapshot roof)
        {
            if (inClosedCockpit)
                return CameraShelterState.ClosedCockpit;

            if (!IsFiniteVec3D(camPos))
                return CameraShelterState.OpenOutdoors;

            if (roomMask != null)
            {
                if (roomMask.ActiveGridCount > 0 && ShelterData.IsPointInRoomGrids(camPos, roomMask.Grids, roomMask.ActiveGridCount))
                    return CameraShelterState.SealedInterior;

                if (roomMask.ActiveGridCount == 0 && roomMask.RoomBoxCount > 0 && IsPointInAnyRoom(camPos, roomMask.RoomBoxes, roomMask.RoomBoxCount))
                    return CameraShelterState.SealedInterior;
            }

            if (IsPointUnderRoof(camPos, roof, MinRoofClearanceMeters))
                return CameraShelterState.UnderRoof;

            return CameraShelterState.OpenOutdoors;
        }

        /// <summary>
        /// A3: custom airtight block-bridge promotion. Vanilla seats/helms built into a player-made pressurized
        /// bridge (e.g. <c>OpenCockpitSmall</c>, whose definition carries <c>IsPressurized=false</c>) never set
        /// <c>m_insideClosedCockpit</c>, so the heated-windshield driver-sightline defroster and the cockpit glass
        /// frame stayed disabled on custom canopies. When the seat frame is valid AND the eye is inside an airtight
        /// <c>RoomMask</c> room (<see cref="CameraShelterState.SealedInterior"/>), the pilot is optically in exactly
        /// the same situation as inside a monolithic cockpit block, so the cockpit frame is published and
        /// <c>inClosedCockpit</c> is raised. The shelter state itself stays <c>SealedInterior</c> (it is literally an
        /// airtight room; fog/precip shelter handling is identical).
        /// </summary>
        public static bool PromoteUnpressurizedSeatToClosedCockpit(
            bool inClosedCockpit,
            bool hasUnpressurizedSeatFrame,
            CameraShelterState shelterState)
        {
            return !inClosedCockpit
                && hasUnpressurizedSeatFrame
                && shelterState == CameraShelterState.SealedInterior;
        }

        internal static bool IsFiniteVec3(Vector3 v)
        {
            return !float.IsNaN(v.X) && !float.IsInfinity(v.X)
                && !float.IsNaN(v.Y) && !float.IsInfinity(v.Y)
                && !float.IsNaN(v.Z) && !float.IsInfinity(v.Z);
        }

        internal static bool IsFiniteVec3D(Vector3D v)
        {
            return !double.IsNaN(v.X) && !double.IsInfinity(v.X)
                && !double.IsNaN(v.Y) && !double.IsInfinity(v.Y)
                && !double.IsNaN(v.Z) && !double.IsInfinity(v.Z);
        }

        static Vector3D SafeNormalizeF(Vector3 v, Vector3D fallback)
        {
            if (!IsFiniteVec3(v))
                return fallback;
            Vector3D vd = new Vector3D(v.X, v.Y, v.Z);
            double lenSq = vd.LengthSquared();
            if (lenSq < 1e-12)
                return fallback;
            return vd / Math.Sqrt(lenSq);
        }
    }
}
