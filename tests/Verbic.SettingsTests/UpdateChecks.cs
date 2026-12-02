using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Verbic;

internal static class UpdateChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        var key = new byte[32];
        Ed25519.GeneratePublicKey(seed, 0, key, 0);
        var asset = new ReleaseAsset(ReleaseUpdate.WindowsFile, 4, new string('0', 64));
        var manifest = new ReleaseManifest("Verbic", "stable", "1.0.2", asset,
            asset with { Name = ReleaseUpdate.MacFile }, "appcast");
        string Envelope(ReleaseManifest m, bool tamper)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(m), signature = new byte[64];
            Ed25519.Sign(seed, 0, bytes, 0, bytes.Length, signature, 0);
            if (tamper) bytes[^1] ^= 1;
            return JsonSerializer.Serialize(new SignedRelease(Convert.ToBase64String(bytes), Convert.ToBase64String(signature)));
        }
        bool Reject(string value, byte[] pub)
        {
            try { ReleaseUpdate.Verify(value, pub); return false; }
            catch (InvalidDataException) { return true; }
        }
        var signed = Envelope(manifest, false);
        check(ReleaseUpdate.Verify(signed, key) == manifest, "authenticated stable release binds version and both packages");
        check(Reject(Envelope(manifest, true), key), "edited release payload is rejected");
        check(Reject(signed, RandomNumberGenerator.GetBytes(32)), "another publisher cannot authorize updates");
        check(Reject(Envelope(manifest with { Channel = "dev" }, false), key), "development feed cannot update stable");
        check(Reject(Envelope(manifest with { Windows = asset with { Name = "../test.exe" } }, false), key), "a signed manifest cannot select a different installation target");
        check(Reject(Envelope(manifest with { Version = "1.0.2.4" }, false), key), "MSI and bundle versions have exactly three components");
        check(JsonSerializer.Deserialize<Settings>("{}")!.AutomaticUpdates, "legacy settings default to automatic checks");
    }
}
