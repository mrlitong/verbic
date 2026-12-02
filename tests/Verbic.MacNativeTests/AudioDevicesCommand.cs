namespace Verbic;

// Lists input devices without opening any of them, so it needs no microphone access.
sealed class AudioDevicesCommand : ISelfTestCommand
{
    public string Name => "audio-devices";
    public string Usage => "audio-devices   lists input devices and the default entry (no permission needed)";

    public int Run(string[] args, Report report)
    {
        if (args.Length != 0) { Console.Error.WriteLine("Usage: " + Usage); return 2; }
        var choices = MacMicrophone.Devices();
        report.Info("audio.devices", (choices.Count == 0 ? 0 : choices.Count - 1).ToString());
        for (int i = 0; i < choices.Count; i++)
        {
            var choice = choices[i];
            report.Info($"audio.choice[{i}]", $"{choice.Name} | id={choice.Id ?? "(default)"}{(choice.Available ? "" : " | unavailable")}");
        }
        report.Info("audio.microphoneAccess", MacPermissions.Microphone.ToString());
        return 0;
    }
}
