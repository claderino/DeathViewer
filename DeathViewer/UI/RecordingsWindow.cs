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
        ImGui.TextWrapped("Share a death video with your party by sending them the mp4. " +
                            "For another player's point of view, use ARealmRecorded: they record their own view, " +
                            "share the .dat file, and drop it into the ARR replay folder below.");
        ImGui.TextDisabled($"ARR replay folder: {ArrReplayFolder ?? "(ARealmRecorded not detected)"}");
        if (ImGui.Button("Open ARR replay folder"))
            OpenArrFolder();
    }
}
