using System.Diagnostics;
using System.IO.Compression;

namespace DeathViewer.Capture;

public static class FfmpegLocator {
    private const string DownloadUrl =
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    /// <summary>Returns a usable ffmpeg executable path, or null.</summary>
    public static string? Find(string configured) {
        if (!string.IsNullOrWhiteSpace(configured)) {
            if (File.Exists(configured))
                return configured;
            Service.PluginLog.Warning($"DeathViewer: configured ffmpeg path does not exist: {configured}");
        }

        if (IsUsable("ffmpeg"))
            return "ffmpeg";

        var candidates = new List<string> {
            @"C:\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\obs-studio\bin\64bit\ffmpeg.exe",
            @"C:\Program Files (x86)\obs-studio\bin\32bit\ffmpeg.exe",
        };
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData)) {
            // winget-installed ffmpeg (Gyan.FFmpeg / BtbN.FFmpeg)
            var winget = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(winget)) {
                foreach (var dir in Directory.GetDirectories(winget, "*ffmpeg*", SearchOption.TopDirectoryOnly)) {
                    try {
                        foreach (var exe in Directory.GetFiles(dir, "ffmpeg.exe", SearchOption.AllDirectories))
                            candidates.Add(exe);
                    } catch {
                        // ignore
                    }
                }
            }
        }

        foreach (var c in candidates) {
            if (File.Exists(c) && IsUsable(c))
                return c;
        }

        return null;
    }

    private static bool IsUsable(string path) {
        try {
            var psi = new ProcessStartInfo {
                FileName = path,
                Arguments = "-version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null)
                return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0;
        } catch {
            return false;
        }
    }

    /// <summary>Downloads a static ffmpeg build into <paramref name="dir"/> and returns the exe path.</summary>
    public static async Task<string?> DownloadAsync(string dir, CancellationToken ct = default) {
        try {
            Directory.CreateDirectory(dir);
            var zipPath = Path.Combine(dir, "ffmpeg.zip");
            Service.PluginLog.Information("DeathViewer: downloading ffmpeg (this can take a moment)...");
            using (var http = new HttpClient())
            using (var resp = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using (var fs = File.Create(zipPath))
                    await resp.Content.CopyToAsync(fs, ct);
            }

            var extractDir = Path.Combine(dir, "extract");
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
            File.Delete(zipPath);
            var exe = Directory.GetFiles(extractDir, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (exe == null)
                return null;
            var dest = Path.Combine(dir, "ffmpeg.exe");
            File.Copy(exe, dest, overwrite: true);
            return dest;
        } catch (Exception e) {
            Service.PluginLog.Error(e, "DeathViewer: ffmpeg download failed");
            return null;
        }
    }
}
