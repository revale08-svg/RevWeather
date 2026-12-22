#if !WEATHER_NO_GAME
using System;
using System.Collections.Generic;
using System.Threading;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.ModAPI;

namespace Revale.Weather
{
    /// <summary>
    /// Server-authoritative secure multiplayer synchronization for physically based light optics
    /// across Torch dedicated servers, listen hosts, and Pulsar clients.
    /// Strictly server-safe: zero SharpDX, RevRenderBus, VRage.Audio, or VRage.Render references.
    /// </summary>
    public static class LightOpticsSync
    {
        private static readonly object _stateLock = new object();
        private static readonly object _pendingReqLock = new object();
        private static readonly HashSet<long> _pendingStreamInIds = new HashSet<long>();

        private static volatile WeatherConfig _config = WeatherConfig.CreateDefault();
        private static Action<string> _log;
        private static volatile bool _attached;
        private static int _streamInFlushScheduled;

        public static bool IsAttached
        {
            get { return _attached; }
        }

        public static void UpdateConfig(WeatherConfig cfg)
        {
            _config = cfg ?? WeatherConfig.CreateDefault();
        }

        /// <summary>
        /// Attaches the secure multiplayer message handler for the active session.
        /// On non-server MP clients, immediately requests all customized light blocks from the server.
        /// Safe to call from any thread; marshals handler registration onto UpdateThread when needed.
        /// </summary>
        public static void AttachSession(WeatherConfig cfg, Action<string> log)
        {
            _config = cfg ?? WeatherConfig.CreateDefault();
            _log = log;

            LightOpticsStorage.EnsureStorageGuidRegistered();

            MySandboxGame game = MySandboxGame.Static;
            if (game != null && game.UpdateThread != null && Thread.CurrentThread != game.UpdateThread)
            {
                game.Invoke(AttachSessionOnGameThread, "RevaleWeather.LightOpticsSync.Attach");
                return;
            }

            AttachSessionOnGameThread();
        }

        /// <summary>
        /// Detaches the secure multiplayer message handler and clears session caches cleanly
        /// on the game thread (avoiding races with in-flight network messages).
        /// </summary>
        public static void DetachSession()
        {
            lock (_pendingReqLock)
            {
                _pendingStreamInIds.Clear();
            }
            Interlocked.Exchange(ref _streamInFlushScheduled, 0);

            MySandboxGame game = MySandboxGame.Static;
            if (game != null && game.UpdateThread != null && Thread.CurrentThread != game.UpdateThread)
            {
                try
                {
                    game.Invoke(DetachSessionOnGameThread, "RevaleWeather.LightOpticsSync.Detach");
                    return;
                }
                catch
                {
                    DetachSessionCleanupFallback();
                    return;
                }
            }

            DetachSessionOnGameThread();
        }

        /// <summary>
        /// Requests a full batch sync of all customized light blocks from the server (non-server MP clients only).
        /// </summary>
        public static void RequestSyncFromServer()
        {
            try
            {
                IMyMultiplayer mp = MyAPIGateway.Multiplayer;
                if (mp == null || !mp.MultiplayerActive || Sync.IsServer)
                    return;

                byte[] payload = LightOpticsModel.EncodeSyncRequestPacket(null);
                mp.SendMessageToServer(LightOpticsModel.NetChannelId, payload, true);
            }
            catch (Exception ex)
            {
                Log("[LightOpticsSync] Failed requesting sync from server: " + ex.Message);
            }
        }

        /// <summary>
        /// Broadcasts authoritative server optics enable state and range limits (MsgServerLimits 0x04)
        /// to all connected multiplayer clients. When reclampExistingBlocks is true, also re-clamps any
        /// loaded customized light blocks that exceed the updated limits, persists them to block storage,
        /// applies them locally, and broadcasts changed entries in chunked (&lt;= 128) MsgBatchSync packets.
        /// Safe to call from any thread; marshals onto UpdateThread when needed.
        /// </summary>
        public static void BroadcastServerLimits(WeatherConfig cfg, bool reclampExistingBlocks)
        {
            WeatherConfig activeCfg = cfg ?? _config ?? WeatherConfig.CreateDefault();
            _config = activeCfg;

            MySandboxGame game = MySandboxGame.Static;
            if (game != null && game.UpdateThread != null && Thread.CurrentThread != game.UpdateThread)
            {
                try
                {
                    game.Invoke(
                        delegate { BroadcastServerLimitsOnGameThread(activeCfg, reclampExistingBlocks); },
                        "RevaleWeather.LightOpticsSync.BroadcastServerLimits");
                }
                catch (Exception ex)
                {
                    Log("[LightOpticsSync] Failed marshaling BroadcastServerLimits to game thread: " + ex.Message);
                }
                return;
            }

            BroadcastServerLimitsOnGameThread(activeCfg, reclampExistingBlocks);
        }

        /// <summary>
        /// Applies a local UI/PB edit to a light block, persists to MyModStorageComponent, refreshes
        /// local light properties, and replicates over multiplayer cleanly.
        /// </summary>
        public static void NotifyLocalEdit(MyCubeBlock block, LightOpticsSettings settings)
        {
            if (block == null || block.MarkedForClose || block.Closed)
                return;
            if (!LightOpticsHooks.IsOpticsEnabled())
                return;

            LightOpticsSettings clamped = LightOpticsHooks.ClampSettingsForBlock(block, settings);
            clamped.HasCustomOptics = true;

            IMyMultiplayer mp = MyAPIGateway.Multiplayer;
            bool mpActive = mp != null && mp.MultiplayerActive;
            bool isAuthoritative = Sync.IsServer || !mpActive;

            LightOpticsStorage.SaveAndCache(block, clamped);
            LightOpticsHooks.ApplyExternalOpticsToBlock(block, clamped);

            if (!mpActive)
                return;

            try
            {
                byte[] payload = LightOpticsModel.EncodeUpdatePacket(block.EntityId, clamped);
                if (isAuthoritative)
                    mp.SendMessageToOthers(LightOpticsModel.NetChannelId, payload, true);
                else
                    mp.SendMessageToServer(LightOpticsModel.NetChannelId, payload, true);
            }
            catch (Exception ex)
            {
                Log("[LightOpticsSync] Failed sending light optics update: " + ex.Message);
            }
        }

        /// <summary>
        /// Queues a streamed-in light block ID on a non-server MP client to coalesce into a single
        /// chunked MsgRequestSync packet on the next game tick (handles grids streaming out and back in).
        /// </summary>
        internal static void RequestBlockSyncIfNeeded(long entityId)
        {
            if (!_attached || entityId == 0L || Sync.IsServer)
                return;

            IMyMultiplayer mp = MyAPIGateway.Multiplayer;
            if (mp == null || !mp.MultiplayerActive)
                return;

            lock (_pendingReqLock)
            {
                _pendingStreamInIds.Add(entityId);
            }

            if (Interlocked.CompareExchange(ref _streamInFlushScheduled, 1, 0) == 0)
            {
                MySandboxGame game = MySandboxGame.Static;
                if (game != null)
                {
                    game.Invoke(FlushPendingStreamInRequests, "RevaleWeather.LightOpticsSync.FlushStreamIn");
                }
                else
                {
                    Interlocked.Exchange(ref _streamInFlushScheduled, 0);
                }
            }
        }

        private static void AttachSessionOnGameThread()
        {
            lock (_stateLock)
            {
                if (_attached)
                    return;

                IMyMultiplayer mp = MyAPIGateway.Multiplayer;
                if (mp != null)
                {
                    try
                    {
                        mp.RegisterSecureMessageHandler(LightOpticsModel.NetChannelId, OnSecureMessage);
                        _attached = true;
                    }
                    catch (Exception ex)
                    {
                        Log("[LightOpticsSync] Failed registering secure message handler: " + ex.Message);
                        return;
                    }
                }
            }

            LightOpticsStorage.EnsureStorageGuidRegistered();

            if (Sync.IsServer)
            {
                LightOpticsHooks.ScanLoadedBlocksIntoStorage();
            }
            else
            {
                RequestSyncFromServer();
            }
        }

        private static void DetachSessionOnGameThread()
        {
            lock (_stateLock)
            {
                if (_attached)
                {
                    _attached = false;
                    try
                    {
                        IMyMultiplayer mp = MyAPIGateway.Multiplayer;
                        if (mp != null)
                            mp.UnregisterSecureMessageHandler(LightOpticsModel.NetChannelId, OnSecureMessage);
                    }
                    catch (Exception ex)
                    {
                        Log("[LightOpticsSync] Failed unregistering secure message handler: " + ex.Message);
                    }
                }
            }

            ClearSessionCaches();
        }

        private static void DetachSessionCleanupFallback()
        {
            lock (_stateLock)
            {
                _attached = false;
            }
            ClearSessionCaches();
        }

        private static void ClearSessionCaches()
        {
            LightOpticsStorage.Clear();
            LightOpticsHooks.ClearRenderPadCache();
            LightOpticsHooks.ClearServerLimitsOverride();
        }

        private static void BroadcastServerLimitsOnGameThread(WeatherConfig cfg, bool reclampExistingBlocks)
        {
            if (!Sync.IsServer)
                return;

            IMyMultiplayer mp = MyAPIGateway.Multiplayer;
            bool mpActive = mp != null && mp.MultiplayerActive;

            if (mpActive)
            {
                try
                {
                    byte[] limitsPacket = LightOpticsModel.EncodeServerLimitsPacket(
                        cfg.EnableLightOptics,
                        cfg.MaxSpotlightConeBaseRadius,
                        cfg.MaxSpotlightDistanceMeters,
                        cfg.MaxLargeInteriorLightRadius);
                    mp.SendMessageToOthers(LightOpticsModel.NetChannelId, limitsPacket, true);
                }
                catch (Exception ex)
                {
                    Log("[LightOpticsSync] Failed broadcasting MsgServerLimits: " + ex.Message);
                }
            }

            if (!reclampExistingBlocks)
                return;

            var changed = new List<KeyValuePair<long, LightOpticsSettings>>();
            LightOpticsHooks.ReclampLoadedCustomizedBlocks(cfg, changed);

            if (!mpActive || changed.Count == 0)
                return;

            try
            {
                for (int offset = 0; offset < changed.Count; offset += LightOpticsModel.MaxBatchPacketEntries)
                {
                    int chunkCount = Math.Min(LightOpticsModel.MaxBatchPacketEntries, changed.Count - offset);
                    byte[] batchPacket = LightOpticsModel.EncodeBatchPacket(changed, offset, chunkCount);
                    mp.SendMessageToOthers(LightOpticsModel.NetChannelId, batchPacket, true);
                }
            }
            catch (Exception ex)
            {
                Log("[LightOpticsSync] Failed broadcasting re-clamped light blocks: " + ex.Message);
            }
        }

        private static void FlushPendingStreamInRequests()
        {
            Interlocked.Exchange(ref _streamInFlushScheduled, 0);

            if (!_attached || Sync.IsServer)
                return;

            IMyMultiplayer mp = MyAPIGateway.Multiplayer;
            if (mp == null || !mp.MultiplayerActive)
                return;

            List<long> ids = null;
            lock (_pendingReqLock)
            {
                if (_pendingStreamInIds.Count == 0)
                    return;
                ids = new List<long>(_pendingStreamInIds);
                _pendingStreamInIds.Clear();
            }

            try
            {
                var chunk = new List<long>(Math.Min(ids.Count, LightOpticsModel.MaxBatchPacketEntries));
                for (int offset = 0; offset < ids.Count; offset += LightOpticsModel.MaxBatchPacketEntries)
                {
                    chunk.Clear();
                    int end = Math.Min(ids.Count, offset + LightOpticsModel.MaxBatchPacketEntries);
                    for (int i = offset; i < end; i++)
                    {
                        LightOpticsSettings cached;
                        if (!LightOpticsStorage.TryGetCached(ids[i], out cached) || !cached.HasCustomOptics)
                            chunk.Add(ids[i]);
                    }
                    if (chunk.Count > 0)
                    {
                        byte[] payload = LightOpticsModel.EncodeSyncRequestPacket(chunk);
                        mp.SendMessageToServer(LightOpticsModel.NetChannelId, payload, true);
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[LightOpticsSync] Failed flushing stream-in sync request: " + ex.Message);
            }
        }

        private static void OnSecureMessage(ushort channelId, byte[] data, ulong senderSteamId, bool isFromServer)
        {
            if (channelId != LightOpticsModel.NetChannelId || data == null || data.Length < 5)
                return;

            try
            {
                byte msgType = data[4];
                if (Sync.IsServer)
                {
                    if (isFromServer || senderSteamId == 0ul)
                        return;

                    switch (msgType)
                    {
                        case LightOpticsModel.MsgUpdateBlock:
                            HandleServerUpdateBlock(data, senderSteamId);
                            break;
                        case LightOpticsModel.MsgRequestSync:
                            HandleServerSyncRequest(data, senderSteamId);
                            break;
                    }
                }
                else
                {
                    if (!isFromServer)
                        return;

                    switch (msgType)
                    {
                        case LightOpticsModel.MsgUpdateBlock:
                            HandleClientUpdateBlock(data);
                            break;
                        case LightOpticsModel.MsgBatchSync:
                            HandleClientBatchSync(data);
                            break;
                        case LightOpticsModel.MsgServerLimits:
                            HandleClientServerLimits(data);
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[LightOpticsSync] Error processing secure message: " + ex.Message);
            }
        }

        private static void HandleServerUpdateBlock(byte[] data, ulong senderSteamId)
        {
            WeatherConfig cfg = _config;
            if (cfg == null || !cfg.EnableLightOptics)
                return;

            long entityId;
            LightOpticsSettings incoming;
            if (!LightOpticsModel.TryDecodeUpdatePacket(data, out entityId, out incoming))
                return;

            MyCubeBlock block = MyEntities.GetEntityById(entityId) as MyCubeBlock;
            if (block == null || block.MarkedForClose || block.Closed)
                return;

            if (!LightOpticsHooks.IsSupportedLightBlock(block))
                return;

            if (!HasTerminalAccess(block, senderSteamId))
                return;

            LightOpticsSettings clamped = LightOpticsHooks.ClampSettingsForBlock(block, incoming, cfg);
            clamped.HasCustomOptics = true;

            LightOpticsStorage.SaveAndCache(block, clamped);
            LightOpticsHooks.ApplyExternalOpticsToBlock(block, clamped);

            IMyMultiplayer mp = MyAPIGateway.Multiplayer;
            if (mp != null && mp.MultiplayerActive)
            {
                byte[] validatedPayload = LightOpticsModel.EncodeUpdatePacket(entityId, clamped);
                mp.SendMessageToOthers(LightOpticsModel.NetChannelId, validatedPayload, true);
            }
        }

        private static void HandleServerSyncRequest(byte[] data, ulong senderSteamId)
        {
            var requestedIds = new List<long>();
            if (!LightOpticsModel.TryDecodeSyncRequestPacket(data, requestedIds))
                return;

            IMyMultiplayer mp = MyAPIGateway.Multiplayer;
            if (mp == null || !mp.MultiplayerActive)
                return;

            // On full join sync (requestedIds.Count == 0), send authoritative MsgServerLimits FIRST
            // (even when 0 blocks are customized) so clients apply server enable/limits before batch entries.
            if (requestedIds.Count == 0)
            {
                WeatherConfig cfg = _config ?? WeatherConfig.CreateDefault();
                byte[] limitsPacket = LightOpticsModel.EncodeServerLimitsPacket(
                    cfg.EnableLightOptics,
                    cfg.MaxSpotlightConeBaseRadius,
                    cfg.MaxSpotlightDistanceMeters,
                    cfg.MaxLargeInteriorLightRadius);
                mp.SendMessageTo(LightOpticsModel.NetChannelId, limitsPacket, senderSteamId, true);
            }

            var toSend = new List<KeyValuePair<long, LightOpticsSettings>>();
            if (requestedIds.Count == 0)
            {
                LightOpticsStorage.CopyAllCustomized(toSend);
            }
            else
            {
                for (int i = 0; i < requestedIds.Count; i++)
                {
                    long id = requestedIds[i];
                    LightOpticsSettings settings;
                    if (LightOpticsStorage.TryGetCached(id, out settings) && settings.HasCustomOptics)
                    {
                        toSend.Add(new KeyValuePair<long, LightOpticsSettings>(id, settings));
                    }
                    else
                    {
                        MyCubeBlock block = MyEntities.GetEntityById(id) as MyCubeBlock;
                        if (block != null
                            && !block.MarkedForClose
                            && !block.Closed
                            && LightOpticsHooks.TryLoadCustomizedFromBlock(block, out settings))
                        {
                            toSend.Add(new KeyValuePair<long, LightOpticsSettings>(id, settings));
                        }
                    }
                }
            }

            if (toSend.Count == 0)
                return;

            for (int offset = 0; offset < toSend.Count; offset += LightOpticsModel.MaxBatchPacketEntries)
            {
                int chunkCount = Math.Min(LightOpticsModel.MaxBatchPacketEntries, toSend.Count - offset);
                byte[] batchPacket = LightOpticsModel.EncodeBatchPacket(toSend, offset, chunkCount);
                mp.SendMessageTo(LightOpticsModel.NetChannelId, batchPacket, senderSteamId, true);
            }
        }

        private static void HandleClientUpdateBlock(byte[] data)
        {
            long entityId;
            LightOpticsSettings incoming;
            if (!LightOpticsModel.TryDecodeUpdatePacket(data, out entityId, out incoming))
                return;

            ApplyRemoteEntryOnClient(entityId, incoming);
        }

        private static void HandleClientBatchSync(byte[] data)
        {
            var batch = new List<KeyValuePair<long, LightOpticsSettings>>();
            if (!LightOpticsModel.TryDecodeBatchPacket(data, batch))
                return;

            for (int i = 0; i < batch.Count; i++)
                ApplyRemoteEntryOnClient(batch[i].Key, batch[i].Value);
        }

        private static void HandleClientServerLimits(byte[] data)
        {
            bool enableOptics;
            float maxConeBaseRadius;
            float maxSpotDistance;
            float maxLargeInteriorRadius;
            if (!LightOpticsModel.TryDecodeServerLimitsPacket(
                data,
                out enableOptics,
                out maxConeBaseRadius,
                out maxSpotDistance,
                out maxLargeInteriorRadius))
            {
                return;
            }

            LightOpticsHooks.SetServerLimitsOverride(
                enableOptics,
                maxConeBaseRadius,
                maxSpotDistance,
                maxLargeInteriorRadius);
            LightOpticsHooks.RefreshAllLoadedLights();
        }

        private static void ApplyRemoteEntryOnClient(long entityId, LightOpticsSettings incoming)
        {
            if (entityId == 0L)
                return;

            incoming.HasCustomOptics = true;

            MyCubeBlock block = MyEntities.GetEntityById(entityId) as MyCubeBlock;
            if (block != null && !block.MarkedForClose && !block.Closed && LightOpticsHooks.IsSupportedLightBlock(block))
            {
                LightOpticsSettings clamped = LightOpticsHooks.ClampSettingsForBlock(
                    block,
                    incoming,
                    cfgOverride: null,
                    isRemoteServerSync: true);
                clamped.HasCustomOptics = true;
                LightOpticsStorage.SaveAndCache(block, clamped);
                LightOpticsHooks.ApplyExternalOpticsToBlock(block, clamped, isRemoteServerSync: true);
            }
            else
            {
                // Grid has not streamed in yet on this client; cache so Init applies it immediately on stream-in.
                LightOpticsStorage.CacheExternal(entityId, incoming);
            }
        }

        private static bool HasTerminalAccess(MyCubeBlock block, ulong senderSteamId)
        {
            if (block == null || senderSteamId == 0ul)
                return false;

            try
            {
                IMySession session = MyAPIGateway.Session;
                if (session != null && session.GetUserPromoteLevel(senderSteamId) >= MyPromoteLevel.SpaceMaster)
                    return true;

                IMyPlayerCollection players = MyAPIGateway.Players;
                if (players == null)
                    return false;

                long identityId = players.TryGetIdentityId(senderSteamId);
                if (identityId == 0L)
                    return false;

                MyTerminalBlock terminal = block as MyTerminalBlock;
                if (terminal != null)
                    return terminal.CanPlayerChangeValue(identityId);

                return block.GetUserRelationToOwner(identityId).IsFriendly();
            }
            catch
            {
                return false;
            }
        }

        private static void Log(string msg)
        {
            Action<string> logger = _log;
            if (logger != null)
            {
                try { logger(msg); }
                catch { }
            }
        }
    }
}
#endif
