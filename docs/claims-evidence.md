# Claims → machine-code evidence (reviewable)

Every behavioral claim DeathViewer relies on, quoted verbatim from the Ghidra
decompiler output of `ffxiv_dx11.exe` (build 14363655). Artifacts live on the analysis
machine: `D:\dv_ghidra_deep.txt` (full listings, 25 fns), `D:\dv_ghidra_out.txt` /
`out2` / `out3`, `D:\dv_sess.txt`, `D:\pe_game.txt`, plus the `.dat` parser output.
Line numbers refer to those files. RVAs assume image base 0x140000000.

## C1. requestPlayback's guards are all local data fields (no network)
`D:\dv_ghidra_deep.txt:13-35` (fn `FUN_140849e80` @ 0x849E80):
```
13:  if ((*(byte *)(param_1 + 0x742) & 4) == 0) {              // status: not saving packets
14:    bVar1 = *(byte *)(param_1 + 0x743);
17:               FUN_1405f54b0(*(undefined8 *)(DAT_14290de90 + 0x2b40),0x5e,
18:                             *(undefined2 *)(param_1 + 0x5d2));  // lookup keyed by u16 @ module+0x5D2
20:         ((*(char *)(*plVar3 + 0x31) == '\x02' && (*(int *)(param_1 + 0x434) == 0)))) {
23:          FUN_140e17600(&DAT_142afd8f0,0x56);                 // auto-create replay-menu agent on pass 1
27:          cVar2 = FUN_140b86bb0(uVar4);                       // uiIdle
29:            cVar2 = FUN_1408497a0(param_1,param_2);           // innerBegin
32:              *(byte *)(param_1 + 0x743) = ... | 1;           // success: controls |= 1
```
No socket/connect call anywhere in the function body (lines 3–47).

## C2. innerBegin validates the swapped header + content row
`D:\dv_ghidra_deep.txt:64-90` (fn @ 0x8497A0):
```
17:    lVar8 = *(longlong *)(param_1 + 0x5b8) - *(longlong *)(param_1 + 0x5b0);   // header array
19:    if ((lVar8 / 0x68 != 0) && (*(int *)(param_1 + 0x434) != 10)) {
23:      if ((*(short *)(lVar7 + 0xc + lVar8) == 5) && ((*(byte *)(lVar7 + 0x28 + lVar8) & 1) != 0)) {  // fmtVer==5, info&1
24:        iVar1 = *(int *)(lVar7 + 0x10 + lVar8);                                 // gameBuildNumber
31:        lVar2 = *(longlong *)(lVar7 + 0x30 + lVar8);                             // localCID
38:        lVar8 = FUN_14083c820(*(undefined2 *)(lVar7 + 0x20 + lVar8));           // lookup by header contentID
40:        if ((lVar8 == 0) || ((*(byte *)(lVar8 + 0x7c) & 2) == 0))               // sheet 0x1DC row +0x7c & 2
```
(`FUN_14083c820` = `GetRowBySheetIndexAndRowId(*(DAT_14290de90+0x2b40), 0x1dc, id)` —
`dv_ghidra_deep.txt:138-152`.)

## C3. uiIdle gate fields
`D:\dv_ghidra_deep.txt:340-353` (fn @ 0xB86BB0):
```
  if ((((DAT_1428c66b8 == 0) && (*(int *)(param_1 + 0x3f88) == 0)) &&
      (*(longlong *)(param_1 + 0x3f78) == 0)) && (*(longlong *)(param_1 + 0x4508) == 0)) {
    return 0;   // idle/ok
```
These are the four fields the maximal pass zeroes (ui+0x3f78/+0x3f88/+0x4508, DAT_1428c66b8).

## C4. beginPlayback needs only controls bit1 + status bit4 clear; param2==0 early-returns
`D:\dv_ghidra_deep.txt:355-410` (fn `FUN_14084e570` @ 0x84E570):
```
10:  bVar1 = *(byte *)(param_1 + 0x743);
12:    *(byte *)(param_1 + 0x743) = bVar1 & 0xfe;
13:    if ((param_2 == '\0') || ((*(byte *)(param_1 + 0x742) & 4) != 0)) {
          ... return;                                              // early return when param2==0
18:    *(byte *)(param_1 + 0x743) = bVar1 & 0x72 | 4;                // sets InPlayback bit
20:    *(byte *)(param_1 + 0x742) = *(byte *)(param_1 + 0x742) & 0x7f;
40:    if (*(int *)(param_1 + 0x434) == 0) {
41:      *(undefined4 *)(param_1 + 0x434) = 7;                      // load header+chapters from file
```
→ PlayDirect calls it with param2=1. No network calls in the body.

## C5. endRecording is the .dat flush (dataLoadType=5)
`D:\dv_ghidra_out3.txt:3-60` (fn @ 0x84D500), line 28: `*(undefined4 *)(param_1 + 0x434) = 5;`
under `status |= 8` (line 17) when `dataLoadType==0 && +0x5a8==0` (line 21).

## C6. Replay load/unload is ActorControl opcode 0x3A3 (=931)
`D:\dv_ghidra_out3.txt:63-84` (fn `receiveActorControlPacket` @ 0x84B6E0), line 84:
`if (*param_3 == 0x3a3) {` — our detour hooks this and loads/unloads the .dat.

## C7. Segment feeder call site
`D:\dv_ghidra_out3.txt:314` (`getReplayDataSegment_site` @ 0x850DF9, inside
`playbackUpdate` @ 0x850A80, listed at line 734 of out3) — the inlined
`48 39 43 38 0F 83 …` compare; DeathViewer redirects this call to its hook.

## C8. Map texture path format
`D:\dv_ghidra_deep.txt:1828` (fn @ 0xFC5BF0): `"ui/map/%s/%s/%sm%s"` built from the
territory `Bg` path split at the last separator (lines 1783–1830). Observed runtime
value for territory 1164: `ui/map/z5d2/01/z5d201m_m` (from the user's dalamud.log).

## C9. Lobby redirect keys are plain config (no patch needed)
`D:\dv_sess.txt:11-16`: strings `LobbyHost01` @ RVA 0x2132E98 and `LobbyPort01` @
0x2132EA8 are both referenced only from the bootstrap config reader
`FUN_1400b9a60` (xref at 0x1400bc62b / 0x1400bc68f). `sessionKey` @ 0x241BA90 is
referenced from fns 0x1A4BDB0 and 0x1A4B7D0 (dv_sess.txt:2-9) — the cipher to RE next.

## C10. Boot refusal string + bypass
`Unable to launch application. Launch using the ffxivboot.exe file.` at RVA 0x2149DF0,
pointed to from the message table at 0x1428B47D8 (data), table consumed by fn 0x4BAA0
(`D:\dv_bootmain.txt`). The same config reader (`FUN_1400b9a60`) that handles
`LobbyHost01` also reads **`SkipBootupVercheck`** (string RVA 0x2133520, xref at
0x1400BECC5) — setting `SkipBootupVercheck = 1` in ffxiv.cfg skips the bootup check, so
the 2nd client can be launched as `ffxiv_dx11.exe` directly with forwarded session args
(the plugin writes the key into ffxiv.cfg just for the launch and restores the file).

## C11. .dat file format + opcode offsets (from the user's own captures)
Parser walk of `logs/FFXIV_0040002E936CA05A_001.dat` (62,712 B): magic `FFXIVREPLAY\0`,
fmtVer=5 @0x0C, build=14363655 @0x10, segments from 0x36C as
`u16 op, u16 payloadLen, u32 ms, u32 objectId` + payload (stride 12+len; walks to exact
EOF). Offsets: PlayerSpawn 0x00D1 pos floats @+0x210 / name @+0x252 / job u8 @+0x1A;
NpcSpawn 0x012C pos @+0x200 / BNpcBase id u32 @+0x0C / model u32 @+0x08; ActorControl
0x03A3 cat u16 @+0 (death=0x6); PositionUpdate 0x03C2: x,y,z = u16 @+6/+8/+10 with
world = v/32768 − 1000 (linear fit vs spawn floats: α≈32.77, β≈32768, residual <1),
heading u16 @+4. (Analysis scripts and outputs on the analysis machine.)

## C12. PE surface (CFG, imports, sections)
`D:\pe_game.txt`: sections `.text .rdata .data .pdata _RDATA .fptable _guard_c _guard_d
.rsrc .reloc` (CFG present → no code patches), 32 exports all GPU-related
(NVSDK_NGX_*, GFSDK_SSAO_*, NvOptimusEnablement, AmdPowerXpress…), imports incl.
D3D11/DXGI/WINHTTP/WS2_32/CRYPT32/WINTRUST/BINK2W64/STEAM_API64/DININPUT8/HID/IMM32.
