using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using VRageMath;

#if !WEATHER_NO_GAME
using HarmonyLib;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using Sandbox.ModAPI;
using VRage.Collections;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Layer 1 shelter scanner (game thread, 4 Hz): collects all airtight rooms
    /// (pressurized or depressurized) and enclosed cockpits from the 16 nearest grids within 180m.
    /// Publishes lock-free RoomMaskSnapshot instances from a pre-allocated ring buffer
    /// (zero per-tick heap allocations in steady state).
    /// </summary>
    public sealed class AirtightRoomScanner
    {
        public const string RoomIdLookupAppDomainKey = "RevaleWeather/RoomIdLookup/1";

        public volatile RoomMaskSnapshot Snapshot = RoomMaskSnapshot.Empty;
        public int ActiveGridCount { get; private set; }
        public int ActiveCellCount { get; private set; }
        public int ActiveRoomBoxCount { get; private set; }
        public int EnclosureCacheHits { get; private set; }
        public int EnclosureZeroRoomSkips { get; private set; }
        public int EnclosureFallbackRebuilds { get; private set; }
        public bool IsSubscribedToEnclosureBus { get; private set; }

#if !WEATHER_NO_GAME
        const double ReachMeters = 180.0;
        const double RefreshIntervalSec = 0.25;
        const int MaxRoomBoxes = 64;
        const int RingSlots = 8;

        struct LocalCellBox
        {
            public Vector3I Min;
            public Vector3I Max;
        }

        sealed class SnapshotSlot
        {
            public readonly RoomGridInput[] Grids = new RoomGridInput[ShelterData.MaxGrids];
            public readonly RoomGpuBox[] Boxes = new RoomGpuBox[MaxRoomBoxes];
            // G11: ring-paired snapshot wrapper re-initialized in place on publish (0 B per refresh)
            public readonly RoomMaskSnapshot Snap;

            public SnapshotSlot()
            {
                Snap = new RoomMaskSnapshot(Grids, 0, 0, Boxes, 0);
            }
        }

        struct GridCacheMeta
        {
            public long EnclosureVersion;
            public ulong CockpitHash;
            public bool FromBus;
        }

        sealed class GridRoomEntry
        {
            public readonly Vector3I[] Cells;
            public readonly ushort[] RoomIds;

            public GridRoomEntry(Vector3I[] cells, ushort[] roomIds)
            {
                Cells = cells ?? EmptyCells;
                RoomIds = roomIds ?? EmptyRoomIds;
            }
        }

        static readonly Vector3I[] EmptyCells = new Vector3I[0];
        static readonly ushort[] EmptyRoomIds = new ushort[0];
        static readonly Comparison<MyCubeGrid> GridDistanceComparison = CompareGridsByDistance;

        [ThreadStatic]
        static Vector3D _sortEyePos;

        readonly SnapshotSlot[] _ring = new SnapshotSlot[RingSlots];
        int _ringCursor;
        bool _topologyDirty;

        readonly List<MyEntity> _prunedEntities = new List<MyEntity>(64);
        readonly List<MyCubeGrid> _nearby = new List<MyCubeGrid>(32);
        readonly List<IMyOxygenRoom> _rooms = new List<IMyOxygenRoom>(16);
        readonly HashSet<Vector3I> _roomCells = new HashSet<Vector3I>();
        readonly List<Vector3I> _addedScratch = new List<Vector3I>(256);
        readonly Dictionary<long, Vector3I[]> _topology = new Dictionary<long, Vector3I[]>();
        readonly Dictionary<long, ushort[]> _topologyRoomIds = new Dictionary<long, ushort[]>();
        readonly ConcurrentDictionary<long, GridRoomEntry> _roomLookup = new ConcurrentDictionary<long, GridRoomEntry>();
        readonly Dictionary<Vector3I, ushort> _cellRooms = new Dictionary<Vector3I, ushort>();
        readonly HashSet<ushort> _usedRoomIds = new HashSet<ushort>();
        readonly Dictionary<long, List<LocalCellBox>> _roomBoxCache = new Dictionary<long, List<LocalCellBox>>();
        readonly Stack<List<LocalCellBox>> _boxListPool = new Stack<List<LocalCellBox>>(16);
        readonly HashSet<long> _present = new HashSet<long>();
        readonly List<long> _expired = new List<long>(16);
        readonly Dictionary<long, GridCacheMeta> _meta = new Dictionary<long, GridCacheMeta>();
        readonly long[] _presentIds = new long[ShelterData.MaxGrids];
        readonly Action<long, long> _onTopologyChanged;
        readonly Func<long, int, int, int, int> _lookupRoomIdDelegate;
        bool _lookupPublished;
        volatile int _presentIdCount;
        volatile bool _immediateRefreshRequested;
        readonly HashSet<Vector3I> _cells = new HashSet<Vector3I>();
        readonly RoomTopologyBuilder _topologyBuilder = new RoomTopologyBuilder();

        object _session;
        double _nextRefresh = double.NegativeInfinity;
        bool _errorLogged;
#endif

        public AirtightRoomScanner()
        {
#if !WEATHER_NO_GAME
            _onTopologyChanged = OnTopologyChanged;
            _lookupRoomIdDelegate = LookupRoomId;
            for (int i = 0; i < RingSlots; i++)
                _ring[i] = new SnapshotSlot();
            for (int i = 0; i < 16; i++)
                _boxListPool.Push(new List<LocalCellBox>(8));
            lock (string.Intern(RoomIdLookupAppDomainKey))
                AppDomain.CurrentDomain.SetData(RoomIdLookupAppDomainKey, _lookupRoomIdDelegate);
            _lookupPublished = true;
#endif
        }

        public void Dispose()
        {
            Reset();
#if !WEATHER_NO_GAME
            lock (string.Intern(RoomIdLookupAppDomainKey))
            {
                if (ReferenceEquals(AppDomain.CurrentDomain.GetData(RoomIdLookupAppDomainKey), _lookupRoomIdDelegate))
                    AppDomain.CurrentDomain.SetData(RoomIdLookupAppDomainKey, null);
            }
            _lookupPublished = false;
#endif
        }

        public void ResetSession()
        {
            Reset();
        }

        public void Reset()
        {
#if !WEATHER_NO_GAME
            _session = null;
            _nextRefresh = double.NegativeInfinity;
            _topologyDirty = false;
            _nearby.Clear();
            _prunedEntities.Clear();
            _topology.Clear();
            _topologyRoomIds.Clear();
            _roomLookup.Clear();
            _meta.Clear();
            _presentIdCount = 0;
            _immediateRefreshRequested = false;
            Unsubscribe();
            foreach (var kv in _roomBoxCache)
            {
                kv.Value.Clear();
                _boxListPool.Push(kv.Value);
            }
            _roomBoxCache.Clear();
#endif
            Snapshot = RoomMaskSnapshot.Empty;
            ActiveGridCount = 0;
            ActiveCellCount = 0;
            ActiveRoomBoxCount = 0;
        }

        public void Update(Vector3D eyePos, double timeSec, Action<string> log)
        {
#if !WEATHER_NO_GAME
            try
            {
                var session = MyAPIGateway.Session;
                if (!ReferenceEquals(session, _session) || timeSec < _nextRefresh - RefreshIntervalSec * 4.0)
                {
                    Reset();
                    _session = session;
                }
                if (session == null || MyAPIGateway.Entities == null || !ShelterEvaluator.IsFiniteVec3D(eyePos))
                {
                    Snapshot = RoomMaskSnapshot.Empty;
                    ActiveGridCount = 0;
                    ActiveCellCount = 0;
                    ActiveRoomBoxCount = 0;
                    return;
                }
                if (!_lookupPublished)
                {
                    lock (string.Intern(RoomIdLookupAppDomainKey))
                        AppDomain.CurrentDomain.SetData(RoomIdLookupAppDomainKey, _lookupRoomIdDelegate);
                }
                if (MySandboxGame.IsPaused && ReferenceEquals(session, _session) && _nextRefresh > double.NegativeInfinity)
                    return;

                if (timeSec >= _nextRefresh || _immediateRefreshRequested)
                {
                    _immediateRefreshRequested = false;
                    _nextRefresh = timeSec + RefreshIntervalSec;
                    RefreshTopology(eyePos);
                    _topologyDirty = true;
                }

                // Skip slot swap & snapshot wrapper allocation when stationary (same topology & grid WorldMatrices)
                if (!_topologyDirty && SnapshotMatchesNearbyGrids())
                    return;

                _topologyDirty = false;
                RoomMaskSnapshot prevSnap = Snapshot;
                _ringCursor = (_ringCursor + 1) % RingSlots;
                SnapshotSlot slot = _ring[_ringCursor];

                int gridIdx = 0;
                int totalCells = 0;
                int boxIdx = 0;
                // Route 7A: a publish caused purely by grid motion keeps the previous topology version, so the GPU
                // room-cell payload is never re-sorted / re-packed while a ship is simply flying.
                bool topologyChanged = false;

                for (int i = 0; i < _nearby.Count && gridIdx < ShelterData.MaxGrids; i++)
                {
                    MyCubeGrid grid = _nearby[i];
                    if (grid == null || grid.Closed || grid.MarkedForClose) continue;

                    Vector3I[] cells;
                    ushort[] roomIds;
                    if (!_topology.TryGetValue(grid.EntityId, out cells) || cells.Length == 0) continue;
                    if (!_topologyRoomIds.TryGetValue(grid.EntityId, out roomIds) || roomIds == null || roomIds.Length != cells.Length)
                        roomIds = null;
                    if (totalCells + cells.Length > ShelterData.MaxCells) continue;

                    MatrixD worldMatrix = grid.WorldMatrix;
                    double gridSize = grid.GridSize;

                    if (!topologyChanged)
                    {
                        topologyChanged = gridIdx >= prevSnap.ActiveGridCount
                            || !ReferenceEquals(prevSnap.Grids[gridIdx].Cells, cells)
                            || !ReferenceEquals(prevSnap.Grids[gridIdx].CellRoomIds, roomIds)
                            || prevSnap.Grids[gridIdx].GridSize != gridSize;
                    }

                    slot.Grids[gridIdx++] = new RoomGridInput
                    {
                        WorldMatrix = worldMatrix,
                        GridSize = gridSize,
                        Cells = cells,
                        CellRoomIds = roomIds,
                        RenderObjectId = grid.Render?.GetRenderObjectID() ?? uint.MaxValue,
                    };
                    totalCells += cells.Length;

                    List<LocalCellBox> localBoxes;
                    if (_roomBoxCache.TryGetValue(grid.EntityId, out localBoxes))
                    {
                        for (int b = 0; b < localBoxes.Count && boxIdx < MaxRoomBoxes; b++)
                        {
                            LocalCellBox lb = localBoxes[b];
                            slot.Boxes[boxIdx++] = RoomGpuBox.FromCellBounds(worldMatrix, gridSize, lb.Min, lb.Max);
                        }
                    }
                }

                if (gridIdx == 0)
                {
                    Snapshot = RoomMaskSnapshot.Empty;
                    ActiveGridCount = 0;
                    ActiveCellCount = 0;
                    ActiveRoomBoxCount = 0;
                }
                else
                {
                    if (gridIdx != prevSnap.ActiveGridCount || totalCells != prevSnap.ActiveCellCount)
                        topologyChanged = true;
                    long keepTopology = topologyChanged ? 0L : prevSnap.TopologyVersion;
                    slot.Snap.Set(slot.Grids, gridIdx, totalCells, slot.Boxes, boxIdx, keepTopology, eyePos);
                    Snapshot = slot.Snap;
                    ActiveGridCount = gridIdx;
                    ActiveCellCount = totalCells;
                    ActiveRoomBoxCount = boxIdx;
                }
            }
            catch (Exception ex)
            {
                Snapshot = RoomMaskSnapshot.Empty;
                ActiveGridCount = 0;
                ActiveCellCount = 0;
                ActiveRoomBoxCount = 0;
                if (!_errorLogged && log != null)
                {
                    _errorLogged = true;
                    log("AirtightRoomScanner error: " + ex.Message);
                }
            }
#else
            Snapshot = RoomMaskSnapshot.Empty;
            ActiveGridCount = 0;
            ActiveCellCount = 0;
            ActiveRoomBoxCount = 0;
#endif
        }

#if !WEATHER_NO_GAME
        bool SnapshotMatchesNearbyGrids()
        {
            RoomMaskSnapshot prev = Snapshot;
            int expected = 0;
            int totalCells = 0;
            for (int i = 0; i < _nearby.Count && expected < ShelterData.MaxGrids; i++)
            {
                MyCubeGrid grid = _nearby[i];
                if (grid == null || grid.Closed || grid.MarkedForClose) continue;
                Vector3I[] cells;
                if (!_topology.TryGetValue(grid.EntityId, out cells) || cells.Length == 0) continue;
                if (totalCells + cells.Length > ShelterData.MaxCells) continue;

                if (expected >= prev.ActiveGridCount)
                    return false;
                ushort[] roomIds;
                if (!_topologyRoomIds.TryGetValue(grid.EntityId, out roomIds))
                    roomIds = null;
                uint renderId = grid.Render?.GetRenderObjectID() ?? uint.MaxValue;
                if (!ReferenceEquals(prev.Grids[expected].Cells, cells) ||
                    !ReferenceEquals(prev.Grids[expected].CellRoomIds, roomIds) ||
                    prev.Grids[expected].RenderObjectId != renderId ||
                    prev.Grids[expected].WorldMatrix != grid.WorldMatrix)
                    return false;

                totalCells += cells.Length;
                expected++;
            }
            return expected == prev.ActiveGridCount;
        }
        static int CompareGridsByDistance(MyCubeGrid a, MyCubeGrid b)
        {
            double da = ((IMyCubeGrid)a).WorldAABB.DistanceSquared(_sortEyePos);
            double db = ((IMyCubeGrid)b).WorldAABB.DistanceSquared(_sortEyePos);
            return da.CompareTo(db);
        }

        List<LocalCellBox> RentBoxList(long entityId)
        {
            List<LocalCellBox> list;
            if (_roomBoxCache.TryGetValue(entityId, out list))
            {
                list.Clear();
                return list;
            }
            list = _boxListPool.Count > 0 ? _boxListPool.Pop() : new List<LocalCellBox>(8);
            list.Clear();
            _roomBoxCache[entityId] = list;
            return list;
        }

        void RefreshTopology(Vector3D eyePos)
        {
            _nearby.Clear();
            _present.Clear();
            _prunedEntities.Clear();

            var sphere = new BoundingSphereD(eyePos, ReachMeters);
            MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref sphere, _prunedEntities);

            for (int i = 0; i < _prunedEntities.Count; i++)
            {
                var grid = _prunedEntities[i] as MyCubeGrid;
                if (grid != null && !grid.Closed && !grid.MarkedForClose)
                    _nearby.Add(grid);
            }

            if (_nearby.Count > 1)
            {
                _sortEyePos = eyePos;
                _nearby.Sort(GridDistanceComparison);
            }
            if (_nearby.Count > ShelterData.MaxGrids)
                _nearby.RemoveRange(ShelterData.MaxGrids, _nearby.Count - ShelterData.MaxGrids);

            int presentCount = 0;
            bool busActive = GridEnclosureBridge.IsServiceActive();
            if (busActive)
            {
                if (GridEnclosureBridge.SubscribeTopologyChanged(_onTopologyChanged))
                    IsSubscribedToEnclosureBus = true;
            }
            else if (IsSubscribedToEnclosureBus)
            {
                Unsubscribe();
            }

            for (int i = 0; i < _nearby.Count; i++)
            {
                MyCubeGrid grid = _nearby[i];
                _present.Add(grid.EntityId);
                if (presentCount < _presentIds.Length)
                    _presentIds[presentCount++] = grid.EntityId;
                var api = (IMyCubeGrid)grid;
                var gas = api.GasSystem;
                if (gas != null && gas.IsProcessingData)
                    continue;

                long busVersion = 0L;
                bool busProcessing = false;
                int busRooms = 0;
                bool hasSnapshot = busActive && GridEnclosureBridge.TryGetGridState(grid.EntityId, out busVersion, out busProcessing, out busRooms);

                ulong cockpitHash = 0UL;
                GridCacheMeta cached = default(GridCacheMeta);
                bool hasCached = _topology.ContainsKey(grid.EntityId) && _meta.TryGetValue(grid.EntityId, out cached);
                if (!hasCached)
                    cached = default(GridCacheMeta);

                GridEnclosureCacheDecision decision = GridEnclosureCacheDecision.RebuildGasAndCockpits;
                if (hasSnapshot)
                {
                    cockpitHash = ComputeCockpitHash(grid);
                    decision = GridEnclosureBridge.EvaluateGridCache(
                        busActive, true, busVersion, busProcessing, busRooms,
                        hasCached, hasCached && cached.FromBus ? cached.EnclosureVersion : -1L,
                        cached.CockpitHash, cockpitHash);
                }

                if (decision == GridEnclosureCacheDecision.HoldWhileProcessing)
                    continue;
                if (decision == GridEnclosureCacheDecision.KeepCached)
                {
                    EnclosureCacheHits++;
                    continue;
                }

                _cells.Clear();
                _cellRooms.Clear();
                _usedRoomIds.Clear();
                _rooms.Clear();
                List<LocalCellBox> localBoxes = RentBoxList(grid.EntityId);

                bool gasReadSucceeded = false;
                if (decision == GridEnclosureCacheDecision.SkipGasZeroAirtight)
                {
                    EnclosureZeroRoomSkips++;
                    gasReadSucceeded = true;
                }
                else
                {
                    EnclosureFallbackRebuilds++;
                    gasReadSucceeded = CollectAirtightRooms(gas, grid.EntityId, localBoxes);
                }

                // Enclosed cockpits stay dry inside regardless of power state (zero-alloc struct enumerator)
                foreach (MyCockpit seat in grid.GetFatBlocks<MyCockpit>())
                {
                    if (seat == null || seat.Closed || seat.MarkedForClose)
                        continue;
                    MyCockpitDefinition def = seat.BlockDefinition;
                    if (def == null || !def.IsPressurized)
                        continue;

                    var slim = seat.SlimBlock;
                    if (slim == null)
                        continue;

                    ushort cockpitRoomId = ShelterData.ComputeStableRoomId(grid.EntityId, slim.Min, _usedRoomIds);
                    for (int x = slim.Min.X; x <= slim.Max.X; x++)
                        for (int y = slim.Min.Y; y <= slim.Max.Y; y++)
                            for (int z = slim.Min.Z; z <= slim.Max.Z; z++)
                            {
                                if (_cells.Count >= ShelterData.MaxCells)
                                    continue;
                                var cell = new Vector3I(x, y, z);
                                ushort existing;
                                if (!_cellRooms.TryGetValue(cell, out existing))
                                    _cellRooms[cell] = cockpitRoomId;
                                _cells.Add(cell);
                            }

                    localBoxes.Add(new LocalCellBox { Min = slim.Min, Max = slim.Max });
                }

                if (_cells.Count == 0)
                {
                    _topology[grid.EntityId] = EmptyCells;
                    _topologyRoomIds[grid.EntityId] = EmptyRoomIds;
                    GridRoomEntry removedEmpty;
                    _roomLookup.TryRemove(grid.EntityId, out removedEmpty);
                }
                else
                {
                    Vector3I[] prevArr;
                    ushort[] prevRooms;
                    _topology.TryGetValue(grid.EntityId, out prevArr);
                    _topologyRoomIds.TryGetValue(grid.EntityId, out prevRooms);
                    Vector3I[] arr;
                    ushort[] roomArr;
                    bool reused = _topologyBuilder.Commit(_cells, _cellRooms, prevArr, prevRooms, out arr, out roomArr);
                    _topology[grid.EntityId] = arr;
                    _topologyRoomIds[grid.EntityId] = roomArr;
                    GridRoomEntry existingEntry;
                    if (!reused || !_roomLookup.TryGetValue(grid.EntityId, out existingEntry) || !ReferenceEquals(existingEntry.Cells, arr))
                        _roomLookup[grid.EntityId] = new GridRoomEntry(arr, roomArr);
                }

                bool cacheTrustedFromBus = hasSnapshot && gasReadSucceeded;
                _meta[grid.EntityId] = new GridCacheMeta
                {
                    EnclosureVersion = cacheTrustedFromBus ? busVersion : -1L,
                    CockpitHash = cockpitHash,
                    FromBus = cacheTrustedFromBus,
                };
            }
            _presentIdCount = presentCount;

            _expired.Clear();
            foreach (var kv in _topology)
            {
                if (!_present.Contains(kv.Key))
                    _expired.Add(kv.Key);
            }
            for (int i = 0; i < _expired.Count; i++)
            {
                long id = _expired[i];
                _topology.Remove(id);
                _topologyRoomIds.Remove(id);
                GridRoomEntry removedLookup;
                _roomLookup.TryRemove(id, out removedLookup);
                _meta.Remove(id);
                List<LocalCellBox> removed;
                if (_roomBoxCache.TryGetValue(id, out removed))
                {
                    removed.Clear();
                    _boxListPool.Push(removed);
                    _roomBoxCache.Remove(id);
                }
            }
        }

        /// <summary>Zero-alloc FNV-1a mix of the pressurized-cockpit set (count, id, pressurized, cell bounds).</summary>
        static ulong ComputeCockpitHash(MyCubeGrid grid)
        {
            ulong h = 14695981039346656037UL;
            int count = 0;
            foreach (MyCockpit seat in grid.GetFatBlocks<MyCockpit>())
            {
                if (seat == null || seat.Closed || seat.MarkedForClose)
                    continue;
                var slim = seat.SlimBlock;
                if (slim == null)
                    continue;
                MyCockpitDefinition def = seat.BlockDefinition;
                count++;
                h = Mix(h, (ulong)seat.EntityId);
                h = Mix(h, def != null && def.IsPressurized ? 1UL : 0UL);
                h = Mix(h, unchecked((uint)slim.Min.X));
                h = Mix(h, unchecked((uint)slim.Min.Y));
                h = Mix(h, unchecked((uint)slim.Min.Z));
                h = Mix(h, unchecked((uint)slim.Max.X));
                h = Mix(h, unchecked((uint)slim.Max.Y));
                h = Mix(h, unchecked((uint)slim.Max.Z));
            }
            return Mix(h, (ulong)count);
        }

        static ulong Mix(ulong h, ulong v)
        {
            unchecked
            {
                h ^= v;
                return h * 1099511628211UL;
            }
        }

        void OnTopologyChanged(long gridId, long version)
        {
            // May run on any thread: read-only scan of a game-thread-written id array; a torn read only costs/skips one early refresh.
            int n = _presentIdCount;
            for (int i = 0; i < n; i++)
            {
                if (_presentIds[i] == gridId)
                {
                    _immediateRefreshRequested = true;
                    return;
                }
            }
        }

        void Unsubscribe()
        {
            GridEnclosureBridge.UnsubscribeTopologyChanged(_onTopologyChanged);
            IsSubscribedToEnclosureBus = false;
        }

        int LookupRoomId(long gridId, int cx, int cy, int cz)
        {
            try
            {
                GridRoomEntry entry;
                if (!_roomLookup.TryGetValue(gridId, out entry))
                    return 0;
                Vector3I[] cells = entry.Cells;
                ushort[] roomIds = entry.RoomIds;
                if (cells == null || roomIds == null || cells.Length == 0 || cells.Length != roomIds.Length)
                    return 0;

                var key = new Vector3I(cx, cy, cz);
                int lo = 0;
                int hi = cells.Length - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    int cmp = CellComparer.Instance.Compare(cells[mid], key);
                    if (cmp == 0)
                        return (int)roomIds[mid];
                    if (cmp < 0) lo = mid + 1;
                    else hi = mid - 1;
                }
            }
            catch
            {
            }
            return 0;
        }

        // Keen's public GetRooms(List<...>) rebuilds and stores a new HashSet for EVERY
        // room, including the usually huge open room. Use the same reverse lookup only
        // for airtight rooms, with one scanner-owned destination (never Keen's task scratch).
        static class GasTopology
        {
            internal static readonly AccessTools.FieldRef<MyGridGasSystem, MyOxygenCube> Cube;
            internal static readonly AccessTools.FieldRef<MyGridGasSystem, MyConcurrentList<MyOxygenRoom>> Rooms;

            static GasTopology()
            {
                try
                {
                    Cube = AccessTools.FieldRefAccess<MyGridGasSystem, MyOxygenCube>("m_cubeRoom");
                    Rooms = AccessTools.FieldRefAccess<MyGridGasSystem, MyConcurrentList<MyOxygenRoom>>("m_rooms");
                }
                catch { } // Keep the public API as a compatibility fallback if Keen changes the private layout.
            }
        }

        bool CollectAirtightRooms(IMyGridGasSystem gas, long gridId, List<LocalCellBox> localBoxes)
        {
            if (gas == null || gas.IsProcessingData)
                return false;

            if (gas is MyGridGasSystem live && GasTopology.Cube != null && GasTopology.Rooms != null)
            {
                MyOxygenCube cube = GasTopology.Cube(live);
                MyConcurrentList<MyOxygenRoom> rooms = GasTopology.Rooms(live);
                if (cube == null || rooms == null || rooms.Count == 0)
                    return false;
                foreach (MyOxygenRoom room in rooms)
                {
                    if (room == null || !room.IsAirtight)
                        continue;
                    _roomCells.Clear();
                    cube.GetBlocksOfRoom(room, _roomCells);
                    AddAirtightRoom(new HashSetReader<Vector3I>(_roomCells), gridId, localBoxes);
                }
                return true;
            }

            if (!gas.GetRooms(_rooms))
                return false;
            for (int i = 0; i < _rooms.Count; i++)
            {
                IMyOxygenRoom room = _rooms[i];
                if (room != null && room.IsAirtight && room.Blocks.IsValid)
                    AddAirtightRoom(room.Blocks, gridId, localBoxes);
            }
            return true;
        }

        void AddAirtightRoom(HashSetReader<Vector3I> cells, long gridId, List<LocalCellBox> localBoxes)
        {
            if (!AddRoomBounded(cells, out LocalCellBox roomBox))
                return;
            ushort roomId = ShelterData.ComputeStableRoomId(gridId, roomBox.Min, _usedRoomIds);
            for (int i = 0; i < _addedScratch.Count; i++)
                _cellRooms[_addedScratch[i]] = roomId;
            localBoxes.Add(roomBox);
        }

        bool AddRoomBounded(HashSetReader<Vector3I> blocks, out LocalCellBox bounds)
        {
            _addedScratch.Clear();
            bool hasAny = false;
            Vector3I minC = default(Vector3I);
            Vector3I maxC = default(Vector3I);

            foreach (Vector3I cell in blocks)
            {
                if (_cells.Add(cell))
                    _addedScratch.Add(cell);

                if (_cells.Count > ShelterData.MaxCells)
                {
                    // Omit partial room so no fake dry hole appears
                    for (int i = 0; i < _addedScratch.Count; i++)
                        _cells.Remove(_addedScratch[i]);
                    bounds = default(LocalCellBox);
                    return false;
                }

                if (!hasAny)
                {
                    minC = cell;
                    maxC = cell;
                    hasAny = true;
                }
                else
                {
                    if (cell.X < minC.X) minC.X = cell.X;
                    if (cell.Y < minC.Y) minC.Y = cell.Y;
                    if (cell.Z < minC.Z) minC.Z = cell.Z;
                    if (cell.X > maxC.X) maxC.X = cell.X;
                    if (cell.Y > maxC.Y) maxC.Y = cell.Y;
                    if (cell.Z > maxC.Z) maxC.Z = cell.Z;
                }
            }

            bounds = new LocalCellBox { Min = minC, Max = maxC };
            return hasAny;
        }
#endif
    }
}
