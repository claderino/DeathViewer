# Complete map of every file in D:\ffxiv_binaries (49 files)

Answer to "did you RE all of them": the game exe (`ffxiv_dx11.exe`) had full Ghidra
analysis before; **as of this commit every first-party binary has been imported,
analyzed and string→function-xref mapped in Ghidra** (project `/c/ghidraproj2`),
and every PE file has a full PE dump (sections/exports/imports) in `D:\pe_all.txt`.
The three large third-party DLLs (CEF/NGX/ICU) are mapped at PE+strings level —
they are Chromium/NVIDIA/ICU, not game code (see §3).

Evidence artifacts on the analysis machine: `D:\dv_survey_<file>.txt` (per-binary
Ghidra survey: function count, defined data, external libs, keyword→string→function
xrefs), `D:\pe_all.txt` / `D:\pe_game.txt`, `D:\strings_*.txt`,
`D:\dv_ghidra_deep.txt` (full decompiler listings of the game's replay subsystem).

## 1. game/ — the client

| File | Size | RE depth | Key findings |
|---|---|---|---|
| `ffxiv_dx11.exe` | 52 MB | **full Ghidra** (111,992 fns) + capmap + deep decompiles | replay engine (see `ffxiv-replay-engine-deep.md`), Havok hk2014, embedded Lua UI, sqpack loader, DLSS/NGX/HBAO+, Bink/WMV video, CFG, `.fptable`; imports D3D11/DXGI/WINHTTP/WS2_32/CRYPT32/BINK2W64/STEAM_API64… |
| `bink2w64.dll` / `bink2w32.dll` | 437/347 KB | Ghidra (605 fns, 64-bit) + 83 exports | RAD Bink2 codec: `BinkOpen`, `BinkDoFrameAsync`, `BinkCopyToBuffer`, `BinkOpenXAudio2/DirectSound` — all cutscene video |
| `nvngx_dlss.dll` | 53 MB | PE+strings (third-party NVIDIA NGX) | DLSS runtime; game exe exports `NVSDK_NGX_*` wrappers |
| `XInputXIV3/9.dll` | 115 KB each | Ghidra (395 fns) | shims exporting `XInputWrapper_GetState/SetState/Enable/GetVersion` — game loads one depending on OS |
| `steam_api64.dll` (boot) | 317 KB | Ghidra (1,110 fns) | Valve Steamworks; game uses `SteamUser023/SteamFriends018/SteamUtils010` + screenshots interface |
| `*.json`, `item_sets.db`, `mod_cache.db`, `XivMods.json`, `ReShade*.ini`, `ReshadeEffectShaderToggler.addon64`, `ffxivgame.ver/.bck`, `fileinfo.fiin` | — | data files | modding-tool artifacts living in the game dir (TexTools/Penumbra/ReShade); `ffxivgame.ver` = build stamp used by boot |

## 2. boot/ — first-party tools (all Ghidra-analyzed)

| File | Fns | Role / key findings (evidence: `dv_survey_*.txt`) |
|---|---|---|
| `ffxivboot.exe` (32-bit) / `ffxivboot64.exe` | 4,633 / 2,682 | Bootstrapper: version/patch verification (`ffxivgame.ver`), disk-space checks, registry, mutex single-instance, then launches the game or the launcher. Contains `HttpClientUpdater`, `Ticket` handling @ `0x14001ABC0`. **With no args it opens the launcher** — DeathViewer's 2nd client therefore launches `game\ffxiv_dx11.exe` directly with forwarded session args |
| `ffxivlauncher64.exe` | 3,310 | Official launcher: CEF embedded browser for login/news/Mog Station; endpoints `https://launcher.finalfantasyxiv.com/v750/`, `http://account.square-enix.com/account/content/ffxivlogin`, `frontier.ffxiv.com`; JS bridge `fromAppSteamSession` (chunked Steam session ticket) @ `0x140015AA0`; ETW logging; own DXGI factory @ `0x140024F70` |
| `ffxivupdater64.exe` | 2,836 | Patcher/downloader: file I/O, volume info, `CreateProcessW` to hand off |
| `ffxivconfig64.exe` | 539 | Graphics/system config tool: DXGI adapter enumeration, writes `ffxiv.cfg` |
| `ffxivsysinfo.exe` / `ffxivsysinfo64.exe` | ~693 | Hardware survey for support tickets: `GlobalMemoryStatusEx`, drives, registry |
| `libcef.dll` + `icudt.dll` + `locales/` | 25 MB / 10 MB | **Third-party Chromium Embedded Framework** (build `chromium_1364`) + ICU; 107 `cef_*` exports (browser, cookies, scheme handlers, JS extensions). PE+strings level only |

## 3. Third-party scoping decision

`libcef.dll` (CEF/Chromium), `nvngx_dlss.dll` (NVIDIA NGX/DLSS), `icudt.dll` (ICU) are
vendored third-party runtimes — mapped via PE exports/imports + string inventories
(`D:\strings_libcef.dll.txt` etc.), not function-level RE; the game-side glue for NGX
is in the exe's `NVSDK_NGX_*` exports (documented in the capabilities doc).

## 4. Repro

```
# PE surface for all 17 PE files
python /d/pe_dump.py $(find /d/ffxiv_binaries -name '*.exe' -o -name '*.dll') > pe_all.txt
# strings (ascii+utf16) per file
python /d/strx.py <file> strings_<name>.txt
# Ghidra: import+analyze each first-party binary into project /c/ghidraproj2, then survey
JAVA_HOME=/c/RE/jdk21/jdk-21.0.12+8 /c/RE/ghidra_12.1.3_PUBLIC/support/analyzeHeadless \
  /c/ghidraproj2 dv2 -import <file>
JAVA_HOME=... analyzeHeadless /c/ghidraproj2 dv2 -process <name> -noanalysis \
  -scriptPath /c/ghidra_scripts -postScript survey.java     # -> D:/dv_survey_<name>.txt
# game exe deep dive (project /c/ghidraproj): decomp.java / deep.java / capmap.java
```
