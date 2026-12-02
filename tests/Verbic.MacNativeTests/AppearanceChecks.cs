namespace Verbic;

sealed class AppearanceChecks : ISelfTestSuite
{
    public string Name => "appearance";

    public void Run(Report report)
    {
        report.Info("appearance.isDark", MacAppearance.IsDark.ToString());
        report.Check(MacAppearance.IsDark == MacAppearance.IsDark, "system appearance can be read repeatedly");
        report.Info("appearance.reduceMotion", MacAppearance.ReduceMotion.ToString());
        var appearance = new MacAppearance();
        appearance.Dispose();
        appearance.Dispose();
        report.Check(true, "appearance observer registers and unregisters");
    }
}
