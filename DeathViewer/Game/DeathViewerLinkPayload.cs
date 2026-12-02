using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;

namespace DeathViewer.Game;

/// <summary>
/// Custom payload embedded in our clickable chat links. Carries the death timestamp
/// (to find the matching <see cref="DeathRecord"/>) and which link was clicked.
/// </summary>
public class DeathViewerLinkPayload : Payload {
    private const byte CustomPayloadId = 190;

    public const uint ActionVideo = 0;
    public const uint ActionReplay = 1;
    public const uint ActionFolder = 2;

    public long DeathTicks { get; private set; }
    public uint Action { get; private set; }

    public override PayloadType Type => PayloadType.Unknown;

    private DeathViewerLinkPayload() {
    }

    public DeathViewerLinkPayload(long deathTicks, uint action) {
        DeathTicks = deathTicks;
        Action = action;
    }

    public static DeathViewerLinkPayload? Decode(RawPayload rawPayload) {
        var data = rawPayload.Data;
        if (data.Length < 3 || data[1] != CustomPayloadId)
            return null;
        using var reader = new BinaryReader(new MemoryStream(data));
        reader.BaseStream.Position = 3;
        var payload = new DeathViewerLinkPayload();
        payload.DecodeImpl(reader, reader.BaseStream.Length - 1);
        return payload;
    }

    protected override byte[] EncodeImpl() {
        var p1 = MakeInteger((uint)(DeathTicks >> 32));
        var p2 = MakeInteger((uint)DeathTicks);
        var p3 = MakeInteger(Action);
        var result = new List<byte> { 2, CustomPayloadId, (byte)(p1.Length + p2.Length + p3.Length + 1) };
        result.AddRange(p1);
        result.AddRange(p2);
        result.AddRange(p3);
        result.Add(3);
        return result.ToArray();
    }

    protected override void DecodeImpl(BinaryReader reader, long endOfStream) {
        var p1 = GetInteger(reader);
        var p2 = GetInteger(reader);
        var p3 = GetInteger(reader);
        DeathTicks = ((long)p1 << 32) | p2;
        Action = p3;
    }
}
