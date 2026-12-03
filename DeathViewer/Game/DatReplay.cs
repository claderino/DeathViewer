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
    /// <summary>BNpcName row id for NPC spawns (u32 @+0xC of the 0x012C payload); 0 for players.</summary>
    public uint NameId;
    /// <summary>Raw model field of an NPC spawn (u32 @+0x8 of 0x012C); 0 for players.</summary>
    public uint ModelField;
    /// <summary>ClassJob id (u8 @+0x1A of the 0x00D1 payload); 0 for NPCs.</summary>
    public byte Job;
    /// <summary>Level (u8 @+0x1B of the 0x00D1 payload).</summary>
    public byte Level;
}

/// <summary>An ActorControl (0x03A3) or status (0x0175) event from the replay.</summary>
public sealed class DatEvent {
    public uint Ms;
    public uint EntityId;
    public ushort Category;
    public uint P1, P2, P3, P4;
    public string Kind = "";
}

/// <summary>One ActionEffect (0x034A) action: who cast what on whom for how much.</summary>
public sealed class DatDamage {
    public uint Ms;
    public uint CasterId;
    public uint TargetId;   // the segment's objectID field is the target
    public ushort ActionId;
    public uint Amount;     // u32@48 of the payload (0 for non-damaging actions)
    public uint Flags;      // u32@44
}

/// <summary>One interpolated movement sample parsed from a PositionUpdate (0x03C2) segment.</summary>
public sealed class DatPosSample {
    public uint Ms;
    public float X, Y, Z, Rot;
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
    public const ushort OpPositionUpdate = 0x03C2;
    public const ushort OpStatusEffect = 0x0175;
    public const ushort OpActionEffect = 0x034A; // S2C ActionEffect (single target) - verified on real .dat: caster=u32@0, actionId=u16@12, dmg=u32@48, segment oid=target
    public const ushort ActorControlDeath = 0x6;

    // Spawn packet payload offsets (identified from real .dat captures on build 14363655).
    private const int PlayerSpawnPosOff = 0x210;
    private const int PlayerSpawnNameOff = 0x252;
    private const int NpcSpawnPosOff = 0x200;
    private const int NpcSpawnNameIdOff = 0x0C;
    private const int NpcSpawnModelOff = 0x08;
    private const int PlayerSpawnJobOff = 0x1A;
    private const int PlayerSpawnLevelOff = 0x1B;

    // FFXIVReplay file layout: sizeof(Header)=0x68, ChapterArray = 4 + 64*0xC = 0x304.
    private const int DataOffset = 0x68 + 0x304;

    public string Path = "";
    public uint ContentId;
    public uint TotalMs;
    public uint GameBuild;
    public readonly List<DatActor> Actors = new();
    public readonly List<(uint ms, uint entityId)> Deaths = new();
    /// <summary>Per-actor movement tracks from PositionUpdate (0x03C2) segments, sorted by ms.</summary>
    public readonly Dictionary<uint, List<DatPosSample>> Tracks = new();
    /// <summary>All ActorControl (0x03A3) + status (0x0175) events, in file order.</summary>
    public readonly List<DatEvent> Events = new();
    /// <summary>Damage/heal actions from ActionEffect packets (0x034A), in file order.</summary>
    public readonly List<DatDamage> Damages = new();
    /// <summary>Count per opcode across the whole data section (debug: identifies which opcodes a given .dat carries).</summary>
    public readonly Dictionary<ushort, int> OpcodeCounts = new();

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

                replay.OpcodeCounts.TryGetValue(opcode, out var oc);
                replay.OpcodeCounts[opcode] = oc + 1;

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
                            Job = len > PlayerSpawnLevelOff ? bytes[data + PlayerSpawnJobOff] : (byte)0,
                            Level = len > PlayerSpawnLevelOff ? bytes[data + PlayerSpawnLevelOff] : (byte)0,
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
                            NameId = len >= NpcSpawnNameIdOff + 4 ? BitConverter.ToUInt32(bytes, data + NpcSpawnNameIdOff) : 0u,
                            ModelField = len >= NpcSpawnModelOff + 4 ? BitConverter.ToUInt32(bytes, data + NpcSpawnModelOff) : 0u,
                        };
                        actors[oid] = a;
                        break;
                    }
                    case OpActorControl when len >= 20: {
                        var cat = BitConverter.ToUInt16(bytes, data);
                        replay.Events.Add(new DatEvent {
                            Ms = ms,
                            EntityId = oid,
                            Category = cat,
                            P1 = BitConverter.ToUInt32(bytes, data + 4),
                            P2 = BitConverter.ToUInt32(bytes, data + 8),
                            P3 = BitConverter.ToUInt32(bytes, data + 12),
                            P4 = BitConverter.ToUInt32(bytes, data + 16),
                            Kind = "actorctl",
                        });
                        if (cat == ActorControlDeath) {
                            replay.Deaths.Add((ms, oid));
                            if (actors.TryGetValue(oid, out var dead))
                                dead.DeathMs = ms;
                        }
                        break;
                    }

                    // status effect packet: status id u16 @+0 (decoded from real captures)
                    case OpStatusEffect when len >= 8:
                        replay.Events.Add(new DatEvent {
                            Ms = ms,
                            EntityId = oid,
                            Category = BitConverter.ToUInt16(bytes, data),
                            Kind = "status",
                        });
                        break;

                    // ActionEffect (damage/heal): caster u32@0, actionId u16@12, flags u32@44,
                    // amount u32@48; the segment objectID is the target (verified on real .dat)
                    case OpActionEffect when len >= 56: {
                        var dmg = new DatDamage {
                            Ms = ms,
                            CasterId = BitConverter.ToUInt32(bytes, data),
                            TargetId = oid,
                            ActionId = BitConverter.ToUInt16(bytes, data + 12),
                            Flags = BitConverter.ToUInt32(bytes, data + 44),
                            Amount = BitConverter.ToUInt32(bytes, data + 48),
                        };
                        replay.Damages.Add(dmg);
                        replay.Events.Add(new DatEvent {
                            Ms = ms,
                            EntityId = oid,
                            Category = dmg.ActionId,
                            P1 = dmg.CasterId,
                            P2 = dmg.Amount,
                            P3 = dmg.Flags,
                            Kind = "damage",
                        });
                        break;
                    }

                    // PositionUpdate: u16 x,y,z @+6,+8,+10 with world = v/32.768 - 1000
                    // (decoded from real captures; heading u16 @+4 in 1/65536 turns).
                    case OpPositionUpdate when len >= 16: {
                        if (!replay.Tracks.TryGetValue(oid, out var track)) {
                            track = new List<DatPosSample>();
                            replay.Tracks[oid] = track;
                        }
                        track.Add(new DatPosSample {
                            Ms = ms,
                            X = BitConverter.ToUInt16(bytes, data + 6) / 32768f - 1000f,
                            Y = BitConverter.ToUInt16(bytes, data + 8) / 32768f - 1000f,
                            Z = BitConverter.ToUInt16(bytes, data + 10) / 32768f - 1000f,
                            Rot = BitConverter.ToUInt16(bytes, data + 4) * (MathF.PI * 2f / 65536f),
                        });
                        break;
                    }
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

    /// <summary>Interpolated world position of an actor at <paramref name="ms"/>; falls back to spawn pos.</summary>
    public (float x, float y, float z, float rot)? GetPosAt(uint entityId, uint ms) {
        if (Tracks.TryGetValue(entityId, out var track) && track.Count > 0) {
            if (ms <= track[0].Ms)
                return (track[0].X, track[0].Y, track[0].Z, track[0].Rot);
            var last = track[^1];
            if (ms >= last.Ms)
                return (last.X, last.Y, last.Z, last.Rot);
            // binary search for the surrounding samples
            var lo = 0; var hi = track.Count - 1;
            while (hi - lo > 1) {
                var mid = (lo + hi) / 2;
                if (track[mid].Ms <= ms) lo = mid; else hi = mid;
            }
            var a = track[lo]; var b = track[hi];
            var t = (ms - a.Ms) / (float)Math.Max(1, b.Ms - a.Ms);
            return (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.Rot + (b.Rot - a.Rot) * t);
        }
        if (Actors.FirstOrDefault(a => a.EntityId == entityId) is { } actor)
            return (actor.X, actor.Y, actor.Z, 0f);
        return null;
    }

    /// <summary>Enumerates the raw data segments of a .dat (for streaming to a fake zone server).</summary>
    public static IEnumerable<(ushort op, uint ms, uint oid, byte[] payload)> ReadSegments(string path) {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < DataOffset + 12 || Encoding.ASCII.GetString(bytes, 0, 11) != "FFXIVREPLAY")
            yield break;
        var p = DataOffset;
        while (p + 12 <= bytes.Length) {
            var opcode = BitConverter.ToUInt16(bytes, p);
            var len = BitConverter.ToUInt16(bytes, p + 2);
            var ms = BitConverter.ToUInt32(bytes, p + 4);
            var oid = BitConverter.ToUInt32(bytes, p + 8);
            if (len > 0x8000 || p + 12 + len > bytes.Length)
                yield break;
            yield return (opcode, ms, oid, bytes.AsSpan(p + 12, len).ToArray());
            p += 12 + len;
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
