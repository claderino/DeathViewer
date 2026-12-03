#!/usr/bin/env python3
"""
DeathViewer fake-server keepalive-only stub (Option B1).

Goal: let a real ffxiv_dx11.exe client reach a logged-in, in-zone state against a
LOCAL stub so the vanilla duty-replay (.dat) playback can run without a real login.
The replay playback itself is fully client-side (proven by RE: requestPlayback gates
are local data fields), so the zone server only needs to complete the handshake and
ACK keepalives - no gameplay responses.

Redirect the client WITHOUT patching (RE-verified): the game's bootstrap config
reader (ffxiv_dx11.exe+0xB9A60) honors these ffxiv.cfg keys:
    LobbyHost01 = 127.0.0.1
    LobbyPort01 = 55555
(put them in Documents/My Games/FINAL FANTASY XIV - A Realm Reborn/ffxiv.cfg, or pass
the same keys on the command line if supported by your launcher setup).

Status: skeleton with full packet logging. The lobby login response and the zone
session-key exchange formats are pinned to specific functions for the next RE pass:
  - session key setup/encrypt: ffxiv_dx11.exe+0x1A4BDB0, +0x1A4B7D0 ("sessionKey")
  - DktSessionId config: +0xB1110
  - lobby host/port config: +0xB9A60 ("LobbyHost01/01")
Until those are decoded, the stub logs every frame/opcode it receives so the exact
response bytes can be lifted from a real session capture (pcap-tools are in /c/RE).
"""
import argparse, socket, struct, threading, sys, time, datetime

def log(*a):
    print(f"[{datetime.datetime.now():%H:%M:%S}]", *a, flush=True)

class Conn:
    def __init__(self, sock, name):
        self.sock = sock
        self.name = name
        self.buf = b""
    def recv_some(self):
        try:
            d = self.sock.recv(65536)
        except OSError:
            return b""
        return d

def hexdump(b, maxn=64):
    return " ".join(f"{x:02x}" for x in b[:maxn]) + (" ..." if len(b) > maxn else "")

def lobby_session(c: Conn, zone_port: int, replay_path: str | None):
    log(f"[lobby] connection from {c.sock.getpeername()}")
    while True:
        d = c.recv_some()
        if not d:
            log("[lobby] closed"); return
        c.buf += d
        log(f"[lobby] +{len(d)}B (total {len(c.buf)}): {hexdump(c.buf)}")
        # TODO: parse lobby login packet (ticket), reply with zone assignment pointing
        # at our zone listener. Exact response format pinned to RE of the lobby handler.
        # For now: log and keep the connection open (keepalive-only stub).
        if len(c.buf) >= 16:
            # attempt: first 16 bytes as header, log fields
            magic, = struct.unpack_from("<I", c.buf, 0)
            log(f"[lobby] hdr u32[0]=0x{magic:08x}")
            c.buf = b""

def zone_session(c: Conn, replay_path: str | None):
    log(f"[zone] connection from {c.sock.getpeername()}")
    sent_replay = False
    last_keepalive = 0.0
    while True:
        d = c.recv_some()
        if not d:
            log("[zone] closed"); return
        c.buf += d
        now = time.time()
        # FFXIV zone wire packets: 16-byte header. Log and answer keepalives.
        while len(c.buf) >= 16:
            size, = struct.unpack_from("<I", c.buf, 0)
            if size < 16 or size > 65536:
                log(f"[zone] bad size {size}, raw: {hexdump(c.buf, 96)}")
                c.buf = c.buf[1:]  # resync
                continue
            if len(c.buf) < size:
                break
            pkt = c.buf[:size]
            c.buf = c.buf[size:]
            ptype, = struct.unpack_from("<H", pkt, 4)   # guess: type at +4
            log(f"[zone] pkt size={size} type=0x{ptype:04x}: {hexdump(pkt[16:], 48)}")
            # Keepalive: answer with a same-type zero-payload packet so the client's
            # KeepAliveZone logic stays satisfied (exact opcode confirmed from capture).
            ack = struct.pack("<IHHII", 16, ptype, 0, 0, 0, 0)
            try:
                c.sock.sendall(ack)
                last_keepalive = now
            except OSError:
                return
        # replay mode: once connected, stream the .dat's server->client segments as
        # if they were live zone packets (they are stored decrypted IPC in the file)
        if replay_path and not sent_replay:
            sent_replay = True
            stream_replay(c, replay_path)

def stream_replay(c: Conn, path: str):
    log(f"[zone] replay mode: streaming segments from {path}")
    try:
        data = open(path, "rb").read()
    except OSError as e:
        log(f"[zone] cannot open replay: {e}"); return
    if data[:11] != b"FFXIVREPLAY":
        log("[zone] not a replay file"); return
    off = 0x36C
    n = 0
    while off + 12 <= len(data):
        op, ln, ms, oid = struct.unpack_from("<HHII", data, off)
        if ln < 4 or off + 12 + ln > len(data):
            break
        payload = data[off + 12: off + 12 + ln]
        # wrap as a zone wire packet: 16-byte header + IPC
        hdr = struct.pack("<IHHII", 16 + ln, op, 0, ms & 0xFFFFFFFF, oid, 0)
        try:
            c.sock.sendall(hdr + payload)
        except OSError:
            return
        n += 1
        off += 12 + ln
        time.sleep(0.001)
    log(f"[zone] streamed {n} replay segments")

def serve(host: str, port: int, name: str, handler):
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    s.bind((host, port))
    s.listen(4)
    log(f"[{name}] listening on {host}:{port}")
    while True:
        sock, _ = s.accept()
        threading.Thread(target=handler, args=(Conn(sock, name),), daemon=True).start()

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--lobby-port", type=int, default=55555)
    ap.add_argument("--zone-port", type=int, default=55556)
    ap.add_argument("--replay", default=None, help="optional .dat whose segments are streamed to the zone client")
    a = ap.parse_args()
    log("DeathViewer fake-server stub (keepalive-only). Redirect the client with "
        "LobbyHost01=%s LobbyPort01=%d in ffxiv.cfg" % (a.host, a.lobby_port))
    threading.Thread(target=serve, args=(a.host, a.lobby_port, "lobby",
        lambda c: lobby_session(c, a.zone_port, a.replay)), daemon=True).start()
    serve(a.host, a.zone_port, "zone",
        lambda c: zone_session(c, a.replay))

if __name__ == "__main__":
    main()
