using System;
using Hkmp.Api.Client;
using Hkmp.Api.Server;

namespace HkmpEnemySync
{
    /// <summary>
    /// HKMP client addon. Registered programmatically by <see cref="HkmpEnemySyncMod"/>.
    /// </summary>
    public class EnemySyncClientAddon : ClientAddon
    {
        protected override string Name => Identifier.Name;
        protected override string Version => Identifier.AddonVersion;
        public override bool NeedsNetwork => true;

        public EnemySyncClientAddon()
        {
            SyncLog.Info("Client addon instance constructed");
        }

        public override void Initialize(IClientApi clientApi)
        {
            SyncLog.Info(
                $"HKMP called client addon Initialize (addon version {Identifier.AddonVersion})"
            );
            try
            {
                EnemySyncClient.Initialize(this, clientApi);
            }
            catch (Exception e)
            {
                SyncLog.Exception("Client addon Initialize threw", e);
            }
        }
    }

    /// <summary>
    /// HKMP server addon. Registered programmatically by <see cref="HkmpEnemySyncMod"/>.
    /// </summary>
    public class EnemySyncServerAddon : ServerAddon
    {
        protected override string Name => Identifier.Name;
        protected override string Version => Identifier.AddonVersion;
        public override bool NeedsNetwork => true;

        private EnemySyncServer _server;

        public EnemySyncServerAddon()
        {
            SyncLog.Info("Server addon instance constructed");
        }

        public override void Initialize(IServerApi serverApi)
        {
            SyncLog.Info(
                $"HKMP called server addon Initialize (addon version {Identifier.AddonVersion})"
            );
            try
            {
                _server = new EnemySyncServer(this, serverApi);
                _server.Initialize();
            }
            catch (Exception e)
            {
                SyncLog.Exception("Server addon Initialize threw", e);
            }
        }
    }
}
