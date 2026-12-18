using Qx.Game.Api;
using Qx.Model.Wired;
using Qx.Protocol;

namespace Qx.Game.Wired;

internal static partial class WiredDescriptors
{
    public static ApiDescriptor UiConfigurationGet { get; } = RequestResponse<WiredUiConfigurationGetRequest, WiredUIConfiguration>(
        ApiIds.WiredUiGetConfiguration,
        "Get Wired UI configuration",
        "Requests and returns the configuration of a Wired UI furniture item in the current room. Keeps the client editor closed unless hide_window is false.",
        MessageKeys.Wired.Ui.ConfigurationGet,
        MessageKeys.Wired.Ui.Configuration,
        [
            new("furni_id", typeof(Id), true, null, "Positive Wired UI furniture identifier.", IdConstraint()),
            new("hide_window", typeof(bool), false, true, "Keep the client's Wired UI editor window from opening."),
            TimeoutParameter()
        ],
        ReadHints());

    public static ApiDescriptor UiConfigurationUpdate { get; } = RequestResponse<WiredUiConfigurationUpdateRequest, WiredUIUpdateResult>(
        ApiIds.WiredUiUpdateConfiguration,
        "Update Wired UI configuration",
        "Saves the complete configuration of a Wired UI furniture item and waits for the hotel update result.",
        MessageKeys.Wired.Ui.ConfigurationUpdate,
        MessageKeys.Wired.Ui.ConfigurationUpdateResult,
        [
            new("data", typeof(WiredUIData), true, null, "Complete Wired UI configuration data."),
            new("hide_window", typeof(bool), false, true, "Suppress client UI update handling for the save result."),
            TimeoutParameter()
        ],
        WriteHints(false, true));

    public static ApiDescriptor UiInputSend { get; } = RequestResponse<WiredUiInputRequest, WiredUIInputResult>(
        ApiIds.WiredUiSendInput,
        "Send Wired UI input",
        "Submits an unprefixed user interaction to a live Wired UI window (such as primary, secondary, close, key_left, or a cutscene option ID) and waits for the correlated hotel acknowledgement.",
        MessageKeys.Wired.Ui.Input,
        MessageKeys.Wired.Ui.InputResult,
        [
            new("furni_id", typeof(Id), true, null, "Positive Wired UI furniture identifier.", IdConstraint()),
            new("input_name", typeof(string), true, null, "Unprefixed UI input name.", new(MinLength: 1, MaxUtf8Bytes: ushort.MaxValue)),
            new("value", typeof(string), false, string.Empty, "Optional input value payload.", TextConstraint()),
            new("request_id", typeof(int?), false, null, "Optional positive request identifier; generated monotonically when omitted.", new(Minimum: 1)),
            TimeoutParameter()
        ],
        WriteHints(false, false));

    public static ApiDescriptor UiClose { get; } = SendCall<WiredUiCloseRequest>(
        ApiIds.WiredUiClose,
        "Close Wired UI window",
        "Sends a request to close a live Wired UI window without waiting for a response.",
        MessageKeys.Wired.Ui.CloseRequest,
        [new("furni_id", typeof(Id), true, null, "Positive Wired UI furniture identifier.", IdConstraint())],
        WriteHints(false, true));

    public static ApiDescriptor CinematicSpeechComplete { get; } = SendCall<WiredCinematicSpeechCompleteRequest>(
        ApiIds.WiredCinematicCompleteSpeech,
        "Complete cinematic speech",
        "Notifies the hotel that a cinematic speech bubble finished via next click, timeout or cancellation.",
        MessageKeys.Wired.Cinematic.SpeechComplete,
        [
            new("speech_id", typeof(int), true, null, "Speech identifier from the CinematicWired speech operation.", new(Minimum: 0)),
            new("reason", typeof(CinematicSpeechCompletionReason), false, CinematicSpeechCompletionReason.NextClicked, "Completion reason."),
            new("room_id", typeof(Id?), false, null, "Optional room identifier; defaults to the active room.")
        ],
        WriteHints(false, true));

    public static ApiDescriptor CinematicSkip { get; } = SendCall<WiredCommandRequest>(
        ApiIds.WiredCinematicSkip,
        "Skip cinematic",
        "Requests skipping the active Wired cinematic sequence in the current room.",
        MessageKeys.Wired.Cinematic.Skip,
        [],
        WriteHints(false, true));

    public static ApiDescriptor ContextMenuClick { get; } = SendCall<WiredContextMenuClickRequest>(
        ApiIds.WiredContextMenuClick,
        "Click Wired context menu item",
        "Invokes an action from a Wired user or furniture context menu. For furniture, positive target_id is a floor furni ID and negative target_id is a negated wall furni ID.",
        MessageKeys.Wired.ContextMenu.Click,
        [
            new("is_user", typeof(bool), true, null, "True for a room user target, false for a furniture target."),
            new("target_id", typeof(int), true, null, "User room index when is_user is true; positive floor furni ID or negative wall furni ID when false."),
            new("action_id", typeof(int), true, null, "Non-zero action identifier from WiredClickUserResponse or WiredClickFurniResponse.")
        ],
        WriteHints(false, false));

    public static ApiDescriptor RegionUpdate { get; } = SendCall<WiredRegionUpdateRequest>(
        ApiIds.WiredRegionUpdate,
        "Update furniture region data",
        "Updates the title, description, geometry, color and tile areas of a Wired furniture region.",
        MessageKeys.Wired.Regions.DataUpdate,
        [new("data", typeof(SetFurnitureRegionData), true, null, "Complete furniture region data payload.")],
        WriteHints(false, true));

    public static ApiDescriptor UiConfigurationOpened { get; } = Event<WiredEvent<WiredUIOpenConfiguration>>(
        ApiIds.WiredUiConfigurationOpened,
        "Wired UI configuration opened",
        "Publishes hotel requests to open the configuration editor of a Wired UI furniture item.",
        [Observe(MessageKeys.Wired.Ui.ConfigurationOpen)]);

    public static ApiDescriptor UiShown { get; } = Event<WiredEvent<WiredUIShow>>(
        ApiIds.WiredUiShown,
        "Wired UI shown",
        "Publishes live Wired UI windows displayed by the hotel.",
        [Observe(MessageKeys.Wired.Ui.Show)]);

    public static ApiDescriptor UiClosed { get; } = Event<WiredEvent<WiredUIClose>>(
        ApiIds.WiredUiClosed,
        "Wired UI closed",
        "Publishes hotel commands closing a live Wired UI window.",
        [Observe(MessageKeys.Wired.Ui.Close)]);

    public static ApiDescriptor UiInputResultReceived { get; } = Event<WiredEvent<WiredUIInputResult>>(
        ApiIds.WiredUiInputResultReceived,
        "Wired UI input result",
        "Publishes hotel acknowledgements for Wired UI user interactions.",
        [Observe(MessageKeys.Wired.Ui.InputResult)]);

    public static ApiDescriptor CinematicReceived { get; } = Event<WiredEvent<CinematicWired>>(
        ApiIds.WiredCinematicReceived,
        "Cinematic Wired received",
        "Publishes batches of Wired cinematic camera, effect, darkness and speech operations.",
        [Observe(MessageKeys.Wired.Cinematic.Operations)]);

    public static ApiDescriptor FurniClickResponded { get; } = Event<WiredEvent<WiredClickFurniResponse>>(
        ApiIds.WiredFurniClickResponded,
        "Wired furni click response",
        "Publishes Wired furniture context menu responses for floor and wall items.",
        [Observe(MessageKeys.Wired.ContextMenu.FurniClickResult)]);

    public static ApiDescriptor TraxSoundPlayed { get; } = Event<WiredEvent<WiredPlayTraxSound>>(
        ApiIds.WiredTraxSoundPlayed,
        "Wired Trax sound played",
        "Publishes Trax sound samples triggered by Wired.",
        [Observe(MessageKeys.Wired.Trax.PlaySound)]);

    public static ApiDescriptor FurniTransparencyUpdated { get; } = Event<WiredEvent<WiredFurniTransparency>>(
        ApiIds.WiredFurniTransparencyUpdated,
        "Wired furni transparency updated",
        "Publishes transparency updates applied to room furniture by Wired.",
        [Observe(MessageKeys.Wired.Visualization.FurniTransparency)]);

    public static ApiDescriptor FurniHighlightUpdated { get; } = Event<WiredEvent<WiredFurniHighlight>>(
        ApiIds.WiredFurniHighlightUpdated,
        "Wired furni highlight updated",
        "Publishes highlight updates applied to room furniture by Wired.",
        [Observe(MessageKeys.Wired.Visualization.FurniHighlight)]);

    public static ApiDescriptor FurniVisualizationStateUpdated { get; } = Event<WiredEvent<WiredFurniVisualizationState>>(
        ApiIds.WiredFurniVisualizationStateUpdated,
        "Wired furni visualization state updated",
        "Publishes the full furniture transparency and highlight visualization state of the room.",
        [Observe(MessageKeys.Wired.Visualization.FurniState)]);

    public static ApiDescriptor UserTransparencyUpdated { get; } = Event<WiredEvent<WiredUserTransparency>>(
        ApiIds.WiredUserTransparencyUpdated,
        "Wired user transparency updated",
        "Publishes transparency updates applied to room users by Wired.",
        [Observe(MessageKeys.Wired.Visualization.UserTransparency)]);

    public static ApiDescriptor UserHighlightUpdated { get; } = Event<WiredEvent<WiredUserHighlight>>(
        ApiIds.WiredUserHighlightUpdated,
        "Wired user highlight updated",
        "Publishes highlight updates applied to room users by Wired.",
        [Observe(MessageKeys.Wired.Visualization.UserHighlight)]);

    public static ApiDescriptor UserVisualizationStateUpdated { get; } = Event<WiredEvent<WiredUserVisualizationState>>(
        ApiIds.WiredUserVisualizationStateUpdated,
        "Wired user visualization state updated",
        "Publishes the full user transparency and highlight visualization state of the room.",
        [Observe(MessageKeys.Wired.Visualization.UserState)]);
}
