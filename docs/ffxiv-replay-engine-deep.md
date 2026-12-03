# ffxiv_dx11.exe — deep dive: ContentsReplay (duty replay) engine, map builder, boot path

Binary: build **14363655** (branch ver_750), image base `0x140000000`, **112k functions**,
fully analyzed in Ghidra (project `/c/ghidraproj`). This document is the line-level
analysis of the entire replay/map subsystem — full decompiler listings (2,258 lines) are
in `dv_ghidra_deep.txt` on the analysis machine; every function below is quoted from it.
(Scope note: "every line" is done for these subsystems — the whole 52 MB exe is 112k
functions; the capability inventory for the rest is in `ffxiv-binary-capabilities-full.md`.)

## 1. requestPlayback @ `0x849E80` (the gate — complete logic)

```
if (status@0x742 & 4) == 0                                   // not currently saving packets
  && (controls@0x743 & 7) == 0                               // bits 1,2,4 clear
  && (r = contentLookup(*(DAT_14290de90+0x2b40), sheet 0x5e, u16@module+0x5D2)) != 0
      && *r != 0 && (*r)+0x31 == 2                            // row flag byte == 2
      && dataLoadType@0x434 == 0)
{
    if (agentLookup(0x56) == 0) agentCreate(0x56);            // pass 1 creates it -> returns 0
    else if (uiIdle(uiModule) == 0                            // uiIdle @ 0xB86BB0
             && innerBegin(module, slot) != 0)
    {
        agentCall(0x56, 1); controls |= 1; slot@0x458 = slot;
        openReplayUI(0x7bc,...); return 1;
    }
}
return 0;
```

So the exact refusal reasons, in order: **status bit4** (recording in progress),
**controls bits 1/2/4**, **the sheet-0x5e lookup keyed by u16 @ module+0x5D2**
(initZonePacket.territoryType) whose row must have byte +0x31 == 2, **dataLoadType != 0**,
**agent 0x56 missing (first call only creates it)**, **UI not idle**, **innerBegin**.

## 2. innerBegin @ `0x8497A0`

Requires: `slot < headerCount` (0x5F2160), `dataLoadType != 10`,
`savedReplayHeaders[slot].replayFormatVersion@+0xC == 5`, `info@+0x28 & 1`,
`gameBuildNumber@+0x10 == currentBuild(module)` (0x850460), `localCID@+0x30 == DAT_142ae3ca0`,
and `contentRowLookup(0x83C820)(header.contentID@+0x20)` — which is
`ExdModule.GetRowBySheetIndexAndRowId(*(DAT_14290de90+0x2b40), sheet 0x1DC, contentId)` —
must return a row with `byte +0x7c & 2`. **This is the content-level "replayable" bit
(sheet 0x1DC = ContentFinderCondition), keyed by the header's contentID — not territory.**

## 3. uiIdle @ `0xB86BB0`

Returns 0 (ok) only if `DAT_1428c66b8 == 0 && ui+0x3f88 == 0 && ui+0x3f78 == 0 &&
ui+0x4508 == 0` — i.e. no modal/busy flags on the UI module. If any game UI is in a
"busy" state, playback is refused.

## 4. beginPlayback @ `0x84E570`

If `controls & 1` (set by successful requestPlayback): clears bit0, and if not saving
packets (`status&4==0`): zeroes the working buffers (0x30/0x10/0x420/0x428/0x430/0x38/0x40),
sets `controls = (controls & 0x72) | 4` (**in-playback bit**), `localCID@0x450 = current`,
resets the segment reader at 0x48 (0x36C bytes), pokes UI agent 0x37, calls a vtable fn
(+0x4a8) on the object at `DAT_14290de90`, and if `dataLoadType == 0` sets `dataLoadType = 7`
(load header+chapters from file, offset 0x36C). **No network calls anywhere.**

## 5. onZoneInPacket @ `0x84B030` / endRecording @ `0x84D500` / onLogin @ `0x84DD10`

- onZoneInPacket: calls endRecording first (flush on zone change), clears status bits,
  sets `controls |= 2`, stores the InitZone packet at 0x5D0 (u16 territoryType @+2,
  u16 contentFinderCondition @+6), drives the zone transition.
- endRecording: if `status & 4 && !(status & 8)` → set bit8; when idle sets
  `dataLoadType = 5` (save replay) — **this is the .dat flush**; DeathViewer calls it on
  death/stop to save immediately instead of waiting for duty end.
- onLogin: loads the 3 saved replay headers (0x68 each) from the slot files, gated on
  `status&4==0 && controls&4==0 && dataLoadType==0`.

## 6. receiveActorControlPacket @ `0x84B6E0` / writePacket @ `0x84D6B0` / playbackUpdate @ `0x850A80`

- receiveActorControlPacket: dispatch on u16 category; **category 931 (0x3A3) = replay
  load/unload** (`*(bool*)(packet+4)` → LoadReplay/UnloadReplay in our detour); cat 6 = death.
- writePacket: the record path (appends DataSegment to the in-memory buffer when recording).
- playbackUpdate (2,715 B): the per-frame playback pump; calls the inlined
  GetReplayDataSegment at `0x850DF9` (`48 39 43 38 …`) — the call site DeathViewer
  redirects to feed segments from the loaded .dat.

## 7. Map path builder @ `0xFC5BF0` + caller

Takes the territory's `Bg` path string, splits at the **last** separator: `a` = everything
before it, `b` = last component, then `join(a, b)` → and formats
`"ui/map/%s/%s/%sm%s"` with those components (+ a table entry `PTR_DAT_1428d6ec8[param_4]`).
Observed output for territory 1164: `ui/map/z5d2/01/z5d201m_m` (+ `.tex`). DeathViewer now
recomputes this from `TerritoryType.Bg` directly (validated against the sqpack index via
`GameData.FileExists`) instead of calling `AgentMap.OpenMapByMapId` — which was what popped
the in-game map window open.

## 8. Boot / direct-launch path

- `ffxivboot.exe` with no args opens the **launcher** (`ffxivlauncher64.exe`); the game
  itself is started by boot forwarding the session args to `game\ffxiv_dx11.exe`.
  DeathViewer's 2nd-client now launches `ffxiv_dx11.exe` directly with the current
  process's command line forwarded (working dir = game dir).
- The game exe contains the string "Unable to launch application. Launch using the
  ffxivboot.exe file." (RVA `0x2149DF0`) and config key `SkipBootupVercheck`
  (RVA `0x2133520`, read by the bootstrap config fn `0xB9A60`).

## 9. Instrumentation contract (what DeathViewer logs now)

`ReplayPlayer.Play` logs, per attempt: header validity/build/CID match, then the full gate
report — `controls`, `dataLoadType`, the sheet-0x5e lookup result for both the territory
and the content id as key (byte +0x31), the sheet-0x1DC content row (byte +0x7c), uiIdle,
currentBuild — with pointer sanity checks before any deref (the earlier crash was a bad
deref of `DAT_14290de90` in the report itself, now guarded). Then requestPlayback pass 1/2,
plus an adaptive pass 3 with the content id as the 0x5D2 key if the territory key failed.

## Playback start flow (verified in decomp, fixes the infinite-loading blackscreen)

- `requestPlayback` (0x849E80) gates → `innerBegin` (0x8497A0) → on success calls
  `agentCall(0x56, 1)` (0xE17280), sets `controls |= 1`, stores the slot, and calls
  `openReplayUI(0x7bc)` (0xB367D0). It does NOT call `beginPlayback` itself.
- `beginPlayback` (0x84E570, called with param2=1) requires `controls & 1`; it clears bit 1,
  sets `controls = (controls & 0x72) | 4`, resets the replay state, pokes the UI module
  (`0xB8A5B0(ui, 0x37, 1)`), and if `dataLoadType == 0` sets **`dataLoadType = 7`** with
  `dataOffset = 0x36C` — arming a load of header+chapters **from the on-disk slot file**
  (`replay/FFXIV_<cid:X16>_<slot:D3>.dat`).
- The `dataLoadType` state machine (0→7→…) is driven inside
  `receiveActorControlPacket` (0x84B6E0, opcode 931 begins the load, 932 = 0x3A4 ends via
  0x84E7D0) and `writePacket` (0x84D6B0). **Zeroing `dataLoadType`/`dataOffset` from a
  per-frame hook starves this state machine and the replay hangs on the loading screen** —
  that was the blackscreen root cause on top of the missing slot staging. DeathViewer's
  `PlaybackUpdate` detour therefore no longer touches those fields, and the 931 detour only
  swaps the in-memory replay while a DeathViewer-initiated playback is active.
- `playbackUpdate` (0x850A80) calls `0x849FA0`, which when `controls & 7 == 4` sets bit 2
  and opens UI `0x7BD` (the replay loading screen), then feeds replay segments through
  `0x84EBA0` (injected as if they came from the server — no real zone server needed).
