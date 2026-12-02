using System.Threading.Channels;

namespace Verbic;

// The prefix belongs to the same capture, before confirmation. It is immutable at handoff;
// subsequent audio uses the existing bounded upload queue. Only recognition reads this reader.
internal sealed class PrefixAudioReader(IReadOnlyList<byte[]> prefix, ChannelReader<byte[]> live) : ChannelReader<byte[]>
{
    int index;
    public override bool TryRead(out byte[] item)
    {
        if (index < prefix.Count) { item = prefix[index++]; return true; }
        return live.TryRead(out item!);
    }
    public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
        => index < prefix.Count ? ValueTask.FromResult(true) : live.WaitToReadAsync(cancellationToken);
}
