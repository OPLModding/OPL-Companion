# OPL Companion

OPL Companion is a Puck plugin providing OPL server companion features, including server-browser presentation, message-board and settings tools, competitive skating configuration, zone overlays, goalie practice controls, and optional administrator-controlled trophy displays.

## Scoreboard stat alignment

On clients, Companion centres the SOG and SV% headings above their values and
matches their column spacing to G/A/P. The fix applies when the native scoreboard
initializes and renders, including player joins and stat updates. It works on
servers without DomaStatsBranch and restores the previous layout when Companion
is disabled. Row backgrounds, hover colours, stat values and sorting are left to
Puck and installed reskins.

## Chat positioning

`Settings > Interface` includes `CHAT X` and `CHAT Y` directly below `CHAT SCALE`.
They move the chat live from left to right and top to bottom (0 to 100), keep
its scale and opacity controls, and save automatically. The position follows
screen/UI size changes and is included in Companion settings presets. The
controls share the `ChatHorizontal` / `ChatVertical` preferences used by
Italiano's Extra UI Options. Disabling Companion restores the previous layout.

## Competitive skating admin panel

Listed server admins can open F3 to edit skating settings when the server enables the panel. The integration label shows which server plugin supplies the live values. OPL Skating provides 35 controls and owns its startup settings in `config/OPLSkating.json`. Supported standalone PakCompetitiveSkating versions use `PakSkatingConfig.json`.

Moving a slider edits a local draft. **Default** stages the plugin defaults, **Load** stages saved values, **Submit** applies the draft to live gameplay, and **Save** writes it to disk. Reopen F3 to refresh a draft after another admin changes the settings.

If neither plugin is available, F3 hides the editor. CompetitiveAdjustments manages its embedded skating through F4. When using OPL Skating, leave **Enable CompetitiveSkating** off in F4 to avoid applying skating twice.

## OPL Arena integration

The client build also includes the Sydney/TLAN OPL Arena integration. It is
client-only and activates when the TLAN Arena workshop mod is enabled. The
`OPL ARENA` toggle is available in `Settings > Game`, immediately above
`Show Puck Silhouette`, and is enabled by default.

When enabled, the Companion supplies the Sydney arena, TLAN day/night skybox
and lighting integration, Sydney-positioned floodlights with adjustable field
illumination, goal-dome sirens and period lights, the optional
Locker Room stadium snapshot, and the TRL ice texture handling. When disabled,
the standard TLAN arena behavior remains active and the Companion's OPL arena
effects are disabled; TRL textures remain available in the Locker Room.

Changing the toggle displays `Changes will be reflected next time you enter a
server`. The arena selection is refreshed for the next arena load.

`FLOODLIGHT FIELD ILLUMINATION` in `Settings > Game` adjusts the ice and board
lighting live from 0x to 20x (default 9x). Field beams aim downward with overlapping corner
coverage. TLAN's live floodlight state controls activation, including dawn/dusk
hysteresis; its natural sun lights the field during the day and its directional
night key casts scenery shadows at night. With `stickShadows: true`, sticks use
a separate constant-strength downward projection matching the base-game realtime
light. Their native shadow casting is suppressed while this projection is active
and restored when OPL Arena is disabled or unloaded. Sun direction and floodlight
intensity do not alter these stick silhouettes. Companion's spotlights provide
illumination without additional scenery shadows or extra shadow maps.

The TLAN floodlight intensity slider maps linearly from 0 to 500, including the
visible lamp glow. Older multiplier settings are migrated and saved in
`SydneyTLANArena.json`. Crowd meshes receive a steady textured fill while the
floodlights are on. With `iceReflectionFilter` enabled, the live game ice has
direct specular hotspots suppressed and its nighttime reflection smoothness
softened; the selected reskin smoothness is preserved for daylight.

`GOAL SIREN BEAM INTENSITY` adjusts the red spotlights' surface illumination and
visible shafts from 1x to 10x (default 4x), retaining the saved
`goalSirenIntensityMultiplier` value. `GOAL SIREN HOUSING GLOW` independently
adjusts housing, bulb and bar glow on a linear 1x to 10x scale (default 10x),
saved as `goalSirenHousingGlowMultiplier`. Existing combined intensity settings
seed the new glow control with their square root to retain the previous emission
level; subsequent beam adjustments do not change the glow. The green period
lights always run at a fixed 3x during intermission or a warmup test, independent
of both sliders.

The red emergency beacon has a compact emissive bulb and two rounded glass bars
inside the translucent housing. Two opposing horizontal red-orange (`#FF2A1A`)
spotlights sweep the surroundings, with 40-degree outer and 24-degree inner
cones. The lights stay continuously on; bulb/bar emission pulses from 60-100%
twice per revolution, peaking as either beam faces the camera. The housing has
a separate faint emission pulse while its glass opacity stays fixed. The glow
slider controls this emission independently of the beam intensity slider.

Each spotlight has an additive cone mesh made from four faint feathered layers.
Their silhouettes fade with viewing angle and their brightness falls with
distance. The cones use the URP shaders included in the game, with no custom
shader bundle. Their reach covers the stadium/stands, excluding harbour/sky
scenery; higher intensity reveals more of the distant tail. These meshes only
suggest haze: actual surface illumination comes from the two spotlights, with
Unity's distance attenuation and no added shadows. Glass, bars and haze do not
cast shadows or block the lights. White specular hotspots are disabled.

Emission uses TLAN's existing bloom profile. While red beacons are active,
Companion enables HDR and post processing on the main camera if necessary,
then restores the previous camera settings. Bloom intensity and the arena's
other lights retain their TLAN settings. TLAN currently sets the URP additional
light limit to eight per object; the sirens add two lights per goal end.

Intermission uses the independent steady green emitter at 3x with no rotation.
The scoring rotor updates in the late frame at a fixed 372.6 degrees/second,
matching the tuned 1.38x setting from the former 270 degrees/second speed
control. The rotation slider is removed, and the old rotation setting is
removed from saved configuration on migration.

In warmup, `/sirens on` and `/sirens off` test the red sirens;
`/periodlight on` and `/periodlight off` test the fixed-strength green lights.
The siren test command activates both ends. Live goals activate only the siren
beside the goal that conceded, clearing the opposite end. Replay keeps that
same end and waits for the replay puck to enter the goal before activating it.

While OPL Arena is enabled, a legacy floodlight activation threshold of 85 degrees
or higher is interpreted as TLAN's normal 3-degree twilight threshold. This keeps
TLAN's night shadow key from overriding the daytime sun. The saved TLAN settings
are preserved, and normal thresholds continue to follow TLAN's controls.

The client output includes `SydneyTLANArena.json`, `TLANArena_Defaults.json`, and
the `AssetBundles/` directory beside `OPLServerBanners.dll`. The TLAN Arena
Workshop mod is required for the arena integration. Remove or disable the standalone `SydneyTLANArena` plugin
when using this integrated build so its Harmony hooks and settings UI are not
loaded twice.

## Trophy commands

The optional `TrophyCommands` build enables the cup displays. The normal Release build leaves them disabled. Only Steam IDs listed by the Puck server's `admin_steam_ids.json` can use these commands:

| Command | Behaviour |
| --- | --- |
| `/wbw cup` | Spawn or despawn the WBW Cup at centre ice. |
| `/bi cup` | Spawn or despawn the BI Cup at centre ice. |

The active cup remains visible through game-phase changes until it is toggled off. Cups are visual-only: they have no collider, Rigidbody, or server-side rendered object.

## Build

Build from the repository root with a .NET SDK and a B1692 Puck client installation. The project targets .NET Framework 4.8 and uses the assemblies included with Puck.

```powershell
dotnet build OPLServerBanners.csproj -c TrophyCommands
```

Use `-c Release` in place of `-c TrophyCommands` to build with cup commands disabled. If Puck is installed outside the default Windows Steam library, append `-p:PuckInstallDir="<Puck install directory>"`.

The DLL and accompanying files are written to the build output directory. To also install them, append `-p:DeployOnBuild=true` and `-p:CompanionPluginDir="<path to Plugins/OPLServerBanners>"`. The build creates the `B1692/` subfolder there. Override it with `-p:PuckBuild="<build folder>"` when targeting another Puck build.

The integrated goalie speed cap is configured in `serverconfig.json`:

```json
"configVersion": 2,
"goalieSpeedCap": {
  "enabled": true,
  "maxSpeed": 9.25
}
```

When an older `serverconfig.json` is loaded, OPL upgrades it in place by adding only missing settings and preserving existing values and unknown properties. The patch is applied on both the dedicated server and client. Remove the standalone `GoalieSpeedCap.dll` before enabling this integrated version so the movement and dash methods are not patched twice.

## Goalie disconnect pause

The optional goalie disconnect pause is disabled by default. Enable it in `serverconfig.json`:

```json
"goalieDisconnectPause": {
  "enabled": true
}
```

During active play, a disconnecting live goalie pauses the game clock and freezes live players, sticks, and pucks. Players who join during the pause can spawn; their bodies and sticks freeze as soon as they spawn. Their rigidbody constraints and linear/angular velocities are restored when play resumes. The server broadcasts `Goalie Disconnected. Vote /unpause to unfreeze game` with the orange Companion prefix. The pause is resolved by either:

| Command | Permission | Behaviour |
| --- | --- | --- |
| `/adminunpause` or `/adunpause` | MuteMod Admin/Moderator | Starts the three-second resume countdown. |
| `/unpause` | All connected players | Starts or casts the native player vote to resume. |

The admin aliases require MuteMod to be loaded. Puck server admins recognized by MuteMod and Steam IDs in MuteMod's `ModIds`/`ModeratorIds` configuration are accepted; OPL does not grant access to unrelated mod roles. Both admin unpause and a successful player vote show `3`, `2`, `1`, `Go!` in chat. Players, sticks, pucks and the clock stay frozen until `Go!`. During the pause, the stick's movement update is held and all frozen rigidbodies report zero velocity; saved momentum returns on `Go!`. The former `/resume`, `/adminresume` and `/adresume` commands show a correction while this emergency pause is active. After a pause is resolved, the next goalie disconnect during active play can trigger a new pause.

Companion 1.4.3 detects goalie departure before Puck B1692 removes the player and clears their role. It logs pause activation and resumption to the server log. Server shutdown does not trigger this pause.

Run the controller regression checks with `dotnet run --project tests/GoalieDisconnectPause.Tests.csproj -c Release`. These use B1692 lifecycle doubles to check departure ordering, configuration and phase restrictions, momentum restoration, resume commands, and subsequent disconnects; live Unity physics and MuteMod integration still require an in-game check.

## Install

For local plugin installation, use `Plugins/OPLServerBanners/B1692/` within the Puck client or dedicated-server directory. The same DLL runs on both. The build includes these shared files:

```text
B1692/
  OPLServerBanners.dll
  serverconfig.json
  MessageBoard/
```

On the client, also install `SydneyTLANArena.json`, `TLANArena_Defaults.json`, and the OPL Arena `AssetBundles/` directory beside the DLL. Dedicated servers can omit all three. For the `TrophyCommands` build, also install `Assets/Trophies/s4_trophies` under `B1692/` on both the client and server.

Restart Puck or the dedicated server after updating the plugin. Servers using the Steam Workshop version must also receive the updated Workshop build.

Companion stores its writable `serverconfig.json` and `SydneyTLANArena.json` in `config/OPLServerBanners/` under the game directory. If a file is missing, Companion first looks for an existing copy in the plugin folder one level above `B1692/`. Clients also check the root of the Companion Workshop item. If no existing copy is found, Companion uses the packaged default. The message board uses the game-root `MessageBoard/` directory.

### Steam Workshop client installation

The Workshop package is also a native client code mod. It contains the same
`OPLServerBanners.dll` as the local build. Subscribe to Workshop item
`3726105987` and enable it in Puck's mod manager. Puck loads the plugin and
arena bundle from the item, so a separate local installation is unnecessary.
To use the OPL Arena, also enable the TLAN Arena mod and the `OPL ARENA`
option under `Settings > Game`.

If both a local copy and the Workshop copy are present, Companion detects the
second assembly path and makes that instance a no-op, preventing duplicate
Harmony patches and duplicate arena effects.

When packaging Companion for the Workshop, place the `B1692/` directory at the root of the item.

### Testing an unpublished build

Enable the local Companion plugin and disable the Workshop copy. If clients will use the local build to join a test server, set `requireWorkshopModForClients` to `false` in the server's writable Companion configuration. Also check the server's own required-mod list, which Puck enforces separately.

## Assets

This repository contains the built `assets/trophies/s4_trophies` and
`assets/opl-arena/AssetBundles/oplsydney` runtime bundles. Trophy FBX files,
the Unity authoring project, and legacy warmup-obstacle source and bundles are
intentionally excluded.

## Repository layout

```text
src/Core/             Plugin bootstrap and shared server helpers
src/Compatibility/    Optional third-party mod compatibility
src/Features/         Source grouped by OPL Companion feature
assets/trophies/      Runtime trophy AssetBundle
assets/opl-arena/     Runtime Sydney arena AssetBundles
config/               Default server and message-board configuration
docs/                 Feature documentation and reference material
examples/             Configuration examples
tools/                Maintainer utilities
```
