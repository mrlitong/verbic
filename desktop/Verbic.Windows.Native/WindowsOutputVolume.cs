using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Verbic;

internal sealed class WindowsOutputVolume(MMDevice device) : IOutputVolume
{
    readonly Guid context = Guid.NewGuid();
    int changed;
    bool watching;

    public static IOutputVolume Open()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return new WindowsOutputVolume(enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console));
        }
        catch (COMException error) { throw new OutputVolumeException(error.ErrorCode, error); }
    }

    public float Volume
    {
        get
        {
            try { return device.AudioEndpointVolume.MasterVolumeLevelScalar; }
            catch (COMException error) { throw new OutputVolumeException(error.ErrorCode, error); }
        }
        set
        {
            try
            {
                var endpoint = device.AudioEndpointVolume;
                endpoint.NotificationGuid = context;
                endpoint.MasterVolumeLevelScalar = value;
            }
            catch (COMException error) { throw new OutputVolumeException(error.ErrorCode, error); }
        }
    }

    public float Decibels
    {
        get
        {
            try { return device.AudioEndpointVolume.MasterVolumeLevel; }
            catch (COMException) { return float.NaN; } // No readable dB control: keep the original cue.
        }
    }

    public IRecordingSoundPlayback? Play(byte[] wave) => WindowsEndpointSound.Start(device, wave);

    public void WatchChanges()
    {
        device.AudioEndpointVolume.OnVolumeNotification += VolumeChanged;
        watching = true;
    }

    void VolumeChanged(AudioVolumeNotificationData data)
    {
        if (data.EventContext != context) Interlocked.Exchange(ref changed, 1);
    }

    public bool HasChanged => Volatile.Read(ref changed) != 0;

    public void Dispose()
    {
        try
        {
            if (watching) device.AudioEndpointVolume.OnVolumeNotification -= VolumeChanged;
            device.Dispose();
        }
        catch (COMException error) { throw new OutputVolumeException(error.ErrorCode, error); }
    }
}
