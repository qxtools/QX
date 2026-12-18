using Qx.Game.Api;
using Qx.Game.Wired;
using Qx.Model.Wired;

namespace Qx.Scripting;

public partial class ScriptGlobals
{
    public Task<WiredUIConfiguration> GetWiredUiConfiguration(Id furniId, bool hideWindow = true, int timeoutMs = 10000) =>
        wired_call<WiredUiConfigurationGetRequest, WiredUIConfiguration>(
            ApiIds.WiredUiGetConfiguration,
            new WiredUiConfigurationGetRequest(furniId, hideWindow, timeoutMs));

    public Task<WiredUIUpdateResult> UpdateWiredUiConfiguration(WiredUIData data, bool hideWindow = true, int timeoutMs = 10000) =>
        wired_call<WiredUiConfigurationUpdateRequest, WiredUIUpdateResult>(
            ApiIds.WiredUiUpdateConfiguration,
            new WiredUiConfigurationUpdateRequest(data, hideWindow, timeoutMs));

    public Task<WiredUIInputResult> SendWiredUiInput(
        Id furniId,
        string inputName,
        string value = "",
        int? requestId = null,
        int timeoutMs = 10000) =>
        wired_call<WiredUiInputRequest, WiredUIInputResult>(
            ApiIds.WiredUiSendInput,
            new WiredUiInputRequest(furniId, inputName, value, requestId, timeoutMs));

    public void CloseWiredUi(Id furniId) =>
        wired_send(
            ApiIds.WiredUiClose,
            new WiredUiCloseRequest(furniId));

    public IDisposable OnWiredUiConfigurationOpened(Action<WiredUIOpenConfiguration> callback) =>
        wired_event(ApiIds.WiredUiConfigurationOpened, callback);

    public IDisposable OnWiredUiShown(Action<WiredUIShow> callback) =>
        wired_event(ApiIds.WiredUiShown, callback);

    public IDisposable OnWiredUiClosed(Action<WiredUIClose> callback) =>
        wired_event(ApiIds.WiredUiClosed, callback);

    public IDisposable OnWiredUiInputResult(Action<WiredUIInputResult> callback) =>
        wired_event(ApiIds.WiredUiInputResultReceived, callback);
}
