using System.Net;
using System.Net.Sockets;

namespace DeathViewer.Game;

/// <summary>
/// In-plugin fake lobby+zone server (Option B1: offline replay, no real login).
/// The duty-replay playback itself is fully client-side (RE-proven), so the zone
/// side only has to complete the handshake and ACK keepalives. Lobby/zone listeners
/// log every frame to the Dalamud log; a .dat can be streamed as live zone packets.
///
/// The client is redirected WITHOUT patching: the game's bootstrap config reader
/// (ffxiv_dx11.exe+0xB9A60) honors LobbyHost01/LobbyPort01 in ffxiv.cfg. For the
/// offline client we generate a separate -userpath dir with such an ffxiv.cfg so
/// the main client's real login config is untouched.
/// </summary>
public sealed class FakeServer : IDisposable {
    private CancellationTokenSource? cts;
    private TcpListener? lobbyListener;
    private TcpListener? zoneListener;
    private Task? lobbyTask;
    private Task? zoneTask;

    public int LobbyPort { get; private set; } = 55555;
    public int ZonePort { get; private set; } = 55556;
    public bool IsRunning => cts is { IsCancellationRequested: false };
    public string? ReplayPath { get; set; }

    public bool Start(int lobbyPort = 55555, int zonePort = 55556) {
        if (IsRunning)
            return true;
        try {
            LobbyPort = lobbyPort;
            ZonePort = zonePort;
            cts = new CancellationTokenSource();
            lobbyListener = new TcpListener(IPAddress.Loopback, lobbyPort);
            zoneListener = new TcpListener(IPAddress.Loopback, zonePort);
            lobbyListener.Start();
            zoneListener.Start();
            lobbyTask = AcceptLoop(lobbyListener, LobbySession, cts.Token);
            zoneTask = AcceptLoop(zoneListener, ZoneSession, cts.Token);
            DvLog.Info($"fake server: listening lobby=127.0.0.1:{lobbyPort} zone=127.0.0.1:{zonePort}");
            return true;
        } catch (Exception e) {
            DvLog.Error(e, "fake server start failed");
            Stop();
            return false;
        }
    }

    public void Stop() {
        try { cts?.Cancel(); } catch { }
        try { lobbyListener?.Stop(); } catch { }
        try { zoneListener?.Stop(); } catch { }
        cts?.Dispose();
        cts = null;
        lobbyListener = null;
        zoneListener = null;
        DvLog.Info("fake server: stopped");
    }

    private static async Task AcceptLoop(TcpListener listener, Func<TcpClient, CancellationToken, Task> handler, CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            TcpClient client;
            try {
                client = await listener.AcceptTcpClientAsync(ct);
            } catch {
                return;
            }
            _ = Task.Run(() => handler(client, ct), ct);
        }
    }

    // The lobby connection is plain HTTP/1.1 over raw TCP (the game uses WinHTTP:
    // WinHttpConnect/WinHttpOpenRequest/WinHttpSendRequest at exe+0x1CFACF0 with headers
    // "User-Agent:FF14 CLIENT\r\nContent-Type:text/xml\n\rContent-Length:%d").
    // The body is "//**sqexNNNN" + an XML document; responses are the same shape and are
    // parsed into a flat tag->value map (lookup fn exe+0x1C62330). The login handler
    // (exe+0x1A4BDB0, request type 1) reads return_code/return_status/sessionKey/lastaccess;
    // the zone-assignment handler (exe+0x1A4CE70) reads zoneId/ticketId.
    // RE evidence: D:/dv_lobbyproto*.txt, docs/fake-server-stub.md.
    private string sessionKeyHex = NewSessionKey();

    private static string NewSessionKey() {
        var b = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(b);
        return Convert.ToHexString(b);
    }

    private string BuildLobbyResponse(string cmd, string requestXml) {
        // The response XML is parsed into a tag->value map (lookup fn exe+0x1C62330) and
        // handlers navigate head/params/item (schema strings at 0x241ba70-0x241c260).
        // Lobby commands seen in sendCmd (exe+0x1A4EDB0): session/get_init (login, reads
        // sessionKey+lastaccess via handler exe+0x1A4BDB0), session/set_fin, view/get_init,
        // information/get_headline_all, userdata/get_history, plus world-list (zoneId/
        // ticketId, handler exe+0x1A4CE70) and character-info commands. One superset
        // response covers all of them; the client logs tell us if a key is still missing.
        var xml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<response><head>" +
            "<return_code>OK</return_code><return_status>OK</return_status>" +
            "</head><params>" +
            "<item>" +
            "<gamesession>DeathViewer</gamesession>" +
            "<sessionid>DeathViewer</sessionid>" +
            "<characterid>1</characterid><characterId>1</characterId>" +
            $"<sessionKey>{sessionKeyHex}</sessionKey>" +
            "<lastaccess>0</lastaccess>" +
            "<ticketId>DeathViewer</ticketId>" +
            "<lsb_id>1</lsb_id>" +
            "<zoneId>1</zoneId><zoneid>1</zoneid>" +
            "<world>1</world><worldid>1</worldid><worldId>1</worldId>" +
            "<name>DeathViewer</name>" +
            "</item>" +
            "<item><id>1</id><worldId>1</worldId><name>DeathViewer</name><zoneId>1</zoneId><status>1</status></item>" +
            "<item><characterid>1</characterid><characterId>1</characterId><name>DeathViewer</name><world>1</world><worldId>1</worldId><zoneId>1</zoneId></item>" +
            "</params></response>";
        return cmd + xml;
    }

    private async Task LobbySession(TcpClient client, CancellationToken ct) {
        using (client) {
            DvLog.Info($"[fake-lobby] connection from {client.Client.RemoteEndPoint}");
            var stream = client.GetStream();
            var buf = new List<byte>(65536);
            var tmp = new byte[65536];
            try {
                while (!ct.IsCancellationRequested) {
                    int headerEnd;
                    while ((headerEnd = IndexOf(buf, "\r\n\r\n")) < 0) {
                        var n = await stream.ReadAsync(tmp, ct);
                        if (n <= 0) return;
                        buf.AddRange(tmp.AsSpan(0, n));
                        if (buf.Count > 1 << 20) return;
                    }
                    var headerText = System.Text.Encoding.ASCII.GetString(buf.ToArray(), 0, headerEnd);
                    var lines = headerText.Split("\r\n");
                    var requestLine = lines.Length > 0 ? lines[0] : "";
                    var contentLength = 0;
                    var expectsContinue = false;
                    foreach (var line in lines) {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            int.TryParse(line.Substring(15).Trim(), out contentLength);
                        if (line.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase) &&
                            line.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
                            expectsContinue = true;
                    }
                    // WinHTTP may wait for 100-continue before sending the body - answer it
                    // or the request stalls forever.
                    if (expectsContinue)
                        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"), ct);
                    var bodyStart = headerEnd + 4;
                    while (buf.Count < bodyStart + contentLength) {
                        var n = await stream.ReadAsync(tmp, ct);
                        if (n <= 0) break;
                        buf.AddRange(tmp.AsSpan(0, n));
                    }
                    var body = System.Text.Encoding.UTF8.GetString(buf.ToArray(), bodyStart, Math.Min(contentLength, buf.Count - bodyStart));
                    buf.RemoveRange(0, bodyStart + contentLength);

                    // body = "//**sqexNNNN" + xml
                    var cmd = "";
                    var xml = body;
                    if (body.StartsWith("//**") && body.Length > 10) {
                        cmd = body.Substring(0, 10); // "//**sqexNNNN"
                        xml = body.Substring(10);
                    }
                    var debug = Plugin.Instance?.Config.DebugLogging == true;
                    DvLog.Info($"[fake-lobby] {requestLine} body[{body.Length}B] cmd={cmd} xml={(debug ? xml : Trunc(xml, 600))}");

                    var respBody = System.Text.Encoding.UTF8.GetBytes(BuildLobbyResponse(cmd, xml));
                    var respHead = System.Text.Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/xml\r\nContent-Length: {respBody.Length}\r\nConnection: keep-alive\r\n\r\n");
                    await stream.WriteAsync(respHead, ct);
                    await stream.WriteAsync(respBody, ct);
                    DvLog.Info($"[fake-lobby] replied 200 ({respBody.Length}B body) cmd={cmd} sessionKey={sessionKeyHex.Substring(0, 8)}…");
                }
            } catch (Exception e) {
                DvLog.Warn($"[fake-lobby] session ended: {e.Message}");
            }
            DvLog.Info("[fake-lobby] closed");
        }
    }

    private static int IndexOf(List<byte> buf, string pattern) {
        var p = System.Text.Encoding.ASCII.GetBytes(pattern);
        for (var i = 0; i + p.Length <= buf.Count; i++) {
            var ok = true;
            for (var j = 0; j < p.Length; j++)
                if (buf[i + j] != p[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";

    private async Task ZoneSession(TcpClient client, CancellationToken ct) {
        using (client) {
            DvLog.Info($"[fake-zone] connection from {client.Client.RemoteEndPoint}");
            var stream = client.GetStream();
            var buf = new List<byte>(65536);
            var tmp = new byte[65536];
            try {
                while (!ct.IsCancellationRequested) {
                    var n = await stream.ReadAsync(tmp, ct);
                    if (n <= 0)
                        break;
                    buf.AddRange(tmp.AsSpan(0, n));
                    // frames: 16-byte header, u32 size at +0
                    while (buf.Count >= 16) {
                        var size = BitConverter.ToUInt32(buf.ToArray(), 0);
                        if (size < 16 || size > 65536) {
                            DvLog.Warn($"[fake-zone] bad frame size {size}: {Convert.ToHexString(buf.ToArray().AsSpan(0, Math.Min(buf.Count, 96)))}");
                            buf.RemoveAt(0); // resync
                            continue;
                        }
                        if (buf.Count < size)
                            break;
                        var pkt = buf.GetRange(0, (int)size).ToArray();
                        buf.RemoveRange(0, (int)size);
                        var ptype = BitConverter.ToUInt16(pkt, 4);
                        DvLog.Info($"[fake-zone] pkt size={size} type=0x{ptype:X4}: {Convert.ToHexString(pkt.AsSpan(16, Math.Min(pkt.Length - 16, 48)))}");
                        // keepalive-only: ACK with a same-type empty packet
                        var ack = new byte[16];
                        BitConverter.GetBytes((ushort)16).CopyTo(ack, 0);
                        BitConverter.GetBytes(ptype).CopyTo(ack, 4);
                        await stream.WriteAsync(ack, ct);
                    }
                    // stream the replay's server->client segments once connected
                    if (ReplayPath != null) {
                        var rp = ReplayPath;
                        ReplayPath = null;
                        await StreamReplay(stream, rp, ct);
                    }
                }
            } catch (Exception e) {
                DvLog.Warn($"[fake-zone] session ended: {e.Message}");
            }
            DvLog.Info("[fake-zone] closed");
        }
    }

    private static async Task StreamReplay(NetworkStream stream, string path, CancellationToken ct) {
        try {
            foreach (var (op, ms, oid, payload) in DatReplay.ReadSegments(path)) {
                if (ct.IsCancellationRequested)
                    return;
                var frame = new byte[16 + payload.Length];
                BitConverter.GetBytes((uint)frame.Length).CopyTo(frame, 0);
                BitConverter.GetBytes(op).CopyTo(frame, 4);
                BitConverter.GetBytes(ms).CopyTo(frame, 8);
                BitConverter.GetBytes(oid).CopyTo(frame, 12);
                payload.CopyTo(frame, 16);
                await stream.WriteAsync(frame, ct);
            }
            DvLog.Info($"[fake-zone] streamed replay {Path.GetFileName(path)}");
        } catch (Exception e) {
            DvLog.Warn($"[fake-zone] replay stream failed: {e.Message}");
        }
    }

    /// <summary>
    /// Launches a second game client pointed at this fake server: writes a minimal
    /// ffxiv.cfg with LobbyHost01/LobbyPort01 into a fresh -userpath dir and starts
    /// ffxiv_dx11.exe with that userpath plus the current session args forwarded.
    /// </summary>
    public bool LaunchOfflineClient(string? replayPath = null) {
        try {
            var exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exe) || !exe.EndsWith("ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase)) {
                DvLog.Warn("offline client: cannot locate ffxiv_dx11.exe");
                return false;
            }
            if (!IsRunning && !Start())
                return false;
            ReplayPath = replayPath;

            var userDir = Path.Combine(Path.GetTempPath(), "DeathViewerOffline");
            Directory.CreateDirectory(userDir);
            // -userpath is a boot arg: it makes the game read its config from this dir.
            // Point the lobby at our stub and skip the bootup version check there.
            File.WriteAllText(Path.Combine(userDir, "ffxiv.cfg"),
                $"LobbyHost01 = 127.0.0.1\nLobbyPort01 = {LobbyPort}\nSkipBootupVercheck = 1\n");

            // Stage the chosen replay into the OFFLINE client's own replay folder
            // (<userpath>/replay/FFXIV_<cid>_000.dat) so its Duty Replay menu lists it.
            if (replayPath != null && File.Exists(replayPath)) {
                try {
                    var cid = Service.PlayerState.ContentId;
                    var rdir = Path.Combine(userDir, "replay");
                    Directory.CreateDirectory(rdir);
                    var slot = Path.Combine(rdir, $"FFXIV_{cid:X16}_000.dat");
                    File.Copy(replayPath, slot, overwrite: true);
                    DvLog.Info($"offline client: staged {Path.GetFileName(replayPath)} as {slot}");
                } catch (Exception e) {
                    DvLog.Warn($"offline client: could not stage replay into userpath: {e.Message}");
                }
            }

            // Forward the current session args, but DROP any existing -userpath: the game is
            // normally already launched with -userpath=<Documents dir> (updater cmdline,
            // dv_survey_ffxivupdater64_exe.txt), and if both are present the first one wins -
            // our appended -userpath would be ignored and the offline client would read the
            // REAL config and go to the real lobby (no [fake-lobby] connections - the exact
            // iteration-2 symptom).
            var forwarded = new List<string>();
            var rawArgs = Environment.GetCommandLineArgs().Skip(1).ToList();
            for (var i = 0; i < rawArgs.Count; i++) {
                var a = rawArgs[i];
                if (a.StartsWith("-userpath=", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (a.Equals("-userpath", StringComparison.OrdinalIgnoreCase) && i + 1 < rawArgs.Count) {
                    i++; // skip the value token too
                    continue;
                }
                // The launcher passes the session ticket as a raw '//**sqexNNNN...**//' arg;
                // forwarding it to the boot stub crashed it (0xC0000005, iteration-3 log).
                // The fake lobby doesn't validate tickets, so drop it and pass a dummy.
                if (a.StartsWith("//**", StringComparison.Ordinal))
                    continue;
                forwarded.Add(a.Contains(' ') ? $"\"{a}\"" : a);
            }
            var args = string.Join(" ", forwarded);
            // Launch through ffxivboot (the game exe alone hits the boot check); boot
            // understands -userpath and execs the game with the forwarded session args.
            var gameDir = Path.GetDirectoryName(exe)!;
            // The 64-bit game must be launched via the 64-bit boot stub (ffxivboot.exe is
            // 32-bit, machine 0x14C; ffxivboot64.exe is 0x8664 - verified in pe_all.txt).
            // Direct ffxiv_dx11.exe hits the boot check ("launch using ffxivboot.exe").
            var bootDir = Path.GetFullPath(Path.Combine(gameDir, "..", "boot"));
            var boot64 = Path.Combine(bootDir, "ffxivboot64.exe");
            var boot32 = Path.Combine(bootDir, "ffxivboot.exe");
            var launchExe = File.Exists(boot64) ? boot64 : File.Exists(boot32) ? boot32 : exe;
            var finalArgs = $"{args} -userpath=\"{userDir}\" \"//**sqex0003DeathViewerOfflineTicket**//\"".Trim();
            var psi = new System.Diagnostics.ProcessStartInfo(launchExe, finalArgs) {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(launchExe),
            };
            var proc = System.Diagnostics.Process.Start(psi);
            DvLog.Info($"offline client launched via {launchExe} args='{finalArgs}' (userpath={userDir}, lobby=127.0.0.1:{LobbyPort}, replay={(replayPath == null ? "none" : Path.GetFileName(replayPath))})");
            Service.ChatGui.Print($"[DeathViewer] Offline client launched via {Path.GetFileName(launchExe)} (pid {proc?.Id.ToString() ?? "?"}) - watch for [fake-lobby] requests in the log.");
            // verify the boot stub didn't die instantly (e.g. bad args / missing dll)
            _ = Task.Run(async () => {
                try {
                    await Task.Delay(5000);
                    if (proc is { HasExited: true })
                        DvLog.Warn($"offline client process {proc.Id} exited immediately, code={proc.ExitCode} - boot stub rejected the args");
                    else
                        DvLog.Info($"offline client process {proc?.Id} still running after 5s");
                } catch { }
            });
            return true;
        } catch (Exception e) {
            DvLog.Error(e, "offline client launch failed");
            return false;
        }
    }

    public void Dispose() => Stop();
}
