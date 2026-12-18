using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Hkmp.Api.Client;
using Hkmp.Api.Client.Networking;
using Hkmp.Networking.Packet;
using Hkmp.Networking.Packet.Data;
using HutongGames.PlayMaker;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace HkmpEnemySync
{
    /// <summary>
    /// Client-side enemy synchronization.
    ///
    /// Authority model: for every scene, the connected player with the lowest player ID is the
    /// scene authority. Only that player simulates enemies and sends snapshots/state/health.
    /// All other players freeze their local copies (PlayMaker FSMs disabled, rigidbodies made
    /// kinematic) and follow the authority. Their hits are intercepted and forwarded to the
    /// authority as damage requests instead of changing local HP.
    /// </summary>
    internal class EnemySyncClient : MonoBehaviour
    {
        private const float StateSendInterval = 0.05f;
        private const float ScanInterval = 0.25f;
        private const float SnapshotInterval = 2.0f;
        private const float HealthPollInterval = 0.05f;
        private const float RemoteDeathHideDelay = 1.5f;
        private const float StateHeartbeatInterval = 1.0f;

        private static EnemySyncClient _instance;
        private static readonly FieldInfo EvasionField =
            typeof(HealthManager).GetField("evasionByHitRemaining", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo DamageOverrideField =
            typeof(HealthManager).GetField("damageOverride", BindingFlags.Instance | BindingFlags.NonPublic);

        private EnemySyncClientAddon _addon;
        private IClientApi _api;
        private IClientAddonNetworkSender<ServerPacketId> _sender;
        private IClientAddonNetworkReceiver<ClientPacketId> _receiver;

        private bool _connected;
        private bool _helloPending;
        private float _nextHelloTime;
        private ushort? _localPlayerId;
        private ushort _authorityId = ushort.MaxValue;
        private bool _hasAuthorityInfo;
        private bool _isAuthority;
        private bool _remoteModeActive;
        private string _currentScene = "";
        private bool _isSceneChanging;

        private readonly Dictionary<uint, LocalEnemy> _bySyncId = new Dictionary<uint, LocalEnemy>();
        private readonly Dictionary<HealthManager, LocalEnemy> _byHealthManager =
            new Dictionary<HealthManager, LocalEnemy>();
        private readonly List<LocalEnemy> _localEntities = new List<LocalEnemy>();
        private readonly Dictionary<uint, SnapshotData> _deadEntities = new Dictionary<uint, SnapshotData>();
        private readonly Dictionary<string, ushort> _authorityByScene =
            new Dictionary<string, ushort>(StringComparer.Ordinal);

        private float _nextScanTime;
        private float _nextStateSendTime;
        private float _nextHealthPollTime;
        private float _nextSnapshotBroadcastTime;
        private Transform _attackDummy;

        // Diagnostics (written in the periodic Stats line in EnemySync.log).
        private float _nextStatsLogTime;
        private int _lastTrackedCount = -1;
        private int _lastFoundCount = -1;
        private long _statesRx;
        private long _statesRxUnknown;
        private long _snapshotEntriesRx;
        private long _snapshotEntriesUnmatched;
        private long _healthUpdatesRx;
        private long _statesTx;
        private long _snapshotsBatchesTx;
        private long _snapshotEntriesTx;
        private long _hitsIntercepted;
        private long _damageRequestsSent;
        private long _damageRequestsApplied;
        private int _snapshotBatchAlive;
        private int _snapshotBatchDead;
        private int _snapshotBatchUnmatched;
        private bool _snapshotBatchDirty;
        private int _unmatchedSnapshotLogs;
        private int _unknownStateLogs;

        private class LocalEnemy
        {
            public HealthManager Hm;
            public Rigidbody2D Body;
            public uint LocalId;
            public uint SyncId;
            public int MaxHp;

            public bool Suppressed;
            public PlayMakerFSM[] Fsms;
            public bool[] FsmEnabled;
            public Rigidbody2D[] Bodies;
            public RigidbodyType2D[] BodyTypes;
            public float[] GravityScales;

            public bool HasTarget;
            public Vector2 TargetPosition;
            public Vector2 TargetVelocity;
            public float TargetScaleX = 1f;
            public float TargetScaleY = 1f;
            public float TargetRotation;
            public float TargetTime;

            public bool Removed;
            public float DeadTime = -1f;

            public bool HasSentState;
            public int LastSentHp = int.MinValue;
            public int LastSentMaxHp = -1;
            public bool LastSentDead;
            public byte LastSentState = 255;
            public float LastSentX;
            public float LastSentY;
            public float LastSentVx;
            public float LastSentVy;
            public float LastSentScaleX = 1f;
            public float LastSentScaleY = 1f;
            public float LastSentRotation;
            public float LastSendTime = -999f;
        }

        public static void Initialize(EnemySyncClientAddon addon, IClientApi clientApi)
        {
            if (_instance != null)
            {
                SyncLog.Warn("Client addon initialized twice, ignoring the second instance");
                return;
            }

            SyncLog.Info("Client addon initializing: creating persistent MonoBehaviour");
            var gameObject = new GameObject("HKMP EnemySync Client");
            DontDestroyOnLoad(gameObject);
            _instance = gameObject.AddComponent<EnemySyncClient>();
            _instance.Setup(addon, clientApi);
        }

        private void Setup(EnemySyncClientAddon addon, IClientApi clientApi)
        {
            _addon = addon;
            _api = clientApi;
            _currentScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            SyncLog.Info($"Client addon Setup: active scene='{_currentScene}'");

            try
            {
                _sender = clientApi.NetClient.GetNetworkSender<ServerPacketId>(addon);
                _receiver = clientApi.NetClient.GetNetworkReceiver<ClientPacketId>(
                    addon,
                    PacketFactory.CreateClientBound
                );
                SyncLog.Info("Client addon obtained network sender/receiver");
            }
            catch (Exception e)
            {
                SyncLog.Exception("Failed to obtain network access", e);
                return;
            }

            _receiver.RegisterPacketHandler<WelcomePacket>(ClientPacketId.Welcome, OnWelcome);
            _receiver.RegisterPacketHandler<AuthorityUpdatePacket>(ClientPacketId.AuthorityUpdate, OnAuthorityUpdate);
            _receiver.RegisterPacketHandler<PacketDataCollection<EntityStateData>>(ClientPacketId.EntityState, OnRemoteEntityStates);
            _receiver.RegisterPacketHandler<PacketDataCollection<HealthUpdateData>>(ClientPacketId.HealthUpdate, OnRemoteHealthUpdates);
            _receiver.RegisterPacketHandler<PacketDataCollection<DamageRequestData>>(ClientPacketId.DamageRequest, OnDamageRequests);
            _receiver.RegisterPacketHandler<PacketDataCollection<SnapshotData>>(ClientPacketId.Snapshot, OnSnapshots);
            _receiver.RegisterPacketHandler(ClientPacketId.RequestSnapshot, OnRequestSnapshot);
            SyncLog.Info("Client addon registered 7 packet handlers");

            clientApi.ClientManager.ConnectEvent += OnConnect;
            clientApi.ClientManager.DisconnectEvent += OnDisconnect;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnActiveSceneChanged;

            try
            {
                On.HealthManager.Hit += OnHealthManagerHit;
                On.HealthManager.ApplyExtraDamage += OnHealthManagerApplyExtraDamage;
                SyncLog.Info("Client addon installed HealthManager.Hit and ApplyExtraDamage hooks");
            }
            catch (Exception e)
            {
                SyncLog.Exception("Failed to install HealthManager hooks", e);
            }

            SyncLog.Info($"Client addon v{Identifier.Version} initialized");
        }

        private void OnDestroy()
        {
            if (_instance == this)
            {
                _instance = null;
            }
        }

        // ------------------------------------------------------------------
        // Connection / scene / authority handling
        // ------------------------------------------------------------------

        private void OnConnect()
        {
            if (_connected)
            {
                return;
            }

            _connected = true;
            _helloPending = true;
            _nextHelloTime = 0f;
            _localPlayerId = null;
            _hasAuthorityInfo = false;
            _isAuthority = false;
            _remoteModeActive = false;
            _authorityByScene.Clear();
            _nextStatsLogTime = 0f;
            ResetDiagnosticCounters();
            SyncLog.Info("Client ConnectEvent: connected to server, sending Hello");
            SendHello();
        }

        private void ResetDiagnosticCounters()
        {
            _lastTrackedCount = -1;
            _lastFoundCount = -1;
            _statesRx = 0;
            _statesRxUnknown = 0;
            _snapshotEntriesRx = 0;
            _snapshotEntriesUnmatched = 0;
            _healthUpdatesRx = 0;
            _statesTx = 0;
            _snapshotsBatchesTx = 0;
            _snapshotEntriesTx = 0;
            _hitsIntercepted = 0;
            _damageRequestsSent = 0;
            _damageRequestsApplied = 0;
            _snapshotBatchAlive = 0;
            _snapshotBatchDead = 0;
            _snapshotBatchUnmatched = 0;
            _snapshotBatchDirty = false;
            _unmatchedSnapshotLogs = 0;
            _unknownStateLogs = 0;
        }

        private void OnDisconnect()
        {
            SyncLog.Info("Client DisconnectEvent: disconnecting, releasing all enemies");
            RestoreAllLocalEntities();
            _bySyncId.Clear();
            _byHealthManager.Clear();
            _localEntities.Clear();
            _deadEntities.Clear();
            _authorityByScene.Clear();
            _connected = false;
            _helloPending = false;
            _localPlayerId = null;
            _authorityId = ushort.MaxValue;
            _hasAuthorityInfo = false;
            _isAuthority = false;
            _remoteModeActive = false;
            SyncLog.Info("Client disconnected state cleared");
        }

        private void SendHello()
        {
            if (!_connected)
            {
                return;
            }

            try
            {
                _sender.SendSingleData(
                    ServerPacketId.Hello,
                    new HelloPacket { ProtocolVersion = Protocol.Version }
                );
                // Keep retrying until Welcome arrives; Hello is idempotent on the server.
                SyncLog.Debug($"Sent Hello to server (protocol v{Protocol.Version})");
            }
            catch (Exception e)
            {
                // Addon ID may not be assigned yet; retry from Update.
                _helloPending = true;
                SyncLog.Debug($"SendHello failed (will retry): {e.Message}");
            }
        }

        private void OnWelcome(WelcomePacket packet)
        {
            _helloPending = false;
            _connected = true;
            _localPlayerId = packet.PlayerId;
            SyncLog.Info(
                $"Received Welcome: local player id={packet.PlayerId}, server protocol v{packet.ProtocolVersion}, client protocol v{Protocol.Version}, scene='{_currentScene}'"
            );

            if (packet.ProtocolVersion != Protocol.Version)
            {
                SyncLog.Warn(
                    $"Protocol mismatch: server v{packet.ProtocolVersion}, client v{Protocol.Version}"
                );
            }

            ApplyAuthorityForCurrentScene();
        }

        private void OnAuthorityUpdate(AuthorityUpdatePacket packet)
        {
            if (string.IsNullOrEmpty(packet.SceneName))
            {
                return;
            }

            _authorityByScene[packet.SceneName] = packet.AuthorityId;
            SyncLog.Info(
                $"Received AuthorityUpdate: scene='{packet.SceneName}', authority={AuthorityLabel(packet.AuthorityId)}, currentScene='{_currentScene}', localPlayerId={(_localPlayerId.HasValue ? _localPlayerId.Value.ToString() : "unknown")}"
            );
            if (packet.SceneName == _currentScene)
            {
                ApplyAuthority(packet.AuthorityId);
            }
        }

        private string AuthorityLabel(ushort authorityId)
        {
            if (authorityId == ushort.MaxValue)
            {
                return "none";
            }

            if (_localPlayerId.HasValue && _localPlayerId.Value == authorityId)
            {
                return authorityId + " (me)";
            }

            return authorityId.ToString();
        }

        private void ApplyAuthorityForCurrentScene()
        {
            if (string.IsNullOrEmpty(_currentScene))
            {
                return;
            }

            if (_authorityByScene.TryGetValue(_currentScene, out var authorityId))
            {
                ApplyAuthority(authorityId);
            }
        }

        private void ApplyAuthority(ushort authorityId)
        {
            if (!_localPlayerId.HasValue)
            {
                // We do not know our own ID yet; wait for Welcome.
                return;
            }

            if (_hasAuthorityInfo && _authorityId == authorityId)
            {
                return;
            }

            var hadPreviousAuthority = _hasAuthorityInfo;
            var previousAuthority = _hasAuthorityInfo ? _authorityId : ushort.MaxValue;
            _authorityId = authorityId;
            _hasAuthorityInfo = true;

            if (_localPlayerId.Value == authorityId)
            {
                SyncLog.Info(
                    $"Role change in scene '{_currentScene}': I am now AUTHORITY (was {AuthorityLabel(previousAuthority)}, {(hadPreviousAuthority ? "previous" : "first assignment")}), entities={_localEntities.Count}"
                );
                _remoteModeActive = false;
                BecomeAuthority();
            }
            else
            {
                _isAuthority = false;
                var authorityChanged = previousAuthority != authorityId;
                if (!_remoteModeActive || authorityChanged)
                {
                    _remoteModeActive = true;
                    SyncLog.Info(
                        $"Role change in scene '{_currentScene}': REMOTE mode following player {authorityId} (was {AuthorityLabel(previousAuthority)}), suppressing {_localEntities.Count} local entities and requesting snapshot"
                    );
                    foreach (var entity in _localEntities)
                    {
                        if (entity != null && !entity.Removed)
                        {
                            Suppress(entity);
                        }
                    }

                    SendRequestSnapshot();
                }
            }
        }

        private void BecomeAuthority()
        {
            _isAuthority = true;
            var count = 0;
            foreach (var entity in _localEntities)
            {
                if (entity != null && !entity.Removed)
                {
                    ReleaseSuppression(entity);
                    entity.HasSentState = false;
                    entity.LastSentHp = int.MinValue;
                    entity.LastSentMaxHp = -1;
                    entity.LastSentState = 255;
                    entity.LastSentDead = false;
                    entity.LastSendTime = -999f;
                    count++;
                }
            }

            _nextSnapshotBroadcastTime = 0f;
            _nextStateSendTime = 0f;
            _nextHealthPollTime = 0f;
            SyncLog.Info(
                $"Became enemy authority for scene '{_currentScene}': released suppression on {count} entities, immediate snapshot scheduled"
            );
        }

        private void SendRequestSnapshot()
        {
            if (!_connected || !_localPlayerId.HasValue)
            {
                SyncLog.Debug("RequestSnapshot skipped: not connected or local player id unknown");
                return;
            }

            try
            {
                _sender.SendSingleData(ServerPacketId.RequestSnapshot, new EmptyPacketData());
                SyncLog.Info($"Sent RequestSnapshot to server for scene '{_currentScene}'");
            }
            catch (Exception e)
            {
                // Not connected / no addon ID yet.
                SyncLog.Warn($"SendRequestSnapshot failed: {e.Message}");
            }
        }

        private void OnActiveSceneChanged(Scene oldScene, Scene newScene)
        {
            SyncLog.Info(
                $"Active scene changed: '{oldScene.name}' -> '{newScene.name}' (tracked entities before clear={_localEntities.Count}, suppressed={CountSuppressed()}, deadRecords={_deadEntities.Count})"
            );
            _isSceneChanging = true;
            try
            {
                foreach (var entity in _localEntities)
                {
                    if (entity != null && entity.Hm != null && entity.Suppressed)
                    {
                        ReleaseSuppression(entity);
                    }
                }

                _bySyncId.Clear();
                _byHealthManager.Clear();
                _localEntities.Clear();
                _deadEntities.Clear();

                _currentScene = newScene.name;
                _hasAuthorityInfo = false;
                _isAuthority = false;
                _remoteModeActive = false;
                _authorityId = ushort.MaxValue;
                _nextScanTime = 0f;
                _nextSnapshotBroadcastTime = 0f;
                _nextStateSendTime = 0f;
                _nextHealthPollTime = 0f;
                _nextStatsLogTime = 0f;
                _lastTrackedCount = -1;
                _lastFoundCount = -1;
            }
            finally
            {
                _isSceneChanging = false;
            }
        }

        private int CountSuppressed()
        {
            var count = 0;
            for (var i = 0; i < _localEntities.Count; i++)
            {
                if (_localEntities[i] != null && _localEntities[i].Suppressed)
                {
                    count++;
                }
            }

            return count;
        }

        // ------------------------------------------------------------------
        // Entity discovery / identity
        // ------------------------------------------------------------------

        private void ScanLocalEntities()
        {
            if (string.IsNullOrEmpty(_currentScene))
            {
                return;
            }

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            if (!scene.IsValid() || scene.name != _currentScene)
            {
                _currentScene = scene.IsValid() ? scene.name : "";
                return;
            }

            var found = UnityEngine.Object.FindObjectsOfType<HealthManager>();
            var seen = new HashSet<HealthManager>();
            var skippedPlayers = 0;
            var skippedDead = 0;
            var skippedOtherScene = 0;
            foreach (var hm in found)
            {
                if (hm == null)
                {
                    continue;
                }

                if (hm.gameObject.scene != scene)
                {
                    skippedOtherScene++;
                    continue;
                }

                if (hm.gameObject.CompareTag("Player") || hm.GetComponent<HeroController>() != null)
                {
                    skippedPlayers++;
                    continue;
                }

                // Enemies already dead from save persistence are handled by the game itself.
                if (hm.isDead && hm.hp <= 0)
                {
                    skippedDead++;
                    continue;
                }

                seen.Add(hm);
                if (_byHealthManager.ContainsKey(hm))
                {
                    continue;
                }

                var entity = CreateLocalEnemy(hm, scene);
                if (_remoteModeActive && !_isAuthority)
                {
                    Suppress(entity);
                }
            }

            for (var i = _localEntities.Count - 1; i >= 0; i--)
            {
                var entity = _localEntities[i];
                if (entity == null || entity.Removed)
                {
                    continue;
                }

                var gone = entity.Hm == null
                           || !seen.Contains(entity.Hm)
                           || entity.Hm.gameObject.scene != scene
                           || !entity.Hm.gameObject.activeInHierarchy;
                if (gone)
                {
                    HandleEntityGone(entity);
                }
            }

            if (_localEntities.Count != _lastTrackedCount || found.Length != _lastFoundCount)
            {
                SyncLog.Info(
                    $"Scan scene '{scene.name}': HealthManagers found={found.Length} (skipped: players={skippedPlayers}, alreadyDead={skippedDead}, otherScene={skippedOtherScene}), tracked enemies={_localEntities.Count}, suppressed={CountSuppressed()}, deadRecords={_deadEntities.Count}, role={RoleLabel()}"
                );
                _lastTrackedCount = _localEntities.Count;
                _lastFoundCount = found.Length;
            }
            else
            {
                SyncLog.Debug(
                    $"Scan scene '{scene.name}': no changes (found={found.Length}, tracked={_localEntities.Count}, suppressed={CountSuppressed()}, role={RoleLabel()})"
                );
            }
        }

        private string RoleLabel()
        {
            if (!_connected)
            {
                return "OFFLINE";
            }

            if (!_localPlayerId.HasValue)
            {
                return "CONNECTING(no player id yet)";
            }

            if (!_hasAuthorityInfo)
            {
                return "NO_AUTHORITY_INFO";
            }

            return _isAuthority
                ? $"AUTHORITY(player {_localPlayerId.Value})"
                : $"REMOTE(following authority {_authorityId})";
        }

        private string EntityLabel(LocalEnemy entity)
        {
            if (entity == null)
            {
                return "<null entity>";
            }

            var name = entity.Hm != null && entity.Hm.gameObject != null
                ? entity.Hm.gameObject.name
                : "<destroyed>";
            return $"'{name}' (syncId=0x{entity.SyncId:X8}, localId=0x{entity.LocalId:X8})";
        }

        private LocalEnemy CreateLocalEnemy(HealthManager hm, Scene scene)
        {
            var localId = ComputeEntityId(scene.name, hm);
            while (_bySyncId.TryGetValue(localId, out var existing) && existing.Hm != hm)
            {
                localId = unchecked(localId + 0x9E3779B9u);
            }

            var entity = new LocalEnemy
            {
                Hm = hm,
                Body = hm.GetComponent<Rigidbody2D>(),
                LocalId = localId,
                SyncId = localId,
                MaxHp = Mathf.Max(1, hm.hp)
            };

            // If a stale dead record exists for a live object in authority mode, drop it.
            if (!_remoteModeActive && _deadEntities.ContainsKey(localId) && !hm.isDead)
            {
                _deadEntities.Remove(localId);
            }

            _byHealthManager[hm] = entity;
            _bySyncId[localId] = entity;
            _localEntities.Add(entity);

            var tr = hm.transform;
            var pos = tr.position;
            SyncLog.Info(
                $"Discovered enemy '{hm.gameObject.name}' parent='{(tr.parent != null ? tr.parent.name : "")}' path='{GetHierarchyPath(tr)}' localId=0x{localId:X8} hp={hm.hp} maxHp={entity.MaxHp} pos=({pos.x:F2},{pos.y:F2}) scale=({tr.localScale.x:F2},{tr.localScale.y:F2}) hasRigidbody={(entity.Body != null)} role={RoleLabel()}"
            );
            return entity;
        }

        private static string GetHierarchyPath(Transform transform)
        {
            var parts = new List<string>(16);
            var current = transform;
            while (current != null)
            {
                parts.Add(current.name);
                current = current.parent;
            }

            parts.Reverse();
            return string.Join("/", parts);
        }

        private void HandleEntityGone(LocalEnemy entity)
        {
            if (entity.Removed)
            {
                return;
            }

            var hm = entity.Hm;
            var label = EntityLabel(entity);
            var hmNull = hm == null;
            var hmDead = !hmNull && hm.isDead;
            var activeInHierarchy = !hmNull && hm.gameObject != null && hm.gameObject.activeInHierarchy;
            var hmHp = hmNull ? -1 : hm.hp;

            // For enemies that died remotely, keep their FSMs disabled and rigidbodies frozen
            // until the object is hidden; restoring them could restart the death sequence.
            var keepSuppressed = _remoteModeActive && !_isAuthority && hmDead;
            if (entity.Suppressed && !keepSuppressed)
            {
                ReleaseSuppression(entity);
            }

            entity.Removed = true;
            if (_bySyncId.TryGetValue(entity.SyncId, out var current) && current == entity)
            {
                _bySyncId.Remove(entity.SyncId);
            }

            if (hm != null)
            {
                _byHealthManager.Remove(hm);
            }

            _localEntities.Remove(entity);

            var sentDespawn = false;
            if (_isAuthority && _connected && _localPlayerId.HasValue && !_isSceneChanging)
            {
                if (!entity.LastSentDead)
                {
                    var snapshot = BuildSnapshotEntry(entity, EntityStateValue.Despawned);
                    RecordDeadEntity(entity.SyncId, snapshot);
                    SendHealthUpdate(
                        new HealthUpdateData
                        {
                            Id = entity.SyncId,
                            Hp = 0,
                            MaxHp = entity.MaxHp,
                            State = EntityStateValue.Despawned
                        }
                    );
                    sentDespawn = true;
                }
            }

            SyncLog.Info(
                $"Entity gone: {label} destroyed={hmNull} isDead={hmDead} hp={hmHp} activeInHierarchy={activeInHierarchy} keepSuppressed={keepSuppressed} lastSentDead={entity.LastSentDead} sentDespawn={sentDespawn} sceneChanging={_isSceneChanging}"
            );
        }

        private static uint ComputeEntityId(string sceneName, HealthManager hm)
        {
            var chain = new List<string>(16);
            var transform = hm.transform;
            while (transform != null)
            {
                chain.Add(transform.GetSiblingIndex().ToString() + ":" + transform.name);
                transform = transform.parent;
            }

            var builder = new StringBuilder(sceneName);
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                builder.Append('|').Append(chain[i]);
            }

            var index = 0;
            var managers = hm.gameObject.GetComponents<HealthManager>();
            for (var i = 0; i < managers.Length; i++)
            {
                if (managers[i] == hm)
                {
                    index = i;
                    break;
                }
            }

            builder.Append('#').Append(index);
            return Fnv1a32(builder.ToString());
        }

        private static uint Fnv1a32(string value)
        {
            var hash = 2166136261u;
            foreach (var c in value)
            {
                hash ^= (byte)(c & 0xFF);
                hash *= 16777619u;
                hash ^= (byte)(c >> 8);
                hash *= 16777619u;
            }

            return hash;
        }

        // ------------------------------------------------------------------
        // Remote suppression / release
        // ------------------------------------------------------------------

        private void Suppress(LocalEnemy entity)
        {
            if (entity == null || entity.Suppressed || entity.Removed || entity.Hm == null)
            {
                return;
            }

            var hm = entity.Hm;
            entity.Suppressed = true;

            entity.Fsms = hm.GetComponentsInChildren<PlayMakerFSM>(true);
            entity.FsmEnabled = new bool[entity.Fsms.Length];
            var disabledFsms = 0;
            for (var i = 0; i < entity.Fsms.Length; i++)
            {
                var fsm = entity.Fsms[i];
                if (fsm == null)
                {
                    continue;
                }

                entity.FsmEnabled[i] = fsm.enabled;
                if (fsm.enabled)
                {
                    fsm.enabled = false;
                    disabledFsms++;
                }
            }

            entity.Bodies = hm.GetComponentsInChildren<Rigidbody2D>(true);
            entity.BodyTypes = new RigidbodyType2D[entity.Bodies.Length];
            entity.GravityScales = new float[entity.Bodies.Length];
            for (var i = 0; i < entity.Bodies.Length; i++)
            {
                var body = entity.Bodies[i];
                if (body == null)
                {
                    continue;
                }

                entity.BodyTypes[i] = body.bodyType;
                entity.GravityScales[i] = body.gravityScale;
                body.velocity = Vector2.zero;
                body.angularVelocity = 0f;
                body.bodyType = RigidbodyType2D.Kinematic;
            }

            var tr = hm.transform;
            entity.TargetPosition = new Vector2(tr.position.x, tr.position.y);
            entity.TargetVelocity = Vector2.zero;
            entity.TargetScaleX = tr.localScale.x;
            entity.TargetScaleY = tr.localScale.y;
            entity.TargetRotation = tr.eulerAngles.z;
            entity.TargetTime = Time.time;
            entity.HasTarget = false;

            SyncLog.Info(
                $"Suppressed enemy {EntityLabel(entity)}: disabled {disabledFsms} of {entity.Fsms.Length} FSMs, froze {entity.Bodies.Length} Rigidbody2D, pos=({tr.position.x:F2},{tr.position.y:F2})"
            );
        }

        private void ReleaseSuppression(LocalEnemy entity)
        {
            if (entity == null || !entity.Suppressed)
            {
                return;
            }

            SyncLog.Info($"Releasing suppression on enemy {EntityLabel(entity)}");
            entity.Suppressed = false;
            entity.HasTarget = false;

            if (entity.Fsms != null && entity.FsmEnabled != null)
            {
                for (var i = 0; i < entity.Fsms.Length && i < entity.FsmEnabled.Length; i++)
                {
                    var fsm = entity.Fsms[i];
                    if (fsm != null)
                    {
                        fsm.enabled = entity.FsmEnabled[i];
                    }
                }
            }

            if (entity.Bodies != null && entity.BodyTypes != null && entity.GravityScales != null)
            {
                for (var i = 0; i < entity.Bodies.Length; i++)
                {
                    var body = entity.Bodies[i];
                    if (body == null)
                    {
                        continue;
                    }

                    body.bodyType = entity.BodyTypes[i];
                    body.gravityScale = entity.GravityScales[i];
                }
            }

            entity.Fsms = null;
            entity.FsmEnabled = null;
            entity.Bodies = null;
            entity.BodyTypes = null;
            entity.GravityScales = null;
        }

        private void RestoreAllLocalEntities()
        {
            foreach (var entity in _localEntities)
            {
                if (entity != null && entity.Suppressed)
                {
                    ReleaseSuppression(entity);
                }
            }
        }

        // ------------------------------------------------------------------
        // Unity update loops
        // ------------------------------------------------------------------

        private void Update()
        {
            var netConnected = false;
            try
            {
                netConnected = _api != null && _api.NetClient.IsConnected;
            }
            catch (Exception)
            {
                netConnected = false;
            }

            if (netConnected && !_connected)
            {
                OnConnect();
            }
            else if (!netConnected && _connected)
            {
                OnDisconnect();
                return;
            }

            if (!_connected)
            {
                return;
            }

            var now = Time.time;
            if (_helloPending && !_localPlayerId.HasValue && now >= _nextHelloTime)
            {
                _nextHelloTime = now + 0.5f;
                SendHello();
            }

            if (_localPlayerId.HasValue && !_hasAuthorityInfo)
            {
                // Covers AuthorityUpdate arriving around a scene change.
                ApplyAuthorityForCurrentScene();
            }

            if (now >= _nextScanTime)
            {
                _nextScanTime = now + ScanInterval;
                try
                {
                    ScanLocalEntities();
                }
                catch (Exception e)
                {
                    SyncLog.Exception("Entity scan failed", e);
                }
            }

            CleanupDeadEntities(now);

            if (_hasAuthorityInfo && _isAuthority && _localPlayerId.HasValue)
            {
                try
                {
                    AuthorityTick(now);
                }
                catch (Exception e)
                {
                    SyncLog.Exception("AuthorityTick failed", e);
                }
            }

            if (_snapshotBatchDirty)
            {
                _snapshotBatchDirty = false;
                SyncLog.Info(
                    $"Snapshot batch received: alive={_snapshotBatchAlive}, dead/despawn={_snapshotBatchDead}, unmatched={_snapshotBatchUnmatched} (scene='{_currentScene}', tracked={_localEntities.Count}, suppressed={CountSuppressed()}, deadRecords={_deadEntities.Count})"
                );
                _snapshotBatchAlive = 0;
                _snapshotBatchDead = 0;
                _snapshotBatchUnmatched = 0;
            }

            if (now >= _nextStatsLogTime)
            {
                _nextStatsLogTime = now + 5f;
                LogPeriodicStats();
            }
        }

        private void LogPeriodicStats()
        {
            SyncLog.Info(
                $"Stats: scene='{_currentScene}' role={RoleLabel()} localPlayer={(_localPlayerId.HasValue ? _localPlayerId.Value.ToString() : "?")} tracked={_localEntities.Count} suppressed={CountSuppressed()} deadRecords={_deadEntities.Count} | tx: state={_statesTx} snapshotBatches={_snapshotsBatchesTx} snapshotEntries={_snapshotEntriesTx} dmgReq={_damageRequestsSent} | rx: state={_statesRx} (unknown={_statesRxUnknown}) snapshotEntries={_snapshotEntriesRx} (unmatched={_snapshotEntriesUnmatched}) health={_healthUpdatesRx} | hooks: hitsIntercepted={_hitsIntercepted} dmgApplied={_damageRequestsApplied}"
            );
        }

        private void LateUpdate()
        {
            if (_isAuthority || !_hasAuthorityInfo || !_remoteModeActive)
            {
                return;
            }

            var now = Time.time;
            var dt = Time.deltaTime;
            var positionBlend = 1f - Mathf.Exp(-18f * dt);
            var scaleBlend = 1f - Mathf.Exp(-20f * dt);
            var rotationBlend = 1f - Mathf.Exp(-20f * dt);

            for (var i = 0; i < _localEntities.Count; i++)
            {
                var entity = _localEntities[i];
                if (entity == null || entity.Removed || entity.Hm == null || !entity.Suppressed || !entity.HasTarget)
                {
                    continue;
                }

                if (!entity.Hm.gameObject.activeInHierarchy)
                {
                    continue;
                }

                var tr = entity.Hm.transform;
                var elapsed = Mathf.Clamp(now - entity.TargetTime, 0f, 0.25f);
                var extrapolation = Mathf.Min(elapsed, 0.12f) * 0.5f;
                var predicted = entity.TargetPosition + entity.TargetVelocity * extrapolation;

                var current = tr.position;
                var distance = Vector2.Distance(new Vector2(current.x, current.y), predicted);
                if (distance > 8f)
                {
                    tr.position = new Vector3(predicted.x, predicted.y, current.z);
                }
                else
                {
                    var next = Vector3.Lerp(current, new Vector3(predicted.x, predicted.y, current.z), positionBlend);
                    tr.position = next;
                }

                var scale = tr.localScale;
                tr.localScale = new Vector3(
                    Mathf.Lerp(scale.x, entity.TargetScaleX, scaleBlend),
                    Mathf.Lerp(scale.y, entity.TargetScaleY, scaleBlend),
                    scale.z
                );

                var rotation = Mathf.LerpAngle(tr.eulerAngles.z, entity.TargetRotation, rotationBlend);
                tr.rotation = Quaternion.Euler(0f, 0f, rotation);
            }
        }

        private IEnumerator HideDeadAfter(HealthManager hm, float delay)
        {
            yield return new WaitForSeconds(delay);

            try
            {
                if (hm != null && hm.gameObject != null && hm.gameObject.activeSelf && hm.isDead)
                {
                    SyncLog.Info($"Remote death hide timer: deactivating dead enemy '{hm.gameObject.name}' after {delay:F1}s");
                    hm.gameObject.SetActive(false);
                }
            }
            catch (Exception e)
            {
                // The game may already have destroyed the object.
                SyncLog.Debug($"Remote death hide timer failed: {e.Message}");
            }
        }

        private void CleanupDeadEntities(float now)
        {
            for (var i = _localEntities.Count - 1; i >= 0; i--)
            {
                var entity = _localEntities[i];
                if (entity == null || entity.Removed || entity.DeadTime < 0f || entity.Hm == null)
                {
                    continue;
                }

                if (now - entity.DeadTime >= RemoteDeathHideDelay)
                {
                    try
                    {
                        if (entity.Hm.gameObject != null && entity.Hm.gameObject.activeSelf && entity.Hm.isDead)
                        {
                            entity.Hm.gameObject.SetActive(false);
                        }
                    }
                    catch (Exception)
                    {
                        // Object was destroyed by the game's own death handling.
                    }

                    entity.DeadTime = -1f;
                }
            }
        }

        // ------------------------------------------------------------------
        // Authority: sending state, health, snapshots
        // ------------------------------------------------------------------

        private void AuthorityTick(float now)
        {
            if (now >= _nextSnapshotBroadcastTime)
            {
                _nextSnapshotBroadcastTime = now + SnapshotInterval;
                BroadcastSnapshot();
            }

            if (now >= _nextStateSendTime)
            {
                _nextStateSendTime = now + StateSendInterval;
                SendEntityStates(now);
            }

            if (now >= _nextHealthPollTime)
            {
                _nextHealthPollTime = now + HealthPollInterval;
                PollHealthChanges();
            }
        }

        private void SendEntityStates(float now)
        {
            foreach (var entity in _localEntities)
            {
                if (entity == null || entity.Removed || entity.Hm == null || entity.Hm.isDead)
                {
                    continue;
                }

                if (!entity.Hm.gameObject.activeInHierarchy)
                {
                    continue;
                }

                var tr = entity.Hm.transform;
                var position = tr.position;
                var linearVelocity = entity.Body != null ? entity.Body.velocity : Vector2.zero;
                var x = position.x;
                var y = position.y;
                var vx = linearVelocity.x;
                var vy = linearVelocity.y;
                var sx = tr.localScale.x;
                var sy = tr.localScale.y;
                var rot = tr.eulerAngles.z;

                var send = !entity.HasSentState
                           || now - entity.LastSendTime >= StateHeartbeatInterval
                           || Mathf.Abs(x - entity.LastSentX) > 0.005f
                           || Mathf.Abs(y - entity.LastSentY) > 0.005f
                           || Mathf.Abs(vx - entity.LastSentVx) > 0.05f
                           || Mathf.Abs(vy - entity.LastSentVy) > 0.05f
                           || Mathf.Abs(sx - entity.LastSentScaleX) > 0.002f
                           || Mathf.Abs(sy - entity.LastSentScaleY) > 0.002f
                           || Mathf.Abs(Mathf.DeltaAngle(rot, entity.LastSentRotation)) > 0.25f;
                if (!send)
                {
                    continue;
                }

                try
                {
                    _sender.SendCollectionData(
                        ServerPacketId.EntityState,
                        new EntityStateData
                        {
                            Id = entity.SyncId,
                            X = x,
                            Y = y,
                            Vx = vx,
                            Vy = vy,
                            ScaleX = sx,
                            ScaleY = sy,
                            Rotation = rot
                        }
                    );
                }
                catch (Exception e)
                {
                    // Connection dropped mid-send; state is resent after reconnect.
                    SyncLog.Debug($"SendEntityState failed for {EntityLabel(entity)}: {e.Message}");
                    return;
                }

                _statesTx++;
                entity.HasSentState = true;
                entity.LastSentX = x;
                entity.LastSentY = y;
                entity.LastSentVx = vx;
                entity.LastSentVy = vy;
                entity.LastSentScaleX = sx;
                entity.LastSentScaleY = sy;
                entity.LastSentRotation = rot;
                entity.LastSendTime = now;
            }
        }

        private void PollHealthChanges()
        {
            for (var i = 0; i < _localEntities.Count; i++)
            {
                var entity = _localEntities[i];
                if (entity == null || entity.Removed || entity.Hm == null)
                {
                    continue;
                }

                var hm = entity.Hm;
                if (hm.isDead)
                {
                    if (entity.LastSentState != EntityStateValue.Dead)
                    {
                        SyncLog.Info(
                            $"PollHealthChanges: {EntityLabel(entity)} is dead (hp={hm.hp}, lastSentState={EnemySyncServer.StateName(entity.LastSentState)})"
                        );
                        entity.MaxHp = Mathf.Max(entity.MaxHp, 1);
                        entity.Hm = hm;
                        SendHealthAndRecord(entity, EntityStateValue.Dead);
                    }
                }
                else if (hm.hp != entity.LastSentHp
                         || entity.MaxHp != entity.LastSentMaxHp
                         || entity.LastSentState != EntityStateValue.Alive)
                {
                    entity.MaxHp = Mathf.Max(entity.MaxHp, hm.hp);
                    SendHealth(entity, EntityStateValue.Alive);
                }
            }
        }

        private void SendHealth(LocalEnemy entity, byte state)
        {
            if (entity.Hm != null)
            {
                entity.LastSentX = entity.Hm.transform.position.x;
                entity.LastSentY = entity.Hm.transform.position.y;
                entity.LastSentVx = entity.Body != null ? entity.Body.velocity.x : 0f;
                entity.LastSentVy = entity.Body != null ? entity.Body.velocity.y : 0f;
                entity.LastSentScaleX = entity.Hm.transform.localScale.x;
                entity.LastSentScaleY = entity.Hm.transform.localScale.y;
                entity.LastSentRotation = entity.Hm.transform.eulerAngles.z;
            }

            var hp = 0;
            if (state == EntityStateValue.Alive && entity.Hm != null)
            {
                hp = entity.Hm.hp;
            }

            SyncLog.Info(
                $"Sending HealthUpdate: {EntityLabel(entity)} hp={hp}/{entity.MaxHp} state={EnemySyncServer.StateName(state)}"
            );
            SendHealthUpdate(
                new HealthUpdateData
                {
                    Id = entity.SyncId,
                    Hp = hp,
                    MaxHp = entity.MaxHp,
                    State = state
                }
            );

            entity.LastSentHp = entity.Hm != null ? entity.Hm.hp : hp;
            entity.LastSentMaxHp = entity.MaxHp;
            entity.LastSentState = state;
            entity.LastSentDead = state == EntityStateValue.Dead;
        }

        private void SendHealthAndRecord(LocalEnemy entity, byte state)
        {
            SendHealth(entity, state);
            if (state != EntityStateValue.Alive)
            {
                RecordDeadEntity(entity.SyncId, BuildSnapshotEntry(entity, state));
            }
        }

        private void SendHealthUpdate(HealthUpdateData data)
        {
            if (!_connected || !_localPlayerId.HasValue)
            {
                return;
            }

            try
            {
                _sender.SendCollectionData(ServerPacketId.HealthUpdate, data);
            }
            catch (Exception e)
            {
                // Not connected / no ID.
                SyncLog.Debug($"SendHealthUpdate failed for entity 0x{data.Id:X8}: {e.Message}");
            }
        }

        private SnapshotData BuildSnapshotEntry(LocalEnemy entity, byte state)
        {
            var data = new SnapshotData
            {
                Id = entity.SyncId,
                MaxHp = entity.MaxHp,
                State = state,
                X = entity.LastSentX,
                Y = entity.LastSentY,
                Vx = entity.LastSentVx,
                Vy = entity.LastSentVy,
                ScaleX = entity.LastSentScaleX,
                ScaleY = entity.LastSentScaleY,
                Rotation = entity.LastSentRotation,
                Hp = 0
            };

            var hm = entity.Hm;
            if (hm != null)
            {
                var tr = hm.transform;
                data.Name = hm.gameObject.name;
                data.ParentName = tr.parent != null ? tr.parent.name : "";
                data.X = tr.position.x;
                data.Y = tr.position.y;
                var body = entity.Body != null ? entity.Body : hm.GetComponent<Rigidbody2D>();
                data.Vx = body != null ? body.velocity.x : 0f;
                data.Vy = body != null ? body.velocity.y : 0f;
                data.ScaleX = tr.localScale.x;
                data.ScaleY = tr.localScale.y;
                data.Rotation = tr.eulerAngles.z;
                if (state == EntityStateValue.Alive)
                {
                    data.Hp = hm.hp;
                }
            }

            return data;
        }

        private void RecordDeadEntity(uint id, SnapshotData snapshot)
        {
            if (snapshot == null)
            {
                return;
            }

            if (_deadEntities.Count >= 2048 && !_deadEntities.ContainsKey(id))
            {
                return;
            }

            _deadEntities[id] = snapshot;
        }

        private void BroadcastSnapshot()
        {
            if (!_isAuthority || !_connected || !_localPlayerId.HasValue)
            {
                return;
            }

            var aliveSent = 0;
            var deadSent = 0;
            foreach (var entity in _localEntities)
            {
                if (entity == null || entity.Removed || entity.Hm == null || entity.Hm.isDead)
                {
                    continue;
                }

                if (!entity.Hm.gameObject.activeInHierarchy)
                {
                    continue;
                }

                var entry = BuildSnapshotEntry(entity, EntityStateValue.Alive);
                try
                {
                    _sender.SendCollectionData(ServerPacketId.Snapshot, entry);
                    aliveSent++;
                }
                catch (Exception e)
                {
                    SyncLog.Warn($"BroadcastSnapshot alive entry failed: {e.Message}");
                    return;
                }
            }

            foreach (var dead in _deadEntities.Values)
            {
                if (dead == null)
                {
                    continue;
                }

                try
                {
                    _sender.SendCollectionData(ServerPacketId.Snapshot, dead);
                    deadSent++;
                }
                catch (Exception e)
                {
                    SyncLog.Warn($"BroadcastSnapshot dead entry failed: {e.Message}");
                    return;
                }
            }

            var sent = aliveSent + deadSent;
            SyncLog.Info(
                $"BroadcastSnapshot in scene '{_currentScene}': alive={aliveSent}, dead/despawn={deadSent}, total={sent} entries (tracked={_localEntities.Count}, deadRecords={_deadEntities.Count})"
            );
            if (sent > 0)
            {
                _snapshotsBatchesTx++;
                _snapshotEntriesTx += sent;
            }
        }

        private void OnRequestSnapshot()
        {
            SyncLog.Info($"Received RequestSnapshot from server/peer (role={RoleLabel()}, scene='{_currentScene}')");
            if (_isAuthority)
            {
                BroadcastSnapshot();
            }
        }

        // ------------------------------------------------------------------
        // Receiving remote data
        // ------------------------------------------------------------------

        private void OnRemoteEntityStates(PacketDataCollection<EntityStateData> packets)
        {
            foreach (var instance in packets.DataInstances)
            {
                var packet = instance as EntityStateData;
                if (packet != null)
                {
                    HandleRemoteEntityState(packet);
                }
            }
        }

        private void HandleRemoteEntityState(EntityStateData packet)
        {
            if (_isAuthority || !_remoteModeActive || !_hasAuthorityInfo || !_localPlayerId.HasValue)
            {
                return;
            }

            _statesRx++;
            if (!_bySyncId.TryGetValue(packet.Id, out var entity) || entity == null || entity.Removed)
            {
                _statesRxUnknown++;
                if (_unknownStateLogs < 5 || _unknownStateLogs % 300 == 0)
                {
                    SyncLog.Debug(
                        $"EntityState for unknown entity 0x{packet.Id:X8} (pos=({packet.X:F2},{packet.Y:F2}), unknown total={_statesRxUnknown})"
                    );
                }

                _unknownStateLogs++;
                return;
            }

            ApplyTransformTarget(entity, packet.X, packet.Y, packet.Vx, packet.Vy, packet.ScaleX, packet.ScaleY,
                packet.Rotation, false);
        }

        private void OnRemoteHealthUpdates(PacketDataCollection<HealthUpdateData> packets)
        {
            foreach (var instance in packets.DataInstances)
            {
                var packet = instance as HealthUpdateData;
                if (packet != null)
                {
                    HandleRemoteHealthUpdate(packet);
                }
            }
        }

        private void HandleRemoteHealthUpdate(HealthUpdateData packet)
        {
            if (_isAuthority || !_remoteModeActive || !_hasAuthorityInfo || !_localPlayerId.HasValue)
            {
                SyncLog.Debug(
                    $"Ignoring HealthUpdate for entity 0x{packet.Id:X8} in role={RoleLabel()} (authority={_hasAuthorityInfo}, remoteMode={_remoteModeActive})"
                );
                return;
            }

            _healthUpdatesRx++;
            LocalEnemy entity;
            _bySyncId.TryGetValue(packet.Id, out entity);
            SyncLog.Info(
                $"Received HealthUpdate: entity=0x{packet.Id:X8} hp={packet.Hp}/{packet.MaxHp} state={EnemySyncServer.StateName(packet.State)}, localEntity={(entity != null ? EntityLabel(entity) : "<not bound yet>")}"
            );

            if (packet.State != EntityStateValue.Alive)
            {
                if (entity != null && entity.Hm != null && !entity.Removed)
                {
                    var record = BuildSnapshotEntry(entity, packet.State);
                    record.Id = packet.Id;
                    record.State = packet.State;
                    record.Hp = 0;
                    record.MaxHp = Mathf.Max(1, packet.MaxHp);
                    RecordDeadEntity(packet.Id, record);
                }
                else if (!_deadEntities.ContainsKey(packet.Id))
                {
                    RecordDeadEntity(
                        packet.Id,
                        new SnapshotData
                        {
                            Id = packet.Id,
                            State = packet.State,
                            Hp = 0,
                            MaxHp = Mathf.Max(1, packet.MaxHp)
                        }
                    );
                }
            }
            else
            {
                _deadEntities.Remove(packet.Id);
            }

            if (entity != null)
            {
                ApplyHealthState(entity, packet.Hp, packet.MaxHp, packet.State);
            }
            else
            {
                SyncLog.Debug(
                    $"HealthUpdate for entity 0x{packet.Id:X8} has no bound local entity yet; waiting for snapshot binding"
                );
            }
        }

        private void OnSnapshots(PacketDataCollection<SnapshotData> packets)
        {
            foreach (var instance in packets.DataInstances)
            {
                var packet = instance as SnapshotData;
                if (packet != null)
                {
                    HandleSnapshot(packet);
                }
            }
        }

        private void HandleSnapshot(SnapshotData packet)
        {
            if (_isAuthority || !_remoteModeActive || !_hasAuthorityInfo || !_localPlayerId.HasValue)
            {
                return;
            }

            _snapshotEntriesRx++;
            if (packet.State != EntityStateValue.Alive)
            {
                _snapshotBatchDead++;
                _snapshotBatchDirty = true;
                RecordDeadEntity(packet.Id, packet);
                var hadEntity = _bySyncId.TryGetValue(packet.Id, out var deadEntity) && deadEntity != null;
                SyncLog.Info(
                    $"Snapshot non-Alive entry: entity=0x{packet.Id:X8} name='{packet.Name}' parent='{packet.ParentName}' hp={packet.Hp}/{packet.MaxHp} state={EnemySyncServer.StateName(packet.State)} pos=({packet.X:F2},{packet.Y:F2}) localEntity={(hadEntity ? EntityLabel(deadEntity) : "<not bound>")}"
                );
                if (hadEntity)
                {
                    ApplyHealthState(deadEntity, 0, packet.MaxHp, packet.State);
                }

                return;
            }

            _deadEntities.Remove(packet.Id);
            var entity = ResolveRemoteEntity(packet);
            if (entity == null)
            {
                _snapshotBatchUnmatched++;
                _snapshotEntriesUnmatched++;
                if (_unmatchedSnapshotLogs < 8 || _unmatchedSnapshotLogs % 100 == 0)
                {
                    SyncLog.Warn(
                        $"Snapshot alive entry could not be matched to any local enemy: entity=0x{packet.Id:X8} name='{packet.Name}' parent='{packet.ParentName}' hp={packet.Hp}/{packet.MaxHp} pos=({packet.X:F2},{packet.Y:F2}) (unmatched total={_snapshotEntriesUnmatched}, tracked={_localEntities.Count})"
                    );
                }

                _unmatchedSnapshotLogs++;
                return;
            }

            _snapshotBatchAlive++;
            _snapshotBatchDirty = true;
            ApplyHealthState(entity, packet.Hp, packet.MaxHp, EntityStateValue.Alive);
            ApplyTransformTarget(entity, packet.X, packet.Y, packet.Vx, packet.Vy, packet.ScaleX, packet.ScaleY,
                packet.Rotation, true);
        }

        private LocalEnemy ResolveRemoteEntity(SnapshotData packet)
        {
            if (_bySyncId.TryGetValue(packet.Id, out var direct) && direct != null && !direct.Removed)
            {
                return direct;
            }

            LocalEnemy best = null;
            var bestDistance = 36f; // snap radius of 6 units (squared distance)
            foreach (var candidate in _localEntities)
            {
                if (candidate == null || candidate.Removed || candidate.Hm == null)
                {
                    continue;
                }

                // Only bind entities that have not been bound to another authority ID yet.
                if (candidate.SyncId != candidate.LocalId)
                {
                    continue;
                }

                if (!string.Equals(candidate.Hm.gameObject.name, packet.Name, StringComparison.Ordinal))
                {
                    continue;
                }

                var parent = candidate.Hm.transform.parent;
                var parentName = parent != null ? parent.name : "";
                if (!string.Equals(parentName, packet.ParentName, StringComparison.Ordinal))
                {
                    continue;
                }

                var position = candidate.Hm.transform.position;
                var dx = position.x - packet.X;
                var dy = position.y - packet.Y;
                var distance = dx * dx + dy * dy;
                if (distance <= bestDistance)
                {
                    bestDistance = distance;
                    best = candidate;
                }
            }

            if (best == null)
            {
                return null;
            }

            if (_bySyncId.TryGetValue(best.SyncId, out var existing) && existing == best)
            {
                _bySyncId.Remove(best.SyncId);
            }

            var matchedName = best.Hm != null ? best.Hm.gameObject.name : "<destroyed>";
            SyncLog.Info(
                $"Snapshot fallback match: authority entity 0x{packet.Id:X8} (name='{packet.Name}', parent='{packet.ParentName}', pos=({packet.X:F2},{packet.Y:F2})) bound to local enemy '{matchedName}' localId=0x{best.LocalId:X8} distance={Mathf.Sqrt(bestDistance):F2} (deterministic hash differed)"
            );
            best.SyncId = packet.Id;
            _bySyncId[packet.Id] = best;
            return best;
        }

        private void ApplyTransformTarget(
            LocalEnemy entity,
            float x,
            float y,
            float vx,
            float vy,
            float scaleX,
            float scaleY,
            float rotation,
            bool snap
        )
        {
            if (entity == null || entity.Removed || entity.Hm == null)
            {
                return;
            }

            if (!entity.Suppressed)
            {
                Suppress(entity);
            }

            entity.HasTarget = true;
            entity.TargetPosition = new Vector2(x, y);
            entity.TargetVelocity = new Vector2(vx, vy);
            entity.TargetScaleX = scaleX;
            entity.TargetScaleY = scaleY;
            entity.TargetRotation = rotation;
            entity.TargetTime = Time.time;

            if (snap)
            {
                var tr = entity.Hm.transform;
                tr.position = new Vector3(x, y, tr.position.z);
                tr.localScale = new Vector3(scaleX, scaleY, tr.localScale.z);
                tr.rotation = Quaternion.Euler(0f, 0f, rotation);
            }
        }

        private void ApplyHealthState(LocalEnemy entity, int hp, int maxHp, byte state)
        {
            if (entity == null || entity.Removed)
            {
                return;
            }

            if (state == EntityStateValue.Despawned)
            {
                SyncLog.Info(
                    $"Applying Despawned to {EntityLabel(entity)}: deactivating local object and removing from tracking"
                );
                entity.Removed = true;
                if (_bySyncId.TryGetValue(entity.SyncId, out var mapped) && mapped == entity)
                {
                    _bySyncId.Remove(entity.SyncId);
                }

                if (entity.Hm != null)
                {
                    _byHealthManager.Remove(entity.Hm);
                    try
                    {
                        if (entity.Hm.gameObject != null)
                        {
                            entity.Hm.gameObject.SetActive(false);
                        }
                    }
                    catch (Exception e)
                    {
                        // Ignore object already being destroyed.
                        SyncLog.Debug($"SetActive(false) during despawn failed: {e.Message}");
                    }
                }

                _localEntities.Remove(entity);
                return;
            }

            var hm = entity.Hm;
            if (hm == null)
            {
                return;
            }

            entity.MaxHp = Mathf.Max(1, maxHp);

            if (state == EntityStateValue.Dead)
            {
                if (hm.isDead)
                {
                    if (entity.DeadTime < 0f)
                    {
                        entity.DeadTime = Time.time;
                    }

                    SyncLog.Debug($"Applying Dead to {EntityLabel(entity)}: already dead locally");
                    return;
                }

                SyncLog.Info(
                    $"Applying Dead to {EntityLabel(entity)}: setting hp 0 and calling HealthManager.Die (hpBefore={hm.hp}, suppressed={entity.Suppressed})"
                );
                hm.hp = 0;
                try
                {
                    hm.Die(null, AttackTypes.Generic, true);
                }
                catch (Exception e)
                {
                    SyncLog.Exception(
                        $"Remote death apply failed on '{hm.gameObject.name}' (entity 0x{entity.SyncId:X8})",
                        e
                    );
                }

                SyncLog.Info(
                    $"Remote death applied on {EntityLabel(entity)}: after Die isDead={hm.isDead}, hp={hm.hp}; object will be hidden in {RemoteDeathHideDelay:F1}s"
                );
                entity.DeadTime = Time.time;
                StartCoroutine(HideDeadAfter(hm, RemoteDeathHideDelay));
                return;
            }

            // Alive state update.
            if (hm.isDead)
            {
                SyncLog.Debug(
                    $"Ignoring Alive health update for {EntityLabel(entity)}: local entity is already dead"
                );
                return;
            }

            var oldHp = hm.hp;
            var newHp = Mathf.Clamp(hp, 0, entity.MaxHp);
            if (oldHp != newHp)
            {
                SyncLog.Info(
                    $"Applying Alive health to {EntityLabel(entity)}: hp {oldHp} -> {newHp} (authority {hp}/{maxHp}, entity maxHp={entity.MaxHp})"
                );
            }

            hm.hp = newHp;
        }

        // ------------------------------------------------------------------
        // Hits: interception on non-authority, requests and health sync on authority
        // ------------------------------------------------------------------

        private static void OnHealthManagerHit(
            On.HealthManager.orig_Hit orig,
            HealthManager self,
            HitInstance hit
        )
        {
            if (self == null)
            {
                orig(self, hit);
                return;
            }

            var instance = _instance;
            if (instance != null)
            {
                bool handled;
                try
                {
                    handled = instance.TryHandleRemoteHit(orig, self, hit);
                }
                catch (Exception e)
                {
                    SyncLog.Exception("Remote hit interception failed", e);
                    handled = false;
                }

                if (handled)
                {
                    return;
                }
            }

            var beforeHp = self.hp;
            var beforeDead = self.isDead;
            orig(self, hit);

            if (instance != null)
            {
                instance.OnLocalHitApplied(self, beforeHp, beforeDead);
            }
        }

        private static void OnHealthManagerApplyExtraDamage(
            On.HealthManager.orig_ApplyExtraDamage orig,
            HealthManager self,
            int damageAmount
        )
        {
            var instance = _instance;
            if (instance != null && self != null)
            {
                bool handled;
                try
                {
                    handled = instance.TryHandleRemoteExtraDamage(self, damageAmount);
                }
                catch (Exception e)
                {
                    SyncLog.Exception("Remote extra damage interception failed", e);
                    handled = false;
                }

                if (handled)
                {
                    return;
                }
            }

            var beforeHp = self != null ? self.hp : 0;
            var beforeDead = self != null && self.isDead;
            orig(self, damageAmount);

            if (instance != null && self != null)
            {
                instance.OnLocalHitApplied(self, beforeHp, beforeDead);
            }
        }

        private bool TryHandleRemoteHit(On.HealthManager.orig_Hit orig, HealthManager self, HitInstance hit)
        {
            if (_isAuthority || !_hasAuthorityInfo || !_remoteModeActive || !_localPlayerId.HasValue)
            {
                return false;
            }

            if (!_byHealthManager.TryGetValue(self, out var entity) || entity == null || entity.Removed ||
                !entity.Suppressed)
            {
                return false;
            }

            if (self.isDead)
            {
                SyncLog.Debug($"Intercepted hit on already-dead remote entity {EntityLabel(entity)} (ignored)");
                return true;
            }

            if (EvasionField != null)
            {
                var evasion = (float)EvasionField.GetValue(self);
                if (evasion > 0f)
                {
                    SyncLog.Info(
                        $"Intercepted hit on remote entity {EntityLabel(entity)} ignored by local evasion (evasionByHitRemaining={evasion}, incomingDamage={hit.DamageDealt}); not forwarded"
                    );
                    return true;
                }
            }

            if (hit.DamageDealt <= 0)
            {
                SyncLog.Debug(
                    $"Intercepted hit on remote entity {EntityLabel(entity)} ignored: DamageDealt={hit.DamageDealt} <= 0"
                );
                return true;
            }

            var actualDirection = hit.GetActualDirection(self.transform);
            var cardinalDirection = DirectionUtils.GetCardinalDirection(actualDirection);

            // Let the original method handle blocking locally (shows block effect without HP loss).
            if (self.IsBlockingByDirection(cardinalDirection, hit.AttackType))
            {
                SyncLog.Info(
                    $"Hit on remote entity {EntityLabel(entity)} blocked locally (dir={cardinalDirection}, attackType={hit.AttackType}); showing block effect, not forwarded"
                );
                return false;
            }

            var damage = Mathf.RoundToInt((float)hit.DamageDealt * hit.Multiplier);
            if (DamageOverrideField != null && (bool)DamageOverrideField.GetValue(self))
            {
                damage = 1;
            }

            if (damage <= 0)
            {
                SyncLog.Debug(
                    $"Intercepted hit on remote entity {EntityLabel(entity)} ignored: computed damage={damage}"
                );
                return true;
            }

            _hitsIntercepted++;
            SyncLog.Info(
                $"Intercepted hit on remote entity {EntityLabel(entity)}: incomingDamage={hit.DamageDealt}, multiplier={hit.Multiplier}, computedDamage={damage}, direction={actualDirection:F2}, attackType={hit.AttackType}, ignoreInvuln={hit.IgnoreInvulnerable}, localHp={self.hp}; playing local feedback and sending DamageRequest"
            );

            // Play hit feedback locally (effects, flash, soul gain, recoil animation) without
            // changing authoritative HP. Temporarily inflate HP so the original method cannot kill
            // the enemy, then restore the authoritative values.
            var savedHp = self.hp;
            var savedDead = self.isDead;
            var feedbackHit = hit;
            feedbackHit.DamageDealt = Mathf.Clamp(hit.DamageDealt, 1, 50);
            feedbackHit.Multiplier = 1f;

            self.hp = 1000000;
            try
            {
                orig(self, feedbackHit);
            }
            catch (Exception e)
            {
                SyncLog.Exception($"Local hit feedback failed on remote entity {EntityLabel(entity)}", e);
            }
            finally
            {
                if (self != null)
                {
                    self.hp = savedHp;
                    self.isDead = savedDead;
                }
            }

            SendDamageRequest(entity.SyncId, damage, actualDirection, hit.IgnoreInvulnerable);
            return true;
        }

        private bool TryHandleRemoteExtraDamage(HealthManager self, int damageAmount)
        {
            if (_isAuthority || !_hasAuthorityInfo || !_remoteModeActive || !_localPlayerId.HasValue)
            {
                return false;
            }

            if (!_byHealthManager.TryGetValue(self, out var entity) || entity == null || entity.Removed ||
                !entity.Suppressed)
            {
                return false;
            }

            if (self.isDead || damageAmount <= 0)
            {
                SyncLog.Debug(
                    $"Intercepted extra damage on remote entity {EntityLabel(entity)} ignored (isDead={self.isDead}, amount={damageAmount})"
                );
                return true;
            }

            _hitsIntercepted++;
            SyncLog.Info(
                $"Intercepted ApplyExtraDamage on remote entity {EntityLabel(entity)}: amount={damageAmount}, localHp={self.hp}; sending DamageRequest (ignoreInvuln=true)"
            );
            SendDamageRequest(entity.SyncId, damageAmount, 0f, true);
            return true;
        }

        private void SendDamageRequest(uint id, int damage, float direction, bool ignoreInvulnerable)
        {
            if (!_connected || !_localPlayerId.HasValue)
            {
                SyncLog.Warn(
                    $"Cannot send DamageRequest for entity 0x{id:X8}: not connected or local player id unknown"
                );
                return;
            }

            try
            {
                _sender.SendCollectionData(
                    ServerPacketId.DamageRequest,
                    new DamageRequestData
                    {
                        Id = id,
                        Damage = damage,
                        Direction = direction,
                        IgnoreInvulnerable = ignoreInvulnerable
                    }
                );
                _damageRequestsSent++;
                SyncLog.Info(
                    $"Sent DamageRequest #{_damageRequestsSent}: entity=0x{id:X8}, damage={damage}, direction={direction:F2}, ignoreInvuln={ignoreInvulnerable}"
                );
            }
            catch (Exception e)
            {
                // Not connected / no ID.
                SyncLog.Warn($"SendDamageRequest failed for entity 0x{id:X8}: {e.Message}");
            }
        }

        private void OnLocalHitApplied(HealthManager self, int beforeHp, bool beforeDead)
        {
            if (!_isAuthority || !_connected || !_localPlayerId.HasValue || self == null)
            {
                return;
            }

            if (!_byHealthManager.TryGetValue(self, out var entity) || entity == null || entity.Removed)
            {
                return;
            }

            if (self.isDead && !beforeDead)
            {
                SyncLog.Info(
                    $"Authority hit applied: killed {EntityLabel(entity)} (hp {beforeHp} -> {self.hp})"
                );
                entity.MaxHp = Mathf.Max(entity.MaxHp, 1);
                SendHealthAndRecord(entity, EntityStateValue.Dead);
            }
            else if (!self.isDead && self.hp != beforeHp)
            {
                SyncLog.Info(
                    $"Authority hit applied: {EntityLabel(entity)} hp {beforeHp} -> {self.hp}"
                );
                entity.MaxHp = Mathf.Max(entity.MaxHp, self.hp);
                SendHealth(entity, EntityStateValue.Alive);
            }
            else
            {
                SyncLog.Debug(
                    $"Authority hit had no effect on {EntityLabel(entity)}: hp {beforeHp} -> {self.hp}, isDead={self.isDead}"
                );
            }
        }

        private void OnDamageRequests(PacketDataCollection<DamageRequestData> packets)
        {
            foreach (var instance in packets.DataInstances)
            {
                var packet = instance as DamageRequestData;
                if (packet != null)
                {
                    HandleDamageRequest(packet);
                }
            }
        }

        private void HandleDamageRequest(DamageRequestData packet)
        {
            if (!_isAuthority || !_hasAuthorityInfo || !_localPlayerId.HasValue)
            {
                SyncLog.Debug(
                    $"Ignoring DamageRequest for entity 0x{packet.Id:X8} from requester {packet.RequesterId}: not authority (role={RoleLabel()})"
                );
                return;
            }

            if (!_bySyncId.TryGetValue(packet.Id, out var entity) || entity == null || entity.Removed ||
                entity.Hm == null)
            {
                SyncLog.Warn(
                    $"DamageRequest from requester {packet.RequesterId} ignored: unknown entity 0x{packet.Id:X8} (damage={packet.Damage}, scene='{_currentScene}', tracked={_localEntities.Count})"
                );
                return;
            }

            var hm = entity.Hm;
            if (hm.isDead || !hm.gameObject.activeInHierarchy || packet.Damage <= 0)
            {
                SyncLog.Info(
                    $"DamageRequest from requester {packet.RequesterId} ignored on {EntityLabel(entity)}: isDead={hm.isDead}, active={hm.gameObject.activeInHierarchy}, damage={packet.Damage}"
                );
                return;
            }

            var direction = packet.Direction;
            if (float.IsNaN(direction) || float.IsInfinity(direction))
            {
                direction = 0f;
            }

            var damage = Mathf.Clamp(packet.Damage, 1, 9999);

            if (_attackDummy == null)
            {
                var dummyObject = new GameObject("EnemySyncAttackSource");
                DontDestroyOnLoad(dummyObject);
                _attackDummy = dummyObject.transform;
            }

            _attackDummy.position = hm.transform.position;
            var hit = new HitInstance
            {
                Source = _attackDummy.gameObject,
                AttackType = AttackTypes.Generic,
                CircleDirection = false,
                DamageDealt = damage,
                Direction = direction,
                IgnoreInvulnerable = packet.IgnoreInvulnerable,
                MagnitudeMultiplier = 1f,
                MoveAngle = 0f,
                MoveDirection = false,
                Multiplier = 1f,
                IsExtraDamage = false
            };

            SyncLog.Info(
                $"Applying DamageRequest on authority: {EntityLabel(entity)} requester={packet.RequesterId} damage={damage} (raw={packet.Damage}) direction={direction:F2} ignoreInvuln={packet.IgnoreInvulnerable} hpBefore={hm.hp} isDeadBefore={hm.isDead}"
            );
            try
            {
                hm.Hit(hit);
                _damageRequestsApplied++;
                SyncLog.Info(
                    $"Applied DamageRequest on {EntityLabel(entity)}: hpAfter={hm.hp}, isDeadAfter={hm.isDead}"
                );
            }
            catch (Exception e)
            {
                SyncLog.Exception(
                    $"Applying remote damage to '{hm.gameObject.name}' (entity 0x{entity.SyncId:X8}) failed",
                    e
                );
            }
        }
    }
}
