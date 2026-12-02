using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Verbic;

// Callback bodies only signal; the owner schedules enumeration after the COM callback returns.
public sealed class MicrophoneNotifications : IMMNotificationClient, IDisposable
{
    readonly MMDeviceEnumerator enumerator = new();
    readonly Action changed;
    int disposed;

    public MicrophoneNotifications(Action changed)
    {
        this.changed = changed;
        try { Marshal.ThrowExceptionForHR(enumerator.RegisterEndpointNotificationCallback(this)); }
        catch { enumerator.Dispose(); throw; }
    }

    void Changed() { if (Volatile.Read(ref disposed) == 0) changed(); }
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Changed();
    public void OnDeviceAdded(string deviceId) => Changed();
    public void OnDeviceRemoved(string deviceId) => Changed();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    { if (flow == DataFlow.Capture && role == Role.Console) Changed(); }
    public void OnPropertyValueChanged(string deviceId, PropertyKey key)
    { if (IsNameProperty(key)) Changed(); }
    internal static bool IsNameProperty(PropertyKey key) => key.Equals(PropertyKeys.PKEY_Device_FriendlyName)
        || key.Equals(PropertyKeys.PKEY_DeviceInterface_FriendlyName);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { Marshal.ThrowExceptionForHR(enumerator.UnregisterEndpointNotificationCallback(this)); }
        finally { enumerator.Dispose(); }
    }
}
