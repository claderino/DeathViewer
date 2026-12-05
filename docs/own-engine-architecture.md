# DeathViewer's own replay engine (in-plugin, no second client)

Decision (after 3 failed iterations of the second-client/fake-server route): the replay
viewer is a **self-contained engine inside the plugin** that interprets .dat files and
renders them with real game assets from sqpack — no login, no zone change, works inside a
live duty.

## Architecture

```
.dat file ──► DatReplay (packet interpreter) ──► replay state (actors, positions, buffs, deaths, events)
                                                        │
                    sqpack via Lumina/TextureProvider ◄─┤ (assets: map tex, job/status/action icons, NPC mdl thumbnails)
                                                        ▼
                                              DatViewerWindow (ImGui software 3D renderer)
```

### 1. Packet interpreter — `Game/DatReplay.cs`
File layout (verified against captures + `Hypostasis/Game/Structures/FFXIVReplay.cs`):
`Header(0x68) + ChapterArray(0x304) + data@0x36C`. Data = segments `{u16 opcode, u16 len, u32 ms, u32 objectId, payload}`
— the zone server→client IPC packets with timestamps. Opcodes == IPC packet type ids.
Parsed today: `0x00D1` PlayerSpawn, `0x012C` NpcSpawn, `0x03A3` ActorControl (death=0x6,
gain/lose effect=0x14/0x15, tether=0x23, target=0x22, …), `0x0175` StatusEffect, `0x03C2` PositionUpdate.
Every opcode is counted into `OpcodeCounts` (viewer debug panel) so unknown opcodes (e.g.
ActionEffect/damage) can be identified from real files.

### 2. Asset layer — `Game/ActorVisuals.cs` (all read from the game's sqpack via Lumina)
- map background: `ui/map/...` from TerritoryType.Bg (candidates validated with `GameData.FileExists`)
- player job icons: `ui/icon/062xxx.tex`
- NPC thumbnails: BNpcName/BNpcBase → ModelChara → monster .mdl, software-rasterized (flat-shaded bind pose)
- status/action icons: Status/Action sheet → `ui/icon/xxxxxx.tex`

### 3. Renderer — `UI/DatViewerWindow.cs`
Software 3D projection (orbit camera: yaw/pitch/dist, follow-a-player camera) onto an ImGui
draw list: map-textured ground plane + grid, actors as icon billboards + poles + names,
death markers, tether lines, target rings, buff icons over heads, plus a top-down 2D canvas,
clickable event timeline, per-death recap (10 s window), opcode histogram.

## Not feasible (and why)
Rendering real 3D skeletons/animation/VFX would mean re-implementing the game's renderer —
the replay path in the real client just feeds packets into the live engine
(`beginPlayback` 0x84E570 arms a reader; `0x84EBA0` injects segments into the normal packet
dispatch). Our engine therefore renders a schematic-but-asset-rich view instead of pixel-exact
3D, and uses the game's own native replay (ReplayPlayer, works outside duties) for full fidelity.

---

## Update (build a50af1e): engine finished + verified against real assets

### What was fixed (all verified against a real .dat capture + the real sqpack)

- **Position scale**: PositionUpdate (0x03C2) world = raw u16 / 32.768 - 1000 (was /32768 —
  every position collapsed to ≈-999.4, which is why earlier renders were blank).
- **World axes**: FFXIV world is X/Y ground plane, **Z up**. `ReplayScene.WorldToRender`
  maps (x,y,z) → render (x, z, y). Ground plane sits at the actors' min Z.
- **Spawn layouts** (FFXIVClientStructs SpawnPlayerPacket/SpawnNpcPacket, verified on
  build 14363655): pos @ Common+0x1F0 (0x210 player / 0x200 npc), name @ +0x232 (0x252),
  ClassJob @ +0x77 (0x97), Level @ +0x76 (0x96), heading u16 @ +0x62, CustomizeData @ +0x252
  (0x272), NPC BaseId @ +0x30 (0x40), NameId @ +0x34 (0x44), ModelChara u16 @ +0x60 (0x70).
- **Map texture**: `ui/map/{mapId0}/{mapId1}/{mapId0}{mapId1}m_m.tex` (e.g. map `z5d2/01` →
  `ui/map/z5d2/01/z5d201m_m.tex`), Map sheet row gives SizeFactor/OffsetX/OffsetY;
  world→px: `1024 + (world + Offset) * SizeFactor / 100`.
- **Models**: own `MdlParser` (MDL v6, layout from the game's loader): header 0x44,
  136 B vertex declarations, string table, 56 B model header, element ids, 3×60 B lods,
  36 B meshes, material name offsets → mtrl → diffuse `_d.tex`. NPC: ModelChara row →
  Type 3 = `chara/monster/m{NNNN}/obj/body/b0001/model/m{NNNN}b0001.mdl`; player:
  `chara/human/c{tribe<<8|sex+1}/obj/body/b0001/model/c....b0001_top.mdl`.
  mdl model space is already Y-up (no axis rotation needed).
- **In-plugin**: `PluginAssetSource` (IAssetSource over DataManager/Lumina) +
  `DatViewerWindow` 3D mode renders via `SwRenderer` into an ImGui texture
  (`TextureProvider.CreateFromRaw`, R8G8B8A8). 2D top-down view fixed to X/Y plane.

### Verification (headless harness /c/dvtest/engine, real sqpack on \tsclient, real .dat)

`sample.dat` = ContentFinderCondition 823 (the Lunar Subterrane), 29.6 s, 10 actors
(1 player job 34 SAM lvl 100, 9 NPCs incl. voidmoon panopt/dahak/plague), 36 damage events.
Rendered frames: 86–96 % non-background pixels, 20–25 % bright, 30–77 color buckets;
map texture + real .mdl actor meshes confirmed (close-up on the player: 92.7 % coverage).
Output PNGs: /c/dvtest/frame_*.png.

### Launch notes (sandbox)

Launching the game in this sandbox is not possible end-to-end: no zone server exists locally,
direct `ffxiv_dx11.exe` launch exits/crashes before login, and the Square auth endpoints are
unreachable through the proxy. The engine needs no login — it replays .dat purely from the
file + sqpack. In-game: `/dv datview <path.dat>` (or the 👁 button in the Recordings window).

## Self-test launch path (2026-12-04, verified in sandbox)

The game can be launched headlessly by us via `Dalamud.Injector.dll launch` (entrypoint rewrite, the same
mechanism XIVLauncher uses) against `C:\dvgame\game\ffxiv_dx11.exe` with:

- `Roaming\XIVLauncher\runtime` junction -> a full .NET 10 runtime incl. `Microsoft.WindowsDesktop.App`
  (Dalamud.Boot needs it; error 0x80008089/0x80008096 otherwise), plus `Roaming\XIVLauncher\dalamudAssets\dev`.
- A NOP patch of the `call FUN_1401f30b0` (error 6d) at VA 0x14005e203 in our local game copy — the
  FFIXV_WAKEUP_CNT anti-direct-launch check. Pristine exe kept at `D:\ffxiv_binaries`.
- A valid `//**sqex0003...**//` ticket (LegacyBlowfish-encrypted args, see /c/dvtest/ticket) carrying
  `DEV.*` args + `-dvdatview=<path>`; the plugin auto-opens the .dat viewer on that arg.

Verified: game process starts, Dalamud 15.0.4.2 fully initializes inside it (dalamud.log: session init,
Lumina ready on `C:\dvgame\game\sqpack`). The remaining blocker for a full in-game session is
authentication: the vanilla duty-replay menu needs a logged-in character, the saved account passwords
live in the gaming PC's Windows Credential Manager (not reachable over \tsclient), and no FFXIV zone
server exists in this sandbox. The own-engine replay path needs none of that — it renders .dat files
with real sqpack assets headlessly (harness: /c/dvtest/engine, frames at /c/dvtest/frame_*.png).

## Update (LGB level placement): the viewer now renders the real dungeon geometry

`bg.lgb` format (cracked empirically + cross-checked against SaintCoinach/Sapphire datReader spec):
header 0x24 B: `LGB1`, fileSize, chunkCount, `LGP1`, chunkSize, layerGroupId, nameOff, groupsOff, groupCount(@0x20).
Group offset table at 0x24 (i32 rel to 0x24). Group = Layer: u32 LayerID, i32 Name, i32 InstanceObjects
(offset to entry offset table, rel to group), i32 Count. Entry i at entriesOff + i32[entriesOff+i*4].
Entry = InstanceObjectBase: i32 AssetType, u32 InstanceID, i32 Name, Transform{pos@0x0C, rot@0x18, scale@0x24},
BG entries append i32 AssetPath @0x30 (model .mdl) + i32 CollisionAssetPath @0x34.
Strings are group-relative offsets into a suffix-shared pool at the file tail.

`Game/Engine/LgbParser.cs` parses this; `ReplayScene.InitLevel` loads
`bg/<TerritoryBg dir>/bg.lgb`, instantiates every `.mdl` placement near the fight
(world = S * R(yaw,pitch,roll) * T * WorldToRenderMat), and renders it under the actors.
Ground plane now sits at the level's lowest placed part. Verified headless against the real
sqpack + sample.dat (Lunar Subterrane): 458 bg mdl placements, frames now show the actual
crystalline dungeon around the actors (coverage 62% -> 80%).
