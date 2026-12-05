using System.Numerics;
using System.Text;

namespace DeathViewer.Game.Engine;

/// <summary>A placed object from an .lgb layout file.</summary>
public sealed record LgbPlacement(string ModelPath, Vector3 Pos, Vector3 Rot, Vector3 Scale);

/// <summary>
/// Parser for FFXIV .lgb (layout group binary) files, format per SaintCoinach/Sapphire datReader:
/// header 0x24 bytes: "LGB1", fileSize, chunkCount, "LGP1", chunkSize, layerGroupId, nameOff, groupsOff, groupCount(i32 @0x20).
/// Group offset table at 0x24 (i32 offsets relative to 0x24). Each group = Layer header:
/// u32 LayerID, i32 Name, i32 InstanceObjects (offset from group start to the entry offset table),
/// i32 InstanceObject_Count. Entry i at entriesOff + i32[entriesOff + i*4] (relative to entriesOff).
/// Entry = InstanceObjectBase: i32 AssetType, u32 InstanceID, i32 Name, then Transformation
/// (3f translation @0x0C, 3f rotation @0x18, 3f scale @0x24). BG entries append i32 AssetPath @0x30.
/// Strings are offsets relative to the group start; the string pool suffix-shares, so a resolved
/// string may be a suffix of the real path - resolved via suffix lookup in the pool.
/// </summary>
public static class LgbParser {

    public static List<LgbPlacement> Parse(byte[] d) {
        var result = new List<LgbPlacement>();
        if (d.Length < 0x24 || d[0] != 'L' || d[1] != 'G' || d[2] != 'B' || d[3] != '1') return result;
        var groupCount = BitConverter.ToInt32(d, 0x20);
        if (groupCount <= 0 || groupCount > 4096) return result;

        // build string pool from the tail region for suffix resolution
        var poolStart = Math.Min(0x14 + BitConverter.ToInt32(d, 0x18), d.Length - 4);
        var pool = new List<string>();
        {
            var sb = new StringBuilder();
            for (var i = Math.Max(0, poolStart - 0x2000); i < d.Length; i++) {
                if (d[i] == 0) {
                    if (sb.Length > 4) pool.Add(sb.ToString());
                    sb.Clear();
                } else if (d[i] >= 32 && d[i] < 127) sb.Append((char)d[i]);
                else { if (sb.Length > 4) pool.Add(sb.ToString()); sb.Clear(); }
            }
        }

        string Resolve(int groupBase, int off) {
            var a = groupBase + off;
            if (a < 0 || a >= d.Length) return "";
            var e = Array.IndexOf(d, (byte)0, a);
            if (e < 0) e = d.Length;
            var s = Encoding.ASCII.GetString(d, a, e - a);
            if (s.Length == 0 || s.Length > 300) return "";
            // suffix-merge: find the full pool string ending with this suffix
            if (!s.StartsWith("bg/") && !s.StartsWith("chara/") && s.Contains('/')) {
                foreach (var p in pool)
                    if (p.Length > s.Length && p.EndsWith(s, StringComparison.Ordinal))
                        return p;
            }
            return s;
        }

        for (var gi = 0; gi < groupCount; gi++) {
            var tableOff = 0x24 + gi * 4;
            if (tableOff + 4 > d.Length) break;
            var G = 0x24 + BitConverter.ToInt32(d, tableOff);
            if (G < 0 || G + 0x10 > d.Length) continue;
            var instanceObjects = BitConverter.ToInt32(d, G + 0x08);
            var count = BitConverter.ToInt32(d, G + 0x0C);
            if (count <= 0 || count > 100000) continue;
            var entriesOff = G + instanceObjects;
            if (entriesOff < 0 || entriesOff + count * 4L > d.Length) continue;
            for (var i = 0; i < count; i++) {
                var eo = entriesOff + BitConverter.ToInt32(d, entriesOff + i * 4);
                if (eo < 0 || eo + 0x34 > d.Length) continue;
                var assetPath = BitConverter.ToInt32(d, eo + 0x30);
                var path = Resolve(G, assetPath);
                if (!path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)) continue;
                var pos = new Vector3(BitConverter.ToSingle(d, eo + 0x0C), BitConverter.ToSingle(d, eo + 0x10), BitConverter.ToSingle(d, eo + 0x14));
                var rot = new Vector3(BitConverter.ToSingle(d, eo + 0x18), BitConverter.ToSingle(d, eo + 0x1C), BitConverter.ToSingle(d, eo + 0x20));
                var scl = new Vector3(BitConverter.ToSingle(d, eo + 0x24), BitConverter.ToSingle(d, eo + 0x28), BitConverter.ToSingle(d, eo + 0x2C));
                result.Add(new LgbPlacement(path, pos, rot, scl));
            }
        }
        return result;
    }
}
