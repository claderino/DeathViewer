# ffxiv_dx11.exe — reverse-engineering notes (DeathViewer)

Binary analyzed: `ffxiv_dx11.exe`, game build **14363655**, replay format **v5**,
image base `0x140000000`. Tools: pattern scan (custom C# PE scanner) + Ghidra 12.1
headless decompiler (JDK 21). Decompiled pseudocode dumps: `dv_ghidra_out*.txt`
(on the analysis machine, not committed).

All RVAs below are for this exact binary; other builds shift them (that's why the
plugin resolves everything through Dalamud sig scanner / Hypostasis signatures).

## 1. Signature → RVA map (build 14363655)

| Hypostasis/DeathViewer signature | RVA |
|---|---|
| `requestPlayback` `48 89 5C 24 08 57 48 83 EC 30 F6 81 ?? ?? ?? ?? 04` | `0x849E80` |
| `beginPlayback` `40 53 48 83 EC 30 0F B6 81 …` | `0x84E570` |
| `onZoneInPacket` `48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 20 49 8B F8 …` | `0x84B030` |
| `initializeRecording` `40 55 57 48 8D 6C 24 ?? 48 81 EC ?? …` | `0x84CE00` |
| `receiveActorControlPacket` `48 89 5C 24 ?? 48 89 6C 24 ?? …` | `0x84B6E0` |
| `onLogin` `40 53 48 83 EC 20 F6 81 …` | `0x84DD10` |
| `beginRecording` call site `E8 ?? ?? ?? ?? 48 8B 5C 24 ?? 48 83 C4 20 41 5C` | `0x5711E5` (call) |
| `endRecording` call site `E8 ?? ?? ?? ?? 32 C0 EB B2` → target | `0x84D500` |
| `writePacket` call site `E8 ?? ?? ?? ?? 84 C0 74 60 33 C0` → target | `0x84D6B0` |
| `playbackUpdate` call site `E8 ?? ?? ?? ?? F6 83 … 04 74 38 …` → target | `0x850A80` |
| GetReplayDataSegment inlined site `48 39 43 38 0F 83 … 48 8B 4B 30` | `0x850DF9` |
| `displaySelectedDutyRecording` call site `E8 ?? ?? ?? ?? E9 ?? ?? ?? ?? 39 6E 34` | `0xD4C16C` (call) |
| map path builder (xref to `"ui/map/%s/%s/%sm%s"`) | `0xFC5BF0` (fn), xref `0xFC5D22` |

## 2. ContentsReplayModule layout (confirmed against decompiled code)

| Offset | Field | Meaning |
|---|---|---|
| `0x48` | `replayHeader` (FFXIVReplay.Header, 0x68 bytes) | |
| `0xB0` | `chapters` (ChapterArray) | |
| `0x434` | `dataLoadType` | 0=idle, 5=save replay, 6=save header+chapters, 7=load header+chapters, 8=load section, 10=? |
| `0x438/0x440/0x448` | `dataLoadOffset/Length/FileOffset` | |
| `0x450` | `localCID` | must equal logged-in character CID for playback |
| `0x458` | `currentReplaySlot` | 0-2, 255=none |
| `0x5B0/0x5B8` | `savedReplayHeaders` array (3 × 0x68) | |
| `0x5D0` | `initZonePacket` (u16 u0, u16 territoryType@0x5D2, u16 u4, u16 contentFinderCondition@0x5D6) | |
| `0x742` | `status` | bit1 logged-in, bit2 can-record, bit4 **saving packets**, bit5 ready-checked, bit6 save-recording, bit7 barrier-down, bit8 in-playback. `IsRecording = (status & 0x74) == 0x74` |
| `0x743` | `playbackControls` | bit1 waiting-to-enter, bit2 waiting-to-leave, bit4 **in playback**, bit8 paused, bit64 in-duty |

## 3. `.dat` replay file format (verified by parsing real captures)

- Magic `FFXIVREPLAY` (12 bytes), `replayFormatVersion` i16 @0xC (=5), `gameBuildNumber` i32 @0x10,
  `totalMS` u32 @0x18, `displayedMS` @0x1C, `contentID` u16 @0x20, `info` u8 @0x28 (bit1 = up-to-date),
  `localCID` u64 @0x30, `replayLength` i32 @0x48.
- `sizeof(Header) = 0x68`; `ChapterArray = 4 + 64*0xC = 0x304`; data segments start at **0x36C**.
- Each `DataSegment`: u16 opcode, u16 dataLength (**payload only** — stride = 12 + dataLength),
  u32 ms, u32 objectID, then payload. Verified by walking real captures to exact EOF
  (e.g. a 56 KB file = 1,285 segments; dominant op `0x03C2` ×1077 = movement updates,
  `0x0175` ×41, `0x012C` ×12 NPC spawns, `0x00D1` player spawn, `0x03A3` actor control).
- Relevant opcodes (build 14363655, from real captures):
  - `0x00D1` PlayerSpawn (664 B): position floats @+0x210 (x,y,z), name (32 B, null-term) @+0x252.
  - `0x012C` NpcSpawn (656 B): position floats @+0x200.
  - `0x03A3` ActorControl: u16 category @+0; **category 0x6 = death**; 931 (0x3A3) load/unload playback marker is checked on the packet stream by `receiveActorControlPacket`.
- `IsPlayable` requires `gameBuildNumber` match + format version match; `localCID` must match the character.

## 4. Function capabilities (decompiled pseudocode summaries)

### `requestPlayback` @ `0x849E80` — the gate (why playback was refused)
Returns 1 only if ALL hold:
1. `status & 4 == 0` — **not saving packets** (set while recording → in-duty refusal).
2. `playbackControls & 7 == 0`.
3. `contentLookup(global+0x2b40, sheet 0x5e, *(u16*)(module+0x5D2))` resolves to an entry with `*(char*)(entry+0x31) == 2` — keyed by **initZonePacket.territoryType**, so it fails in non-duty zones (inn/overworld) unless the field is set.
4. `dataLoadType (0x434) == 0`.
5. Replay-menu agent id **0x56** (ContentsReplaySetting) exists — if missing, the call *creates* it (`FUN_140e17600`) but still returns 0, so a second call succeeds.
6. UI-manager idle check `FUN_140b86bb0` == 0.
7. Inner begin `FUN_1408497A0` @ `0x8497A0`: slot < header count, `dataLoadType != 10`,
   `savedReplayHeaders[slot].replayFormatVersion == 5`, `info & 1`, `gameBuildNumber` == current,
   `localCID` == current character, content playable bit.
On success: sets `playbackControls |= 1`, `currentReplaySlot = slot`, opens replay UI (`FUN_140b367d0(0x7bc,…)`), returns 1.

**DeathViewer's forced start** (`ReplayPlayer.Play`) sets all of the above as data writes
(status bit4 cleared, controls low bits cleared, territoryType = replay's territory,
dataLoadType = 0, header swapped into slot 0 with info|1 and current localCID), invokes twice
(agent auto-creation), and restores everything on failure. No code patching.

### `beginPlayback` @ `0x84E570`
Requires `playbackControls & 1` (set by successful requestPlayback). Initializes the playback
state, sets `dataLoadType = 7` (load header+chapters) and starts loading sections; refuses if
`status & 4` (recording). So it cannot be used standalone — requestPlayback must succeed first.

### `endRecording` @ `0x84D500`
If `status & 4` (saving) and not already ending: sets `status |= 8`, computes replay length,
and when idle sets `dataLoadType = 5` (save replay) with offsets — i.e. **EndRecording is what
flushes the .dat to disk**, which is why DeathViewer calls it on death / explicit stop to save
the file immediately instead of waiting for duty end.

### `onLogin` @ `0x84DD10`
Loads the 3 saved replay headers (0x68-byte entries) and resolves their content; gated on
`status&4==0`, `playbackControls&4==0`, `dataLoadType==0`.

### `onZoneInPacket` @ `0x84B030`, `initializeRecording` @ `0x84CE00`
Zone-in handler stores the InitZone packet (territory @0x5D2, content @0x5D6); initializeRecording
resets the recorder. DeathViewer hooks onZoneInPacket to drive BeginRecording on whitelisted
content (data-only, no ASM patches — the ARealmRecorded byte patches crashed this build).

### `receiveActorControlPacket` @ `0x84B6E0`
Handles ActorControl; packet category 931 = begin/end playback (load/unload replay data).
DeathViewer hooks it to load our .dat when playback starts.

### `writePacket` @ `0x84D6B0`, `playbackUpdate` @ `0x850A80`, GetReplayDataSegment site @ `0x850DF9`
The record/write path and the playback segment feeder; the segment getter is inlined at
`0x850DF9` (`48 39 43 38 …`) — DeathViewer redirects that call to a hook (same trick as ARR)
to feed segments from our loaded file during playback.

### Map path builder @ `0xFC5BF0`
Builds `"ui/map/%s/%s/%sm%s"` from the territory's path components (split on the last two
separators of the territory resource path). DeathViewer instead resolves the background at
runtime via `AgentMap.OpenMapByMapId(mapId, territoryId)` + `CurrentMapBgPath`, which is the
game's own authoritative resolution, then loads the texture via `TextureProvider`
(the running game has the full sqpack; no asset files need to be copied).

## 5. How DeathViewer maps to this

| Capability | Code | Binary hook |
|---|---|---|
| .dat recording on zone-in | `Game/ArrRecorder.cs` | `onZoneInPacket` hook + `initializeRecording` + `BeginRecording` + status bits 0x12 |
| .dat flush at death/stop | `ArrRecorder.FlushRecording` | `endRecording` @ `0x84D500` (dataLoadType=5 save path) |
| vanilla .dat playback anywhere | `Game/ReplayPlayer.cs` | forced `requestPlayback` gates (section 4) + 931 hook + segment redirect |
| 2nd-client playback | `ReplayPlayer.PlayInSeparateClient` | stage slot file + launch `boot\ffxivboot.exe` |
| in-plugin .dat viewer (2D/3D) | `Game/DatReplay.cs`, `UI/DatViewerWindow.cs` | pure file parsing (section 3) + `AgentMap` map texture |
| video recording | `Capture/CaptureEngine.cs`, `MirrorWindow.cs` | WGC of our own mirror window; unrelated to replay module |

## 6. Repro

```
# pattern scan -> RVAs (custom C# PE scanner, see session notes)
# Ghidra headless decompile of selected functions:
analyzeHeadless C:/ghidraproj dv -import <ffxiv_dx11.exe>            # one-time import+analysis
analyzeHeadless C:/ghidraproj dv -process ffxiv_dx11.exe -noanalysis \
  -scriptPath C:/ghidra_scripts -postScript decomp.java              # decompile targets
```
