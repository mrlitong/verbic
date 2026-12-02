namespace Verbic;

// Uses a private pasteboard per run and temporary bundle fixtures. Never reads or writes the
// general pasteboard, inspects other applications or posts events.
sealed class InputChecks : ISelfTestSuite
{
    public string Name => "input";

    public void Run(Report report)
    {
        Classification(report);
        FocusRules(report);
        Pasteboard(report);
        report.Check(MacDesktopInput.NativeSyntheticTag == MacDesktopInput.SyntheticTag, "native and managed synthetic event tags match");
        report.Check(!MacDesktopInput.IsKeyCodeDown(-1) && !MacDesktopInput.IsKeyDown(0) && !MacDesktopInput.IsKeyDown(0x07),
            "invalid key codes and unmapped virtual keys are never reported held");
        var invalid = MacDesktopInput.InspectFocus(0);
        report.Check(invalid.Status == MacFocusState.AXErrorIllegalArgument && !invalid.Found && !invalid.Blocked && !invalid.Editable,
            "an invalid process id is rejected without inspecting any application");
    }

    static void Classification(Report report)
    {
        string[] chromium = ["com.google.Chrome", "com.google.Chrome.canary", "com.microsoft.edgemac", "company.thebrowser.Browser",
            "com.brave.Browser", "com.microsoft.VSCode", "com.todesktop.230313mzl4w4u92", "com.electron.lark"];
        report.Check(chromium.All(id => MacDesktopInput.IsChromiumLike(id)), "Chromium browsers and Electron editors are enhanced by bundle id");
        string[] native = ["com.apple.Safari", "com.apple.Terminal", "com.googlecode.iterm2", "com.tencent.xinWeChat", "com.google.Chromecast"];
        report.Check(!native.Any(id => MacDesktopInput.IsChromiumLike(id)) && !MacDesktopInput.IsChromiumLike(null),
            "native applications and look-alike ids are not enhanced");

        string root = Path.Combine(Path.GetTempPath(), "verbic-input-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            string bundle = Path.Combine(root, "Sample.app"), frameworks = Path.Combine(bundle, "Contents", "Frameworks");
            Directory.CreateDirectory(Path.Combine(frameworks, "Sparkle.framework", "Resources"));
            report.Check(!MacDesktopInput.IsChromiumLike("com.example.sample", bundle), "a bundle without Chromium frameworks is not enhanced");
            Directory.CreateDirectory(Path.Combine(frameworks, "Electron Framework.framework"));
            report.Check(MacDesktopInput.IsChromiumLike("com.example.sample", bundle), "an unknown bundle with Electron Framework is enhanced");
            Directory.Delete(Path.Combine(frameworks, "Electron Framework.framework"));
            string resources = Path.Combine(frameworks, "Sample Framework.framework", "Resources");
            Directory.CreateDirectory(resources);
            File.WriteAllBytes(Path.Combine(resources, "chrome_100_percent.pak"), []);
            report.Check(MacDesktopInput.IsChromiumLike("com.example.sample", bundle), "a bundle shipping Chromium resource packs is enhanced");
        }
        finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
    }

    static void FocusRules(Report report)
    {
        var password = MacDesktopInput.ClassifyFocus("AXTextField", "AXSecureTextField", null, null, true, false);
        report.Check(password.Blocked && password.Secure && !password.Editable, "a secure text field blocks delivery");
        var disabled = MacDesktopInput.ClassifyFocus("AXTextArea", null, false, true, true, false);
        report.Check(disabled.Blocked && !disabled.Editable, "a disabled element blocks delivery");
        string[] editors = ["AXTextField", "AXTextArea", "AXComboBox"];
        report.Check(editors.All(role => MacDesktopInput.ClassifyFocus(role, null, true, true, true, false) is { Editable: true, Blocked: false }),
            "text fields, text areas and combo boxes with a settable value are editable");
        report.Check(MacDesktopInput.ClassifyFocus("AXTextArea", null, true, true, false, false) is { Editable: false, Blocked: false },
            "a read-only text view is unknown rather than editable");
        report.Check(MacDesktopInput.ClassifyFocus("AXTextField", null, true, false, true, false) is { Editable: false, Blocked: false },
            "a text field without keyboard focus is not editable");
        string[] writable = ["AXCell", "AXRow", "AXImage", "AXStaticText", "AXWebArea"];
        report.Check(writable.All(role => MacDesktopInput.ClassifyFocus(role, null, true, true, true, false) is { Editable: false, Blocked: false }),
            "writable items that are not text editors (renamable items, cells) are unknown");
        report.Check(MacDesktopInput.ClassifyFocus("AXGroup", null, null, null, false, true) is { Editable: true, Blocked: false },
            "an element inside an editable web region is editable");
    }

    static void Pasteboard(Report report)
    {
        string name = "com.verbic.native-selftest." + Guid.NewGuid().ToString("N");
        try
        {
            report.Check(MacDesktopInput.WriteText(name, "原始内容 original", out long first) && first == MacDesktopInput.PasteboardChangeCount(name),
                "writing text returns the change count it owns");
            report.Check(MacDesktopInput.ReadText(name) == "原始内容 original", "written text reads back as UTF-8");
            using var original = MacDesktopInput.PasteboardSnapshot.Take(name);
            report.Check(original?.Items == 1, "a private pasteboard snapshot captures its item");
            if (original is null) return;
            report.Check(MacDesktopInput.WriteText(name, "转录结果", out long inserted) && inserted > first, "writing the transcript changes the count");
            using (var replaced = MacDesktopInput.PasteboardSnapshot.Take(name))
                report.Check(replaced is not null && !replaced.Matches(original), "a changed pasteboard no longer matches the snapshot");
            long restored = original.Restore(name);
            report.Check(restored > inserted && restored == MacDesktopInput.PasteboardChangeCount(name), "restoring takes a new change count");
            using (var after = MacDesktopInput.PasteboardSnapshot.Take(name))
                report.Check(after is not null && after.Matches(original) && MacDesktopInput.ReadText(name) == "原始内容 original",
                    "the restored pasteboard matches the snapshot item for item");

            using var cleared = EmptySnapshot(name);
            report.Check(cleared?.Items == 0, "an empty pasteboard can be snapshotted");
            MacDesktopInput.WriteText(name, "临时", out _);
            report.Check(cleared is not null && cleared.Restore(name) >= 0 && MacDesktopInput.ReadText(name) is null,
                "restoring an empty snapshot leaves the pasteboard empty");
            original.Dispose();
            original.Dispose();
            report.Check(true, "disposing a snapshot twice is safe");
        }
        finally { MacDesktopInput.ReleasePasteboard(name); }
        report.Check(MacDesktopInput.ReadText("") is null && !MacDesktopInput.ReleasePasteboard("") && !MacDesktopInput.ReleasePasteboard("Apple CFPasteboard general"),
            "test helpers refuse the general pasteboard");
    }

    // An empty snapshot restored onto the private pasteboard clears it.
    static MacDesktopInput.PasteboardSnapshot? EmptySnapshot(string name)
    {
        string scratch = name + ".empty";
        try { return MacDesktopInput.PasteboardSnapshot.Take(scratch); }
        finally { MacDesktopInput.ReleasePasteboard(scratch); }
    }
}
