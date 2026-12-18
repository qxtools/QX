using Qx.Protocol;

namespace Qx.Model.Wired;

public sealed record WiredFurniTransparencyEntry(Id FurniId, int Transparency, bool AllowClickThrough, int Easing);

public sealed record WiredFurniHighlightEntry(
    Id FurniId,
    int HighlightType,
    int Strength,
    int ColorRgb24,
    int Animation,
    int Easing);

public sealed record WiredUserTransparencyEntry(int UserIndex, int Transparency, bool AllowClickThrough, int Easing);

public sealed record WiredUserHighlightEntry(
    int UserIndex,
    int HighlightType,
    int Strength,
    int ColorRgb24,
    int Animation,
    int Easing);

public sealed record WiredFurniTransparency(
    IReadOnlyList<Id> FurniIds,
    int Transparency,
    bool AllowClickThrough,
    int Easing) : IParserComposer<WiredFurniTransparency>
{
    public static WiredFurniTransparency Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredFurniTransparency read(in PacketReader p)
    {
        int count = p.ReadInt();
        WiredWire.RequireBoundedCount(count, p.Available, 4, nameof(FurniIds));
        var ids = new Id[count];
        for (int i = 0; i < count; i++)
            ids[i] = p.ReadInt();
        return new(Array.AsReadOnly(ids), p.ReadInt(), p.ReadBool(), p.ReadInt());
    }

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredFurniTransparency value, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(value.FurniIds, nameof(FurniIds));
        var ids = new int[value.FurniIds.Count];
        for (int i = 0; i < value.FurniIds.Count; i++)
            ids[i] = WiredWire.FlashId(value.FurniIds[i]);
        p.WriteInt(ids.Length);
        foreach (int id in ids)
            p.WriteInt(id);
        p.WriteInt(value.Transparency);
        p.WriteBool(value.AllowClickThrough);
        p.WriteInt(value.Easing);
    }
}

public sealed record WiredFurniHighlight(
    IReadOnlyList<Id> FurniIds,
    int HighlightType,
    int Strength,
    int ColorRgb24,
    int Animation,
    int Easing) : IParserComposer<WiredFurniHighlight>
{
    public static WiredFurniHighlight Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredFurniHighlight read(in PacketReader p)
    {
        int count = p.ReadInt();
        WiredWire.RequireBoundedCount(count, p.Available, 4, nameof(FurniIds));
        var ids = new Id[count];
        for (int i = 0; i < count; i++)
            ids[i] = p.ReadInt();
        return new(Array.AsReadOnly(ids), p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt());
    }

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredFurniHighlight value, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(value.FurniIds, nameof(FurniIds));
        var ids = new int[value.FurniIds.Count];
        for (int i = 0; i < value.FurniIds.Count; i++)
            ids[i] = WiredWire.FlashId(value.FurniIds[i]);
        p.WriteInt(ids.Length);
        foreach (int id in ids)
            p.WriteInt(id);
        p.WriteInt(value.HighlightType);
        p.WriteInt(value.Strength);
        p.WriteInt(value.ColorRgb24);
        p.WriteInt(value.Animation);
        p.WriteInt(value.Easing);
    }
}

public sealed record WiredFurniVisualizationState(
    IReadOnlyList<WiredFurniTransparencyEntry> Transparencies,
    IReadOnlyList<WiredFurniHighlightEntry> Highlights) : IParserComposer<WiredFurniVisualizationState>
{
    public static WiredFurniVisualizationState Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredFurniVisualizationState read(in PacketReader p)
    {
        int transparency_count = p.ReadInt();
        WiredWire.RequireBoundedCount(transparency_count, p.Available, 13, nameof(Transparencies));
        var transparencies = new WiredFurniTransparencyEntry[transparency_count];
        for (int i = 0; i < transparency_count; i++)
            transparencies[i] = new(p.ReadInt(), p.ReadInt(), p.ReadBool(), p.ReadInt());

        int highlight_count = p.ReadInt();
        WiredWire.RequireBoundedCount(highlight_count, p.Available, 24, nameof(Highlights));
        var highlights = new WiredFurniHighlightEntry[highlight_count];
        for (int i = 0; i < highlight_count; i++)
            highlights[i] = new(p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt());

        return new(Array.AsReadOnly(transparencies), Array.AsReadOnly(highlights));
    }

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredFurniVisualizationState value, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(value.Transparencies, nameof(Transparencies));
        ArgumentNullException.ThrowIfNull(value.Highlights, nameof(Highlights));
        var t_ids = new int[value.Transparencies.Count];
        for (int i = 0; i < value.Transparencies.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(value.Transparencies[i], nameof(Transparencies));
            t_ids[i] = WiredWire.FlashId(value.Transparencies[i].FurniId);
        }
        var h_ids = new int[value.Highlights.Count];
        for (int i = 0; i < value.Highlights.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(value.Highlights[i], nameof(Highlights));
            h_ids[i] = WiredWire.FlashId(value.Highlights[i].FurniId);
        }

        p.WriteInt(t_ids.Length);
        for (int i = 0; i < t_ids.Length; i++)
        {
            WiredFurniTransparencyEntry entry = value.Transparencies[i];
            p.WriteInt(t_ids[i]);
            p.WriteInt(entry.Transparency);
            p.WriteBool(entry.AllowClickThrough);
            p.WriteInt(entry.Easing);
        }

        p.WriteInt(h_ids.Length);
        for (int i = 0; i < h_ids.Length; i++)
        {
            WiredFurniHighlightEntry entry = value.Highlights[i];
            p.WriteInt(h_ids[i]);
            p.WriteInt(entry.HighlightType);
            p.WriteInt(entry.Strength);
            p.WriteInt(entry.ColorRgb24);
            p.WriteInt(entry.Animation);
            p.WriteInt(entry.Easing);
        }
    }
}

public sealed record WiredUserTransparency(
    IReadOnlyList<int> UserIndices,
    int Transparency,
    bool AllowClickThrough,
    int Easing) : IParserComposer<WiredUserTransparency>
{
    public static WiredUserTransparency Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUserTransparency read(in PacketReader p)
    {
        int count = p.ReadInt();
        WiredWire.RequireBoundedCount(count, p.Available, 4, nameof(UserIndices));
        var indices = new int[count];
        for (int i = 0; i < count; i++)
            indices[i] = p.ReadInt();
        return new(Array.AsReadOnly(indices), p.ReadInt(), p.ReadBool(), p.ReadInt());
    }

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUserTransparency value, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(value.UserIndices, nameof(UserIndices));
        p.WriteInt(value.UserIndices.Count);
        foreach (int index in value.UserIndices)
            p.WriteInt(index);
        p.WriteInt(value.Transparency);
        p.WriteBool(value.AllowClickThrough);
        p.WriteInt(value.Easing);
    }
}

public sealed record WiredUserHighlight(
    IReadOnlyList<int> UserIndices,
    int HighlightType,
    int Strength,
    int ColorRgb24,
    int Animation,
    int Easing) : IParserComposer<WiredUserHighlight>
{
    public static WiredUserHighlight Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUserHighlight read(in PacketReader p)
    {
        int count = p.ReadInt();
        WiredWire.RequireBoundedCount(count, p.Available, 4, nameof(UserIndices));
        var indices = new int[count];
        for (int i = 0; i < count; i++)
            indices[i] = p.ReadInt();
        return new(Array.AsReadOnly(indices), p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt());
    }

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUserHighlight value, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(value.UserIndices, nameof(UserIndices));
        p.WriteInt(value.UserIndices.Count);
        foreach (int index in value.UserIndices)
            p.WriteInt(index);
        p.WriteInt(value.HighlightType);
        p.WriteInt(value.Strength);
        p.WriteInt(value.ColorRgb24);
        p.WriteInt(value.Animation);
        p.WriteInt(value.Easing);
    }
}

public sealed record WiredUserVisualizationState(
    IReadOnlyList<WiredUserTransparencyEntry> Transparencies,
    IReadOnlyList<WiredUserHighlightEntry> Highlights) : IParserComposer<WiredUserVisualizationState>
{
    public static WiredUserVisualizationState Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUserVisualizationState read(in PacketReader p)
    {
        int transparency_count = p.ReadInt();
        WiredWire.RequireBoundedCount(transparency_count, p.Available, 13, nameof(Transparencies));
        var transparencies = new WiredUserTransparencyEntry[transparency_count];
        for (int i = 0; i < transparency_count; i++)
            transparencies[i] = new(p.ReadInt(), p.ReadInt(), p.ReadBool(), p.ReadInt());

        int highlight_count = p.ReadInt();
        WiredWire.RequireBoundedCount(highlight_count, p.Available, 24, nameof(Highlights));
        var highlights = new WiredUserHighlightEntry[highlight_count];
        for (int i = 0; i < highlight_count; i++)
            highlights[i] = new(p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt());

        return new(Array.AsReadOnly(transparencies), Array.AsReadOnly(highlights));
    }

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUserVisualizationState value, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(value.Transparencies, nameof(Transparencies));
        ArgumentNullException.ThrowIfNull(value.Highlights, nameof(Highlights));
        foreach (WiredUserTransparencyEntry entry in value.Transparencies)
            ArgumentNullException.ThrowIfNull(entry, nameof(Transparencies));
        foreach (WiredUserHighlightEntry entry in value.Highlights)
            ArgumentNullException.ThrowIfNull(entry, nameof(Highlights));

        p.WriteInt(value.Transparencies.Count);
        foreach (WiredUserTransparencyEntry entry in value.Transparencies)
        {
            p.WriteInt(entry.UserIndex);
            p.WriteInt(entry.Transparency);
            p.WriteBool(entry.AllowClickThrough);
            p.WriteInt(entry.Easing);
        }

        p.WriteInt(value.Highlights.Count);
        foreach (WiredUserHighlightEntry entry in value.Highlights)
        {
            p.WriteInt(entry.UserIndex);
            p.WriteInt(entry.HighlightType);
            p.WriteInt(entry.Strength);
            p.WriteInt(entry.ColorRgb24);
            p.WriteInt(entry.Animation);
            p.WriteInt(entry.Easing);
        }
    }
}

public sealed record SetFurnitureRegionData(
    Id FurniId,
    string Title,
    string Description,
    int XOffset,
    int YOffset,
    int MinWidth,
    int MinHeight,
    int Color,
    IReadOnlyList<WiredRegionArea> Areas) : IParserComposer<SetFurnitureRegionData>
{
    public static SetFurnitureRegionData Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static SetFurnitureRegionData read(in PacketReader p)
    {
        Id furni_id = p.ReadInt();
        string title = p.ReadString();
        string description = p.ReadString();
        int x_offset = p.ReadInt();
        int y_offset = p.ReadInt();
        int min_width = p.ReadInt();
        int min_height = p.ReadInt();
        int color = p.ReadInt();
        int count = p.ReadInt();
        WiredWire.RequireBoundedCount(count, p.Available, 16, nameof(Areas));
        var areas = new WiredRegionArea[count];
        for (int i = 0; i < count; i++)
            areas[i] = new(p.ReadInt(), p.ReadInt(), p.ReadInt(), p.ReadInt());
        return new(furni_id, title, description, x_offset, y_offset, min_width, min_height, color, Array.AsReadOnly(areas));
    }

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(SetFurnitureRegionData value, in PacketWriter p)
    {
        int furni_id = WiredWire.FlashId(value.FurniId);
        WiredWire.RequireString(value.Title, nameof(Title), in p);
        WiredWire.RequireString(value.Description, nameof(Description), in p);
        ArgumentNullException.ThrowIfNull(value.Areas, nameof(Areas));
        foreach (WiredRegionArea area in value.Areas)
            ArgumentNullException.ThrowIfNull(area, nameof(Areas));

        p.WriteInt(furni_id);
        p.WriteString(value.Title);
        p.WriteString(value.Description);
        p.WriteInt(value.XOffset);
        p.WriteInt(value.YOffset);
        p.WriteInt(value.MinWidth);
        p.WriteInt(value.MinHeight);
        p.WriteInt(value.Color);
        p.WriteInt(value.Areas.Count);
        foreach (WiredRegionArea area in value.Areas)
        {
            p.WriteInt(area.X);
            p.WriteInt(area.Y);
            p.WriteInt(area.Width);
            p.WriteInt(area.Height);
        }
    }
}
