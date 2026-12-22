using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Revale.Weather
{
    /// <summary>Matches TrailDepressionDecal.hlsl struct TrailInstanceGpu - 112 bytes (7 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TrailInstanceGpu
    {
        public const int GpuByteSize = 112;

        public CbFloat4 WorldRow0;   // local [-0.5,+0.5]^3 -> camRel, row 0 (xyz axes, w = translation)
        public CbFloat4 WorldRow1;
        public CbFloat4 WorldRow2;
        public CbFloat4 InvRow0;     // camRel -> local, row 0
        public CbFloat4 InvRow1;
        public CbFloat4 InvRow2;
        public CbFloat4 Params0;     // x = FadeAlpha, y = KindFlags (1 = footprint, 0 = wheel / gear / plate), zw = 0
    }

    /// <summary>Matches TrailDepressionDecal.hlsl cbuffer TrailDepressionCB : register(b10) - 48 bytes (3 float4s).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TrailDepressionCbData
    {
        public const int CbByteSize = 48;

        public uint BaseInstance;
        public uint InstanceCount;
        public float StrengthScale;
        public float RainWetness;

        public float SnowLevel;
        public float HasNormalMap;
        public float HasAlphaMask;
        public float MaxDrawDist;

        public float Pad0, Pad1, Pad2, Pad3;
    }

    /// <summary>One captured Keen trail material batch: contiguous instance range plus Keen's live normal / alpha SRVs.</summary>
    public struct TrailBatchMeta
    {
        public int MaterialIdInt;
        public int MaterialIndex;
        public int FirstInstance;
        public int InstanceCount;
        /// <summary>Keen NormalmapTexture SRV (SharpDX ShaderResourceView in the live plugin); null when absent.</summary>
        public object NormalSrv;
        /// <summary>Keen AlphamaskTexture SRV; null when absent.</summary>
        public object AlphaSrv;
    }

    /// <summary>
    /// Double-buffered capture of Keen trail decal draws (footprints, wheels, landing gears, magnetic plates).
    /// Producer (MyRenderScheduler worker running MyScreenDecals.Preprocess / RenderGbuffer): BeginFrame, then per material
    /// TryBeginMaterialBatch / AppendInstance* / FinishMaterialBatch, then PublishStagingFrame. All writes target the
    /// staging buffer only. Consumer (BeforeLighting, TrailDepressionPass): WaitForStagingIfInFlight, then CopySnapshot,
    /// which reads the last published frame only, so a concurrent producer never races the consumer.
    /// Matrices are VRageMath row-vector (v * M) camera-relative world matrices mapping the unit cube [-0.5,+0.5]^3.
    /// </summary>
    public sealed class TrailBatchCapture
    {
        public const int MaxInstances = 4096;
        public const int MaxBatches = 32;

        internal sealed class FrameBuffer
        {
            public readonly TrailInstanceGpu[] Instances = new TrailInstanceGpu[MaxInstances];
            public readonly TrailBatchMeta[] Batches = new TrailBatchMeta[MaxBatches];
            public int InstanceCount;
            public int BatchCount;
            public int OpenBatch = -1;
            public VRageMath.Vector3D CameraPos;
            public bool HasCameraPos;

            public void Reset()
            {
                for (int i = 0; i < BatchCount; i++)
                    Batches[i] = default(TrailBatchMeta); // drop SRV references
                BatchCount = 0;
                InstanceCount = 0;
                OpenBatch = -1;
                HasCameraPos = false;
            }
        }

        readonly object _lock = new object();
        FrameBuffer _staging = new FrameBuffer();
        FrameBuffer _published = new FrameBuffer();
        int _inFlight;
        int _hasActive;
        int _publishedInstances;
        int _publishedBatches;
        int _generation;

        /// <summary>Incremented by Clear(); consumers drop caches keyed on captured SRVs when it changes.</summary>
        public int Generation { get { return Volatile.Read(ref _generation); } }
        public bool HasActive { get { return Volatile.Read(ref _hasActive) != 0; } }
        public int InstanceCount { get { return Volatile.Read(ref _publishedInstances); } }
        public int BatchCount { get { return Volatile.Read(ref _publishedBatches); } }

        /// <summary>Starts a new staging frame. The published frame stays intact until PublishStagingFrame.</summary>
        public void BeginFrame()
        {
            lock (_lock)
            {
                _staging.Reset();
                _inFlight = 1;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _staging.Reset();
                _published.Reset();
                _inFlight = 0;
                Volatile.Write(ref _hasActive, 0);
                Volatile.Write(ref _publishedInstances, 0);
                Volatile.Write(ref _publishedBatches, 0);
                Interlocked.Increment(ref _generation);
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>
        /// Opens a batch for a Keen material. Returns false when the batch table is full, another batch is still open, or
        /// the same (materialIdInt, materialIndex) was already captured this frame (stereo / repeated passes).
        /// </summary>
        public bool TryBeginMaterialBatch(int materialIdInt, int materialIndex, object normalmapSrvObj, object alphamaskSrvObj, out int batchIndex)
        {
            batchIndex = -1;
            lock (_lock)
            {
                FrameBuffer s = _staging;
                if (s.OpenBatch >= 0 || s.BatchCount >= MaxBatches || s.InstanceCount >= MaxInstances)
                    return false;
                for (int i = 0; i < s.BatchCount; i++)
                {
                    if (s.Batches[i].MaterialIdInt == materialIdInt && s.Batches[i].MaterialIndex == materialIndex)
                        return false;
                }
                int idx = s.BatchCount++;
                s.Batches[idx] = new TrailBatchMeta
                {
                    MaterialIdInt = materialIdInt,
                    MaterialIndex = materialIndex,
                    FirstInstance = s.InstanceCount,
                    InstanceCount = 0,
                    NormalSrv = normalmapSrvObj,
                    AlphaSrv = alphamaskSrvObj,
                };
                s.OpenBatch = idx;
                batchIndex = idx;
                return true;
            }
        }

        /// <summary>Appends one decal box to the open batch. Returns false when full, the batch is not open, or the matrix is singular / non-finite.</summary>
        public bool AppendInstance(int batchIndex, ref VRageMath.Matrix worldMatrix, float fadeAlpha, bool isFootprint)
        {
            VRageMath.Matrix m = worldMatrix;
            float det = m.Determinant();
            if (float.IsNaN(det) || float.IsInfinity(det) || Math.Abs(det) < 1e-10f)
                return false;
            VRageMath.Matrix inv;
            VRageMath.Matrix.Invert(ref m, out inv);
            if (!IsFinite(ref inv) || !IsFinite(ref m))
                return false;
            if (float.IsNaN(fadeAlpha) || float.IsInfinity(fadeAlpha))
                return false;

            lock (_lock)
            {
                FrameBuffer s = _staging;
                if (batchIndex != s.OpenBatch || batchIndex < 0 || s.InstanceCount >= MaxInstances)
                    return false;

                int i = s.InstanceCount++;
                s.Instances[i] = new TrailInstanceGpu
                {
                    WorldRow0 = new CbFloat4(m.M11, m.M21, m.M31, m.M41),
                    WorldRow1 = new CbFloat4(m.M12, m.M22, m.M32, m.M42),
                    WorldRow2 = new CbFloat4(m.M13, m.M23, m.M33, m.M43),
                    InvRow0 = new CbFloat4(inv.M11, inv.M21, inv.M31, inv.M41),
                    InvRow1 = new CbFloat4(inv.M12, inv.M22, inv.M32, inv.M42),
                    InvRow2 = new CbFloat4(inv.M13, inv.M23, inv.M33, inv.M43),
                    Params0 = new CbFloat4(fadeAlpha, isFootprint ? 1f : 0f, 0f, 0f),
                };
                s.Batches[batchIndex].InstanceCount++;
                return true;
            }
        }

        /// <summary>Closes the open staging batch. An empty batch is rolled back so the material can be captured again.</summary>
        public void FinishMaterialBatch(int batchIndex)
        {
            lock (_lock)
            {
                CloseOpenBatchLocked(_staging, batchIndex);
            }
        }

        static void CloseOpenBatchLocked(FrameBuffer s, int batchIndex)
        {
            if (batchIndex != s.OpenBatch || batchIndex < 0)
                return;
            s.OpenBatch = -1;
            if (s.Batches[batchIndex].InstanceCount == 0)
            {
                s.Batches[batchIndex] = default(TrailBatchMeta);
                s.BatchCount = batchIndex;
            }
        }

        public void PublishStagingFrame()
        {
            PublishStagingFrame(VRageMath.Vector3D.Zero, false);
        }

        /// <summary>Atomically promotes the staging frame to the published frame and recycles the old published buffer as staging.</summary>
        public void PublishStagingFrame(VRageMath.Vector3D cameraPos, bool hasCameraPos)
        {
            lock (_lock)
            {
                if (_staging.OpenBatch >= 0)
                    CloseOpenBatchLocked(_staging, _staging.OpenBatch);
                _staging.CameraPos = cameraPos;
                _staging.HasCameraPos = hasCameraPos;

                FrameBuffer old = _published;
                _published = _staging;
                _staging = old;
                _staging.Reset();

                Volatile.Write(ref _publishedInstances, _published.InstanceCount);
                Volatile.Write(ref _publishedBatches, _published.BatchCount);
                Volatile.Write(ref _hasActive, _published.InstanceCount > 0 ? 1 : 0);
                _inFlight = 0;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>Bounded wait for an in-flight producer frame to publish (so the consumer sees the newest frame).</summary>
        public void WaitForStagingIfInFlight(int maxWaitMs = 2)
        {
            if (Volatile.Read(ref _inFlight) == 0)
                return;
            lock (_lock)
            {
                if (_inFlight != 0)
                    Monitor.Wait(_lock, maxWaitMs);
            }
        }

        /// <summary>
        /// Copies finished batches and their instances of the published frame into caller arrays (no allocation). Batch
        /// FirstInstance values are relative to dstInstances. Batches that do not fit entirely are dropped. Returns total instances copied.
        /// </summary>
        public int CopySnapshot(TrailBatchMeta[] dstBatches, TrailInstanceGpu[] dstInstances, out int batchCount)
        {
            VRageMath.Vector3D camPos;
            bool hasCamPos;
            return CopySnapshot(dstBatches, dstInstances, out batchCount, out camPos, out hasCamPos);
        }

        public int CopySnapshot(TrailBatchMeta[] dstBatches, TrailInstanceGpu[] dstInstances, out int batchCount, out VRageMath.Vector3D capturedCamPos, out bool hasCapturedCamPos)
        {
            batchCount = 0;
            capturedCamPos = VRageMath.Vector3D.Zero;
            hasCapturedCamPos = false;
            if (dstBatches == null || dstInstances == null)
                return 0;
            lock (_lock)
            {
                FrameBuffer p = _published;
                capturedCamPos = p.CameraPos;
                hasCapturedCamPos = p.HasCameraPos;
                int total = 0;
                for (int b = 0; b < p.BatchCount && batchCount < dstBatches.Length; b++)
                {
                    TrailBatchMeta meta = p.Batches[b];
                    if (meta.InstanceCount <= 0 || total + meta.InstanceCount > dstInstances.Length)
                        continue;
                    Array.Copy(p.Instances, meta.FirstInstance, dstInstances, total, meta.InstanceCount);
                    meta.FirstInstance = total;
                    dstBatches[batchCount++] = meta;
                    total += meta.InstanceCount;
                }
                return total;
            }
        }

        /// <summary>
        /// Re-bases captured camera-relative instances from the capture-time camera to the current camera:
        /// camDelta = capturedCamPos - currentCamPos. World rows gain +delta; inverse rows lose Inv.xyz . delta.
        /// </summary>
        public static void RecenterInstances(TrailInstanceGpu[] instances, int count, VRageMath.Vector3 camDelta)
        {
            if (instances == null)
                return;
            float dx = camDelta.X, dy = camDelta.Y, dz = camDelta.Z;
            if (!IsFinite(dx) || !IsFinite(dy) || !IsFinite(dz))
                return;
            if (count > instances.Length)
                count = instances.Length;
            for (int i = 0; i < count; i++)
            {
                TrailInstanceGpu t = instances[i];
                t.WorldRow0.W += dx;
                t.WorldRow1.W += dy;
                t.WorldRow2.W += dz;
                t.InvRow0.W -= t.InvRow0.X * dx + t.InvRow0.Y * dy + t.InvRow0.Z * dz;
                t.InvRow1.W -= t.InvRow1.X * dx + t.InvRow1.Y * dy + t.InvRow1.Z * dz;
                t.InvRow2.W -= t.InvRow2.X * dx + t.InvRow2.Y * dy + t.InvRow2.Z * dz;
                instances[i] = t;
            }
        }

        static bool IsFinite(ref VRageMath.Matrix m)
        {
            return IsFinite(m.M11) && IsFinite(m.M12) && IsFinite(m.M13)
                && IsFinite(m.M21) && IsFinite(m.M22) && IsFinite(m.M23)
                && IsFinite(m.M31) && IsFinite(m.M32) && IsFinite(m.M33)
                && IsFinite(m.M41) && IsFinite(m.M42) && IsFinite(m.M43);
        }

        static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }
    }
}
