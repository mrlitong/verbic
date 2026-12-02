using System.Text.Json;
using System.Text.Json.Nodes;
using Verbic;
using Verbic.Localization.Validation;

int checks = 0;
void Check(bool ok, string label) { if (!ok) throw new Exception(label); checks++; Console.WriteLine("PASS " + label); }
// Arguments are the shared core root (language packs) followed by each client root.
string[] roots = args.Select(Path.GetFullPath).ToArray();
string packRoot = roots.Single(r => Directory.Exists(Path.Combine(r, "Localization")) && Directory.GetFiles(Path.Combine(r, "Localization"), "*.json").Length > 0);
// Each root may keep its own exceptions file; the copy below only gives the temporary root the same layout.
string exceptionsFile = roots.Select(r => Path.Combine(r, "Localization", "Validation", "literal-exceptions.json")).First(File.Exists);
var errors = CatalogValidator.Check(roots);
Check(errors.Count == 0, string.Join("\n", errors.DefaultIfEmpty("all packs and source references validated")));
Check(L10n.Languages.Count >= 3, "language discovery from embedded packs");
Check(JsonSerializer.Deserialize<Settings>("{}")!.Language == "zh-Hans", "existing settings keep Simplified Chinese");
Check(L10n.ResolveLanguage("unsupported") == "zh-Hans", "unsupported backup language uses documented default");
int notifications = 0;
L10n.Instance.PropertyChanged += (_, _) => notifications++;
foreach (var pack in L10n.Languages)
{
    L10n.SetLanguage(pack.Culture);
    Check(L10n.Get("TrayMenu.Settings") == pack.Messages["TrayMenu.Settings"].Text, pack.Culture + " resolves selected pack");
    Check(JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(new Settings { Language = pack.Culture }))!.Language == pack.Culture, pack.Culture + " persists selection");
    Check(L10n.Format("VocabularyStore.CsvLineError", 9, "sample").Contains("9") && L10n.Format("VocabularyStore.CsvLineError", 9, "sample").Contains("sample"), pack.Culture + " formats arguments");
    Check(L10n.Get("MainWindow.Weekdays").Split('|').Length == 7, pack.Culture + " weekday labels are complete");
}
Check(notifications >= 2, "language changes notify existing bindings");
try { L10n.Get("Missing.Key"); throw new Exception("Missing key silently accepted"); }
catch (KeyNotFoundException) { Check(true, "missing key fails visibly instead of mixing languages"); }
string temp = Path.Combine(Path.GetTempPath(), "Verbic-localization-" + Guid.NewGuid().ToString("N"));
string client = temp + "-Client";
Directory.CreateDirectory(Path.Combine(temp, "Localization", "Validation"));
try
{
    foreach (var file in Directory.GetFiles(Path.Combine(packRoot, "Localization"), "*.json")) File.Copy(file, Path.Combine(temp, "Localization", Path.GetFileName(file)));
    File.Copy(exceptionsFile, Path.Combine(temp, "Localization", "Validation", "literal-exceptions.json"));
    string path = Path.Combine(temp, "Localization", "en.json"), original = File.ReadAllText(path);
    void Reject(string name, Action<JsonNode> edit, string expected)
    {
        var pack = JsonNode.Parse(original)!; edit(pack); File.WriteAllText(path, pack.ToJsonString());
        Check(CatalogValidator.Check(temp).Any(e => e.Contains(expected)), name);
        File.WriteAllText(path, original);
    }
    Reject("missing translation blocks build", p => p["messages"]!.AsObject().Remove("TrayMenu.Settings"), "missing key");
    Reject("stale source blocks build", p => p["messages"]!["TrayMenu.Settings"]!["source"] = "old source", "source changed");
    Reject("lost argument blocks build", p => p["messages"]!["VocabularyStore.CsvLineError"]!["text"] = "Line {0}", "format arguments differ");
    Reject("malformed format blocks build", p => p["messages"]!["TrayMenu.Settings"]!["text"] = "Bad {", "invalid format");
    Reject("empty translation blocks build", p => p["messages"]!["TrayMenu.Settings"]!["text"] = " ", "empty translation");
    Reject("orphaned translation blocks build", p => p["messages"]!["Removed.Key"] = new JsonObject { ["text"] = "Old", ["source"] = "Old" }, "extra key");
    File.WriteAllText(Path.Combine(temp, "View.xaml"), "<Window><TextBlock Text=\"New hardcoded English\"/></Window>");
    Check(CatalogValidator.Check(temp).Any(e => e.Contains("hardcoded UI text")), "hardcoded English XAML blocked");
    File.Delete(Path.Combine(temp, "View.xaml"));
    File.WriteAllText(Path.Combine(temp, "View.axaml"), "<Window><Button ToolTip.Tip=\"New hardcoded tip\"/></Window>");
    Check(CatalogValidator.Check(temp).Any(e => e.Contains("View.axaml") && e.Contains("hardcoded UI text")), "hardcoded Avalonia attribute text blocked");
    File.WriteAllText(Path.Combine(temp, "View.axaml"), "<Window><TextBlock>New hardcoded English</TextBlock><TextBlock Text=\"{local:Loc Missing.Key}\"/></Window>");
    errors = CatalogValidator.Check(temp);
    Check(errors.Any(e => e.Contains("hardcoded UI text New hardcoded English")) && errors.Any(e => e.Contains("unknown localization key Missing.Key")), "Avalonia element text and unknown Loc keys blocked");
    File.Delete(Path.Combine(temp, "View.axaml"));
    File.WriteAllText(Path.Combine(temp, "View.cs"), "class View { void Show() { label.Text = \"New hardcoded English\"; var text = L10n.Get(\"Missing.Key\"); } }");
    errors = CatalogValidator.Check(temp);
    Check(errors.Any(e => e.Contains("hardcoded UI text")) && errors.Any(e => e.Contains("unknown localization key")), "C# UI literals and unknown keys blocked");
    File.WriteAllText(Path.Combine(temp, "View.cs"), "class View { void Show() { var x = L10n.Format(\"VocabularyStore.CsvLineError\", 9); } }");
    Check(CatalogValidator.Check(temp).Any(e => e.Contains("wrong argument count")), "caller format arity checked");
    File.Delete(Path.Combine(temp, "View.cs"));
    Directory.CreateDirectory(client);
    File.WriteAllText(Path.Combine(client, "View.cs"), "class View { void Show() { label.Text = \"New hardcoded English\"; } }");
    Check(CatalogValidator.Check(temp, client).Any(e => e.StartsWith(Path.GetFileName(client) + "/View.cs:", StringComparison.Ordinal) && e.Contains("hardcoded UI text")), "client roots are scanned with root-qualified paths");
    Check(CatalogValidator.Check(client).Any(e => e.Contains("exactly one root")), "missing language packs block build");
    Directory.Delete(client, true);
    var added = JsonNode.Parse(original)!; added["culture"] = "fr"; added["nativeName"] = "Français";
    File.WriteAllText(Path.Combine(temp, "Localization", "fr.json"), added.ToJsonString());
    Check(CatalogValidator.Check(temp).Count == 0, "additional pack participates without a hardcoded catalog");
}
finally { Directory.Delete(temp, true); if (Directory.Exists(client)) Directory.Delete(client, true); }
Console.WriteLine($"{checks} localization checks passed.");
