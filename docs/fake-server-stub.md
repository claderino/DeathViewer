# Option B1 — fake-server keepalive-only stub (work in progress)

Goal: run a real `ffxiv_dx11.exe` against a **local stub** so the vanilla duty-replay
(.dat) playback works with no real login. RE proves the replay playback itself is 100 %
client-side (`requestPlayback`/`beginPlayback` gates are local data fields; the segment
feeder reads the local file), so the zone server only needs to complete the handshake and
**ACK keepalives** (`KeepAliveZone`/`KeepAliveIntervalZone` config keys, read at
exe+0xB9A60).

## The no-patch redirect lever (verified in the binary)

The bootstrap config reader (`ffxiv_dx11.exe+0xB9A60`) honors config keys
`LobbyHost01` / `LobbyPort01` (strings at RVA 0x2132E98 / 0x2132EA8). Setting them in
`Documents/My Games/FINAL FANTASY XIV - A Realm Reborn/ffxiv.cfg` (or the dev config)
points the client at our stub — **no code patching needed** (CFG + anti-cheat stay happy).

## What exists now — all inside the plugin (no external tools)

`DeathViewer/Game/FakeServer.cs`, toggled from **DeathViewer Config → "Offline replay
(fake server, no login)"**:
- **Start/Stop fake server** button: in-process lobby + zone TCP listeners on
  127.0.0.1:55555/55556, full frame logging to the Dalamud log (`[fake-lobby]`/`[fake-zone]`)
- zone loop parses 16-byte-header frames, ACKs each packet with a same-type empty reply
  (keeps `KeepAliveZone` satisfied), and streams the chosen .dat's decrypted
  server→client IPC segments as live zone packets (`DatReplay.ReadSegments`)
- **Launch offline client** button: writes a minimal `ffxiv.cfg` with
  `LobbyHost01=127.0.0.1` / `LobbyPort01=…` into a fresh `-userpath` temp dir and starts a
  second `ffxiv_dx11.exe` with that userpath + the current session args — the main client's
  real login config is never touched.

## What remains (exact RE anchors, found this session)

1. **Lobby login response format** — the client sends its ticket (from boot/frontier or
   the launcher's `fromAppSteamSession` CEF bridge in `ffxivlauncher64.exe`); the stub must
   answer with a zone-server assignment pointing at itself. Anchor: config fn
   `+0xB9A60` reads `LobbyHost/Port`; the lobby packet handler is the next xref target
   from the `neolobby*.ffxiv.com` strings.
2. **Zone session key exchange + packet encryption** — `sessionKey` string is used by
   fns `ffxiv_dx11.exe+0x1A4BDB0` and `+0x1A4B7D0`; `DktSessionId` read by `+0xB1110`.
   Since WE run the lobby, we choose the session key, so we only need the cipher
   (decompile those two functions).
3. **Wire framing** — the stub logs raw frames; cross-check against a pcap of a real
   session (`/c/RE/pcap-tools` available) to confirm the 16-byte header layout.

## How this plugs into DeathViewer

Once the stub gets the client into a zone, the existing forced-`requestPlayback` path
(or plain Main Menu → Duty Replay) plays the .dat natively — full visual fidelity — with
zero server dependency afterwards. The same stub could later serve the "watch inside a
live duty" case by mixing real server traffic with replay segments.
