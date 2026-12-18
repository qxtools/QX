using Qx.Game.Api;
using Qx.Game.Wired;
using Qx.Model.Wired;

namespace Qx.Scripting;

public partial class ScriptGlobals
{
    public void CompleteCinematicSpeech(
        int speechId,
        CinematicSpeechCompletionReason reason = CinematicSpeechCompletionReason.NextClicked,
        Id? roomId = null) =>
        wired_send(
            ApiIds.WiredCinematicCompleteSpeech,
            new WiredCinematicSpeechCompleteRequest(speechId, reason, roomId));

    public void SkipCinematic() =>
        wired_send(
            ApiIds.WiredCinematicSkip,
            new WiredCommandRequest());

    public IDisposable OnCinematicWired(Action<CinematicWired> callback) =>
        wired_event(ApiIds.WiredCinematicReceived, callback);
}
