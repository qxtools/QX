using Qx.Protocol;

namespace Qx.Model.Wired;

public sealed record WiredContextMenuItem(int Id, string Name, bool Enabled)
{
    internal static IReadOnlyList<WiredContextMenuItem> ParseList(in PacketReader p, string name)
    {
        int count = p.ReadInt();
        WiredWire.RequireBoundedCount(count, p.Available, 7, name);
        var items = new WiredContextMenuItem[count];
        for (int i = 0; i < count; i++)
            items[i] = new(p.ReadInt(), p.ReadString(), p.ReadBool());
        return Array.AsReadOnly(items);
    }

    internal static void ValidateList(IReadOnlyList<WiredContextMenuItem> items, string name, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(items, name);
        foreach (WiredContextMenuItem item in items)
        {
            ArgumentNullException.ThrowIfNull(item, name);
            WiredWire.RequireString(item.Name, name, in p);
        }
    }

    internal static void WriteList(IReadOnlyList<WiredContextMenuItem> items, in PacketWriter p)
    {
        p.WriteInt(items.Count);
        foreach (WiredContextMenuItem item in items)
        {
            p.WriteInt(item.Id);
            p.WriteString(item.Name);
            p.WriteBool(item.Enabled);
        }
    }
}

public sealed record WiredClickFurniResponse(int Id, IReadOnlyList<WiredContextMenuItem> Menu)
    : IParserComposer<WiredClickFurniResponse>
{
    public bool IsWallItem => Id < 0;

    public Id FurniId => Id < 0 ? -(long)Id : Id;

    public static WiredClickFurniResponse Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredClickFurniResponse read(in PacketReader p) =>
        new(p.ReadInt(), WiredContextMenuItem.ParseList(in p, nameof(Menu)));

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredClickFurniResponse value, in PacketWriter p)
    {
        WiredContextMenuItem.ValidateList(value.Menu, nameof(Menu), in p);
        p.WriteInt(value.Id);
        WiredContextMenuItem.WriteList(value.Menu, in p);
    }
}

public sealed record WiredContextMenuClick(bool IsUser, int TargetId, int ActionId)
    : IParserComposer<WiredContextMenuClick>
{
    public static WiredContextMenuClick Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredContextMenuClick read(in PacketReader p) =>
        new(p.ReadBool(), p.ReadInt(), p.ReadInt());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredContextMenuClick value, in PacketWriter p)
    {
        p.WriteBool(value.IsUser);
        p.WriteInt(value.TargetId);
        p.WriteInt(value.ActionId);
    }
}
