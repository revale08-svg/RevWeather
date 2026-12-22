using System;
using System.Collections.Concurrent;

namespace Revale.Weather
{
    public enum GridEnclosureCacheDecision
    {
        /// <summary>Cached cells/boxes are still valid: skip GetRooms and every rebuild allocation.</summary>
        KeepCached = 0,
        /// <summary>Bus reports zero airtight rooms: skip GetRooms, collect pressurized cockpits only.</summary>
        SkipGasZeroAirtight = 1,
        /// <summary>No usable bus data or topology changed: legacy GetRooms + cockpit rebuild.</summary>
        RebuildGasAndCockpits = 2,
        /// <summary>Gas system is mid-rebuild: keep whatever is cached.</summary>
        HoldWhileProcessing = 3,
    }

    /// <summary>
    /// Pure-BCL reader for Rev EngineCore's Route 7A GridEnclosureBus AppDomain store.
    /// Contract is ConcurrentDictionary&lt;string, object&gt; under "Rev.EngineCore.Enclosure.v1"
    /// (with legacy fallback to "Revale.DiscoverseBus.Enclosure.v1").
    /// </summary>
    public static class GridEnclosureBridge
    {
        public const string AppDomainKey = "Rev.EngineCore.Enclosure.v1";
        public const string LegacyAppDomainKey = "Revale.DiscoverseBus.Enclosure.v1";
        const string ServiceActiveKey = "ServiceActive";
        const string SnapshotsKey = "Snapshots";
        const string TopologyHandlersKey = "TopologyHandlers";

        static ConcurrentDictionary<string, object> GetStore()
        {
            return (AppDomain.CurrentDomain.GetData(AppDomainKey) as ConcurrentDictionary<string, object>)
                ?? (AppDomain.CurrentDomain.GetData(LegacyAppDomainKey) as ConcurrentDictionary<string, object>);
        }

        public static bool IsServiceActive()
        {
            ConcurrentDictionary<string, object> store = GetStore();
            object raw;
            if (store == null || !store.TryGetValue(ServiceActiveKey, out raw))
                return false;
            return raw is bool && (bool)raw;
        }

        public static bool TryGetGridState(long gridId, out long version, out bool isProcessing, out int airtightRoomCount)
        {
            version = 0L;
            isProcessing = false;
            airtightRoomCount = 0;

            ConcurrentDictionary<string, object> store = GetStore();
            object raw;
            if (store == null || !store.TryGetValue(SnapshotsKey, out raw))
                return false;

            var snapshots = raw as ConcurrentDictionary<long, object[]>;
            object[] packet;
            if (snapshots == null || !snapshots.TryGetValue(gridId, out packet) || packet == null || packet.Length < 4)
                return false;

            var header = packet[0] as long[];
            var flags = packet[3] as byte[];
            if (header == null || header.Length < 4 || flags == null)
                return false;
            if (header[0] != gridId)
                return false;

            int count = 0;
            for (int i = 0; i < flags.Length; i++)
            {
                if (flags[i] != 0)
                    count++;
            }

            version = header[1];
            isProcessing = header[3] != 0L;
            airtightRoomCount = count;
            return true;
        }

        static Action<long, long>[] GetHandlers(ConcurrentDictionary<string, object> store)
        {
            object raw;
            if (store.TryGetValue(TopologyHandlersKey, out raw))
            {
                var arr = raw as Action<long, long>[];
                if (arr != null)
                    return arr;
            }
            return new Action<long, long>[0];
        }

        /// <summary>
        /// Attaches when the store exists (never creates it). Returns true only when newly added;
        /// idempotent, allocation-free when already subscribed.
        /// </summary>
        public static bool SubscribeTopologyChanged(Action<long, long> handler)
        {
            if (handler == null)
                return false;
            ConcurrentDictionary<string, object> store = GetStore();
            if (store == null)
                return false;

            lock (store)
            {
                Action<long, long>[] current = GetHandlers(store);
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i] == handler)
                        return false;
                }
                var next = new Action<long, long>[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = handler;
                store[TopologyHandlersKey] = next;
                return true;
            }
        }

        public static bool UnsubscribeTopologyChanged(Action<long, long> handler)
        {
            if (handler == null)
                return false;
            ConcurrentDictionary<string, object> store = GetStore();
            if (store == null)
                return false;

            lock (store)
            {
                Action<long, long>[] current = GetHandlers(store);
                int index = -1;
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i] == handler)
                    {
                        index = i;
                        break;
                    }
                }
                if (index < 0)
                    return false;

                if (current.Length == 1)
                {
                    object removed;
                    store.TryRemove(TopologyHandlersKey, out removed);
                    return true;
                }

                var next = new Action<long, long>[current.Length - 1];
                if (index > 0)
                    Array.Copy(current, 0, next, 0, index);
                if (index < current.Length - 1)
                    Array.Copy(current, index + 1, next, index, current.Length - index - 1);
                store[TopologyHandlersKey] = next;
                return true;
            }
        }

        /// <summary>
        /// Pure cache policy. Pass cachedVersion = -1 for entries that were not built from a bus snapshot.
        /// </summary>
        public static GridEnclosureCacheDecision EvaluateGridCache(
            bool busActive,
            bool hasBusSnapshot,
            long busVersion,
            bool busProcessing,
            int busAirtightRooms,
            bool hasCachedEntry,
            long cachedVersion,
            ulong cachedCockpitHash,
            ulong currentCockpitHash)
        {
            if (!busActive || !hasBusSnapshot)
                return GridEnclosureCacheDecision.RebuildGasAndCockpits;
            if (busProcessing)
                return GridEnclosureCacheDecision.HoldWhileProcessing;
            if (hasCachedEntry && cachedVersion == busVersion && cachedCockpitHash == currentCockpitHash)
                return GridEnclosureCacheDecision.KeepCached;
            if (busAirtightRooms <= 0)
                return GridEnclosureCacheDecision.SkipGasZeroAirtight;
            return GridEnclosureCacheDecision.RebuildGasAndCockpits;
        }
    }
}
