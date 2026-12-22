using System;
using System.Collections.Generic;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Snapshot of a shadow-casting spotlight candidate for a single frame of cached shadow scheduling.
    /// </summary>
    public struct ShadowSpotCandidate
    {
        public long LightKey;
        public Vector3D WorldPos;
        public Vector3 Forward;
        public Vector3 Up;
        public float Range;
        public float ApertureCos;
        public float ViewerDistSq;
    }

    /// <summary>
    /// Single shadow-map depth render assignment scheduled for the current frame.
    /// ViewIndex is strictly bounded to [0..3] matching SE's MyViewIds.MAX_SHADOW_PROJECTIONS.
    /// </summary>
    public struct ShadowRenderAssignment
    {
        public int PoolSlot;
        public int ViewIndex;
        public int CandidateIndex;
    }

    /// <summary>
    /// Pure deterministic sticky-slot cached spotlight shadow scheduler.
    /// Maintains up to 24 sticky light-world-space shadow pool slots while strictly capping
    /// per-frame depth renders to &lt;= 4 (ViewIndex 0..3). Never exposes unrendered pool slots.
    /// Compiles cleanly under WEATHER_NO_GAME with zero SharpDX/Render11/Sandbox/Harmony dependencies
    /// and zero steady-state heap allocations per frame.
    /// </summary>
    public sealed class CachedSpotShadowScheduler
    {
        public const int MaxPerFrameRenderViews = 4;
        public const int MaxSupportedPoolSlots = 24;
        public const int SecondarySlotMaxResolution = 512;

        private const double ExistingSlotStabilityBias = 0.95;
        private const double PositionDirtyDistSqThreshold = 1e-8;
        private const float OrientationDirtyDotThreshold = 0.999999f;
        private const float RangeDirtyThreshold = 1e-3f;
        private const float ApertureCosDirtyThreshold = 1e-4f;

        private struct SlotState
        {
            public bool Occupied;
            public bool HasRendered;
            public long LightKey;
            public long LastRenderedFrame;
            public Vector3D PrevPos;
            public Vector3 PrevForward;
            public Vector3 PrevUp;
            public float PrevRange;
            public float PrevApertureCos;
            public int AssignedCandidateIndex;
        }

        private readonly SlotState[] _slots = new SlotState[MaxSupportedPoolSlots];

        // Pre-allocated fixed scratch buffers for zero steady-state per-frame allocations
        private readonly int[] _selectedCandidateIndices = new int[MaxSupportedPoolSlots];
        private readonly long[] _selectedLightKeys = new long[MaxSupportedPoolSlots];
        private readonly float[] _selectedRawDistSq = new float[MaxSupportedPoolSlots];
        private readonly double[] _selectedSortKeys = new double[MaxSupportedPoolSlots];
        private readonly bool[] _selectedHeldSlot = new bool[MaxSupportedPoolSlots];
        private readonly int[] _selectedAssignedSlot = new int[MaxSupportedPoolSlots];

        private readonly int[] _tier1Slots = new int[MaxSupportedPoolSlots];
        private readonly float[] _tier1DistSq = new float[MaxSupportedPoolSlots];
        private readonly bool[] _slotScheduledThisFrame = new bool[MaxSupportedPoolSlots];

        private readonly Vector3D[] _slotPosThisFrame = new Vector3D[MaxSupportedPoolSlots];
        private readonly Vector3[] _slotFwdThisFrame = new Vector3[MaxSupportedPoolSlots];
        private readonly Vector3[] _slotUpThisFrame = new Vector3[MaxSupportedPoolSlots];
        private readonly float[] _slotRangeThisFrame = new float[MaxSupportedPoolSlots];
        private readonly float[] _slotApertureThisFrame = new float[MaxSupportedPoolSlots];
        private readonly float[] _slotDistSqThisFrame = new float[MaxSupportedPoolSlots];

        private long _frameIndex;

        public int ActiveReadySlotCount { get; private set; }

        public void Reset()
        {
            for (int i = 0; i < MaxSupportedPoolSlots; i++)
                _slots[i] = default(SlotState);
            _frameIndex = 0L;
            ActiveReadySlotCount = 0;
        }

        public static int ComputePoolSlotResolution(int poolSlot, int userSpotResolution)
        {
            int baseRes = Math.Max(userSpotResolution, 256);
            return poolSlot >= MaxPerFrameRenderViews
                ? Math.Min(baseRes, SecondarySlotMaxResolution)
                : baseRes;
        }

        public void ScheduleFrame(
            IReadOnlyList<ShadowSpotCandidate> candidates,
            int maxPoolSlots,
            List<ShadowRenderAssignment> outRenderThisFrame,
            List<KeyValuePair<long, int>> outReadyPoolBindings)
        {
            if (outRenderThisFrame != null)
                outRenderThisFrame.Clear();
            if (outReadyPoolBindings != null)
                outReadyPoolBindings.Clear();

            _frameIndex++;

            int effectiveMax = ClampInt(maxPoolSlots, MaxPerFrameRenderViews, MaxSupportedPoolSlots);

            if (candidates == null || candidates.Count == 0)
            {
                for (int s = 0; s < MaxSupportedPoolSlots; s++)
                    _slots[s] = default(SlotState);
                ActiveReadySlotCount = 0;
                return;
            }

            // Step A: Select top <= effectiveMax candidates by nearest ViewerDistSq with slight
            // tie-break stability for lights already holding a slot.
            int selectedCount = SelectTopCandidates(candidates, effectiveMax);

            for (int j = 0; j < selectedCount; j++)
                _selectedAssignedSlot[j] = -1;

            // Step B: Evict slots whose LightKey is not in this frame's selected set (or outside effectiveMax).
            for (int s = 0; s < MaxSupportedPoolSlots; s++)
            {
                if (!_slots[s].Occupied)
                    continue;

                if (s >= effectiveMax)
                {
                    _slots[s] = default(SlotState);
                    continue;
                }

                int selIdx = FindSelectedIndexByKey(_slots[s].LightKey, selectedCount);
                if (selIdx < 0)
                {
                    _slots[s] = default(SlotState);
                }
                else
                {
                    _slots[s].AssignedCandidateIndex = _selectedCandidateIndices[selIdx];
                    _selectedAssignedSlot[selIdx] = s;
                }
            }

            // Step C: Sticky assignment — lights owning a slot < effectiveMax keep it;
            // newly selected lights claim the lowest free slot < effectiveMax.
            for (int j = 0; j < selectedCount; j++)
            {
                if (_selectedAssignedSlot[j] >= 0)
                    continue;

                int freeSlot = FindLowestFreeSlot(effectiveMax);
                if (freeSlot < 0)
                    break;

                _slots[freeSlot] = new SlotState
                {
                    Occupied = true,
                    HasRendered = false,
                    LightKey = _selectedLightKeys[j],
                    LastRenderedFrame = 0L,
                    AssignedCandidateIndex = _selectedCandidateIndices[j],
                };
                _selectedAssignedSlot[j] = freeSlot;
            }

            // Step D: Dirty detection per assigned slot.
            int tier1Count = 0;
            for (int s = 0; s < effectiveMax; s++)
            {
                _slotScheduledThisFrame[s] = false;
                if (!_slots[s].Occupied)
                    continue;

                ShadowSpotCandidate cand = candidates[_slots[s].AssignedCandidateIndex];
                Vector3D safePos = SanitizePos(cand.WorldPos);
                Vector3 normFwd = NormalizeOrDefault(cand.Forward, Vector3.Forward);
                Vector3 normUp = NormalizeOrDefault(cand.Up, Vector3.Up);
                float safeRange = IsFinite(cand.Range) ? cand.Range : 0f;
                float safeAperture = IsFinite(cand.ApertureCos) ? cand.ApertureCos : 0f;
                float safeDistSq = SanitizeDistSq(cand.ViewerDistSq);

                _slotPosThisFrame[s] = safePos;
                _slotFwdThisFrame[s] = normFwd;
                _slotUpThisFrame[s] = normUp;
                _slotRangeThisFrame[s] = safeRange;
                _slotApertureThisFrame[s] = safeAperture;
                _slotDistSqThisFrame[s] = safeDistSq;

                bool neverRendered = !_slots[s].HasRendered;
                bool movedOrRotated = false;
                bool opticsChanged = false;

                if (!neverRendered)
                {
                    double posDeltaSq = Vector3D.DistanceSquared(safePos, _slots[s].PrevPos);
                    movedOrRotated = posDeltaSq > PositionDirtyDistSqThreshold
                        || Vector3.Dot(normFwd, _slots[s].PrevForward) < OrientationDirtyDotThreshold
                        || Vector3.Dot(normUp, _slots[s].PrevUp) < OrientationDirtyDotThreshold;

                    opticsChanged = Math.Abs(safeRange - _slots[s].PrevRange) > RangeDirtyThreshold
                        || Math.Abs(safeAperture - _slots[s].PrevApertureCos) > ApertureCosDirtyThreshold;
                }

                if (neverRendered || movedOrRotated || opticsChanged)
                    InsertTier1Sorted(s, safeDistSq, ref tier1Count);
            }

            // Step E: Schedule up to MaxPerFrameRenderViews (4) renders with ViewIndex = 0..3.
            int scheduledCount = 0;

            // Tier 1 (Immediate / 60 FPS): dirty / moved / optics-changed / never-rendered, nearest first.
            for (int i = 0; i < tier1Count && scheduledCount < MaxPerFrameRenderViews; i++)
            {
                int slotIdx = _tier1Slots[i];
                CommitScheduledRender(slotIdx, scheduledCount, outRenderThisFrame);
                scheduledCount++;
            }

            // Tier 2 (Proximity-Weighted Round-Robin): remaining clean already-rendered lights.
            while (scheduledCount < MaxPerFrameRenderViews)
            {
                int bestSlot = -1;
                double bestScore = -1.0;
                long bestAge = -1L;
                float bestDistSq = float.MaxValue;

                for (int s = 0; s < effectiveMax; s++)
                {
                    if (!_slots[s].Occupied || _slotScheduledThisFrame[s] || !_slots[s].HasRendered)
                        continue;

                    long ageFrames = _frameIndex - _slots[s].LastRenderedFrame;
                    if (ageFrames < 1L)
                        ageFrames = 1L;

                    float distSq = _slotDistSqThisFrame[s];
                    double denom = Math.Max(Math.Sqrt(Math.Max((double)distSq, 0.0)), 4.0);
                    double score = (double)ageFrames / denom;

                    if (bestSlot < 0
                        || score > bestScore
                        || (score == bestScore && (ageFrames > bestAge
                            || (ageFrames == bestAge && distSq < bestDistSq))))
                    {
                        bestSlot = s;
                        bestScore = score;
                        bestAge = ageFrames;
                        bestDistSq = distSq;
                    }
                }

                if (bestSlot < 0)
                    break;

                CommitScheduledRender(bestSlot, scheduledCount, outRenderThisFrame);
                scheduledCount++;
            }

            // Step F: RF-3 Never-Rendered Safety Guard — emit ONLY currently visible assigned slots
            // that have rendered in a prior frame OR were scheduled for render on THIS frame.
            int readyCount = 0;
            for (int s = 0; s < effectiveMax; s++)
            {
                if (_slots[s].Occupied && _slots[s].HasRendered)
                {
                    readyCount++;
                    if (outReadyPoolBindings != null)
                        outReadyPoolBindings.Add(new KeyValuePair<long, int>(_slots[s].LightKey, s));
                }
            }
            ActiveReadySlotCount = readyCount;
        }

        private void CommitScheduledRender(
            int slotIdx,
            int viewIndex,
            List<ShadowRenderAssignment> outRenderThisFrame)
        {
            _slotScheduledThisFrame[slotIdx] = true;
            _slots[slotIdx].HasRendered = true;
            _slots[slotIdx].LastRenderedFrame = _frameIndex;
            _slots[slotIdx].PrevPos = _slotPosThisFrame[slotIdx];
            _slots[slotIdx].PrevForward = _slotFwdThisFrame[slotIdx];
            _slots[slotIdx].PrevUp = _slotUpThisFrame[slotIdx];
            _slots[slotIdx].PrevRange = _slotRangeThisFrame[slotIdx];
            _slots[slotIdx].PrevApertureCos = _slotApertureThisFrame[slotIdx];

            if (outRenderThisFrame != null)
            {
                outRenderThisFrame.Add(new ShadowRenderAssignment
                {
                    PoolSlot = slotIdx,
                    ViewIndex = viewIndex,
                    CandidateIndex = _slots[slotIdx].AssignedCandidateIndex,
                });
            }
        }

        private int SelectTopCandidates(IReadOnlyList<ShadowSpotCandidate> candidates, int effectiveMax)
        {
            int selectedCount = 0;
            int total = candidates.Count;

            for (int i = 0; i < total; i++)
            {
                ShadowSpotCandidate c = candidates[i];
                float rawDistSq = SanitizeDistSq(c.ViewerDistSq);
                bool holdsSlot = FindOccupiedSlotByKey(c.LightKey) >= 0;
                double sortKey = (holdsSlot && rawDistSq < float.MaxValue)
                    ? (double)rawDistSq * ExistingSlotStabilityBias
                    : (double)rawDistSq;

                // Deduplicate if the same LightKey appears more than once in candidates
                int dupIdx = FindSelectedIndexByKey(c.LightKey, selectedCount);
                if (dupIdx >= 0)
                {
                    if (!IsCandidateBetter(
                        sortKey, holdsSlot, rawDistSq, c.LightKey, i,
                        _selectedSortKeys[dupIdx], _selectedHeldSlot[dupIdx], _selectedRawDistSq[dupIdx],
                        _selectedLightKeys[dupIdx], _selectedCandidateIndices[dupIdx]))
                    {
                        continue;
                    }

                    // Remove old duplicate before re-inserting at its improved rank
                    for (int k = dupIdx; k < selectedCount - 1; k++)
                    {
                        _selectedCandidateIndices[k] = _selectedCandidateIndices[k + 1];
                        _selectedLightKeys[k] = _selectedLightKeys[k + 1];
                        _selectedRawDistSq[k] = _selectedRawDistSq[k + 1];
                        _selectedSortKeys[k] = _selectedSortKeys[k + 1];
                        _selectedHeldSlot[k] = _selectedHeldSlot[k + 1];
                    }
                    selectedCount--;
                }

                if (selectedCount == effectiveMax)
                {
                    int last = selectedCount - 1;
                    if (!IsCandidateBetter(
                        sortKey, holdsSlot, rawDistSq, c.LightKey, i,
                        _selectedSortKeys[last], _selectedHeldSlot[last], _selectedRawDistSq[last],
                        _selectedLightKeys[last], _selectedCandidateIndices[last]))
                    {
                        continue;
                    }
                    selectedCount--;
                }

                // Insertion sort into the <= 24 selected array
                int pos = selectedCount;
                while (pos > 0 && IsCandidateBetter(
                    sortKey, holdsSlot, rawDistSq, c.LightKey, i,
                    _selectedSortKeys[pos - 1], _selectedHeldSlot[pos - 1], _selectedRawDistSq[pos - 1],
                    _selectedLightKeys[pos - 1], _selectedCandidateIndices[pos - 1]))
                {
                    _selectedCandidateIndices[pos] = _selectedCandidateIndices[pos - 1];
                    _selectedLightKeys[pos] = _selectedLightKeys[pos - 1];
                    _selectedRawDistSq[pos] = _selectedRawDistSq[pos - 1];
                    _selectedSortKeys[pos] = _selectedSortKeys[pos - 1];
                    _selectedHeldSlot[pos] = _selectedHeldSlot[pos - 1];
                    pos--;
                }

                _selectedCandidateIndices[pos] = i;
                _selectedLightKeys[pos] = c.LightKey;
                _selectedRawDistSq[pos] = rawDistSq;
                _selectedSortKeys[pos] = sortKey;
                _selectedHeldSlot[pos] = holdsSlot;
                selectedCount++;
            }

            return selectedCount;
        }

        private void InsertTier1Sorted(int slotIdx, float distSq, ref int tier1Count)
        {
            int pos = tier1Count;
            while (pos > 0 && (distSq < _tier1DistSq[pos - 1]
                || (distSq == _tier1DistSq[pos - 1] && slotIdx < _tier1Slots[pos - 1])))
            {
                _tier1Slots[pos] = _tier1Slots[pos - 1];
                _tier1DistSq[pos] = _tier1DistSq[pos - 1];
                pos--;
            }

            _tier1Slots[pos] = slotIdx;
            _tier1DistSq[pos] = distSq;
            tier1Count++;
        }

        private int FindOccupiedSlotByKey(long lightKey)
        {
            for (int s = 0; s < MaxSupportedPoolSlots; s++)
            {
                if (_slots[s].Occupied && _slots[s].LightKey == lightKey)
                    return s;
            }
            return -1;
        }

        private int FindSelectedIndexByKey(long lightKey, int selectedCount)
        {
            for (int j = 0; j < selectedCount; j++)
            {
                if (_selectedLightKeys[j] == lightKey)
                    return j;
            }
            return -1;
        }

        private int FindLowestFreeSlot(int effectiveMax)
        {
            for (int s = 0; s < effectiveMax; s++)
            {
                if (!_slots[s].Occupied)
                    return s;
            }
            return -1;
        }

        private static bool IsCandidateBetter(
            double sortKeyA, bool heldA, float rawDistA, long keyA, int idxA,
            double sortKeyB, bool heldB, float rawDistB, long keyB, int idxB)
        {
            if (sortKeyA != sortKeyB) return sortKeyA < sortKeyB;
            if (heldA != heldB) return heldA;
            if (rawDistA != rawDistB) return rawDistA < rawDistB;
            if (keyA != keyB) return keyA < keyB;
            return idxA < idxB;
        }

        private static int ClampInt(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        private static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }

        private static bool IsFinite(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        private static float SanitizeDistSq(float distSq)
        {
            if (!IsFinite(distSq))
                return float.MaxValue;
            return distSq < 0f ? 0f : distSq;
        }

        private static Vector3D SanitizePos(Vector3D p)
        {
            return new Vector3D(
                IsFinite(p.X) ? p.X : 0.0,
                IsFinite(p.Y) ? p.Y : 0.0,
                IsFinite(p.Z) ? p.Z : 0.0);
        }

        private static Vector3 NormalizeOrDefault(Vector3 v, Vector3 fallback)
        {
            if (!IsFinite(v.X) || !IsFinite(v.Y) || !IsFinite(v.Z))
                return fallback;

            double dx = v.X;
            double dy = v.Y;
            double dz = v.Z;
            double lenSq = dx * dx + dy * dy + dz * dz;
            if (lenSq <= 1e-12 || !IsFinite(lenSq))
                return fallback;

            double invLen = 1.0 / Math.Sqrt(lenSq);
            return new Vector3((float)(dx * invLen), (float)(dy * invLen), (float)(dz * invLen));
        }
    }

    /// <summary>
    /// Deterministic spotlight visibility culler with temporal distance hysteresis to eliminate
    /// border strobing/popping when more than maxVisible spotlights compete in dense hangars.
    /// Zero steady-state allocations per frame.
    /// </summary>
    public sealed class SpotlightHysteresisCuller
    {
        public const float DefaultHysteresisFactor = 0.90f;

        private struct ScoredLight
        {
            public int Index;
            public long LightKey;
            public float RawDistSq;
            public float EffDistSq;
        }

        private sealed class ScoredLightComparer : IComparer<ScoredLight>
        {
            public int Compare(ScoredLight a, ScoredLight b)
            {
                int cmp = a.EffDistSq.CompareTo(b.EffDistSq);
                if (cmp != 0) return cmp;
                cmp = a.RawDistSq.CompareTo(b.RawDistSq);
                if (cmp != 0) return cmp;
                cmp = a.LightKey.CompareTo(b.LightKey);
                if (cmp != 0) return cmp;
                return a.Index.CompareTo(b.Index);
            }
        }

        private static readonly IComparer<ScoredLight> Comparer = new ScoredLightComparer();

        private HashSet<long> _prevVisible = new HashSet<long>();
        private HashSet<long> _nextVisible = new HashSet<long>();
        private ScoredLight[] _scratch = new ScoredLight[256];

        public void Reset()
        {
            _prevVisible.Clear();
            _nextVisible.Clear();
        }

        public void SelectVisibleIndices(
            IReadOnlyList<KeyValuePair<long, float>> lightIdAndDistSq,
            int maxVisible,
            float hysteresisFactor,
            List<int> outSelectedIndices)
        {
            if (outSelectedIndices != null)
                outSelectedIndices.Clear();

            if (lightIdAndDistSq == null || lightIdAndDistSq.Count == 0 || maxVisible <= 0)
            {
                _prevVisible.Clear();
                return;
            }

            int count = lightIdAndDistSq.Count;
            _nextVisible.Clear();

            if (count <= maxVisible)
            {
                for (int i = 0; i < count; i++)
                {
                    if (outSelectedIndices != null)
                        outSelectedIndices.Add(i);
                    _nextVisible.Add(lightIdAndDistSq[i].Key);
                }
                SwapVisibleSets();
                return;
            }

            float factor = (!float.IsNaN(hysteresisFactor) && !float.IsInfinity(hysteresisFactor))
                ? ClampFloat(hysteresisFactor, 0.5f, 1.0f)
                : DefaultHysteresisFactor;

            if (_scratch.Length < count)
            {
                int newLen = _scratch.Length;
                while (newLen < count)
                    newLen *= 2;
                _scratch = new ScoredLight[newLen];
            }

            for (int i = 0; i < count; i++)
            {
                KeyValuePair<long, float> entry = lightIdAndDistSq[i];
                long key = entry.Key;
                float raw = entry.Value;
                if (float.IsNaN(raw) || float.IsInfinity(raw))
                    raw = float.MaxValue;
                else if (raw < 0f)
                    raw = 0f;

                bool wasPrev = _prevVisible.Contains(key);
                float eff = (wasPrev && raw < float.MaxValue) ? raw * factor : raw;

                _scratch[i] = new ScoredLight
                {
                    Index = i,
                    LightKey = key,
                    RawDistSq = raw,
                    EffDistSq = eff,
                };
            }

            Array.Sort(_scratch, 0, count, Comparer);

            for (int i = 0; i < maxVisible; i++)
            {
                if (outSelectedIndices != null)
                    outSelectedIndices.Add(_scratch[i].Index);
                _nextVisible.Add(_scratch[i].LightKey);
            }

            SwapVisibleSets();
        }

        private void SwapVisibleSets()
        {
            HashSet<long> tmp = _prevVisible;
            _prevVisible = _nextVisible;
            _nextVisible = tmp;
        }

        private static float ClampFloat(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
