using System.Reflection;
using Verbic;

// Usage: [--report <json path>] [<command> [args...]]. Without a command only the suites
// that need no permission run.
var arguments = args.ToList();
string? reportPath = null;
int reportIndex = arguments.IndexOf("--report");
if (reportIndex >= 0)
{
    if (reportIndex + 1 >= arguments.Count) { Console.Error.WriteLine("--report needs a path."); return 2; }
    reportPath = Path.GetFullPath(arguments[reportIndex + 1]);
    arguments.RemoveRange(reportIndex, 2);
}

var types = typeof(ISelfTestCommand).Assembly.GetTypes().Where(t => t is { IsAbstract: false, IsInterface: false }).ToArray();
var commands = types.Where(t => typeof(ISelfTestCommand).IsAssignableFrom(t))
    .Select(t => (ISelfTestCommand)Activator.CreateInstance(t)!).OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
var suites = types.Where(t => typeof(ISelfTestSuite).IsAssignableFrom(t))
    .Select(t => (ISelfTestSuite)Activator.CreateInstance(t)!).OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();
// Parallel modules add commands in separate files; a name clash must fail loudly.
var duplicate = commands.GroupBy(c => c.Name).FirstOrDefault(g => g.Count() > 1);
if (duplicate is not null) { Console.Error.WriteLine($"Duplicate self-test command: {duplicate.Key}"); return 2; }

if (arguments.Count > 0 && arguments[0] is "help" or "--help" or "-h") { PrintUsage(); return 0; }

var report = new Report();
string commandName = arguments.Count == 0 ? "checks" : arguments[0];
string[] commandArguments = arguments.Skip(1).ToArray();
var selected = arguments.Count == 0 ? null : commands.FirstOrDefault(c => c.Name == commandName);
int exitCode;
try
{
    if (arguments.Count == 0)
    {
        foreach (var suite in suites)
        {
            try { suite.Run(report); }
            catch (Exception error) { report.Check(false, $"{suite.Name} suite completed", error.ToString()); }
        }
        exitCode = report.Failed == 0 ? 0 : 1;
        Console.WriteLine(exitCode == 0 ? $"{report.Passed} checks passed." : $"{report.Failed} of {report.Passed + report.Failed} checks failed.");
    }
    else if (selected is not null)
    {
        exitCode = selected.Run(commandArguments, report);
        if (exitCode == 0 && report.Failed != 0) exitCode = 1;
    }
    else
    {
        Console.Error.WriteLine($"Unknown command: {commandName}");
        PrintUsage();
        exitCode = 2;
    }
}
catch (Exception error)
{
    report.Check(false, $"{commandName} completed", error.ToString());
    exitCode = 1;
}
// Transcript-like text never enters the report; arguments of an unknown command keep only their length.
string[] reportedArguments = selected?.RedactArguments(commandArguments)
    ?? commandArguments.Select(a => $"[arg:{a.Length}]").ToArray();
if (reportPath is not null) report.Write(reportPath, commandName, reportedArguments, exitCode);
return exitCode;

void PrintUsage()
{
    Console.WriteLine("Verbic native self-test");
    Console.WriteLine("Usage: Verbic.MacNativeTests [--report <json path>] [<command> [arguments]]");
    Console.WriteLine();
    Console.WriteLine("Without a command, runs every check that needs no permission:");
    foreach (var suite in suites) Console.WriteLine("  " + suite.Name);
    Console.WriteLine();
    Console.WriteLine("Commands (discovered by reflection: each ISelfTestCommand type in this assembly):");
    foreach (var command in commands) Console.WriteLine("  " + command.Usage);
}
