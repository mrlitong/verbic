namespace Verbic;

// Read-only queries: none of these calls can show a prompt.
sealed class PermissionChecks : ISelfTestSuite
{
    public string Name => "permissions";

    public void Run(Report report)
    {
        bool accessibility = MacPermissions.AccessibilityGranted;
        bool inputMonitoring = MacPermissions.InputMonitoringGranted;
        var microphone = MacPermissions.Microphone;
        report.Info("permissions.accessibility", accessibility.ToString());
        report.Info("permissions.inputMonitoring", inputMonitoring.ToString());
        report.Info("permissions.microphone", microphone.ToString());
        report.Check(Enum.IsDefined(microphone), "microphone authorization is a known AVAuthorizationStatus");
        report.Check(MacPermissions.IsGranted(MacPermission.Accessibility) == accessibility
            && MacPermissions.IsGranted(MacPermission.InputMonitoring) == inputMonitoring
            && MacPermissions.IsGranted(MacPermission.Microphone) == (microphone == MicrophoneAuthorization.Authorized),
            "permission status queries are consistent");
    }
}
