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
