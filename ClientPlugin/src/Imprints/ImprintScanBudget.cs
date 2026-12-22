using System.Diagnostics;

namespace Revale.Weather
{
    /// <summary>
    /// Pure (game-free) wall-clock budget helper for the per-tick thruster / wheel scans in ImprintController.
    /// A scan always completes at least one unit (so it can never stall), then stops once the slice is spent.
    /// </summary>
    internal static class ImprintScanBudget
    {
        public const double SliceMs = 0.4;

        public static readonly long SliceTicks = TicksFor(SliceMs, Stopwatch.Frequency);

        public static long TicksFor(double milliseconds, long timestampFrequency)
        {
            long t = (long)(milliseconds * timestampFrequency / 1000.0);
            return t < 1L ? 1L : t;
        }

        /// <summary>True once <paramref name="unitsDone"/> &gt; 0 and the slice has elapsed.</summary>
        public static bool Exhausted(long startTimestamp, long nowTimestamp, long budgetTicks, int unitsDone)
        {
            return unitsDone > 0 && nowTimestamp - startTimestamp >= budgetTicks;
        }
    }

    /// <summary>
    /// Resume point of a time-sliced round-robin scan: tracks both index fallback and stable sorted EntityId
    /// plus the enumerated-unit index inside that grid so spatial-tree reordering or dynamic grid add/remove
    /// between frames never maps the resume point onto the wrong grid.
    /// </summary>
    internal struct ImprintScanCursor
    {
        public int Grid;
        public int Unit;
        public long GridEntityId;
        public bool HasGridId;

        public void Begin(int gridCount, out int startGrid, out int startUnit)
        {
            if (gridCount <= 0)
            {
                startGrid = 0;
                startUnit = 0;
                return;
            }
            startGrid = Grid >= 0 ? Grid % gridCount : 0;
            startUnit = Unit > 0 ? Unit : 0;
        }

        public void BeginById(long[] sortedIds, int count, out int startGrid, out int startUnit)
        {
            if (sortedIds == null || count <= 0)
            {
                startGrid = 0;
                startUnit = 0;
                return;
            }
            if (!HasGridId)
            {
                startGrid = 0;
                startUnit = 0;
                return;
            }

            // Lower-bound binary search on ascending EntityIds.
            int lo = 0;
            int hi = count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (sortedIds[mid] < GridEntityId)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            if (lo < count)
            {
                startGrid = lo;
                startUnit = sortedIds[lo] == GridEntityId && Unit > 0 ? Unit : 0;
            }
            else
            {
                startGrid = 0;
                startUnit = 0;
            }
        }

        public void Advance(int gridCount)
        {
            Grid = gridCount > 0 ? (Grid + 1) % gridCount : 0;
            Unit = 0;
        }

        public void AdvanceById(long[] sortedIds, int count, int startGrid)
        {
            if (sortedIds == null || count <= 0)
            {
                Grid = 0;
                Unit = 0;
                GridEntityId = 0;
                HasGridId = false;
                return;
            }
            int next = (startGrid + 1) % count;
            Grid = next;
            Unit = 0;
            GridEntityId = sortedIds[next];
            HasGridId = true;
        }

        public void StopAt(int grid, int unit)
        {
            Grid = grid;
            Unit = unit;
        }

        public void StopAtId(long gridEntityId, int unit)
        {
            GridEntityId = gridEntityId;
            HasGridId = true;
            Unit = unit > 0 ? unit : 0;
        }
    }
}
