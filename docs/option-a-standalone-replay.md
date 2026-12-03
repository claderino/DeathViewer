# DeathViewer replay engine — options analysis & chosen architecture

Question: can we replay the ARR-style `.dat` packet recordings with an "emulated
engine" that is **not dependent on being logged in** (unless the vanilla replay
feature itself requires a server response)?

## Verdict from the RE work (build 14363655)

**The replay playback path never talks to the server.** Evidence (decompiled
pseudocode in `dv_ghidra_out*.txt`, capability map in
`docs/ffxiv-binary-capabilities-full.md`):

- `requestPlayback` (`0x849E80`) gates are 100 % local data fields: status bit4
  (`0x742`), `playbackControls` (`0x743`), `dataLoadType` (`0x434`),
  `initZonePacket.territoryType` (`0x5D2`), `savedReplayHeaders[0]` (build +
  localCID match), replay-menu agent 0x56, UI idle flag. No socket calls.
- `beginPlayback` (`0x84E570`) only resets module fields, sets `dataLoadType=7`
  (load header+chapters from file) and pokes UI agents 0x37/0x56. No network.
- The segment feeder (`getReplayDataSegment` site `0x850DF9`, `playbackUpdate`
  `0x850A80`) reads the **local .dat file**; scene load/unload is driven by
  ActorControl category 931 in `receiveActorControlPacket` (`0x84B6E0`).
- The only server touchpoints in a session are keepalives (`KeepAliveZone` /
  `KeepAliveIntervalZone`, config read at `0xB9A60`); a dropped zone connection
  errors to title and would kill a replay.

So "logged in" is only needed to get a real client process into a session at all
(lobby/zone handshake, session keys, localCID) — never for the replay itself.

## The two options

### Option A — standalone emulator (CHOSEN)
Our own lightweight engine inside the plugin: parse the `.dat` ourselves and render
it with ImGui, reading assets (map textures) from the game's sqpack on disk.

- **No login, no server, no zone change, no game-state gates** — pure file parsing,
  works at the title screen and inside live duties.
- The `.dat` contains the complete zone packet stream, so nothing has to be
  re-requested. Verified on real captures: segments walk to exact EOF
  (`u16 op, u16 payloadLen, u32 ms, u32 objectId` + payload; stride 12+len).
- Decoded opcodes so far (build 14363655, from `logs/*.dat` samples):
  - `0x00D1` PlayerSpawn (664 B): world pos floats @+0x210, name @+0x252
  - `0x012C` NpcSpawn (656 B): world pos floats @+0x200
  - `0x03A3` ActorControl (24 B): u16 category @+0 — **0x6 = death**
  - `0x03C2` PositionUpdate (16 B): **x,y,z = u16 @+6,+8,+10, world = v/32.768 − 1000**
    (linear fit vs spawn floats: alpha≈32.77, beta≈32768, residual <1 unit);
    heading u16 @+4 (rad = v·2π/65536)
- Map background: game builds `ui/map/%s/%s/%sm%s` (`0xFC5BF0`) from the
  territory's `Bg` path (TerritoryType sheet, `Map.Id` SeString); in-plugin we
  resolve it via `AgentMap.OpenMapByMapId` + `CurrentMapBgPath` when the UI is
  up, with a plain-grid fallback otherwise.
- Limits: zone packets only — no chat text, no other players' client-side UI
  (hotbars/keypresses). Camera focus on any player works purely from their
  spawn + position packets; no per-player .dat needed.
- Effort: parser + viewer already exist (`Game/DatReplay.cs`,
  `UI/DatViewerWindow.cs`); extended with movement timelines + per-player follow
  camera. Full-fidelity (models/Havok/avfx/UI) would mean re-implementing the
  client — out of scope; the vanilla in-game playback remains the fidelity button.

### Option B — real engine driven offline (NOT chosen as primary)
Run the real `ffxiv_dx11.exe` with the network layer stubbed/faked so no login is
needed:

- (B1) **Fake lobby+zone server**: emulate the login handshake (ticket, session
  key exchange, packet encryption) enough to reach zone-in, then only ACK
  keepalives — replay playback itself needs no gameplay responses (proven above).
  This is what server emulators (Sapphire-style) do for old builds; for 7.50 the
  opcodes/crypto must be re-RE'd and drift every patch. High effort, ongoing
  maintenance.
- (B2) **Data-injection offline session** in an already-logged-in client: force
  post-login state (localCID, session keys) + detour the recv path to feed .dat
  segments + stub send/disconnect. CFG (`_guard_c/_guard_d`) + anti-cheat
  (`check_cheat_packet`, Tofu CRC input telemetry) make code patches risky
  (ASM patches crashed this build before) — only vtable/data hooks are safe.
- Kept as the "full fidelity" path: the existing forced-`requestPlayback`
  data-gate playback (works while logged in, even in-duty) plus the 2nd-client
  launcher.

## Decision

**Option A** for the "watch the .dat anywhere, any perspective, no login" goal:
login-free by construction, zero game modification, and the .dat already contains
everything needed. Option B stays available as the vanilla-fidelity buttons.

## Option A — implementation plan (status)

1. [x] `.dat` parser: header/chapters/segments, spawns, deaths (`DatReplay.cs`)
2. [x] Top-down 2D + software-3D ImGui viewer with map background, timeline
       scrubber (`DatViewerWindow.cs`)
3. [x] Movement opcode `0x03C2` decoded → per-actor position tracks with
       interpolation (`DatReplay.Tracks`, `GetPosAt`)
4. [x] Party list from the .dat with click-to-follow camera in the 3D view
       (works for any player in the packet log)
5. [x] More opcodes: full ActorControl `0x03A3` event stream (category + 4 params,
       death = cat 0x6) and status packets `0x0175` (buff id u16 @+2), shown in an
       Events panel with names resolved from the Status sheet; NPC names resolved
       from the BNpcName sheet via Lumina (`NpcSpawn` nameId = u32 @+0xC, verified
       on captures: 25601/25602 …), read straight from sqpack — no game state needed.
6. [x] Visual assets from sqpack: player job icons (`ui/icon/0621xx.tex`, icon =
       62100 + ClassJob id, job byte = u8 @+0x1A of `0x00D1`) drawn in the party list
       and on markers; NPC thumbnails = bind-pose software render of the monster
       `.mdl` (Lumina `MdlFile`/`Model`, z-buffer rasterizer in `Game/ActorVisuals.cs`,
       model field = u32 @+0x8 of `0x012C`). All cached, fallback to plain markers.
       Note: no sqpack on the analysis machine, so the MDL path candidates are
       best-effort with graceful fallback — verify in game.
7. [ ] Optional later: effect results `0x034A`, textured/animated models
       (needs full client re-implementation — see limits above)
