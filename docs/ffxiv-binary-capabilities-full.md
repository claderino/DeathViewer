# FFXIV binaries — full capability map

Scope: **everything** in `D:\ffxiv_binaries` (49 files, 174 MB), not just the replay
pipeline used by DeathViewer. Target build: **game build 14363655, branch `ver_750`**
(PDB path embedded in the exe: `c:\ws\Ver750GenGl\branches\ver_750\trunk\prog\client\Build\FFXIVGame\x64-Release\ffxiv_dx11.pdb`).

Method / evidence (all artifacts on the analysis machine under `D:\`):
- Ghidra 12.1.3 headless project `/c/ghidraproj` (program `ffxiv_dx11.exe`, image base
  `0x140000000`): **111,992 functions, 1,185,316 defined data items, 26 external libs**
  (`D:\dv_ghidra_stats.txt`).
- PE parser dump of all 17 PE files: sections/exports/imports (`D:\pe_all.txt`,
  `D:\pe_game.txt`).
- String extraction (ASCII + UTF-16LE): **67,779 strings** (`D:\strings_game.txt`).
- Ghidra string→code-xref capability map: keyword groups → strings → referencing
  functions with RVAs (`D:\dv_capmap.txt`, 1,303 lines). RVAs below = absolute
  address − `0x140000000`.
- Decompiled pseudocode of the replay pipeline: `D:\dv_ghidra_out*.txt` and
  `docs/ffxiv-binary-capabilities.md` (DeathViewer-specific mapping).

---

## 1. Binary inventory

| File | Role | Key evidence |
|---|---|---|
| `game/ffxiv_dx11.exe` (52 MB) | the game client | 111,992 functions; sections `.text .rdata .data .pdata _RDATA .fptable _guard_c _guard_d .rsrc .reloc` |
| `boot/ffxivboot.exe` / `ffxivboot64.exe` | bootstrapper: verifies/patches game, launches it | registry + disk-space checks, `ShellExecuteExW`, launches `game/ffxiv_dx11.exe` |
| `boot/ffxivlauncher64.exe` | official launcher (login/news/Mog Station) | CEF (`libcef.dll`), ETW `EventRegister`, registry, `CreateProcessW` to start boot |
| `boot/ffxivupdater64.exe` | patcher/downloader | file I/O, volume info, `CreateProcessW` |
| `boot/ffxivconfig64.exe` | graphics/system config tool | imports `dxgi.dll!CreateDXGIFactory`, writes `ffxiv.cfg` |
| `boot/ffxivsysinfo64.exe` | hardware survey (for support) | `GlobalMemoryStatusEx`, `GetLogicalDrives`, registry writes |
| `boot/libcef.dll` + `icudt.dll` + `locales/` | Chromium Embedded Framework for launcher web UI | **107 `cef_*` exports** (browser create, cookie manager, scheme handlers, extensions, JS `cef_register_extension`) |
| `boot/steam_api64.dll` / `steam_api.dll` | Steam integration | loaded by game at runtime |
| `game/bink2w64.dll` / `bink2w32.dll` | RAD Game Tools Bink 2 video codec | **83 exports**: `BinkOpen`, `BinkDoFrame(Async)`, `BinkCopyToBuffer`, `BinkOpenXAudio2/DirectSound/Miles`, `BinkGoto`, `BinkSetVolume`… |
| `game/nvngx_dlss.dll` (53 MB) | NVIDIA NGX/DLSS runtime | loaded via in-exe `NVSDK_NGX_*` exports |
| `game/XInputXIV3.dll` / `XInputXIV9.dll` | XInput wrapper shims | exports `XInputWrapper_GetState/SetState/Enable/GetVersion` |
| `game/sqpack/**` | game data (not present here; referenced as `/game/sqpack`) | — |
| `game/*.json`, `item_sets.db`, `mod_cache.db`, `XivMods.json`, `ReShade*.ini`, `ReshadeEffectShaderToggler.addon64` | third-party tooling artifacts living in the game dir (TexTools/Penumbra/ReShade) — proof the game dir is the standard modding injection surface | |

## 2. ffxiv_dx11.exe — PE anatomy & API surface

**Exports (32):** all GPU-vendor/render-tech, no game logic exported:
`NVSDK_NGX_*` (DLSS: Init/CreateFeature/EvaluateFeature/Shutdown…), `GFSDK_SSAO_CreateContext_D3D11`
(NVIDIA HBAO+), `AmdPowerXpressRequestHighPerformance`, `NvOptimusEnablement` (hybrid-GPU switching).

**Sections of note:** `.fptable` (dedicated function-pointer table section — used by
tooling to locate engine functions), `_guard_c`/`_guard_d` (**Control Flow Guard** — indirect
calls go through `__guard_dispatch_icall`; relevant for any hooking strategy), `.rsrc`,
`.pdata` (full unwind info → reliable stack walking, used by dbghelp).

**Imports by capability:**

| DLL | Capability |
|---|---|
| `d3d11.dll` (`D3D11CreateDevice`), `dxgi.dll` (`CreateDXGIFactory` @ RVA `0x91FF90`) | D3D11 rendering / swapchain |
| `bink2w64.dll` | cutscene video decode (see §3.6) |
| `WMVCore.dll` (`WMCreateReader`) | WMV/ASF playback (e.g. web/DRM'd video) |
| `WINHTTP.dll` (13 fns), `WS2_32.dll` (`WSASocketW`, `getaddrinfo`, `WSAIoctl`) | all HTTP(S) + TCP/UDP networking |
| `CRYPT32.dll` (`CryptVerifyMessageSignature`, cert APIs), `WINTRUST.dll` (`WinVerifyTrust`) | TLS cert validation **and signed-message verification (packet/auth signatures)** |
| `steam_api64.dll` | Steam (see §3.10) |
| `DINPUT8.dll`, `HID.dll` (11 `HidP_*`/`HidD_*`), `USER32` (`GetRawInputDeviceList`, `SendInput`) | keyboard/mouse/gamepad/HID |
| `IMM32.dll` (13 IME fns) | CJK text input |
| `WINMM.dll` (`timeBeginPeriod`, `timeSetEvent`) | multimedia timers (frame pacing/audio) |
| `OLE32` (`CoCreateInstance`…) | COM — WIC/DirectWrite/etc. via COM |
| `IPHLPAPI.dll` (`IcmpSendEcho`) | ICMP ping (latency checks) |
| `dbghelp.dll` (`MiniDumpWriteDump`, `StackWalk64`), `imagehlp.dll` (cert enumeration) | crash dumps; signed-image cert checks |
| `SHELL32` (`ShellExecuteA`), `USER32` (`SetClipboardData`/`GetClipboardData`, `CreateWindowExA`) | open URLs, clipboard, windowing |
| `SETUPAPI.dll`, `ADVAPI32` (token/ACL), `VERSION.dll` | device enumeration, privileges, file versioning |

## 3. Subsystem capability map (game exe)

### 3.1 Process/window/identity
- Window class **`FFXIVGAME`**, single-instance via **`ReleaseMutex`** + `OpenMutexA`/`CreateMutexA`; version file `/ffxivgame.ver`.
- **No `dalamud`/`plugin` strings exist in the binary** (capmap group came back empty) —
  Dalamud is purely external: it injects a DLL and sig-scans engine functions. All
  plugin-relevant anchors are ordinary internal functions (see §5 index).
- CFG sections present (§2) — byte-patching code is risky on this build (matches the
  ARealmRecorded ASM-patch crashes we saw); data writes/hooks are the safe route.

### 3.2 Network / lobby / auth
- Endpoints compiled in (all referenced from the bootstrap/config function @ RVA `0xB9A60`):
  `frontier.ffxiv.com`, `config-dl.ffxiv.com`, `dctravel.ffxiv.com`,
  **`neolobby01..neolobby10.ffxiv.com`** + `LobbyHost01..10`/`LobbyPort01..10` overrides,
  `SqexID`, `Ticket`.
- HTTP client UA **`SQUARE ENIX HTTP CLIENT 0.1`** @ `0xB2C760`; WinHTTP API; a full HTTP
  response parser exists (`Content-Length:%d` @ `0x1CFACF0`).
- Raw TCP via WS2_32 for zone/lobby game traffic; `IcmpSendEcho` for ping.
- Security: `CryptVerifyMessageSignature` (signed packets/auth), `WinVerifyTrust`,
  anti-cheat hooks: string `check_cheat_packet` and `TofuInputLog: ... SendTofu Packet /
  CRCError` @ `0x9385A0` / `0xBD7830` (input-log telemetry with CRC).

### 3.3 Resource system (sqpack)
- `/game/sqpack` + `/sqpack` path roots @ `0xD2E40` / `0xD66F0`; loader strings
  `SqPackManager::LoadIndexBlocking mainID=0x%x subID=0x%x` @ `0xD2E40` region,
  `UseSqPack`/`UseSqPackCategoryArray` @ `0xB9A60`.
- Excel sheets referenced as `ACTION.DAT`, `ADDON.DAT`, `AVATAR.DAT`, … (`*.DAT` EXD packs).
- Asset path prefixes found: `bgcommon/…tex`, `shader/sm5/shpk/{skin,character}.shpk`
  (@ `0x2B8370`), `vfx/…avfx` (incl. `vfx/grouppose/eff/%s.avfx` @ `0x17E3E00`),
  `chara/`, `ui/`, `sound/`, `icon/`, `font/`, `/collision/list.pcb` (@ `0x727520`),
  `/resources/client/data/movie/win32` (@ `0xD6A80`), `common/graphics/texture/-screenShotCopyRights.tex`.
- **Modding surface:** game dir contains `mod_cache.db`/`XivMods.json` (TexTools/Penumbra
  read/write sqpack through the same index files); the loader is a single choke point —
  this is exactly what Penumbra hooks.

### 3.4 Rendering / graphics pipeline
- D3D11 device creation + `CreateDXGIFactory` @ `0x91FF90`; swapchain/present path
  (ReShade's `.addon64` in the game dir hooks exactly this).
- DLSS/NGX: `NVSDK_NGX_D3D11_*` glue @ `0x206D560` (+ `nvsdk_ngx.log`, `DLSS.Hint.Render.Preset.*` @ `0x375FC0`);
  `GFSDK_SSAO_CreateContext_D3D11`; `ApplyOmniShadow_Map_SSAO`/`_MapChara_SSAO` @ `0x2C3E00`; `SSAO_DX11` config.
- Shader packs `shader/sm5/shpk/*.shpk` (SM5).
- GPU switching exports: `NvOptimusEnablement`, `AmdPowerXpressRequestHighPerformance`.

### 3.5 Physics / animation (Havok, statically linked)
- **Havok hk2014_2_5_r1** embedded (source paths `E:\FFXIV\trunk\prog\externals\Havok\hk2014_2_5_r1\…`),
  `HavokWorkerThread` @ `0x1F57990`, `hkxCamera` class @ `0x586B0`, collision query
  `TtCollision Query` @ `0x1F557C0`, `/collision/list.pcb` loader @ `0x727520`.

### 3.6 Video / cutscenes
- **Bink2**: imports all `Bink*` from `bink2w64.dll` (83 exports in the DLL), movie root
  `/resources/client/data/movie/win32` @ `0xD6A80`; audio via `BinkOpenDirectSound`/`BinkOpenXAudio2`.
- **WMV/ASF** via `WMVCore!WMCreateReader`.
- Cutscene replay is a separate system from duty replay: `BeginCutSceneReplay` @ `0xB68360`,
  `LoadCutSceneReplayData` / `WaitForCutSceneReplayDataLoaded` @ `0x1AA0EE0`,
  `CUT_SCENE_REPLAY_MODE_DEFAULT/RESTORE`, addon `AddonCutSceneReplayDetail`.

### 3.7 UI framework + Lua scripting
- Agent/Addon/Component-GUI framework: `AddonContextMenuTitle`, `YesNoAddon`, `EmjAddon`,
  `CursorAddon` etc. — addon (ULD) instances driven by `Agent*` classes
  (e.g. @ `0xEA7E0`, `0x109B60`).
- **Embedded Lua VM** (UI/event scripting): `game_script/%s/%s.luab` loader @ `0xBB75E0`,
  `OpenLuaUI`/`OPEN_LUA_UI_` @ `0xB68360`/`0xB5E240`, `LuaEventHandler::SceneJump()` @ `0xB6D720`,
  `LUA_PATH`/`LUA_CPATH` @ `0x1C304B0`, `lua error(%d): %s` handlers @ `0x5F05F0`+,
  `LuaDebugger` config. → the game itself runs scripted UI; plugins can ride this.
- Config: `<FINAL FANTASY XIV Config File>` (`ffxiv.cfg`), big config reader @ `0xB1110`
  (`Camera_Modechange`, `ScreenShotDir`, `ScreenShotImageType`, `SSAO_DX11`) and settings
  manager @ `0x9C660` (all `Hotbar*`, `GPose*`, `ContentsReplayEnable` keys).

### 3.8 Camera / group pose (gpose)
- `GPoseInitCameraFocus`, `GPoseTargetFilterNPCLookAt`, `GPoseMotionFilterAction`,
  `GPoseRollRotationCameraCorrection`, `GroupPoseEyelidTracking/OpeningL/R`,
  `GroupPosePortrait*` — all config keys @ `0x9C660`; **`GroupPose` entry @ `0x1AA18D0`**;
  camera collision modes `CAMERA_COLLISION_MODE_{NONE,POSITION,LOOK_AT}` @ `0xB68360`;
  `hkxCamera` @ `0x586B0`; `CAMERA_*` input bindings. → gpose camera focus/swap on any
  actor is an engine feature (this is what "focus another character" plugins use).

### 3.9 Duty replay (ContentsReplay) — summary
Full detail in `docs/ffxiv-binary-capabilities.md`. Anchors: `FFXIVREPLAY` magic handler
@ `0x84CE00` (1.78 MB monolithic module function), `ContentsReplayEnable`/`ContentsReplayReadyCheck*`
UI addons @ `0x9C660`, `requestPlayback` @ `0x849E80`, `endRecording` @ `0x84D500`,
`onZoneInPacket` @ `0x84B030`, segment feeder site @ `0x850DF9`, map path builder @ `0xFC5BF0`.

### 3.10 Steam / social / platform
- Runtime loads `..\boot\steam_api64.dll` @ `0xD4E70`/`0xCF050`; interfaces
  `SteamUser023` @ `0x794480`, `SteamFriends018` @ `0x794450`, `SteamUtils010` @ `0x7944B0`,
  `STEAMAPPS_INTERFACE_VERSION009` @ `0x794420`; `IsSteam=` config @ `0xCF050`;
  Steam Deck detection `SteamDeck` @ `0x1A51940`; **Steam screenshots**
  (`STEAMSCREENSHOTS_INTERFACE_VERSION003`).
- Social strings: linkshell/CWLS, market board/retainer, housing/estate/furniture,
  PvP (`FrontlineRecord`, `ColosseumRecord`), Gold Saucer/Verminion/Mahjong/Triad —
  all present as game systems (see capmap groups); they are data-driven, not separate binaries.

### 3.11 Screenshots / clipboard / misc
- `ScreenShotThread` @ `0x5F7C50`, `screenshots` dir @ `0x5F7800`, `ScreenShotImageType`
  (bmp/jpg/png), `PNGResourceHandle`, `KEY_SCREENSHOT`/`PAD_SCREENSHOT`, copyright
  overlay texture @ `0x228080`. Clipboard via `SetClipboardData` (chat links, copy text).
- Crash dumps via `MiniDumpWriteDump`; `IcmpSendEcho` ping.

### 3.12 Input
- DirectInput8 + full HID preparsed-data API (`HidP_GetCaps`, `HidD_GetFeature`…) —
  arbitrary gamepad/joystick support; RawInput for mouse/keyboard; `XInputXIV*.dll`
  wrapper shims (`XInputWrapper_GetState`); `IMM32` IME; virtual gamepad (`VIRTUAL_PAD_SQUARE`);
  keybinds: `KEY_SCREENSHOT`, `PAD_*` scheme, `KeyBind` config.

## 4. Boot-side capabilities
- `ffxivboot64.exe`: registry config, disk-space checks, version verification, launches
  the game (`ShellExecuteExW`) — this is the "launch with replay slot" lever used by
  DeathViewer's 2nd-client mode (needs a second account; one login per account).
- `ffxivlauncher64.exe` + `libcef.dll`: full embedded browser (login, Mog Station, news,
  store) — 107 CEF exports incl. custom scheme handlers and JS extensions; ETW logging.
- `ffxivupdater64.exe`: patch download/apply; `ffxivconfig64.exe`: writes graphics config
  (uses DXGI to enumerate adapters); `ffxivsysinfo64.exe`: hardware inventory for support.

## 5. Key function index (RVA, build 14363655) — from capmap xrefs

| Capability | RVA | Size |
|---|---|---|
| bootstrap/config+lobby endpoints | `0xB9A60` | 29,672 B |
| config file reader (`ffxiv.cfg`, CAMERA_*, ScreenShot*) | `0xB1110` | 33,129 B |
| settings manager (Hotbar*/GPose*/ContentsReplayEnable) | `0x9C660` | 51,848 B |
| ContentsReplay module monolith (FFXIVREPLAY magic) | `0x84CE00` | 1,779 B |
| duty replay gates | `0x849E80` / `0x84D500` / `0x84B030` / `0x850DF9` | see replay doc |
| BeginCutSceneReplay / camera collision modes | `0xB68360` | 13,459 B |
| LoadCutSceneReplayData | `0x1AA0EE0` | 196 B |
| GroupPose entry | `0x1AA18D0` | 170 B |
| gpose VFX | `0x17E3E00` | 541 B |
| sqpack path/index loader | `0xD2E40`, `0xD66F0` | — |
| HTTP client UA | `0xB2C760` | 255 B |
| HTTP response parser | `0x1CFACF0` | 1,313 B |
| anti-cheat / tofu input log | `0x9385A0`, `0xBD7830` | — |
| DXGI factory / device glue | `0x91FF90` | 828 B |
| NGX/DLSS glue | `0x206D560`, `0x206D350` | — |
| DLSS presets | `0x375FC0` | 522 B |
| SSAO apply | `0x2C3E00` | 3,953 B |
| shader pack loader | `0x2B8370` | 2,269 B |
| bink DLL load | `0x20780B4` | 158 B |
| movie root | `0xD6A80` | 395 B |
| Lua UI open | `0xB68360` / `0xB5E240` | — |
| luab script loader | `0xBB75E0` | 922 B |
| LuaEventHandler | `0xB6D720` | 668 B |
| LUA_PATH/CPATH | `0x1C304B0` | 659 B |
| hkxCamera | `0x586B0` | 101 B |
| Havok worker | `0x1F57990` | 41 B |
| collision pcb list | `0x727520` | 537 B |
| screenshot thread / dir | `0x5F7C50` / `0x5F7800` | 1,032 / 566 B |
| Steam load / IsSteam / interfaces | `0xD4E70`, `0xCF050`, `0x794420–0x7944B0` | — |
| SteamDeck detect | `0x1A51940` | 1,010 B |
| addon framework | `0xEA7E0`, `0x109B60` | — |
| largest single function (script/dispatch blob) | `0x9385A0` | 111,380 B |

## 6. Implications (for plugin work like DeathViewer)
- Everything a plugin needs is reachable via **sig-scanned internal functions + data
  structures**; the exe contains no plugin framework itself (no dalamud strings) and has
  CFG — prefer data writes/virtual hooks over code patches.
- Recording/replay (`.dat`), gpose camera focus, screenshots, Steam overlay, clipboard,
  Lua UI and the sqpack loader are all first-class engine capabilities with stable string
  anchors listed above — each is a reliable signature source.
- Video capture of the client is external (DXGI/WGC or ReShade's own hook); the engine's
  own video path (Bink/WMV) is only for cutscenes.
- `.fptable` + `.pdata` + CFG give tooling a function-pointer table and full unwind data —
  useful for stack-based feature detection.

## 7. Repro

```
# PE surface (all binaries)
python /d/pe_dump.py $(find /d/ffxiv_binaries -name '*.exe' -o -name '*.dll') > pe_all.txt
# strings
python /d/strx.py /d/ffxiv_binaries/game/ffxiv_dx11.exe strings_game.txt     # 67,779 strings
# Ghidra (project /c/ghidraproj, program ffxiv_dx11.exe already analyzed: 111,992 fns)
JAVA_HOME=/c/RE/jdk21/jdk-21.0.12+8 /c/RE/ghidra_12.1.3_PUBLIC/support/analyzeHeadless \
  /c/ghidraproj dv -process ffxiv_dx11.exe -noanalysis \
  -scriptPath /c/ghidra_scripts -postScript progstats.java     # stats -> D:/dv_ghidra_stats.txt
  -scriptPath /c/ghidra_scripts -postScript capmap.java        # string->fn xref map -> D:/dv_capmap.txt
  -scriptPath /c/ghidra_scripts -postScript decomp.java        # targeted decompiles -> D:/dv_ghidra_out*.txt
```
