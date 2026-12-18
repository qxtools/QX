using Qx.Game.Api;
using Qx.Game.Messages;
using Qx.Model.Wired;
using Qx.Protocol;

namespace Qx.Game.Wired;

public sealed record WiredUiConfigurationGetRequest(Id FurniId, bool HideWindow = true, int TimeoutMilliseconds = 10000);

public sealed record WiredUiConfigurationUpdateRequest(WiredUIData Data, bool HideWindow = true, int TimeoutMilliseconds = 10000);

public sealed record WiredUiInputRequest(
    Id FurniId,
    string InputName,
    string Value = "",
    int? RequestId = null,
    int TimeoutMilliseconds = 10000);

public sealed record WiredUiCloseRequest(Id FurniId);

public sealed record WiredCinematicSpeechCompleteRequest(
    int SpeechId,
    CinematicSpeechCompletionReason Reason = CinematicSpeechCompletionReason.NextClicked,
    Id? RoomId = null);

public sealed record WiredContextMenuClickRequest(bool IsUser, int TargetId, int ActionId);

public sealed record WiredRegionUpdateRequest(SetFurnitureRegionData Data);

internal sealed partial class WiredService
{
    private readonly SemaphoreSlim ui_lock = new(1, 1);
    private int ui_input_request_id;
    private GameEvent<WiredEvent<WiredUIOpenConfiguration>> ui_configuration_opened = null!;
    private GameEvent<WiredEvent<WiredUIShow>> ui_shown = null!;
    private GameEvent<WiredEvent<WiredUIClose>> ui_closed = null!;
    private GameEvent<WiredEvent<WiredUIInputResult>> ui_input_result_received = null!;
    private GameEvent<WiredEvent<CinematicWired>> cinematic_received = null!;
    private GameEvent<WiredEvent<WiredClickFurniResponse>> furni_click_responded = null!;
    private GameEvent<WiredEvent<WiredPlayTraxSound>> trax_sound_played = null!;
    private GameEvent<WiredEvent<WiredFurniTransparency>> furni_transparency_updated = null!;
    private GameEvent<WiredEvent<WiredFurniHighlight>> furni_highlight_updated = null!;
    private GameEvent<WiredEvent<WiredFurniVisualizationState>> furni_visualization_state_updated = null!;
    private GameEvent<WiredEvent<WiredUserTransparency>> user_transparency_updated = null!;
    private GameEvent<WiredEvent<WiredUserHighlight>> user_highlight_updated = null!;
    private GameEvent<WiredEvent<WiredUserVisualizationState>> user_visualization_state_updated = null!;

    private void init_subsystem_events(Action<Exception>? observer_error)
    {
        ui_configuration_opened = new(observer_error);
        ui_shown = new(observer_error);
        ui_closed = new(observer_error);
        ui_input_result_received = new(observer_error);
        cinematic_received = new(observer_error);
        furni_click_responded = new(observer_error);
        trax_sound_played = new(observer_error);
        furni_transparency_updated = new(observer_error);
        furni_highlight_updated = new(observer_error);
        furni_visualization_state_updated = new(observer_error);
        user_transparency_updated = new(observer_error);
        user_highlight_updated = new(observer_error);
        user_visualization_state_updated = new(observer_error);
    }

    private void dispose_subsystem_events()
    {
        ui_configuration_opened?.Dispose();
        ui_shown?.Dispose();
        ui_closed?.Dispose();
        ui_input_result_received?.Dispose();
        cinematic_received?.Dispose();
        furni_click_responded?.Dispose();
        trax_sound_played?.Dispose();
        furni_transparency_updated?.Dispose();
        furni_highlight_updated?.Dispose();
        furni_visualization_state_updated?.Dispose();
        user_transparency_updated?.Dispose();
        user_highlight_updated?.Dispose();
        user_visualization_state_updated?.Dispose();
    }

    private void publish_subsystem_event(WiredStateUpdate update, DateTimeOffset received_at)
    {
        switch (update.Kind)
        {
            case WiredStateChangeKind.UiConfigurationOpened when update.Value is WiredUIOpenConfiguration value:
                Publish(ui_configuration_opened, update, received_at, value);
                break;
            case WiredStateChangeKind.UiShown when update.Value is WiredUIShow value:
                Publish(ui_shown, update, received_at, value);
                break;
            case WiredStateChangeKind.UiClosed when update.Value is WiredUIClose value:
                Publish(ui_closed, update, received_at, value);
                break;
            case WiredStateChangeKind.UiInputResultReceived when update.Value is WiredUIInputResult value:
                Publish(ui_input_result_received, update, received_at, value);
                break;
            case WiredStateChangeKind.CinematicReceived when update.Value is CinematicWired value:
                Publish(cinematic_received, update, received_at, value);
                break;
            case WiredStateChangeKind.FurniClickResponded when update.Value is WiredClickFurniResponse value:
                Publish(furni_click_responded, update, received_at, value);
                break;
            case WiredStateChangeKind.TraxSoundPlayed when update.Value is WiredPlayTraxSound value:
                Publish(trax_sound_played, update, received_at, value);
                break;
            case WiredStateChangeKind.FurniTransparencyUpdated when update.Value is WiredFurniTransparency value:
                Publish(furni_transparency_updated, update, received_at, value);
                break;
            case WiredStateChangeKind.FurniHighlightUpdated when update.Value is WiredFurniHighlight value:
                Publish(furni_highlight_updated, update, received_at, value);
                break;
            case WiredStateChangeKind.FurniVisualizationStateUpdated when update.Value is WiredFurniVisualizationState value:
                Publish(furni_visualization_state_updated, update, received_at, value);
                break;
            case WiredStateChangeKind.UserTransparencyUpdated when update.Value is WiredUserTransparency value:
                Publish(user_transparency_updated, update, received_at, value);
                break;
            case WiredStateChangeKind.UserHighlightUpdated when update.Value is WiredUserHighlight value:
                Publish(user_highlight_updated, update, received_at, value);
                break;
            case WiredStateChangeKind.UserVisualizationStateUpdated when update.Value is WiredUserVisualizationState value:
                Publish(user_visualization_state_updated, update, received_at, value);
                break;
        }
    }

    private ValueTask<WiredUIConfiguration> get_ui_configuration(
        WiredUiConfigurationGetRequest request,
        CancellationToken cancellation_token)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ui_call(
            request.FurniId,
            request.HideWindow,
            request.TimeoutMilliseconds,
            MessageContracts.Wired.Ui.ConfigurationGet,
            new WiredUIGetConfiguration(request.FurniId),
            MessageContracts.Wired.Ui.Configuration,
            value => value.Data.FurniId == request.FurniId,
            value => new WiredUIConfiguration(WiredManager.copy_ui_data(value.Data)),
            cancellation_token);
    }

    private ValueTask<WiredUIUpdateResult> update_ui_configuration(
        WiredUiConfigurationUpdateRequest request,
        CancellationToken cancellation_token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Data);
        return ui_call(
            request.Data.FurniId,
            request.HideWindow,
            request.TimeoutMilliseconds,
            MessageContracts.Wired.Ui.ConfigurationUpdate,
            new WiredUIUpdateConfiguration(request.Data),
            MessageContracts.Wired.Ui.ConfigurationUpdateResult,
            value => value.FurniId == request.Data.FurniId,
            static value => value,
            cancellation_token);
    }

    private ValueTask<WiredUIInputResult> send_ui_input(
        WiredUiInputRequest request,
        CancellationToken cancellation_token)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        ValidateId(request.FurniId, nameof(request.FurniId));
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)request.FurniId, int.MaxValue, nameof(request.FurniId));
        ValidateText(request.InputName, nameof(request.InputName), false);
        ValidateText(request.Value, nameof(request.Value), true);
        if (request.RequestId is int explicit_id)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(explicit_id, nameof(request.RequestId));
        ValidateTimeout(request.TimeoutMilliseconds);
        int request_id = request.RequestId ?? Interlocked.Increment(ref ui_input_request_id);
        return Request(
            MessageContracts.Wired.Ui.Input,
            new WiredUIInput(request.FurniId, request_id, request.InputName, request.Value),
            MessageContracts.Wired.Ui.InputResult,
            value => value.FurniId == request.FurniId && value.RequestId == request_id,
            static value => value,
            request.TimeoutMilliseconds,
            cancellation_token);
    }

    private ValueTask<WiredDispatchResult> close_ui(
        WiredUiCloseRequest request,
        CancellationToken cancellation_token)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        ValidateId(request.FurniId, nameof(request.FurniId));
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)request.FurniId, int.MaxValue, nameof(request.FurniId));
        return Dispatch(MessageContracts.Wired.Ui.CloseRequest, new WiredUICloseRequest(request.FurniId), cancellation_token);
    }

    private ValueTask<WiredDispatchResult> complete_cinematic_speech(
        WiredCinematicSpeechCompleteRequest request,
        CancellationToken cancellation_token)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(request.SpeechId);
        if (!Enum.IsDefined(request.Reason))
            throw new ArgumentOutOfRangeException(nameof(request.Reason));
        WiredOperationScope scope = CaptureOperation(cancellation_token);
        using CancellationTokenSource operation = LinkCancellation(cancellation_token);
        CancellationToken operation_token = operation.Token;
        Id room_id = request.RoomId ?? game.Room.RoomId;
        ValidateId(room_id, nameof(request.RoomId));
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)room_id, int.MaxValue, nameof(request.RoomId));
        DispatchInRoom(
            MessageContracts.Wired.Cinematic.SpeechComplete,
            new CompleteCinematicSpeech(room_id, request.SpeechId, request.Reason),
            scope,
            operation_token);
        WiredSnapshot state = CaptureCurrentState(scope, operation_token);
        return ValueTask.FromResult(new WiredDispatchResult(
            time_provider.GetUtcNow(),
            state.Generation,
            state.Revision));
    }

    private ValueTask<WiredDispatchResult> skip_cinematic(
        WiredCommandRequest request,
        CancellationToken cancellation_token)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Dispatch(MessageContracts.Wired.Cinematic.Skip, new SkipCinematic(), cancellation_token);
    }

    private ValueTask<WiredDispatchResult> click_context_menu(
        WiredContextMenuClickRequest request,
        CancellationToken cancellation_token)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        if (request.IsUser)
            ArgumentOutOfRangeException.ThrowIfNegative(request.TargetId, nameof(request.TargetId));
        else if (request.TargetId == 0)
            throw new ArgumentOutOfRangeException(nameof(request.TargetId));
        if (request.ActionId == 0)
            throw new ArgumentOutOfRangeException(nameof(request.ActionId));
        return Dispatch(
            MessageContracts.Wired.ContextMenu.Click,
            new WiredContextMenuClick(request.IsUser, request.TargetId, request.ActionId),
            cancellation_token);
    }

    private ValueTask<WiredDispatchResult> update_region_data(
        WiredRegionUpdateRequest request,
        CancellationToken cancellation_token)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Data);
        ValidateId(request.Data.FurniId, nameof(request.Data.FurniId));
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)request.Data.FurniId, int.MaxValue, nameof(request.Data.FurniId));
        ValidateText(request.Data.Title, nameof(request.Data.Title), true);
        ValidateText(request.Data.Description, nameof(request.Data.Description), true);
        ArgumentNullException.ThrowIfNull(request.Data.Areas, nameof(request.Data.Areas));
        foreach (WiredRegionArea area in request.Data.Areas)
            ArgumentNullException.ThrowIfNull(area, nameof(request.Data.Areas));
        return Dispatch(MessageContracts.Wired.Regions.DataUpdate, request.Data, cancellation_token);
    }

    private async ValueTask<TResult> ui_call<TRequest, TResponse, TResult>(
        Id furni_id,
        bool hide,
        int timeout_milliseconds,
        MessageContract<TRequest> request_contract,
        TRequest message,
        MessageContract<TResponse> response_contract,
        Func<TResponse, bool> match,
        Func<TResponse, TResult> snapshot,
        CancellationToken cancellation_token)
        where TRequest : IParserComposer<TRequest>
        where TResponse : IParserComposer<TResponse>
    {
        ThrowIfDisposed();
        ValidateId(furni_id, nameof(furni_id));
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)furni_id, int.MaxValue, nameof(furni_id));
        ValidateTimeout(timeout_milliseconds);
        WiredOperationScope scope = CaptureOperation(cancellation_token);
        using CancellationTokenSource operation = LinkCancellation(cancellation_token);
        long started = time_provider.GetTimestamp();
        await EnterExclusive(
            ui_lock,
            started,
            timeout_milliseconds,
            request_contract.Key.Value,
            response_contract.Key.Value,
            operation.Token).ConfigureAwait(false);
        try
        {
            return await Request(
                request_contract,
                message,
                response_contract,
                match,
                snapshot,
                RemainingMilliseconds(started, timeout_milliseconds),
                scope,
                operation.Token,
                hide).ConfigureAwait(false);
        }
        finally
        {
            ui_lock.Release();
        }
    }
}
