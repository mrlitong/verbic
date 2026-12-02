namespace Verbic;

// Uses a unique keychain service per run; the real Verbic/DashScope item is never read or written.
sealed class KeyStoreChecks : ISelfTestSuite
{
    public string Name => "keystore";

    public void Run(Report report)
    {
        report.Check(MacKeyStore.Instance.Service == "Verbic/DashScope" && MacKeyStore.Instance.Account == Environment.UserName,
            "the application credential uses service Verbic/DashScope and the current user");
        var interactive = MacKeyStore.Instance.Interactive;
        report.Check(!MacKeyStore.Instance.AllowUserInteraction && interactive.AllowUserInteraction
            && interactive.Service == MacKeyStore.Instance.Service && interactive.Account == MacKeyStore.Instance.Account,
            "background reads never show a keychain prompt; the interactive store names the same item");

        var store = new MacKeyStore($"Verbic/NativeSelfTest/{Guid.NewGuid():N}", Environment.UserName);
        try
        {
            report.Check(store.Load(throwOnError: true) is null, "a missing isolated item loads as null without throwing");
            store.Save("  first-test-key\r\n");
            report.Check(store.Load() == "first-test-key", "saved keys are trimmed and read back");
            report.Check(store.Interactive.Load(throwOnError: true) == "first-test-key", "an interactive read returns the same item");
            store.Save("第二个-test-key-🔑");
            report.Check(store.Load(throwOnError: true) == "第二个-test-key-🔑", "saving again replaces the key and keeps UTF-8 text");
            IKeyStore keys = store;
            keys.Save(null);
            report.Check(keys.Load() is null, "saving null deletes the item");
            keys.Save(null);
            report.Check(true, "deleting a missing item does not throw");
        }
        finally
        {
            try { store.Save(null); } catch (Exception error) { report.Check(false, "isolated keychain item cleaned up", error.Message); }
        }

        const int interactionNotAllowed = -25308;
        report.Check(MacKeyStore.ReadResult(interactionNotAllowed, 0, throwOnError: false) is null, "other keychain failures load as null by default");
        MacKeychainException? failure = null;
        try { MacKeyStore.ReadResult(interactionNotAllowed, 0, throwOnError: true); }
        catch (MacKeychainException error) { failure = error; }
        report.Check(failure?.Status == interactionNotAllowed && failure.Message.Contains("OSStatus -25308"),
            "with throwOnError other failures raise an exception carrying the OSStatus", failure?.Message);
        report.Check(MacKeyStore.ReadResult(-25300, 0, throwOnError: true) is null, "item-not-found never throws");
    }
}
