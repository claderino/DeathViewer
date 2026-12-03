using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace DeathViewer.UI;

public class RecordingsWindow : Window {
    private readonly Plugin plugin;

    public RecordingsWindow(Plugin plugin) : base("DeathViewer Recordings###deathviewerRecordings") {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints {
            MinimumSize = new Vector2(520, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public static string? ArrReplayFolder {
        get {
            try {
                unsafe {
                    var fw = Framework.Instance();
                    if (fw == null)
                        return null;
                    return Path.Combine(fw->UserPathString, "replay");
                }
            } catch {
                return null;
            }
        }
    }

    public static void OpenArrFolder() {
        var path = ArrReplayFolder;
        if (path == null) {
            Service.ChatGui.PrintError("[DeathViewer] Could not determine the ARealmRecorded replay folder.");
            return;
        }
        DeathNotifier.OpenFolder(path);
    }

    public override void Draw() {
        var dir = plugin.Config.OutputDirectory;
        ImGui.Text($"Recordings folder: {dir}");
        ImGui.SameLine();
        if (ImGui.Button("Open folder"))
            DeathNotifier.OpenFolder(dir);
        ImGui.Separator();

        if (!Directory.Exists(dir)) {
            ImGui.TextDisabled("No recordings yet.");
            return;
        }

        var files = Directory.GetFiles(dir, "*.mp4").OrderByDescending(f => File.GetLastWriteTime(f)).ToArray();
        if (files.Length == 0) {
            ImGui.TextDisabled("No recordings yet.");
            return;
        }

        if (ImGui.BeginTable("recs", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY)) {
            ImGui.TableSetupColumn("File", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthFixed, 90);
            ImGui.TableSetupColumn("When", ImGuiTableColumnFlags.WidthFixed, 150);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 140);
            ImGui.TableHeadersRow();
            foreach (var f in files) {
                var fi = new FileInfo(f);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.Text(Path.GetFileName(f));
                ImGui.TableNextColumn();
                ImGui.Text($"{fi.Length / 1024.0 / 1024.0:N1} MB");
                ImGui.TableNextColumn();
                ImGui.Text(fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
                ImGui.TableNextColumn();
                if (ImGui.Button($"Open##{f}"))
                    Process.Start(new ProcessStartInfo { FileName = f, UseShellExecute = true });
                ImGui.SameLine();
                if (ImGui.Button($"Delete##{f}")) {
                    File.Delete(f);
                    var sidecar = Path.ChangeExtension(f, ".death.json");
                    if (File.Exists(sidecar))
                        File.Delete(sidecar);
                }
            }

            ImGui.EndTable();
        }

        ImGui.Separator();
        DrawDatSection(dir);


        ImGui.Separator();
        ImGui.TextWrapped("Share a death video with your party by sending them the mp4. " +
                            "The .dat packet replays can be played back in ARealmRecorded — use the party camera panel " +
                            "(DeathViewer party window) during playback to focus any party member.");
        ImGui.TextDisabled($"ARR replay folder: {ArrReplayFolder ?? "(ARealmRecorded not detected)"}");
        if (ImGui.Button("Open ARR replay folder"))
            OpenArrFolder();
    }

    private string datFilter = "";

    private void DrawDatSection(string dir) {
        ImGui.Text("Packet replays (.dat):");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(180);
        ImGui.InputTextWithHint("##datfilter", "filter…", ref datFilter, 64);
        string[] dats;
        try {
            dats = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.dat").OrderByDescending(File.GetLastWriteTime).ToArray() : [];
        } catch {
            dats = [];
        }
        if (!string.IsNullOrWhiteSpace(datFilter))
            dats = dats.Where(f => Path.GetFileName(f).Contains(datFilter, StringComparison.OrdinalIgnoreCase)).ToArray();

        if (dats.Length == 0) {
            ImGui.TextDisabled("None yet - they appear here after a duty ends.");
            return;
        }

        // full scrollable list (no 20-item cap) so any older .dat can be replayed
        ImGui.BeginChild("##datlist", new System.Numerics.Vector2(0, Math.Min(320, 24 * Math.Min(dats.Length, 12) + 8)), true);
        foreach (var f in dats) {
            ImGui.Text(Path.GetFileName(f));
            ImGui.SameLine();
            if (ImGui.Button($"▶ Play##{f}"))
                plugin.ReplayPlayer.Play(f);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Play natively in this client (works from the overworld/inn)");
            ImGui.SameLine();
            if (ImGui.Button($"👁 View##{f}"))
                plugin.DatViewerWindow.Open(f);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Open the lightweight in-plugin .dat viewer (top-down replay, no login/zone change needed)");
            ImGui.SameLine();
            if (ImGui.Button($"📋 Copy to ARR##{f}")) {
                var target = ArrReplayFolder;
                if (target == null) {
                    Service.ChatGui.PrintError("[DeathViewer] ARealmRecorded replay folder unknown.");
                } else {
                    Directory.CreateDirectory(target);
                    File.Copy(f, Path.Combine(target, Path.GetFileName(f)), overwrite: true);
                    Service.ChatGui.Print($"[DeathViewer] Copied to ARR replay folder. Open ARealmRecorded and load it, then use /dv party to focus players.");
                }
            }
        }
        ImGui.EndChild();

        // the game's own replay folder too (recordings made by the game / ARealmRecorded)
        var gameDir = Game.ArrRecorder.ReplayFolder;
        if (Directory.Exists(gameDir)) {
            string[] gameDats;
            try {
                gameDats = Directory.GetFiles(gameDir, "FFXIV_*.dat")
                    .Where(f => !f.EndsWith(".DeathViewerBak"))
                    .OrderByDescending(File.GetLastWriteTime).ToArray();
            } catch {
                gameDats = [];
            }
            if (gameDats.Length > 0 && ImGui.CollapsingHeader($"Game replay folder ({gameDats.Length})##gamedats")) {
                foreach (var f in gameDats.Take(50)) {
                    ImGui.Text(Path.GetFileName(f));
                    ImGui.SameLine();
                    if (ImGui.Button($"▶ Play##{f}"))
                        plugin.ReplayPlayer.Play(f);
                    ImGui.SameLine();
                    if (ImGui.Button($"👁 View##{f}"))
                        plugin.DatViewerWindow.Open(f);
                }
            }
        }
    }
}
