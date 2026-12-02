using System.IO;
using System.Text;

namespace DeathViewer.Game;

/// <summary>An actor parsed from a .dat replay file (spawn position + optional death time).</summary>
public sealed class DatActor {
    public uint EntityId;
    public string Name = "";
    public bool IsPlayer;
    public float X, Y, Z;
    public uint SpawnMs;
    public uint? DeathMs;
}

/// <summary>
/// Lightweight parser for ARR-style .dat replay files: walks the data segments and
/// extracts actor spawns (PlayerSpawn 0x00D1 / NpcSpawn 0x012C) and deaths
/// (ActorControl 0x03A3, category 0x6). Used by the in-plugin .dat viewer window -
/// no game client state involved, so it works anywhere, even inside a live duty.
/// </summary>
public sealed class DatReplay {
    public const ushort OpPlayerSpawn = 0x00D1;
    public const ushort OpNpcSpawn = 0x012C;
    public const ushort OpActorControl = 0x03A3;
    public const ushort ActorControlDeath = 0x6;

    // Spawn packet payload offsets (identified from real .dat captures on build 14363655).
    private const int PlayerSpawnPosOff = 0x210;
    private const int PlayerSpawnNameOff = 0x252;
    private const int NpcSpawnPosOff = 0x200;

    // FFXIVReplay file layout: sizeof(Header)=0x68, ChapterArray = 4 + 64*0xC = 0x304.
    private const int DataOffset = 0x68 + 0x304;

    public string Path = "";
    public uint ContentId;
    public uint TotalMs;
    public uint GameBuild;
    public readonly List<DatActor> Actors = new();
    public readonly List<(uint ms, uint entityId)> Deaths = new();

    public static DatReplay? Load(string path) {
        try {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < DataOffset + 12)
                return null;
            if (Encoding.ASCII.GetString(bytes, 0, 11) != "FFXIVREPLAY")
                return null;

            var replay = new DatReplay {
                Path = path,
                ContentId = BitConverter.ToUInt16(bytes, 0x20),
                TotalMs = BitConverter.ToUInt32(bytes, 0x18),
                GameBuild = (uint)BitConverter.ToInt32(bytes, 0x10),
            };

            var actors = new Dictionary<uint, DatActor>();
            var p = DataOffset;
            while (p + 12 <= bytes.Length) {
                var opcode = BitConverter.ToUInt16(bytes, p);
                var len = BitConverter.ToUInt16(bytes, p + 2);
                var ms = BitConverter.ToUInt32(bytes, p + 4);
                var oid = BitConverter.ToUInt32(bytes, p + 8);
                if (len > 0x8000 || p + 12 + len > bytes.Length)
                    break;
                var data = p + 12;

                switch (opcode) {
                    case OpPlayerSpawn when len >= PlayerSpawnNameOff + 32: {
                        var name = ReadCString(bytes, data + PlayerSpawnNameOff, 32);
                        var a = new DatActor {
                            EntityId = oid,
                            Name = name,
                            IsPlayer = true,
                            X = BitConverter.ToSingle(bytes, data + PlayerSpawnPosOff),
                            Y = BitConverter.ToSingle(bytes, data + PlayerSpawnPosOff + 4),
                            Z = BitConverter.ToSingle(bytes, data + PlayerSpawnPosOff + 8),
                            SpawnMs = ms,
                        };
                        actors[oid] = a;
                        break;
                    }
                    case OpNpcSpawn when len >= NpcSpawnPosOff + 12: {
                        var a = new DatActor {
                            EntityId = oid,
                            Name = $"NPC 0x{oid:X8}",
                            IsPlayer = false,
                            X = BitConverter.ToSingle(bytes, data + NpcSpawnPosOff),
                            Y = BitConverter.ToSingle(bytes, data + NpcSpawnPosOff + 4),
                            Z = BitConverter.ToSingle(bytes, data + NpcSpawnPosOff + 8),
                            SpawnMs = ms,
                        };
                        actors[oid] = a;
                        break;
                    }
                    case OpActorControl when len >= 4 && BitConverter.ToUInt16(bytes, data) == ActorControlDeath:
                        replay.Deaths.Add((ms, oid));
                        if (actors.TryGetValue(oid, out var dead))
                            dead.DeathMs = ms;
                        break;
                }

                p = data + len;
            }

            replay.Actors.AddRange(actors.Values.OrderBy(a => a.IsPlayer ? 0 : 1).ThenBy(a => a.Name));
            return replay;
        } catch (Exception e) {
            DvLog.Error(e, $"failed to parse .dat {path}");
            return null;
        }
    }

    private static string ReadCString(byte[] bytes, int off, int max) {
        var end = off;
        var limit = Math.Min(bytes.Length, off + max);
        while (end < limit && bytes[end] != 0)
            end++;
        return Encoding.UTF8.GetString(bytes, off, end - off);
    }
}
