using Qx.Protocol;

namespace Qx.Model.Wired;

public enum WiredUIType : short
{
    Notification = 0,
    Warning = 1,
    Confirmation = 2,
    Keyboard = 3,
    CutsceneOptions = 5
}

public enum WiredUIErrorCode
{
    Success = 0,
    TypeMismatch = 1,
    TitleTooLong = 2,
    BodyTooLong = 3,
    ButtonLabelTooLong = 4,
    WindowGroupTooLong = 5,
    NoPermission = 6,
    FurniNotFound = 7,
    InvalidText = 8,
    WiredDisabled = 9,
    InvalidWindowGroup = 10,
    InvalidKeys = 19,
    InvalidCutsceneIdentifier = 23,
    DuplicateCutsceneIdentifier = 24,
    InvalidOptionCount = 25,
    InvalidOptionIdentifier = 26,
    DuplicateOptionIdentifier = 27,
    InvalidOptionText = 28
}

public enum WiredUIInputResultCode
{
    Accepted = 0,
    Rejected = 1,
    Error = 2
}

public sealed record WiredUICutsceneOption(string Id, string Text);

public static class WiredUIKeyboardKeys
{
    public const int ForbiddenChatKey = 84;

    public static IReadOnlyList<int> DefaultKeys { get; } = Array.AsReadOnly([37, 38, 39, 40, 32]);

    public static IReadOnlyList<int> SupportedKeys { get; } = Array.AsReadOnly([
        13, 32, 37, 38, 39, 40,
        48, 49, 50, 51, 52, 53, 54, 55, 56, 57,
        65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77,
        78, 79, 80, 81, 82, 83, 85, 86, 87, 88, 89, 90
    ]);

    public static bool IsSupported(int keyCode) => KeyInputName(keyCode) is not null;

    public static string? KeyInputName(int keyCode) => keyCode switch
    {
        ForbiddenChatKey => null,
        13 => "key_enter",
        32 => "key_space",
        37 => "key_left",
        38 => "key_up",
        39 => "key_right",
        40 => "key_down",
        >= 48 and <= 57 => $"key_{(char)keyCode}",
        >= 65 and <= 90 => $"key_{(char)(keyCode + 32)}",
        _ => null
    };

    public static int MapWasdToArrow(int keyCode) => keyCode switch
    {
        87 => 38,
        65 => 37,
        83 => 40,
        68 => 39,
        _ => keyCode
    };
}

public sealed record WiredUIData(
    Id FurniId,
    WiredUIType Type,
    string UniqueGroupOverrideId = "",
    string Title = "",
    string Body = "",
    string PrimaryButtonLabel = "",
    bool ShowSecondaryButton = false,
    string SecondaryButtonLabel = "",
    IReadOnlyList<int>? Keys = null,
    bool BindWasdToArrows = true,
    bool RepeatTriggerWhenPressed = true,
    string UiId = "",
    IReadOnlyList<WiredUICutsceneOption>? Options = null)
{
    public string? InputPrefix => Type switch
    {
        WiredUIType.Notification => "notification",
        WiredUIType.Warning => "warning",
        WiredUIType.Confirmation => "confirmation",
        WiredUIType.Keyboard => "keyboard",
        WiredUIType.CutsceneOptions => $"cutscene.{UiId}",
        _ => null
    };

    internal static WiredUIData Parse(in PacketReader p)
    {
        Id furni_id = p.ReadInt();
        var type = (WiredUIType)p.ReadShort();
        string group_id = p.ReadString();
        string title = p.ReadString();
        switch (type)
        {
            case WiredUIType.Notification:
                return new(furni_id, type, group_id, title, Body: p.ReadString(), PrimaryButtonLabel: p.ReadString());
            case WiredUIType.Warning:
            {
                string body = p.ReadString();
                string primary = p.ReadString();
                bool show_secondary = p.ReadBool();
                string secondary = show_secondary ? p.ReadString() : string.Empty;
                return new(furni_id, type, group_id, title, body, primary, show_secondary, secondary);
            }
            case WiredUIType.Confirmation:
                return new(furni_id, type, group_id, title, Body: p.ReadString(), PrimaryButtonLabel: p.ReadString(),
                    ShowSecondaryButton: true, SecondaryButtonLabel: p.ReadString());
            case WiredUIType.Keyboard:
            {
                int count = p.ReadInt();
                WiredWire.RequireBoundedCount(count, p.Available, 4, nameof(Keys));
                var keys = new int[count];
                for (int i = 0; i < count; i++)
                    keys[i] = p.ReadInt();
                return new(furni_id, type, group_id, title, Keys: Array.AsReadOnly(keys),
                    BindWasdToArrows: p.ReadBool(), RepeatTriggerWhenPressed: p.ReadBool());
            }
            case WiredUIType.CutsceneOptions:
            {
                string ui_id = p.ReadString();
                int count = p.ReadInt();
                WiredWire.RequireBoundedCount(count, p.Available, 4, nameof(Options));
                var options = new WiredUICutsceneOption[count];
                for (int i = 0; i < count; i++)
                    options[i] = new(p.ReadString(), p.ReadString());
                return new(furni_id, type, group_id, title, UiId: ui_id, Options: Array.AsReadOnly(options));
            }
            default:
                return new(furni_id, type, group_id, title);
        }
    }

    internal void Compose(in PacketWriter p)
    {
        int furni_id = WiredWire.FlashId(FurniId);
        WiredWire.RequireString(UniqueGroupOverrideId, nameof(UniqueGroupOverrideId), in p);
        WiredWire.RequireString(Title, nameof(Title), in p);
        IReadOnlyList<int> keys = Keys ?? [];
        IReadOnlyList<WiredUICutsceneOption> options = Options ?? [];
        switch (Type)
        {
            case WiredUIType.Notification:
                WiredWire.RequireString(Body, nameof(Body), in p);
                WiredWire.RequireString(PrimaryButtonLabel, nameof(PrimaryButtonLabel), in p);
                break;
            case WiredUIType.Warning:
                WiredWire.RequireString(Body, nameof(Body), in p);
                WiredWire.RequireString(PrimaryButtonLabel, nameof(PrimaryButtonLabel), in p);
                if (ShowSecondaryButton)
                    WiredWire.RequireString(SecondaryButtonLabel, nameof(SecondaryButtonLabel), in p);
                break;
            case WiredUIType.Confirmation:
                WiredWire.RequireString(Body, nameof(Body), in p);
                WiredWire.RequireString(PrimaryButtonLabel, nameof(PrimaryButtonLabel), in p);
                WiredWire.RequireString(SecondaryButtonLabel, nameof(SecondaryButtonLabel), in p);
                break;
            case WiredUIType.CutsceneOptions:
                WiredWire.RequireString(UiId, nameof(UiId), in p);
                foreach (WiredUICutsceneOption option in options)
                {
                    ArgumentNullException.ThrowIfNull(option, nameof(Options));
                    WiredWire.RequireString(option.Id, nameof(Options), in p);
                    WiredWire.RequireString(option.Text, nameof(Options), in p);
                }
                break;
        }

        p.WriteInt(furni_id);
        p.WriteShort((short)Type);
        p.WriteString(UniqueGroupOverrideId);
        p.WriteString(Title);
        switch (Type)
        {
            case WiredUIType.Notification:
                p.WriteString(Body);
                p.WriteString(PrimaryButtonLabel);
                break;
            case WiredUIType.Warning:
                p.WriteString(Body);
                p.WriteString(PrimaryButtonLabel);
                p.WriteBool(ShowSecondaryButton);
                if (ShowSecondaryButton)
                    p.WriteString(SecondaryButtonLabel);
                break;
            case WiredUIType.Confirmation:
                p.WriteString(Body);
                p.WriteString(PrimaryButtonLabel);
                p.WriteString(SecondaryButtonLabel);
                break;
            case WiredUIType.Keyboard:
                p.WriteInt(keys.Count);
                foreach (int key in keys)
                    p.WriteInt(key);
                p.WriteBool(BindWasdToArrows);
                p.WriteBool(RepeatTriggerWhenPressed);
                break;
            case WiredUIType.CutsceneOptions:
                p.WriteString(UiId);
                p.WriteInt(options.Count);
                foreach (WiredUICutsceneOption option in options)
                {
                    p.WriteString(option.Id);
                    p.WriteString(option.Text);
                }
                break;
        }
    }
}

public sealed record WiredUIOpenConfiguration(Id FurniId) : IParserComposer<WiredUIOpenConfiguration>
{
    public static WiredUIOpenConfiguration Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUIOpenConfiguration read(in PacketReader p) => new(p.ReadInt());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUIOpenConfiguration value, in PacketWriter p) =>
        p.WriteInt(WiredWire.FlashId(value.FurniId));
}

public sealed record WiredUIGetConfiguration(Id FurniId) : IParserComposer<WiredUIGetConfiguration>
{
    public static WiredUIGetConfiguration Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUIGetConfiguration read(in PacketReader p) => new(p.ReadInt());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUIGetConfiguration value, in PacketWriter p) =>
        p.WriteInt(WiredWire.FlashId(value.FurniId));
}

public sealed record WiredUIConfiguration(WiredUIData Data) : IParserComposer<WiredUIConfiguration>
{
    public static WiredUIConfiguration Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUIConfiguration read(in PacketReader p) => new(WiredUIData.Parse(in p));

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUIConfiguration value, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(value.Data, nameof(Data));
        value.Data.Compose(in p);
    }
}

public sealed record WiredUIUpdateConfiguration(WiredUIData Data) : IParserComposer<WiredUIUpdateConfiguration>
{
    public static WiredUIUpdateConfiguration Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUIUpdateConfiguration read(in PacketReader p) => new(WiredUIData.Parse(in p));

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUIUpdateConfiguration value, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(value.Data, nameof(Data));
        value.Data.Compose(in p);
    }
}

public sealed record WiredUIUpdateResult(Id FurniId, WiredUIErrorCode ErrorCode) : IParserComposer<WiredUIUpdateResult>
{
    public bool Succeeded => ErrorCode == WiredUIErrorCode.Success;

    public static WiredUIUpdateResult Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUIUpdateResult read(in PacketReader p) => new(p.ReadInt(), (WiredUIErrorCode)p.ReadInt());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUIUpdateResult value, in PacketWriter p)
    {
        p.WriteInt(WiredWire.FlashId(value.FurniId));
        p.WriteInt((int)value.ErrorCode);
    }
}

public sealed record WiredUIShow(WiredUIData Data) : IParserComposer<WiredUIShow>
{
    public static WiredUIShow Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUIShow read(in PacketReader p) => new(WiredUIData.Parse(in p));

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUIShow value, in PacketWriter p)
    {
        ArgumentNullException.ThrowIfNull(value.Data, nameof(Data));
        value.Data.Compose(in p);
    }
}

public sealed record WiredUIClose(Id FurniId) : IParserComposer<WiredUIClose>
{
    public static WiredUIClose Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUIClose read(in PacketReader p) => new(p.ReadInt());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUIClose value, in PacketWriter p) =>
        p.WriteInt(WiredWire.FlashId(value.FurniId));
}

public sealed record WiredUICloseRequest(Id FurniId) : IParserComposer<WiredUICloseRequest>
{
    public static WiredUICloseRequest Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUICloseRequest read(in PacketReader p) => new(p.ReadInt());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUICloseRequest value, in PacketWriter p) =>
        p.WriteInt(WiredWire.FlashId(value.FurniId));
}

public sealed record WiredUIInput(Id FurniId, int RequestId, string InputName, string Value = "")
    : IParserComposer<WiredUIInput>
{
    public static WiredUIInput Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUIInput read(in PacketReader p) =>
        new(p.ReadInt(), p.ReadInt(), p.ReadString(), p.ReadString());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUIInput value, in PacketWriter p)
    {
        int furni_id = WiredWire.FlashId(value.FurniId);
        WiredWire.RequireString(value.InputName, nameof(InputName), in p);
        WiredWire.RequireString(value.Value, nameof(Value), in p);
        p.WriteInt(furni_id);
        p.WriteInt(value.RequestId);
        p.WriteString(value.InputName);
        p.WriteString(value.Value);
    }
}

public sealed record WiredUIInputResult(
    Id FurniId,
    int RequestId,
    string InputName,
    WiredUIInputResultCode Result,
    string Value) : IParserComposer<WiredUIInputResult>
{
    public bool Accepted => Result == WiredUIInputResultCode.Accepted;

    public static WiredUIInputResult Parse(in PacketReader p) => FlashWire.Parse(in p, read);

    private static WiredUIInputResult read(in PacketReader p) =>
        new(p.ReadInt(), p.ReadInt(), p.ReadString(), (WiredUIInputResultCode)p.ReadInt(), p.ReadString());

    public void Compose(in PacketWriter p) => FlashWire.Compose(this, in p, write);

    private static void write(WiredUIInputResult value, in PacketWriter p)
    {
        int furni_id = WiredWire.FlashId(value.FurniId);
        WiredWire.RequireString(value.InputName, nameof(InputName), in p);
        WiredWire.RequireString(value.Value, nameof(Value), in p);
        p.WriteInt(furni_id);
        p.WriteInt(value.RequestId);
        p.WriteString(value.InputName);
        p.WriteInt((int)value.Result);
        p.WriteString(value.Value);
    }
}
