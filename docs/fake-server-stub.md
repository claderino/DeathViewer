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
- the lobby listener speaks real **HTTP/1.1** (the game uses WinHTTP, see below): it parses
  the `POST … HTTP/1.1` request + `Content-Length` body, logs the `//**sqexNNNN` command and
  full XML, and answers `200 OK` with a canned `//**sqexNNNN` + XML body containing
  `return_code=OK`, a **self-chosen `sessionKey`** (64 hex chars), `lastaccess`, `zoneId`,
  `gamesession`, `world`, `characterid`, `sessionid`, `ticketId`, `lsb_id` — the flat-map
  parser (exe+0x1C62330) keys on tag names, so one superset response covers all handlers.
- zone loop parses 16-byte-header frames, ACKs each packet with a same-type empty reply
  (keeps `KeepAliveZone` satisfied), and streams the chosen .dat's decrypted
  server→client IPC segments as live zone packets (`DatReplay.ReadSegments`)
- **Launch offline client** button: writes a minimal `ffxiv.cfg` with
  `LobbyHost01=127.0.0.1` / `LobbyPort01=…` into a fresh `-userpath` temp dir and starts a
  second `ffxiv_dx11.exe` with that userpath + the current session args — the main client's
  real login config is never touched.

## Lobby wire protocol — RE findings (this session, decompiled in `D:/dv_lobbyproto*.txt`)

The lobby connection is **HTTP-like over raw TCP** (no TLS on the lobby port):

- Request headers include `User-Agent:FF14 CLIENT`, `Content-Type:text/xml`,
  `Content-Length:%d` (strings_game.txt ~line 67415).
- The body is an XML document **prefixed with a `//**sqexNNNN` command tag**
  (`//**` at RVA 0x213B2A0-ish region; `sqex%04d` formatter at `exe+0x1FC2A0`,
  which literally writes the 4 bytes `//**` = `0x2A2A2F2F` then `sqex%04d`).
  URL/path building with `/` joins + a `GetTickCount()` nonce happens at
  `exe+0x1F9B50`.
- Responses are parsed as XML into a flat key→value map and looked up by name via
  `exe+0x1C62330` (std::map-style lookup; xrefs from the response handlers
  `+0x1A4BDB0`, `+0x1A4B7D0`, `+0x1A50D00`, `+0x1A4E750`, …). Keys the login path reads:
  `return_code` (must be `OK`), `return_status`, **`sessionKey`**, **`lastaccess`**,
  plus `<params><item><gamesession><characterid><sessionid>` / `<zoneId>` (schema
  strings at strings_game.txt ~58626-58700, with `<?xml version="1.0" encoding="UTF-8"?>`
  at ~58727).
- Response handler `exe+0x1A4BDB0` (568 B): for a 2xx response with
  `return_code == "OK"` it stores state=2; **when the request type was 1 (login) it
  extracts `sessionKey` (→ obj+0x108) and `lastaccess` (→ obj+0x170)** — i.e. the lobby
  hands us the zone session key, and since WE run the lobby, WE choose it.
- `LobbyMain`/`GameMain` screen switching: `exe+0xEB940` calls the vfunc at
  `*obj+0x28` with `"LobbyMain"` / `"GameMain"`.
- `DktSessionId` (RVA 0x21315E0) is read by `exe+0xB1110` (33 KB fn; caller
  `exe+0xCF050`) — duty-session id plumbing, not needed for the stub handshake.

So a fake lobby only needs to: read the HTTP-ish request (headers + `Content-Length`
body), and reply with a response whose body is `//**sqexNNNN` + an XML doc containing
`<return_code>OK</return_code>`, `<sessionKey>…</sessionKey>`, `<lastaccess>…</lastaccess>`,
`<zoneId>…</zoneId>` etc. — then the client connects to the zone server (us) and uses
our chosen sessionKey.

## What remains (exact RE anchors)

1. **Exact request/response XML shapes** — decompile `exe+0x1F9B50` (request builder)
   and `exe+0x1A50D00`/`+0x1A4E750` (response handlers) to pin the `<head>`/`<params>`/
   `<item>` nesting the parser requires; see `D:/dv_lobbyproto3.txt`.
2. **Zone session key exchange + packet encryption** — once the lobby hands out our
   sessionKey, the zone client encrypts packets with it; the cipher init is what
   `sessionKey` xrefs in `+0x1A4BDB0`/`+0x1A4B7D0` feed into (decompile + the
   `DktSessionId` reader `+0xB1110` and its caller `+0xCF050` for the zone login
   packet layout).
3. **Zone wire framing** — the stub logs raw frames; cross-check against a pcap of a
   real session to confirm the 16-byte header layout.

## How this plugs into DeathViewer

Once the stub gets the client into a zone, the existing forced-`requestPlayback` path
(or plain Main Menu → Duty Replay) plays the .dat natively — full visual fidelity — with
zero server dependency afterwards. The same stub could later serve the "watch inside a
live duty" case by mixing real server traffic with replay segments.
