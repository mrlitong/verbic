using System.Text.Json;

namespace Verbic;

// A command is selected by name on the command line. Commands may need permissions or
// hardware, so they only run when asked for explicitly. Implementations are discovered by
// reflection; add a new file instead of editing a shared list.
interface ISelfTestCommand
{
    string Name { get; }
    string Usage { get; }
    int Run(string[] args, Report report);

    // The report records arguments; a command that takes user text returns a redacted copy.
    string[] RedactArguments(string[] args) => args;
}

// A suite runs in the default (argument-free) pass and must not prompt for permissions,
// touch hardware or read real user data.
interface ISelfTestSuite
{
    string Name { get; }
    void Run(Report report);
}

// Collects check results and observations; thread-safe because native callbacks may report.
sealed class Report
{
    readonly object gate = new();
    readonly List<(string Name, bool Ok, string? Detail)> checks = [];
    readonly List<(DateTimeOffset Time, string Name, string Value)> info = [];
    readonly DateTimeOffset started = DateTimeOffset.Now;

    // Prepended to every check and info name, so a command run inside the guide keeps its own
    // field names under a step prefix. Set only between runs, when no callback is reporting.
    public string Prefix { get; set; } = "";

    public int Passed { get { lock (gate) return checks.Count(c => c.Ok); } }
    public int Failed { get { lock (gate) return checks.Count(c => !c.Ok); } }

    public bool Check(bool ok, string name, string? detail = null)
    {
        lock (gate)
        {
            name = Prefix + name;
            checks.Add((name, ok, detail));
            Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (ok || detail is null ? "" : ": " + detail));
        }
        return ok;
    }

    public void Info(string name, string value)
    {
        lock (gate)
        {
            name = Prefix + name;
            info.Add((DateTimeOffset.Now, name, value));
            Console.WriteLine($"INFO {name}: {value}");
        }
    }

    // The latest value recorded under the full name (prefix included), or null.
    public string? Value(string name)
    {
        lock (gate)
        {
            for (int i = info.Count - 1; i >= 0; i--)
                if (info[i].Name == name) return info[i].Value;
            return null;
        }
    }

    public void Write(string path, string command, string[] arguments, int exitCode)
    {
        lock (gate)
        {
            string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
            if (folder is not null) Directory.CreateDirectory(folder);
            using var stream = File.Create(path);
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();
            json.WriteString("command", command);
            json.WriteStartArray("arguments");
            foreach (var argument in arguments) json.WriteStringValue(argument);
            json.WriteEndArray();
            json.WriteString("process", Environment.ProcessPath);
            json.WriteString("startedAt", started);
            json.WriteString("finishedAt", DateTimeOffset.Now);
            json.WriteNumber("exitCode", exitCode);
            json.WriteBoolean("ok", exitCode == 0);
            json.WriteNumber("passed", checks.Count(c => c.Ok));
            json.WriteNumber("failed", checks.Count(c => !c.Ok));
            json.WriteStartArray("checks");
            foreach (var (name, ok, detail) in checks)
            {
                json.WriteStartObject();
                json.WriteString("name", name);
                json.WriteBoolean("ok", ok);
                if (detail is not null) json.WriteString("detail", detail);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteStartArray("info");
            foreach (var (time, name, value) in info)
            {
                json.WriteStartObject();
                json.WriteString("time", time);
                json.WriteString("name", name);
                json.WriteString("value", value);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
    }
}
