# DISCLAIMER RU/ENG
Мод почти полнойстью написан ии, я просто хотел погонять с синхроном врагов. поэтому я выкладываю это чтобы люди с прямыми руками сделали из этого нормальный мод, ну или нет кому не всё равно

this mod was almost entirely made by ai, i just wanted to play around with enemy sync, thats why i upload it here so good programmers can actually make this into good mod. or not, who cares








# HKMP EnemySync mod

A standalone Hollow Knight Modding API mod that acts as an HKMP addon and synchronizes enemies
between co-op clients. It is loaded by the Modding API from `Mods\HkmpEnemySync\HkmpEnemySync.dll`
and registers an HKMP `ClientAddon` and `ServerAddon` programmatically (the same approach
HkmpPouch uses). It uses only HKMP's built-in addon networking, so HkmpPouch is not required.

Targets Hollow Knight 1.5.78.11833 and HKMP v2.4.3. Mod version `0.1.0-alpha`
(HKMP addon version `0.1.0a`), protocol `1`. This is an early **alpha** release: expect
missing features and protocol changes between builds.

## How it works

- **Scene authority**: for every scene, the server picks the player with the lowest player ID
  among the players currently in that scene as the scene's enemy authority.
- **Authority client**: simulates enemies normally and sends:
  - entity snapshots (every ~2 s and immediately on becoming authority),
  - transform/velocity/scale/rotation updates (~20 Hz, delta-sent),
  - health/death/despawn updates (polled every 50 ms and on hit hooks).
- **Non-authority clients**: suppress local enemy behavior (PlayMaker FSMs disabled,
  Rigidbody2D frozen) and apply state from the authority with interpolation.
- **Damage**: when a non-authority player hits an enemy, the hit is intercepted:
  - local hit feedback (effects, flash, soul gain, recoil) plays using the original
    `HealthManager.Hit` with temporarily inflated HP,
  - a damage request is sent to the server and forwarded to the scene authority,
  - the authority applies the damage through `HealthManager.Hit` with a synthetic `HitInstance`.
- **Death**: the authority replicates death reliably; non-authority clients play the death
  effect via `HealthManager.Die` and hide the object after 1.5 s.
- **Entity identity**: FNV-1a hash of `scene + hierarchy path (sibling indices + names) +
  HealthManager ordinal`. Non-authority clients that compute a different hash fall back to
  matching by object name, parent name, and closest position, then adopt the authority's ID.
- **Late joiners**: server sends authority info on Hello and when scene membership changes;
  authority rebroadcasts snapshots so late joiners converge.

## Building

Requirements: .NET SDK with .NET Framework 4.7.2 reference assemblies.

```powershell
cd "<Hollow Knight>\HkmpEnemySync"
dotnet build -c Release
```

By default the project looks for the game's managed assemblies in
`..\hollow_knight_Data\Managed` (relative to the project folder). If the project is stored
elsewhere, pass `-p:HollowKnightManaged="<path to hollow_knight_Data\Managed>"`.

The post-build target:

- removes any old copy from `hollow_knight_Data\Managed\Mods\HKMP\HkmpEnemySync.dll`
  (so the addon is not loaded twice),
- copies `HkmpEnemySync.dll` to `hollow_knight_Data\Managed\Mods\HkmpEnemySync\`, and
- copies it to `HkmpEnemySync\dist\HkmpEnemySync.dll`.

If Hollow Knight is installed elsewhere, pass
`-p:HollowKnightManaged="<path to hollow_knight_Data\Managed>"`.

## Installing

1. Build, or copy `dist\HkmpEnemySync.dll` into
   `<Hollow Knight>\hollow_knight_Data\Managed\Mods\HkmpEnemySync\`.
   Make sure no old copy remains in `Mods\HKMP\`.
2. Install HKMP as usual and make sure it is enabled.
3. Every player in the co-op session must have the same DLL version installed.
4. **Dedicated server**: the standalone HKMP server does not run the Modding API, but
   `HkmpEnemySync.dll` can still be loaded next to `HKMPServer.exe` for the server-side addon
   (logging works there too). Using the in-game "Host server" option (embedded server) is the
   primary supported setup.

No configuration files are needed. Look for `[EnemySync]` lines in `ModLog.txt` and, for
detailed diagnostics, in the dedicated log file below.

## Logging (what to send when reporting a problem)

The mod writes a detailed log to:

- `hollow_knight_Data\Managed\Mods\HkmpEnemySync\EnemySync.log` (next to the mod DLL; if the
  folder is read-only it falls back to `%USERPROFILE%\AppData\LocalLow\Team Cherry\Hollow Knight\EnemySync.log`),
- and mirrors non-debug lines to `ModLog.txt` with the `[EnemySync]` prefix.

The log rotates to `EnemySync.log.prev` once it exceeds 4 MB and is safe to send as-is. It records:

- mod construction, addon registration, HKMP addon `Initialize`, hook installation,
- connect/disconnect, `Hello`/`Welcome` with assigned player IDs, protocol mismatches,
- scene changes, `AuthorityUpdate`s, role changes (AUTHORITY vs REMOTE), snapshot requests,
- entity discovery (`Discovered enemy ... localId=... hp=... pos=...`), removal/despawn,
- snapshot batches sent/received (alive/dead/unmatched counts), unmatched snapshot entries,
- suppression/release of local enemies, fallback hash matches,
- every intercepted hit (damage, direction, attack type, evasion/block results),
- damage requests sent/forwarded/applied and resulting HP/death,
- health updates sent/received and local death/despawn application,
- a `Stats:` line every 5 seconds per client with counters for packets sent/received,
- full exception stack traces for any failure.

When reporting an issue, please include for **every** player and for the server/host:

1. `EnemySync.log` from each machine (and `EnemySync.log.prev` if present),
2. `ModLog.txt` from each machine,
3. the exact reproduction steps (scene, which player hosted, who joined first, what went wrong)
   and the in-game time/approximate time of the problem.

## Protocol

Client to server (`ServerPacketId`): `Hello`, `EntityState` (unreliable), `HealthUpdate`,
`DamageRequest`, `Snapshot`, `RequestSnapshot`.

Server to client (`ClientPacketId`): `Welcome`, `AuthorityUpdate`, `EntityState`,
`HealthUpdate`, `DamageRequest`, `Snapshot`, `RequestSnapshot`.

The server does not interpret game state; it assigns a player ID to each client, elects a
scene authority, relays packets only to players in the same scene, and routes damage requests
to the scene authority.

## Known limitations (v1)

- **No FSM/animation state sync.** Enemy AI FSMs on non-authority clients are disabled, so
  only the authority client sees full enemy attack behavior/animation; other clients see
  enemies move via transform sync and react to hits/death, but locally enemies do not run
  their attack patterns.
- **Bosses and scripted encounters** that depend heavily on PlayMaker FSM state, or that keep
  HP outside `HealthManager.hp` in FSM variables, may not sync correctly. Boss phases and
  arena transitions are only simulated on the authority.
- **Enemy behavior is only authoritative on the authority client.** Suppressed enemies on
  non-authority clients do not attack, so those players mostly take contact/projectile damage
  only from whatever the authority's simulation sends to them through HKMP; enemy-driven
  damage to non-authority players is not authoritatively simulated.
- **Dynamic spawn/despawn**: enemies spawned or activated later are matched by name/parent/
  position heuristics; enemies that are deactivated and later reactivated by a script on the
  authority are hidden permanently on non-authority clients until a matching new object appears.
- **Journal/kill counters**: remote death replication calls `HealthManager.Die`, which on the
  receiving client can trigger that client's own death effects/journal kill recording.
- **No persistence sync for save-file flags** beyond what `HealthManager` itself does.
- Protocol version is `1`; mismatched addon versions log a warning but still attempt to talk.
