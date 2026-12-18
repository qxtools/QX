using Qx.Protocol;

namespace Qx.Model.Wired;

public sealed record WiredPlayTraxSound(Id RoomId, int SampleId) : IParserComposer<WiredPlayTraxSound>
{
    public bool IsGlobal => (long)RoomId == -1;

    public static bool IsValidSampleId(int sampleId) =>
        sampleId is (>= 1 and <= 648) or (>= 737 and <= 754);

    public static WiredPlayTraxSound Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredPlayTraxSound read(in PacketReader p) => new(p.ReadInt(), p.ReadInt());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredPlayTraxSound value, in PacketWriter p)
    {
        p.WriteInt(WiredWire.FlashId(value.RoomId));
        p.WriteInt(value.SampleId);
    }
}
