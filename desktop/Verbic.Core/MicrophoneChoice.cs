namespace Verbic;

// A selectable capture device; Id null means the system default at recording time.
public record MicrophoneChoice(string? Id, string Name, bool Available = true)
{
    // The unlocalized default endpoint name lets UI language changes reuse an enumeration.
    public string? DefaultDeviceName { get; init; }
    public MicrophoneChoice Localized() => Id is not null ? this : !Available
        ? this with { Name = L10n.Get("Microphone.DefaultUnavailable") }
        : DefaultDeviceName is { } name ? this with { Name = L10n.Format("Microphone.DefaultDevice", name) } : this;

    public override string ToString() => Name;
}
