using System.Text.RegularExpressions;

using Dalamud.Plugin.Services;

using Lumina;
using Lumina.Data.Files;
using Lumina.Excel.Sheets;

namespace DeathViewer.Game.Engine;

/// <summary>
/// In-plugin <see cref="IAssetSource"/> backed by Dalamud's DataManager (the live game's
/// sqpack through Lumina). Loads .mdl via <see cref="MdlParser"/> and resolves each mesh's
/// diffuse texture through the material (.mtrl) referenced by the model.
/// </summary>
public sealed class PluginAssetSource : IAssetSource {
    private readonly IDataManager dm;

    public PluginAssetSource(IDataManager dm) {
        this.dm = dm;
    }

    private Lumina.GameData Gd => dm.GameData;

    private static T V<T>(T? x) where T : struct => x.GetValueOrDefault();

    public Mesh[]? LoadMdl(string path) {
        try {
            var fr = Gd.GetFile(path);
            if (fr == null) return null;
            var model = MdlParser.Parse(fr.Data);
            if (model == null) return null;
            var dir = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
            for (var i = 0; i < model.Meshes.Length; i++) {
                var mat = model.MaterialNames[i];
                if (string.IsNullOrEmpty(mat)) continue;
                var tex = FindDiffuseTex(dir, mat);
                if (tex != null) model.Meshes[i].TexturePath = tex;
            }
            return model.Meshes;
        } catch (Exception e) {
            DvLog.Warn($"LoadMdl {path}: {e.Message}");
            return null;
        }
    }

    private string? FindDiffuseTex(string modelDir, string matName) {
        var name = matName.TrimStart('/');
        var candidates = new[] {
            $"{modelDir}/../material/v0001/{name}",
            $"{modelDir}/{name}",
            name,
        };
        foreach (var mc in candidates) {
            var parts = mc.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            for (var i = 1; i < parts.Count; i++)
                if (parts[i] == "..") { parts.RemoveAt(i); parts.RemoveAt(i - 1); i -= 2; }
            var mtrlPath = string.Join('/', parts);
            try {
                if (!Gd.FileExists(mtrlPath)) continue;
                var mtrl = Gd.GetFile(mtrlPath);
                if (mtrl == null) continue;
                var strs = Regex.Matches(System.Text.Encoding.ASCII.GetString(mtrl.Data), "[ -~]{6,}")
                    .Select(m => m.Value)
                    .Where(s => s.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                    .Distinct().ToList();
                return strs.FirstOrDefault(s => s.Contains("_d.tex")) ?? strs.FirstOrDefault();
            } catch { }
        }
        return null;
    }

    public byte[]? GetRaw(string path) {
        try { return Gd.GetFile(path)?.Data; } catch { return null; }
    }

    public SwTexture? LoadTex(string path) {
        try {
            var tex = Gd.GetFile<TexFile>(path);
            if (tex == null) return null;
            var w = (int)tex.Header.Width; var h = (int)tex.Header.Height;
            var src = tex.ImageData; // Lumina decodes to B8G8R8A8 (BCnEncoder ships with Dalamud)
            if (src.Length < w * h * 4) return null;
            var rgba = new byte[w * h * 4];
            for (var i = 0; i < w * h; i++) {
                rgba[i * 4] = src[i * 4 + 2];
                rgba[i * 4 + 1] = src[i * 4 + 1];
                rgba[i * 4 + 2] = src[i * 4];
                rgba[i * 4 + 3] = src[i * 4 + 3];
            }
            return new SwTexture(w, h, rgba);
        } catch (Exception e) {
            DvLog.Warn($"LoadTex {path}: {e.Message}");
            return null;
        }
    }

    public (SwTexture?, float, float, float) LoadMapImage(uint mapRowId, string territoryBg, string mapId) {
        float sf = 100f, offX = 0, offY = 0;
        try {
            var map = V(dm.GetExcelSheet<Map>()!.GetRowOrDefault(mapRowId));
            sf = map.SizeFactor; offX = map.OffsetX; offY = map.OffsetY;
            if (string.IsNullOrEmpty(mapId)) mapId = map.Id.ToString() ?? "";
        } catch (Exception e) {
            DvLog.Warn($"LoadMapImage row {mapRowId}: {e.Message}");
        }

        var cands = new List<string>();
        var parts = mapId.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2) {
            var p0 = parts[0]; var p1 = parts[1];
            cands.Add($"ui/map/{p0}/{p1}/{p0}{p1}m_m.tex");
            cands.Add($"ui/map/{p0}/{p1}/{p0}{p1}m_s.tex");
            cands.Add($"ui/map/{p0}/{p0}{p1}m_m.tex");
        }
        foreach (var c in cands) {
            try {
                if (!Gd.FileExists(c)) continue;
                var t = LoadTex(c);
                if (t != null) return (t, sf, offX, offY);
            } catch { }
        }
        return (null, sf, offX, offY);
    }

    public string? ResolveModelPath(DatActor a) {
        try {
            if (a.IsPlayer) {
                var ids = new[] { (a.Tribe << 8) | (a.Sex + 1), (a.Tribe << 8) | a.Sex, 0x0101 };
                foreach (var id in ids) {
                    foreach (var suffix in new[] { "_top", "" }) {
                        var p = $"chara/human/c{id:X4}/obj/body/b0001/model/c{id:X4}b0001{suffix}.mdl";
                        if (Gd.FileExists(p)) return p;
                    }
                }
                return "chara/human/c0101/obj/body/b0001/model/c0101b0001_top.mdl";
            }
            uint mcRow = a.ModelCharaRow;
            if (mcRow == 0 && a.BaseId != 0)
                mcRow = V(dm.GetExcelSheet<BNpcBase>()!.GetRowOrDefault(a.BaseId)).ModelChara.RowId;
            if (mcRow != 0) {
                var mc = V(dm.GetExcelSheet<ModelChara>()!.GetRowOrDefault(mcRow));
                var t = mc.GetType();
                var type = Convert.ToUInt32(t.GetProperty("Type")!.GetValue(mc));
                var model = Convert.ToUInt32(t.GetProperty("Model")!.GetValue(mc));
                var kind = type switch {
                    3 => $"chara/monster/m{model:D4}/obj/body/b0001/model/m{model:D4}b0001.mdl",
                    4 => $"chara/demihuman/d{model:D4}/obj/body/b0001/model/d{model:D4}b0001.mdl",
                    _ => $"chara/human/c{model:D4}/obj/body/b0001/model/c{model:D4}b0001_top.mdl",
                };
                if (Gd.FileExists(kind)) return kind;
                var alt = $"chara/monster/m{model:D4}/model/m{model:D4}b0001.mdl";
                if (Gd.FileExists(alt)) return alt;
            }
            if (a.BaseId != 0) {
                var p = $"chara/monster/m{a.BaseId:D4}/obj/body/b0001/model/m{a.BaseId:D4}b0001.mdl";
                if (Gd.FileExists(p)) return p;
            }
            return null;
        } catch (Exception e) {
            DvLog.Warn($"ResolveModelPath: {e.Message}");
            return null;
        }
    }
}
