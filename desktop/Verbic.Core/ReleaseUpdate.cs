using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace Verbic;

internal sealed record ReleaseAsset(string Name, long Size, string Sha256);
internal sealed record ReleaseManifest(string Product, string Channel, string Version, ReleaseAsset Windows, ReleaseAsset Mac, string Appcast);
internal sealed record SignedRelease(string Payload, string Signature);
internal sealed record PendingUpdate(ReleaseManifest Manifest, string Package, string Envelope);

internal sealed class ReleaseUpdate : IDisposable
{
#if VERBIC_STABLE
    public static bool Stable => true;
#else
    public static bool Stable => false;
#endif
    public static Version Current => Version.Parse(typeof(ReleaseUpdate).Assembly.GetName().Version!.ToString(3));
    public static string Build => typeof(ReleaseUpdate).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    internal const string Marker = "<!-- verbic-update-v1 ";
    internal const string WindowsFile = "Verbic-Windows-x64.msi", MacFile = "Verbic-Mac-arm64.dmg";
    static readonly byte[] PublicKey = ReadKey();
    readonly HttpClient http;
    readonly string folder;
    readonly bool mac;
    internal static string PendingPointer(string folder) => Path.Combine(folder, "pending.json");
    internal string Pointer => PendingPointer(folder);

    public ReleaseUpdate(string folder, bool mac, HttpMessageHandler? handler = null)
    {
        this.folder = folder;
        this.mac = mac;
        http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false });
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Verbic-Updater");
        http.Timeout = Timeout.InfiniteTimeSpan;
    }

    static byte[] ReadKey()
    {
        using var reader = new StreamReader(typeof(ReleaseUpdate).Assembly.GetManifestResourceStream("Verbic.UpdatePublicKey")!);
        return Convert.FromBase64String(reader.ReadToEnd());
    }

    internal static ReleaseManifest Verify(string envelope) => Verify(envelope, PublicKey);

    internal static ReleaseManifest Verify(string envelope, byte[] publicKey)
    {
        var signed = JsonSerializer.Deserialize<SignedRelease>(envelope) ?? throw new InvalidDataException();
        var bytes = Convert.FromBase64String(signed.Payload);
        var sig = Convert.FromBase64String(signed.Signature);
        if (sig.Length != 64 || !Ed25519.Verify(sig, 0, publicKey, 0, bytes, 0, bytes.Length))
            throw new InvalidDataException();
        var m = JsonSerializer.Deserialize<ReleaseManifest>(bytes) ?? throw new InvalidDataException();
        if (m.Product != "Verbic" || m.Channel != "stable" || !Version.TryParse(m.Version, out var v) ||
            v.Build < 0 || v.Revision >= 0 || v.ToString(3) != m.Version ||
            !Valid(m.Windows, WindowsFile) || !Valid(m.Mac, MacFile) || string.IsNullOrEmpty(m.Appcast))
            throw new InvalidDataException();
        return m;
    }

    static bool Valid(ReleaseAsset? a, string name) => a is { Size: > 0 and <= 536870912 } &&
        a.Name == name && a.Sha256 is { Length: 64 } && a.Sha256.All(Uri.IsHexDigit);

    PendingUpdate Locate(ReleaseManifest manifest, string envelope) => new(manifest,
        Path.Combine(folder, manifest.Version, mac ? MacFile : WindowsFile), envelope);

    public PendingUpdate? ReadPending()
    {
        if (!File.Exists(Pointer)) return null;
        var envelope = File.ReadAllText(Pointer);
        var manifest = Verify(envelope);
        return Version.Parse(manifest.Version) > Current ? Locate(manifest, envelope) : null;
    }

    public void Consume() => File.Delete(Pointer);

    public async Task<PendingUpdate?> CheckAsync(Action<string> downloading, CancellationToken token)
    {
        using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
        check.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await http.GetAsync("https://api.github.com/repos/mrlitong/verbic/releases/latest", HttpCompletionOption.ResponseHeadersRead, check.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(256 * 1024, check.Token);
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(check.Token));
        var release = document.RootElement;
        var body = release.GetProperty("body").GetString() ?? "";
        int start = body.IndexOf(Marker, StringComparison.Ordinal);
        int end = start < 0 ? -1 : body.IndexOf(" -->", start + Marker.Length, StringComparison.Ordinal);
        if (end < 0) throw new InvalidDataException();
        string envelope = body[(start + Marker.Length)..end];
        var manifest = Verify(envelope);
        if (release.GetProperty("tag_name").GetString() != "v" + manifest.Version ||
            release.GetProperty("prerelease").GetBoolean() || release.GetProperty("draft").GetBoolean()) throw new InvalidDataException();
        if (Version.Parse(manifest.Version) <= Current) return null;
        var update = Locate(manifest, envelope);
        var asset = mac ? manifest.Mac : manifest.Windows;
        downloading(manifest.Version);
        using var download = CancellationTokenSource.CreateLinkedTokenSource(token);
        download.CancelAfter(TimeSpan.FromMinutes(10));
        string directory = Path.GetDirectoryName(update.Package)!;
        Directory.CreateDirectory(directory);
        string part = update.Package + ".partial";
        try
        {
            using var package = await DownloadFromGitHub(manifest.Version, asset.Name, download.Token);
            package.EnsureSuccessStatusCode();
            await using var input = await package.Content.ReadAsStreamAsync(download.Token);
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
            {
                byte[] buffer = new byte[65536];
                int count;
                while ((count = await input.ReadAsync(buffer, download.Token)) > 0)
                {
                    if (output.Length + count > asset.Size) throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, count), download.Token);
                }
            }
            await using (var verified = await OpenVerifiedAsync(part, asset, download.Token)) { }
            download.Token.ThrowIfCancellationRequested();
            File.Move(part, update.Package, true);
            await File.WriteAllTextAsync(Pointer + ".tmp", envelope, download.Token);
            File.Move(Pointer + ".tmp", Pointer, true);
            return update;
        }
        finally { File.Delete(part); }
    }

    async Task<HttpResponseMessage> DownloadFromGitHub(string version, string name, CancellationToken token)
    {
        var url = new Uri($"https://github.com/mrlitong/verbic/releases/download/v{version}/{name}");
        for (int redirects = 0; redirects <= 4; redirects++)
        {
            var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is < 300 or >= 400) return response;
            var next = response.Headers.Location;
            response.Dispose();
            if (next is null) throw new InvalidDataException();
            url = new Uri(url, next);
            if (url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || !string.IsNullOrEmpty(url.UserInfo) ||
                (url.Host != "github.com" && !url.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException();
        }
        throw new InvalidDataException();
    }

    public void CleanInstalledPackages()
    {
        if (!Directory.Exists(folder)) return;
        foreach (string dir in Directory.EnumerateDirectories(folder))
        {
            string name = Path.GetFileName(dir);
            if (!Version.TryParse(name, out var v) || v.ToString() != name || v > Current) continue;
            string file = Path.Combine(dir, mac ? MacFile : WindowsFile);
            File.Delete(file);
            File.Delete(file + ".partial");
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
    }

    public static async Task<FileStream> OpenVerifiedAsync(string path, ReleaseAsset asset, CancellationToken token)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        try
        {
            if (stream.Length != asset.Size || !Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public static bool ExpectedFailure(Exception e) => e is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException
        or OperationCanceledException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException;
    public void Dispose() => http.Dispose();
}
