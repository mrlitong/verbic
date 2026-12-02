using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Text;

namespace Verbic;

internal static class MacUpdate
{
    static string App => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../.."));
    static string Helper => Path.Combine(App, "Contents/MacOS/VerbicUpdate");
    public static bool CanInstall()
    {
        if (!File.Exists(Helper) ||
            App.Contains("/AppTranslocation/", StringComparison.Ordinal)) return false;
        using var probe = Process.Start(new ProcessStartInfo(Helper) { UseShellExecute = false, ArgumentList = { "--can-install", App } });
        return probe is not null && probe.WaitForExit(2000) && probe.ExitCode == 0;
    }

    public static async Task Install(PendingUpdate update, bool quiet, string label, bool dark, CancellationToken token)
    {
        using var image = await ReleaseUpdate.OpenVerifiedAsync(update.Package, update.Manifest.Mac, token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string route = "/" + Guid.NewGuid().ToString("N") + "/";
        string feed = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{route}appcast.xml";
        using var serving = CancellationTokenSource.CreateLinkedTokenSource(token);
        var server = Serve(listener, route, Convert.FromBase64String(update.Manifest.Appcast), image, serving.Token);
        try
        {
            await UpdateHandoff.Start(Helper, [App, feed, update.Manifest.Version, SoftwareUpdates.LockPath,
                Environment.ProcessId.ToString(), quiet ? "tray" : "window", label, dark ? "dark" : "light"], token);
        }
        finally
        {
            serving.Cancel();
            try { await server; } catch (OperationCanceledException) when (serving.IsCancellationRequested) { }
        }
    }

    static async Task Serve(TcpListener listener, string route, byte[] xml, FileStream image, CancellationToken token)
    {
        while (true)
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
            string? line = await reader.ReadLineAsync(token);
            string? target = line?.Split(' ') is ["GET", var path, _] ? path : null;
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            bool feed = target == route + "appcast.xml";
            if (!feed && target != route + ReleaseUpdate.MacFile)
            {
                await stream.WriteAsync("HTTP/1.1 404 Not Found\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), token);
                continue;
            }
            var header = $"HTTP/1.1 200 OK\r\nContent-Type: {(feed ? "application/xml" : "application/octet-stream")}\r\nContent-Length: {(feed ? xml.Length : image.Length)}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
            if (feed) await stream.WriteAsync(xml, token);
            else { image.Position = 0; await image.CopyToAsync(stream, token); }
        }
    }
}
