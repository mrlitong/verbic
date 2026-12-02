namespace Verbic;

// Only opening failures use these messages; runtime device failures keep their retry-card text.
internal static class MicrophoneStartError
{
    public static string Describe(Exception error, string? deviceId) => error.HResult switch
    {
        unchecked((int)0x80070490) or unchecked((int)0x88890004) => Missing(deviceId),
        unchecked((int)0x80070005) => L10n.Get("MicrophoneTestSession.AccessDenied"),
        _ => L10n.Get("App.MicrophoneError") + error.Message,
    };

    public static string Missing(string? deviceId)
        => L10n.Get(deviceId is null ? "App.NoMicrophone" : "App.SelectedMicrophoneUnavailable");
}
