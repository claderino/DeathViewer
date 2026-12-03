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

    private async Task LobbySession(TcpClient client, CancellationToken ct) {
        using (client) {
            DvLog.Info($"[fake-lobby] connection from {client.Client.RemoteEndPoint}");
            var buf = new byte[65536];
            try {
                while (!ct.IsCancellationRequested) {
                    var n = await client.GetStream().ReadAsync(buf, ct);
                    if (n <= 0)
                        break;
                    DvLog.Info($"[fake-lobby] +{n}B: {Convert.ToHexString(buf.AsSpan(0, Math.Min(n, 96)))}");
                    // TODO(next RE pass): parse the lobby login packet (ticket) and reply with
                    // a zone assignment pointing at 127.0.0.1:ZonePort. Anchors: config reader
                    // ffxiv_dx11.exe+0xB9A60 (LobbyHost01/LobbyPort01), sessionKey fns +0x1A4BDB0/+0x1A4B7D0.
                }
            } catch (Exception e) {
                DvLog.Warn($"[fake-lobby] session ended: {e.Message}");
            }
            DvLog.Info("[fake-lobby] closed");
        }
    }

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

            var args = string.Join(" ", Environment.GetCommandLineArgs().Skip(1)
                .Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
            // Launch through ffxivboot (the game exe alone hits the boot check); boot
            // understands -userpath and execs the game with the forwarded session args.
            var gameDir = Path.GetDirectoryName(exe)!;
            var bootExe = Path.GetFullPath(Path.Combine(gameDir, "..", "boot", "ffxivboot.exe"));
            var launchExe = File.Exists(bootExe) ? bootExe : exe;
            var psi = new System.Diagnostics.ProcessStartInfo(launchExe, $"{args} -userpath=\"{userDir}\"".Trim()) {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(launchExe),
            };
            System.Diagnostics.Process.Start(psi);
            DvLog.Info($"offline client launched via {launchExe} (userpath={userDir}, lobby=127.0.0.1:{LobbyPort}, replay={(replayPath == null ? "none" : Path.GetFileName(replayPath))})");
            return true;
        } catch (Exception e) {
            DvLog.Error(e, "offline client launch failed");
            return false;
        }
    }

    public void Dispose() => Stop();
}
