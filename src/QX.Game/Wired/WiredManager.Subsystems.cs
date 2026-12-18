using Qx.Game.Messages;
using Qx.Model.Wired;

namespace Qx.Game.Wired;

public sealed partial class WiredManager
{
    private readonly Dictionary<Id, WiredUIData> active_ui_windows = [];
    private readonly Dictionary<Id, WiredFurniTransparencyEntry> furni_transparencies = [];
    private readonly Dictionary<Id, WiredFurniHighlightEntry> furni_highlights = [];
    private readonly Dictionary<int, WiredUserTransparencyEntry> user_transparencies = [];
    private readonly Dictionary<int, WiredUserHighlightEntry> user_highlights = [];

    public event Action<WiredUIOpenConfiguration>? UiConfigurationOpened;
    public event Action<WiredUIShow>? UiShown;
    public event Action<WiredUIClose>? UiClosed;
    public event Action<WiredUIInputResult>? UiInputResultReceived;
    public event Action<CinematicWired>? CinematicReceived;
    public event Action<WiredClickFurniResponse>? FurniClickResponded;
    public event Action<WiredPlayTraxSound>? TraxSoundPlayed;
    public event Action<WiredFurniTransparency>? FurniTransparencyUpdated;
    public event Action<WiredFurniHighlight>? FurniHighlightUpdated;
    public event Action<WiredFurniVisualizationState>? FurniVisualizationStateUpdated;
    public event Action<WiredUserTransparency>? UserTransparencyUpdated;
    public event Action<WiredUserHighlight>? UserHighlightUpdated;
    public event Action<WiredUserVisualizationState>? UserVisualizationStateUpdated;

    private void observe_subsystems()
    {
        OnIncoming(MessageContracts.Wired.Ui.ConfigurationOpen, (message, state_generation) =>
            Store(state_generation, WiredStateChangeKind.UiConfigurationOpened, message, static () => { },
                preserve_collections: true, after_publish: () => UiConfigurationOpened?.Invoke(message)));

        OnIncoming(MessageContracts.Wired.Ui.Show, (message, state_generation) =>
        {
            var value = new WiredUIShow(copy_ui_data(message.Data));
            Store(state_generation, WiredStateChangeKind.UiShown, value, () =>
            {
                active_ui_windows[value.Data.FurniId] = value.Data;
            }, after_publish: () => UiShown?.Invoke(value));
        });

        OnIncoming(MessageContracts.Wired.Ui.Close, (message, state_generation) =>
            Store(state_generation, WiredStateChangeKind.UiClosed, message, () =>
            {
                active_ui_windows.Remove(message.FurniId);
            }, after_publish: () => UiClosed?.Invoke(message)));

        OnIncoming(MessageContracts.Wired.Ui.InputResult, (message, state_generation) =>
            Store(state_generation, WiredStateChangeKind.UiInputResultReceived, message, static () => { },
                preserve_collections: true, after_publish: () => UiInputResultReceived?.Invoke(message)));

        OnIncoming(MessageContracts.Wired.Cinematic.Operations, (message, state_generation) =>
        {
            var value = copy_cinematic(message);
            Store(state_generation, WiredStateChangeKind.CinematicReceived, value, static () => { },
                preserve_collections: true, after_publish: () => CinematicReceived?.Invoke(value));
        });

        OnIncoming(MessageContracts.Wired.ContextMenu.FurniClickResult, (message, state_generation) =>
        {
            var value = new WiredClickFurniResponse(message.Id, ReadOnly(message.Menu));
            Store(state_generation, WiredStateChangeKind.FurniClickResponded, value, static () => { },
                preserve_collections: true, after_publish: () => FurniClickResponded?.Invoke(value));
        });

        OnIncoming(MessageContracts.Wired.Trax.PlaySound, (message, state_generation) =>
            Store(state_generation, WiredStateChangeKind.TraxSoundPlayed, message, static () => { },
                preserve_collections: true, after_publish: () => TraxSoundPlayed?.Invoke(message)));

        OnIncoming(MessageContracts.Wired.Visualization.FurniTransparency, (message, state_generation) =>
        {
            var value = message with { FurniIds = ReadOnly(message.FurniIds) };
            Store(state_generation, WiredStateChangeKind.FurniTransparencyUpdated, value, () =>
            {
                foreach (Id id in value.FurniIds)
                    furni_transparencies[id] = new(id, value.Transparency, value.AllowClickThrough, value.Easing);
            }, after_publish: () => FurniTransparencyUpdated?.Invoke(value));
        });

        OnIncoming(MessageContracts.Wired.Visualization.FurniHighlight, (message, state_generation) =>
        {
            var value = message with { FurniIds = ReadOnly(message.FurniIds) };
            Store(state_generation, WiredStateChangeKind.FurniHighlightUpdated, value, () =>
            {
                foreach (Id id in value.FurniIds)
                    furni_highlights[id] = new(id, value.HighlightType, value.Strength, value.ColorRgb24, value.Animation, value.Easing);
            }, after_publish: () => FurniHighlightUpdated?.Invoke(value));
        });

        OnIncoming(MessageContracts.Wired.Visualization.FurniState, (message, state_generation) =>
        {
            var value = new WiredFurniVisualizationState(ReadOnly(message.Transparencies), ReadOnly(message.Highlights));
            Store(state_generation, WiredStateChangeKind.FurniVisualizationStateUpdated, value, () =>
            {
                furni_transparencies.Clear();
                foreach (WiredFurniTransparencyEntry entry in value.Transparencies)
                    furni_transparencies[entry.FurniId] = entry;
                furni_highlights.Clear();
                foreach (WiredFurniHighlightEntry entry in value.Highlights)
                    furni_highlights[entry.FurniId] = entry;
            }, after_publish: () => FurniVisualizationStateUpdated?.Invoke(value));
        });

        OnIncoming(MessageContracts.Wired.Visualization.UserTransparency, (message, state_generation) =>
        {
            var value = message with { UserIndices = ReadOnly(message.UserIndices) };
            Store(state_generation, WiredStateChangeKind.UserTransparencyUpdated, value, () =>
            {
                foreach (int index in value.UserIndices)
                    user_transparencies[index] = new(index, value.Transparency, value.AllowClickThrough, value.Easing);
            }, after_publish: () => UserTransparencyUpdated?.Invoke(value));
        });

        OnIncoming(MessageContracts.Wired.Visualization.UserHighlight, (message, state_generation) =>
        {
            var value = message with { UserIndices = ReadOnly(message.UserIndices) };
            Store(state_generation, WiredStateChangeKind.UserHighlightUpdated, value, () =>
            {
                foreach (int index in value.UserIndices)
                    user_highlights[index] = new(index, value.HighlightType, value.Strength, value.ColorRgb24, value.Animation, value.Easing);
            }, after_publish: () => UserHighlightUpdated?.Invoke(value));
        });

        OnIncoming(MessageContracts.Wired.Visualization.UserState, (message, state_generation) =>
        {
            var value = new WiredUserVisualizationState(ReadOnly(message.Transparencies), ReadOnly(message.Highlights));
            Store(state_generation, WiredStateChangeKind.UserVisualizationStateUpdated, value, () =>
            {
                user_transparencies.Clear();
                foreach (WiredUserTransparencyEntry entry in value.Transparencies)
                    user_transparencies[entry.UserIndex] = entry;
                user_highlights.Clear();
                foreach (WiredUserHighlightEntry entry in value.Highlights)
                    user_highlights[entry.UserIndex] = entry;
            }, after_publish: () => UserVisualizationStateUpdated?.Invoke(value));
        });
    }

    private void clear_subsystems()
    {
        active_ui_windows.Clear();
        furni_transparencies.Clear();
        furni_highlights.Clear();
        user_transparencies.Clear();
        user_highlights.Clear();
    }

    internal static WiredUIData copy_ui_data(WiredUIData value) => value with
    {
        Keys = value.Keys is null ? null : ReadOnly(value.Keys),
        Options = value.Options is null ? null : ReadOnly(value.Options)
    };

    private static CinematicWired copy_cinematic(CinematicWired value) => new(
        value.RoomId,
        ReadOnly(value.Operations.Select(op => op with { Params = ReadOnly(op.Params) })));
}
