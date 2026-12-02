using Dalamud.Game.ClientState.Objects.SubKinds;

namespace DeathViewer.Game;

/// <summary>One position sample of a player character at a point in time.</summary>
public sealed class PositionSample {
    public DateTime Time;
    public uint EntityId;
    public string Name = "";
    public float X;
    public float Z;
    public float HpPct = 1f;
    public bool IsLocal;
}

/// <summary>
/// Rolling timeline of every player character's position (sampled ~5x per second),
/// used for the better-deaths-style top-down replay around a death.
/// </summary>
public sealed class PositionTimeline {
    private readonly List<PositionSample> samples = new();
    private readonly object sync = new();

    public TimeSpan Retention { get; set; } = TimeSpan.FromSeconds(240);

    public void Sample() {
        try {
            var now = DateTime.Now;
            var localId = Service.ObjectTable.LocalPlayer?.EntityId ?? 0u;
            var batch = new List<PositionSample>(32);
            foreach (var obj in Service.ObjectTable) {
                if (obj is not IPlayerCharacter pc)
                    continue;
                var pos = pc.Position;
                batch.Add(new PositionSample {
                    Time = now,
                    EntityId = pc.EntityId,
                    Name = pc.Name.TextValue,
                    X = pos.X,
                    Z = pos.Z,
                    HpPct = pc.MaxHp > 0 ? (float)pc.CurrentHp / pc.MaxHp : 1f,
                    IsLocal = pc.EntityId == localId,
                });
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
}
