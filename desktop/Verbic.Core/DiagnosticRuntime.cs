namespace Verbic;

internal static class DiagnosticRuntime
{
    internal static int Run(string folder, Func<int> run)
    {
        var writer = LocalDiagnostics.For(folder);
        writer.StartSession();
        int fatal = 0;
        void Fatal(Exception? error)
        {
            if (Interlocked.Exchange(ref fatal, 1) != 0) return;
            var value = error is null ? new DiagnosticEvent(DiagnosticArea.Runtime, DiagnosticCode.FatalException) { Error = DiagnosticError.Other }
                : DiagnosticEvent.FailureEvent(DiagnosticArea.Runtime, error) with { Code = DiagnosticCode.FatalException };
            writer.Record(value);
            writer.FlushAsync().GetAwaiter().GetResult();
        }
        UnhandledExceptionEventHandler handler = (_, e) => Fatal(e.ExceptionObject as Exception);
        EventHandler<UnobservedTaskExceptionEventArgs> unobserved = (_, e) =>
        {
            // Notification can be delayed until task collection. Preserve the runtime's exception policy;
            // this is not a fatal event and SetObserved is deliberately not called.
            writer.Record(DiagnosticEvent.FailureEvent(DiagnosticArea.Runtime, e.Exception.GetBaseException()) with { Code = DiagnosticCode.UnobservedTaskException });
        };
        AppDomain.CurrentDomain.UnhandledException += handler;
        TaskScheduler.UnobservedTaskException += unobserved;
        try
        {
            int result = run();
            if (Volatile.Read(ref fatal) == 0) writer.EndSessionAsync().GetAwaiter().GetResult();
            return result;
        }
        catch (Exception error) { Fatal(error); throw; }
        finally { AppDomain.CurrentDomain.UnhandledException -= handler; TaskScheduler.UnobservedTaskException -= unobserved; }
    }
}
