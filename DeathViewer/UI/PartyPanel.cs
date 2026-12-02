using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace DeathViewer.UI;

/// <summary>
/// Clickable party list that swings the camera to any party member:
/// left-click a name (or the camera button) to enter idle cam on them, the gpose
/// button drops into gpose where you can click any character in the viewport.
/// Works live and during ARealmRecorded playback of a DeathViewer-recorded .dat
/// (all party members are in the packet log; ARR blocks gpose packets during playback).
/// </summary>
public class PartyPanel : Window {
    private readonly Plugin plugin;

    public PartyPanel(Plugin plugin) : base("DeathViewer Party Camera###deathviewerParty") {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints {
            MinimumSize = new Vector2(260, 120),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public override void Draw() {
        ImGui.TextDisabled("Click a player to focus the camera (idle cam).");
        ImGui.SameLine();
        if (ImGui.Button("GPose"))
            EnterGpose();
        ImGui.Separator();

        var party = Service.PartyList;
        if (party.Length == 0) {
            DrawMember(Service.ObjectTable.LocalPlayer?.Name.TextValue ?? "You",
                Service.ObjectTable.LocalPlayer?.EntityId ?? 0xE0000000);
            return;
        }

        for (var i = 0; i < party.Length; i++) {
            var member = party[i];
            if (member == null)
                continue;
            DrawMember(member.Name.TextValue, member.EntityId);
        }
    }

    private static void DrawMember(string name, uint entityId) {
        ImGui.PushID((int)entityId);
        if (ImGui.Button("🎥##cam", new Vector2(28, 0)))
            FocusCamera(entityId);
        ImGui.SameLine();
        if (ImGui.Selectable(name, false, ImGuiSelectableFlags.None, new Vector2(0, 0)))
            FocusCamera(entityId);
        ImGui.PopID();
    }

    private static unsafe void FocusCamera(uint entityId) {
        var fw = Framework.Instance();
        if (fw == null)
            return;
        var ui = fw->GetUIModule();
        if (ui == null)
            return;
        var obj = Service.ObjectTable.SearchById(entityId);
        if (obj != null)
            Service.TargetManager.FocusTarget = obj;
        ui->EnterIdleCam(0, entityId);
    }

    private static unsafe void EnterGpose() {
        var fw = Framework.Instance();
        if (fw == null)
            return;
        var ui = fw->GetUIModule();
        if (ui != null)
            ui->EnterGPose();
    }
}
