using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;

namespace DeathViewer.Game;

/// <summary>One position sample of a combat actor at a point in time.</summary>
public sealed class PositionSample {
    public DateTime Time;
    public uint EntityId;
    public string Name = "";
    public float X;
    public float Z;
    public float HpPct = 1f;
    public bool IsLocal;
    public bool IsPlayer;
    public uint Territory;
}

/// <summary>
/// Rolling timeline of every combat actor's position (players AND enemies, sampled
/// ~5x per second), used for the better-deaths-style top-down replay around a death.
/// </summary>
public sealed class PositionTimeline {
    private readonly List<PositionSample> samples = new();
    private readonly object sync = new();

    public TimeSpan Retention { get; set; } = TimeSpan.FromSeconds(240);

    public void Sample() {
        try {
            var now = DateTime.Now;
            var localId = Service.ObjectTable.LocalPlayer?.EntityId ?? 0u;
            var territory = Service.ClientState.TerritoryType;
            var batch = new List<PositionSample>(48);
            foreach (var obj in Service.ObjectTable) {
                if (obj is not IBattleChara bc)
                    continue;
                var pos = bc.Position;
                batch.Add(new PositionSample {
                    Time = now,
                    EntityId = bc.EntityId,
                    Name = bc.Name.TextValue,
                    X = pos.X,
                    Z = pos.Z,
                    HpPct = bc.MaxHp > 0 ? (float)bc.CurrentHp / bc.MaxHp : 1f,
                    IsLocal = bc.EntityId == localId,
                    IsPlayer = bc is IPlayerCharacter,
                    Territory = territory,
                });
                if (batch.Count >= 100)
                    break;
            }

            lock (sync) {
                samples.AddRange(batch);
                var cutoff = now - Retention;
                var idx = samples.FindIndex(s => s.Time >= cutoff);
                if (idx > 0)
                    samples.RemoveRange(0, idx);
            }
        } catch (Exception e) {
            DvLog.Error(e, "position sampling failed");
        }
    }

    public List<PositionSample> GetWindow(DateTime start, DateTime end) {
        lock (sync)
            return samples.Where(s => s.Time >= start && s.Time <= end).ToList();
    }

    /// <summary>Saves the samples in [start,end] to a json sidecar (for persistent per-death top-down replays).</summary>
    public string SaveWindow(string path, DateTime start, DateTime end) {
        var window = GetWindow(start, end);
        var data = new {
            BaseTime = start,
            Territory = window.FirstOrDefault()?.Territory ?? 0,
            Samples = window.Select(s => new {
                T = (s.Time - start).TotalSeconds,
                s.EntityId,
                s.Name,
                s.X,
                s.Z,
                s.HpPct,
                s.IsLocal,
                s.IsPlayer,
            }),
        };
        File.WriteAllText(path, Newtonsoft.Json.JsonConvert.SerializeObject(data));
        return path;
    }

    /// <summary>Loads a sidecar written by <see cref="SaveWindow"/>.</summary>
    public static List<PositionSample> LoadWindow(string path, out uint territory) {
        territory = 0;
        var json = Newtonsoft.Json.JsonConvert.DeserializeObject<SidecarFile>(File.ReadAllText(path));
        if (json == null)
            return new List<PositionSample>();
        territory = json.Territory;
        var start = json.BaseTime;
        return json.Samples.Select(s => new PositionSample {
            Time = start + TimeSpan.FromSeconds(s.T),
            EntityId = s.EntityId,
            Name = s.Name,
            X = s.X,
            Z = s.Z,
            HpPct = s.HpPct,
            IsLocal = s.IsLocal,
            IsPlayer = s.IsPlayer,
            Territory = json.Territory,
        }).ToList();
    }

    private sealed class SidecarFile {
        public DateTime BaseTime { get; set; }
        public uint Territory { get; set; }
        public List<SidecarSample> Samples { get; set; } = new();
    }

    private sealed class SidecarSample {
        public double T { get; set; }
        public uint EntityId { get; set; }
        public string Name { get; set; } = "";
        public float X { get; set; }
        public float Z { get; set; }
        public float HpPct { get; set; }
        public bool IsLocal { get; set; }
        public bool IsPlayer { get; set; }
    }
}
