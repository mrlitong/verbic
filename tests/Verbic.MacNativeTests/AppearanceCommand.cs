namespace Verbic;

sealed class AppearanceCommand : ISelfTestCommand
{
    public string Name => "appearance";
    public string Usage => "appearance [--watch <seconds>]   prints Dark/Light and, with --watch, every change";

    public int Run(string[] args, Report report)
    {
        double seconds = 0;
        if (args.Length != 0 && (args.Length != 2 || args[0] != "--watch" || !double.TryParse(args[1], System.Globalization.CultureInfo.InvariantCulture, out seconds) || seconds <= 0))
        {
            Console.Error.WriteLine("Usage: " + Usage);
            return 2;
        }
        report.Info("appearance.isDark", MacAppearance.IsDark.ToString());
        if (seconds == 0) return 0;

        int changes = 0;
        using var appearance = new MacAppearance();
        appearance.Changed += dark =>
        {
            Interlocked.Increment(ref changes);
            report.Info("appearance.changed", dark ? "Dark" : "Light");
        };
        // Changes are delivered by the main run loop, which this thread runs while watching.
        report.Check(MacNative.RunMainLoop(TimeSpan.FromSeconds(seconds)), "watched appearance on the main run loop");
        report.Info("appearance.changes", changes.ToString());
        return 0;
    }
}
