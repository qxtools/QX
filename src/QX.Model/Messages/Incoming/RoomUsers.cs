using Qx.Protocol;

namespace Qx.Model.Messages.Incoming;

/// <summary>Represents the <c>Users</c> message, received when users, pets or bots are added to the room.</summary>
/// <param name="Avatars">The avatars that were added.</param>
public sealed record RoomUsers(IReadOnlyList<Avatar> Avatars) : IParserComposer<RoomUsers>
{
    /// <summary>Parses the message from a packet.</summary>
    /// <param name="p">The packet reader.</param>
    public static RoomUsers Parse(in PacketReader p) =>
        FlashWire.Parse(in p, ParseFlash);

    private static RoomUsers ParseFlash(in PacketReader p)
    {
        if (Html5Wire.Applies(in p))
            return new(p.ParseArray<Avatar>());

        int saved = p.Pos;
        try
        {
            Avatar[] modern = ParseAvatars(in p, true);
            if (p.Available == 0)
                return new(modern);
        }
        catch
        {
        }
        p.Pos = saved;
        return new(ParseAvatars(in p, false));
    }

    private static Avatar[] ParseAvatars(in PacketReader p, bool flashTrailingInt)
    {
        int count = p.ReadLength();
        var avatars = new Avatar[count];
        for (int i = 0; i < count; i++)
            avatars[i] = Avatar.Parse(in p, flashTrailingInt);
        return avatars;
    }

    /// <summary>Composes the message into a packet.</summary>
    /// <param name="p">The packet writer.</param>
    public void Compose(in PacketWriter p) =>
        FlashWire.Compose(this, in p, ComposeFlash);

    private static void ComposeFlash(RoomUsers value, in PacketWriter p) =>
        p.ComposeArray(value.Avatars);
}
