using Qx.Protocol;

namespace Qx.Model.Wired;

public enum CinematicWiredAction
{
    Stop = 70,
    Shake = 71,
    Move = 72,
    Follow = 73,
    Zoom = 74,
    Fx = 75,
    Control = 76,
    Darkness = 79,
    Speech = 80,
    CloseSpeech = 86
}

public enum CinematicSpeechCompletionReason
{
    NextClicked = 0,
    Timeout = 1,
    Cancelled = 2
}

public sealed record CinematicWiredOperation(
    CinematicWiredAction ActionCode,
    IReadOnlyList<int> Params,
    string? Text = null)
{
    internal static CinematicWiredOperation Parse(in PacketReader p)
    {
        var action = (CinematicWiredAction)p.ReadInt();
        int count = p.ReadInt();
        WiredWire.RequireBoundedCount(count, p.Available, 4, nameof(Params));
        var values = new int[count];
        for (int i = 0; i < count; i++)
            values[i] = p.ReadInt();
        string? text = action == CinematicWiredAction.Speech ? p.ReadString() : null;
        return new(action, Array.AsReadOnly(values), text);
    }

    internal void Validate(in PacketWriter p, string name)
    {
        ArgumentNullException.ThrowIfNull(Params, name);
        if (ActionCode == CinematicWiredAction.Speech)
            WiredWire.RequireString(Text ?? string.Empty, nameof(Text), in p);
    }

    internal void Write(in PacketWriter p)
    {
        p.WriteInt((int)ActionCode);
        p.WriteInt(Params.Count);
        foreach (int value in Params)
            p.WriteInt(value);
        if (ActionCode == CinematicWiredAction.Speech)
            p.WriteString(Text ?? string.Empty);
    }
}

public sealed record CinematicWired(Id RoomId, IReadOnlyList<CinematicWiredOperation> Operations)
    : IParserComposer<CinematicWired>
{
    public static CinematicWired Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static CinematicWired read(in PacketReader p)
    {
        Id room_id = p.ReadInt();
        int count = p.ReadInt();
        WiredWire.RequireBoundedCount(count, p.Available, 8, nameof(Operations));
        var ops = new CinematicWiredOperation[count];
        for (int i = 0; i < count; i++)
            ops[i] = CinematicWiredOperation.Parse(in p);
        return new(room_id, Array.AsReadOnly(ops));
    }

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(CinematicWired value, in PacketWriter p)
    {
        int room_id = WiredWire.FlashId(value.RoomId);
        ArgumentNullException.ThrowIfNull(value.Operations, nameof(Operations));
        foreach (CinematicWiredOperation op in value.Operations)
        {
            ArgumentNullException.ThrowIfNull(op, nameof(Operations));
            op.Validate(in p, nameof(Operations));
        }
        p.WriteInt(room_id);
        p.WriteInt(value.Operations.Count);
        foreach (CinematicWiredOperation op in value.Operations)
            op.Write(in p);
    }
}

public sealed record CompleteCinematicSpeech(Id RoomId, int SpeechId, CinematicSpeechCompletionReason Reason)
    : IParserComposer<CompleteCinematicSpeech>
{
    public static CompleteCinematicSpeech Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static CompleteCinematicSpeech read(in PacketReader p) =>
        new(p.ReadInt(), p.ReadInt(), (CinematicSpeechCompletionReason)p.ReadInt());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(CompleteCinematicSpeech value, in PacketWriter p)
    {
        p.WriteInt(WiredWire.FlashId(value.RoomId));
        p.WriteInt(value.SpeechId);
        p.WriteInt((int)value.Reason);
    }
}

public sealed record SkipCinematic : IParserComposer<SkipCinematic>
{
    public static SkipCinematic Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static SkipCinematic read(in PacketReader p)
    {
        WiredWire.RequireEmpty(in p, nameof(SkipCinematic));
        return new();
    }

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, static (_, in _) => { });
}
