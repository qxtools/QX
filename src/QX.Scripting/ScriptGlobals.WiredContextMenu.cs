using Qx.Game.Api;
using Qx.Game.Wired;
using Qx.Model.Wired;

namespace Qx.Scripting;

public partial class ScriptGlobals
{
    public void ClickWiredContextMenu(bool isUser, int targetId, int actionId) =>
        wired_send(
            ApiIds.WiredContextMenuClick,
            new WiredContextMenuClickRequest(isUser, targetId, actionId));

    public void UpdateFurnitureRegionData(SetFurnitureRegionData data) =>
        wired_send(
            ApiIds.WiredRegionUpdate,
            new WiredRegionUpdateRequest(data));

    public IDisposable OnWiredClickFurniResponse(Action<WiredClickFurniResponse> callback) =>
        wired_event(ApiIds.WiredFurniClickResponded, callback);

    public IDisposable OnWiredPlayTraxSound(Action<WiredPlayTraxSound> callback) =>
        wired_event(ApiIds.WiredTraxSoundPlayed, callback);

    public IDisposable OnWiredFurniTransparency(Action<WiredFurniTransparency> callback) =>
        wired_event(ApiIds.WiredFurniTransparencyUpdated, callback);

    public IDisposable OnWiredFurniHighlight(Action<WiredFurniHighlight> callback) =>
        wired_event(ApiIds.WiredFurniHighlightUpdated, callback);

    public IDisposable OnWiredFurniVisualizationState(Action<WiredFurniVisualizationState> callback) =>
        wired_event(ApiIds.WiredFurniVisualizationStateUpdated, callback);

    public IDisposable OnWiredUserTransparency(Action<WiredUserTransparency> callback) =>
        wired_event(ApiIds.WiredUserTransparencyUpdated, callback);

    public IDisposable OnWiredUserHighlight(Action<WiredUserHighlight> callback) =>
        wired_event(ApiIds.WiredUserHighlightUpdated, callback);

    public IDisposable OnWiredUserVisualizationState(Action<WiredUserVisualizationState> callback) =>
        wired_event(ApiIds.WiredUserVisualizationStateUpdated, callback);
}
