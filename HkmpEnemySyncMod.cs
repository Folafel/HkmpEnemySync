using System;
using System.Collections.Generic;
using Hkmp.Api.Client;
using Hkmp.Api.Server;
using Modding;
using UnityEngine;

namespace HkmpEnemySync
{
    /// <summary>
    /// Standalone Hollow Knight mod entry point.
    ///
    /// Like HkmpPouch, this mod is loaded by the Modding API from Mods\HkmpEnemySync and registers
    /// its HKMP client/server addon instances programmatically before HKMP finishes loading mods.
    /// </summary>
    public class HkmpEnemySyncMod : Mod
    {
        public HkmpEnemySyncMod() : base("HkmpEnemySync")
        {
            SyncLog.Initialize();
            SyncLog.Info(
                $"Mod constructed; assembly='{typeof(HkmpEnemySyncMod).Assembly.Location}', log='{SyncLog.LogPath}'"
            );
        }

        public override string GetVersion()
        {
            return Identifier.Version;
        }

        public override int LoadPriority()
        {
            // Same early priority as HkmpPouch so addons are registered before
            // ModHooks.FinishedLoadingModsHook makes HKMP load its addon list.
            return -1000;
        }

        public override void Initialize(Dictionary<string, Dictionary<string, GameObject>> preloadedObjects)
        {
            SyncLog.Info("Standalone mod Initialize: registering HKMP addons");

            try
            {
                ClientAddon.RegisterAddon(new EnemySyncClientAddon());
                SyncLog.Info("Registered HKMP client addon 'EnemySync'");
            }
            catch (Exception e)
            {
                SyncLog.Exception(
                    "Failed to register HKMP client addon (is HKMP installed and enabled?)",
                    e
                );
            }

            try
            {
                ServerAddon.RegisterAddon(new EnemySyncServerAddon());
                SyncLog.Info("Registered HKMP server addon 'EnemySync'");
            }
            catch (Exception e)
            {
                SyncLog.Exception(
                    "Failed to register HKMP server addon (is HKMP installed and enabled?)",
                    e
                );
            }
        }
    }
}
