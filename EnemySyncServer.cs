using System;
using System.Collections.Generic;
using System.Text;
using Hkmp.Api.Server;
using Hkmp.Api.Server.Networking;
using Hkmp.Networking.Packet.Data;

namespace HkmpEnemySync
{
    /// <summary>
    /// Server-side relay for the EnemySync addon.
    ///
    /// HKMP does not broadcast addon data automatically, so this class:
    ///  - tells each client its own player ID,
    ///  - selects a scene authority (lowest player ID in each scene),
    ///  - relays authority snapshots/state/health to other players in the same scene,
    ///  - routes damage requests from non-authority players to the scene authority.
    /// </summary>
    internal class EnemySyncServer
    {
        private readonly ServerAddon _addon;
        private readonly IServerApi _api;

        private IServerAddonNetworkSender<ClientPacketId> _sender;
        private IServerAddonNetworkReceiver<ServerPacketId> _receiver;

        private readonly object _lock = new object();
        private readonly Dictionary<ushort, string> _lastScene = new Dictionary<ushort, string>();
        private readonly Dictionary<string, ushort> _lastAuthority =
            new Dictionary<string, ushort>(StringComparer.Ordinal);

        private long _entityStateRelayed;
        private long _entityStateDropped;
        private long _snapshotEntriesRelayed;
        private long _snapshotDropped;
        private long _healthRelayed;
        private long _damageForwarded;
        private long _snapshotRequestsForwarded;
        private long _snapshotEntryCountSinceLog;
        private DateTime _lastSnapshotLogUtc = DateTime.MinValue;

        public EnemySyncServer(ServerAddon addon, IServerApi api)
        {
            _addon = addon;
            _api = api;
        }

        public void Initialize()
        {
            SyncLog.Info("Server addon Initialize: obtaining network sender/receiver");
            _sender = _api.NetServer.GetNetworkSender<ClientPacketId>(_addon);
            _receiver = _api.NetServer.GetNetworkReceiver<ServerPacketId>(
                _addon,
                PacketFactory.CreateServerBound
            );

            _receiver.RegisterPacketHandler<HelloPacket>(ServerPacketId.Hello, OnHello);
            _receiver.RegisterPacketHandler<PacketDataCollection<EntityStateData>>(ServerPacketId.EntityState, OnEntityStates);
            _receiver.RegisterPacketHandler<PacketDataCollection<HealthUpdateData>>(ServerPacketId.HealthUpdate, OnHealthUpdates);
            _receiver.RegisterPacketHandler<PacketDataCollection<DamageRequestData>>(ServerPacketId.DamageRequest, OnDamageRequests);
            _receiver.RegisterPacketHandler<PacketDataCollection<SnapshotData>>(ServerPacketId.Snapshot, OnSnapshots);
            _receiver.RegisterPacketHandler(ServerPacketId.RequestSnapshot, OnRequestSnapshot);

            var manager = _api.ServerManager;
            manager.PlayerConnectEvent += OnPlayerConnect;
            manager.PlayerDisconnectEvent += OnPlayerDisconnect;
            manager.PlayerEnterSceneEvent += OnPlayerEnterScene;
            manager.PlayerLeaveSceneEvent += OnPlayerLeaveScene;

            SyncLog.Info("Server addon initialized: packet handlers and player/scene events registered");
        }

        private static string PlayerLabel(IServerPlayer player)
        {
            if (player == null)
            {
                return "<null>";
            }

            return $"player {player.Id} ('{player.Username}')";
        }

        private void OnHello(ushort id, HelloPacket packet)
        {
            SyncLog.Info($"Server received Hello from player {id} (client protocol v{packet.ProtocolVersion})");
            if (packet.ProtocolVersion != Protocol.Version)
            {
                SyncLog.Warn(
                    $"Protocol mismatch: player {id} uses v{packet.ProtocolVersion}, server uses v{Protocol.Version}"
                );
            }

            try
            {
                _sender.SendSingleData(
                    ClientPacketId.Welcome,
                    new WelcomePacket
                    {
                        ProtocolVersion = Protocol.Version,
                        PlayerId = id
                    },
                    id
                );
                SyncLog.Info($"Sent Welcome to player {id} (assigned id {id}, protocol v{Protocol.Version})");
            }
            catch (Exception e)
            {
                SyncLog.Exception($"Failed to send Welcome to player {id}", e);
                return;
            }

            var player = _api.ServerManager.GetPlayer(id);
            if (player == null)
            {
                SyncLog.Warn($"Hello from player {id}: player is not known to ServerManager yet");
                return;
            }

            var scene = player.CurrentScene ?? "";
            lock (_lock)
            {
                _lastScene[id] = scene;
            }

            SyncLog.Info($"{PlayerLabel(player)} Hello completed; current scene='{scene}'");
            if (!string.IsNullOrEmpty(scene))
            {
                RecomputeScene(scene);
            }
        }

        private void OnPlayerConnect(IServerPlayer player)
        {
            if (player == null)
            {
                SyncLog.Warn("PlayerConnectEvent fired with null player");
                return;
            }

            lock (_lock)
            {
                _lastScene[player.Id] = player.CurrentScene ?? "";
            }

            SyncLog.Info(
                $"PlayerConnectEvent: {PlayerLabel(player)}, scene='{player.CurrentScene ?? ""}', ip={player.IpAddressString}"
            );
        }

        private void OnPlayerEnterScene(IServerPlayer player)
        {
            if (player == null)
            {
                return;
            }

            var newScene = player.CurrentScene ?? "";
            string oldScene;
            lock (_lock)
            {
                _lastScene.TryGetValue(player.Id, out oldScene);
                _lastScene[player.Id] = newScene;
            }

            SyncLog.Info(
                $"PlayerEnterSceneEvent: {PlayerLabel(player)} scene '{oldScene ?? ""}' -> '{newScene}'"
            );

            if (!string.IsNullOrEmpty(oldScene) && oldScene != newScene)
            {
                RecomputeScene(oldScene);
            }

            if (!string.IsNullOrEmpty(newScene))
            {
                RecomputeScene(newScene);
            }
        }

        private void OnPlayerLeaveScene(IServerPlayer player)
        {
            if (player == null)
            {
                return;
            }

            string oldScene;
            lock (_lock)
            {
                _lastScene.TryGetValue(player.Id, out oldScene);
                _lastScene[player.Id] = "";
            }

            SyncLog.Info(
                $"PlayerLeaveSceneEvent: {PlayerLabel(player)} left scene '{oldScene ?? ""}' (CurrentScene='{player.CurrentScene ?? ""}')"
            );

            if (!string.IsNullOrEmpty(oldScene))
            {
                RecomputeScene(oldScene);
            }
        }

        private void OnPlayerDisconnect(IServerPlayer player)
        {
            if (player == null)
            {
                SyncLog.Warn("PlayerDisconnectEvent fired with null player");
                return;
            }

            string oldScene;
            lock (_lock)
            {
                _lastScene.TryGetValue(player.Id, out oldScene);
                _lastScene.Remove(player.Id);
            }

            SyncLog.Info(
                $"PlayerDisconnectEvent: {PlayerLabel(player)} (last tracked scene='{oldScene ?? ""}')"
            );

            if (!string.IsNullOrEmpty(oldScene))
            {
                RecomputeScene(oldScene);
            }
        }

        private void RecomputeScene(string scene)
        {
            if (string.IsNullOrEmpty(scene))
            {
                return;
            }

            var players = GetPlayersInScene(scene);
            ushort authority = ushort.MaxValue;
            var members = new StringBuilder();
            foreach (var player in players)
            {
                if (members.Length > 0)
                {
                    members.Append(", ");
                }

                members.Append(player.Id).Append(':').Append(player.Username ?? "?");
                if (player.Id < authority)
                {
                    authority = player.Id;
                }
            }

            ushort previousAuthority;
            bool hadPreviousAuthority;
            lock (_lock)
            {
                hadPreviousAuthority = _lastAuthority.TryGetValue(scene, out previousAuthority);
                _lastAuthority[scene] = authority;
            }

            var previousText = !hadPreviousAuthority
                ? "unset"
                : previousAuthority == ushort.MaxValue ? "none" : previousAuthority.ToString();
            SyncLog.Info(
                $"RecomputeScene '{scene}': members=[{members}], authority={(authority == ushort.MaxValue ? "none" : authority.ToString())} (previous={previousText})"
            );

            foreach (var player in players)
            {
                try
                {
                    _sender.SendSingleData(
                        ClientPacketId.AuthorityUpdate,
                        new AuthorityUpdatePacket
                        {
                            SceneName = scene,
                            AuthorityId = authority
                        },
                        player.Id
                    );
                }
                catch (Exception e)
                {
                    SyncLog.Exception($"Failed to send AuthorityUpdate to player {player.Id}", e);
                }
            }
        }

        private List<IServerPlayer> GetPlayersInScene(string scene)
        {
            var result = new List<IServerPlayer>();
            var players = _api.ServerManager.Players;
            if (players == null)
            {
                return result;
            }

            foreach (var player in players)
            {
                if (player != null && player.CurrentScene == scene)
                {
                    result.Add(player);
                }
            }

            return result;
        }

        private ushort GetAuthority(string scene)
        {
            ushort authority = ushort.MaxValue;
            var players = _api.ServerManager.Players;
            if (players == null)
            {
                return authority;
            }

            foreach (var player in players)
            {
                if (player != null && player.CurrentScene == scene && player.Id < authority)
                {
                    authority = player.Id;
                }
            }

            return authority;
        }

        private string GetPlayerScene(ushort id)
        {
            var player = _api.ServerManager.GetPlayer(id);
            if (player == null)
            {
                return "";
            }

            return player.CurrentScene ?? "";
        }

        private bool IsSenderAuthority(ushort id, out string scene)
        {
            scene = GetPlayerScene(id);
            if (string.IsNullOrEmpty(scene))
            {
                return false;
            }

            return GetAuthority(scene) == id;
        }

        private void RelayToOthersInScene<TPacket>(
            string scene,
            ushort senderId,
            ClientPacketId packetId,
            TPacket data
        ) where TPacket : Hkmp.Networking.Packet.IPacketData, new()
        {
            foreach (var other in GetPlayersInScene(scene))
            {
                if (other.Id == senderId)
                {
                    continue;
                }

                try
                {
                    _sender.SendCollectionData(packetId, data, other.Id);
                }
                catch (Exception e)
                {
                    SyncLog.Exception($"Relay {packetId} from player {senderId} to player {other.Id} failed", e);
                }
            }
        }

        private void OnEntityStates(ushort id, PacketDataCollection<EntityStateData> packets)
        {
            foreach (var instance in packets.DataInstances)
            {
                var packet = instance as EntityStateData;
                if (packet != null)
                {
                    HandleEntityState(id, packet);
                }
            }
        }

        private void HandleEntityState(ushort id, EntityStateData packet)
        {
            if (!IsSenderAuthority(id, out var scene))
            {
                _entityStateDropped++;
                if (_entityStateDropped <= 5 || _entityStateDropped % 500 == 0)
                {
                    SyncLog.Warn(
                        $"Dropped EntityState from non-authority player {id} (scene='{GetPlayerScene(id)}', dropped total={_entityStateDropped})"
                    );
                }

                return;
            }

            RelayToOthersInScene(scene, id, ClientPacketId.EntityState, packet);

            _entityStateRelayed++;
            if (_entityStateRelayed == 1 || _entityStateRelayed % 1000 == 0)
            {
                SyncLog.Info(
                    $"Relayed {_entityStateRelayed} EntityState packets so far (latest: authority={id} scene='{scene}' entity=0x{packet.Id:X8} pos=({packet.X:F2},{packet.Y:F2}) vel=({packet.Vx:F2},{packet.Vy:F2}) scale=({packet.ScaleX:F2},{packet.ScaleY:F2}))"
                );
            }
            else
            {
                SyncLog.Debug(
                    $"Relay EntityState: authority={id} scene='{scene}' entity=0x{packet.Id:X8} pos=({packet.X:F2},{packet.Y:F2})"
                );
            }
        }

        private void OnHealthUpdates(ushort id, PacketDataCollection<HealthUpdateData> packets)
        {
            foreach (var instance in packets.DataInstances)
            {
                var packet = instance as HealthUpdateData;
                if (packet != null)
                {
                    HandleHealthUpdate(id, packet);
                }
            }
        }

        private void HandleHealthUpdate(ushort id, HealthUpdateData packet)
        {
            if (!IsSenderAuthority(id, out var scene))
            {
                SyncLog.Warn(
                    $"Dropped HealthUpdate from non-authority player {id} (scene='{GetPlayerScene(id)}'): entity=0x{packet.Id:X8} hp={packet.Hp}/{packet.MaxHp} state={StateName(packet.State)}"
                );
                return;
            }

            _healthRelayed++;
            SyncLog.Info(
                $"Relay HealthUpdate #{_healthRelayed}: authority={id} scene='{scene}' entity=0x{packet.Id:X8} hp={packet.Hp}/{packet.MaxHp} state={StateName(packet.State)}"
            );
            RelayToOthersInScene(scene, id, ClientPacketId.HealthUpdate, packet);
        }

        private void OnSnapshots(ushort id, PacketDataCollection<SnapshotData> packets)
        {
            foreach (var instance in packets.DataInstances)
            {
                var packet = instance as SnapshotData;
                if (packet != null)
                {
                    HandleSnapshot(id, packet);
                }
            }
        }

        private void HandleSnapshot(ushort id, SnapshotData packet)
        {
            if (!IsSenderAuthority(id, out var scene))
            {
                _snapshotDropped++;
                if (_snapshotDropped <= 5 || _snapshotDropped % 200 == 0)
                {
                    SyncLog.Warn(
                        $"Dropped Snapshot entry from non-authority player {id} (scene='{GetPlayerScene(id)}', dropped total={_snapshotDropped})"
                    );
                }

                return;
            }

            RelayToOthersInScene(scene, id, ClientPacketId.Snapshot, packet);

            _snapshotEntriesRelayed++;
            _snapshotEntryCountSinceLog++;
            var now = DateTime.UtcNow;
            var nonAlive = packet.State != EntityStateValue.Alive;
            if (nonAlive || (now - _lastSnapshotLogUtc).TotalMilliseconds >= 2000)
            {
                SyncLog.Info(
                    $"Relay Snapshot entries from authority={id} scene='{scene}': {_snapshotEntryCountSinceLog} entries since last log, total={_snapshotEntriesRelayed}; latest: entity=0x{packet.Id:X8} name='{packet.Name}' parent='{packet.ParentName}' hp={packet.Hp}/{packet.MaxHp} state={StateName(packet.State)} pos=({packet.X:F2},{packet.Y:F2})"
                );
                _snapshotEntryCountSinceLog = 0;
                _lastSnapshotLogUtc = now;
            }
            else
            {
                SyncLog.Debug(
                    $"Relay Snapshot: authority={id} scene='{scene}' entity=0x{packet.Id:X8} name='{packet.Name}' hp={packet.Hp}/{packet.MaxHp} state={StateName(packet.State)} pos=({packet.X:F2},{packet.Y:F2})"
                );
            }
        }

        private void OnDamageRequests(ushort id, PacketDataCollection<DamageRequestData> packets)
        {
            foreach (var instance in packets.DataInstances)
            {
                var packet = instance as DamageRequestData;
                if (packet != null)
                {
                    HandleDamageRequest(id, packet);
                }
            }
        }

        private void HandleDamageRequest(ushort id, DamageRequestData packet)
        {
            var scene = GetPlayerScene(id);
            if (string.IsNullOrEmpty(scene))
            {
                SyncLog.Warn(
                    $"DamageRequest from player {id} ignored: sender has no current scene (entity=0x{packet.Id:X8}, dmg={packet.Damage})"
                );
                return;
            }

            var authority = GetAuthority(scene);
            if (authority == ushort.MaxValue || authority == id)
            {
                SyncLog.Warn(
                    $"DamageRequest from player {id} in scene='{scene}' ignored: no other authority (authority={authority}, entity=0x{packet.Id:X8}, dmg={packet.Damage})"
                );
                return;
            }

            packet.RequesterId = id;
            _damageForwarded++;
            SyncLog.Info(
                $"Forwarding DamageRequest #{_damageForwarded}: from player {id} -> authority {authority} scene='{scene}' entity=0x{packet.Id:X8} dmg={packet.Damage} dir={packet.Direction:F2} ignoreInvuln={packet.IgnoreInvulnerable}"
            );
            try
            {
                _sender.SendCollectionData(ClientPacketId.DamageRequest, packet, authority);
            }
            catch (Exception e)
            {
                SyncLog.Exception($"Failed to forward damage request to authority {authority}", e);
            }
        }

        private void OnRequestSnapshot(ushort id)
        {
            var scene = GetPlayerScene(id);
            if (string.IsNullOrEmpty(scene))
            {
                SyncLog.Warn($"RequestSnapshot from player {id} ignored: sender has no current scene");
                return;
            }

            var authority = GetAuthority(scene);
            if (authority == ushort.MaxValue || authority == id)
            {
                SyncLog.Warn(
                    $"RequestSnapshot from player {id} in scene='{scene}' ignored: sender is already authority or no authority exists (authority={authority})"
                );
                return;
            }

            _snapshotRequestsForwarded++;
            SyncLog.Info(
                $"Forwarding RequestSnapshot #{_snapshotRequestsForwarded}: from player {id} -> authority {authority} scene='{scene}'"
            );
            try
            {
                _sender.SendSingleData(ClientPacketId.RequestSnapshot, new EmptyPacketData(), authority);
            }
            catch (Exception e)
            {
                SyncLog.Exception($"Failed to forward snapshot request to authority {authority}", e);
            }
        }

        internal static string StateName(byte state)
        {
            switch (state)
            {
                case EntityStateValue.Alive:
                    return "Alive";
                case EntityStateValue.Dead:
                    return "Dead";
                case EntityStateValue.Despawned:
                    return "Despawned";
                default:
                    return "Unknown(" + state + ")";
            }
        }
    }
}
