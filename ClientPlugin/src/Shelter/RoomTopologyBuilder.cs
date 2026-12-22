using System;
using System.Collections.Generic;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Pure (game-free) builder for the per-grid airtight-room cell / room-id arrays published through
    /// RoomMaskSnapshot and the RoomIdLookup delegate (read by the render thread and any other thread).
    /// Those arrays are IMMUTABLE once published, so they are never pooled or rewritten in place.
    /// Instead the sort happens in reusable power-of-two scratch buffers, and the result is compared with the
    /// previously published arrays: identical content keeps the old references (0 B, and the snapshot's
    /// ReferenceEquals topology-change test stays false); only a real topology change allocates fresh exact-size arrays.
    /// Game thread only.
    /// </summary>
    internal sealed class RoomTopologyBuilder
    {
        Vector3I[] _scratchCells = new Vector3I[256];
        ushort[] _scratchRooms = new ushort[256];

        public int ReuseCount { get; private set; }
        public int AllocatedCount { get; private set; }
        public int ScratchCapacity { get { return _scratchCells.Length; } }

        /// <summary>
        /// <paramref name="cells"/> must be non-empty. Returns true when the previous arrays are still exact
        /// (outputs alias them); false when new immutable arrays were allocated.
        /// </summary>
        public bool Commit(
            HashSet<Vector3I> cells,
            Dictionary<Vector3I, ushort> cellRooms,
            Vector3I[] prevCells,
            ushort[] prevRooms,
            out Vector3I[] outCells,
            out ushort[] outRooms)
        {
            int n = cells.Count;
            if (n > _scratchCells.Length)
            {
                int cap = _scratchCells.Length;
                while (cap < n)
                    cap <<= 1;
                _scratchCells = new Vector3I[cap];
                _scratchRooms = new ushort[cap];
            }

            cells.CopyTo(_scratchCells);
            for (int i = 0; i < n; i++)
            {
                ushort rid;
                _scratchRooms[i] = cellRooms.TryGetValue(_scratchCells[i], out rid) ? rid : (ushort)0;
            }
            Array.Sort(_scratchCells, _scratchRooms, 0, n, CellComparer.Instance);

            if (prevCells != null && prevRooms != null && prevCells.Length == n && prevRooms.Length == n)
            {
                bool same = true;
                for (int i = 0; i < n; i++)
                {
                    if (prevCells[i] != _scratchCells[i] || prevRooms[i] != _scratchRooms[i])
                    {
                        same = false;
                        break;
                    }
                }
                if (same)
                {
                    ReuseCount++;
                    outCells = prevCells;
                    outRooms = prevRooms;
                    return true;
                }
            }

            var arr = new Vector3I[n];
            var roomArr = new ushort[n];
            Array.Copy(_scratchCells, arr, n);
            Array.Copy(_scratchRooms, roomArr, n);
            AllocatedCount++;
            outCells = arr;
            outRooms = roomArr;
            return false;
        }
    }
}
