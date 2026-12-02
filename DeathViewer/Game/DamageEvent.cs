namespace DeathViewer.Game;

public enum EventKind {
    Damage,
    Heal,
    DoT,
    HoT,
}

public record DamageEvent {
    public required DateTime Time { get; init; }
    public uint TargetId { get; init; }
    public string Source { get; init; } = string.Empty;
    public string Action { get; init; } = string.Empty;
    public uint Icon { get; init; }
    public long Amount { get; init; }
    public bool Crit { get; init; }
    public bool DirectHit { get; init; }
    public bool Parried { get; init; }
    public bool Blocked { get; init; }
    public DamageType DamageType { get; init; }
    public EventKind Kind { get; init; }
}

public record DeathRecord {
    public required uint PlayerId { get; init; }
    public required string PlayerName { get; init; }
    public required DateTime TimeOfDeath { get; init; }
    public List<DamageEvent> Events { get; init; } = new();
    public string? VideoPath { get; set; }
    public Task? VideoTask { get; set; }
    /// <summary>Sidecar with the sampled actor positions around this death (top-down PiP replay).</summary>
    public string? PositionsPath { get; set; }
}
