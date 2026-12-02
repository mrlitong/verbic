using System.Text;
using System.Text.Json;
using Verbic;

string folder = Path.Combine(Path.GetTempPath(), "verbic-dictionary-" + Guid.NewGuid());
Directory.CreateDirectory(folder);
int checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine("PASS " + name); checks++;
}
void Reject(Action action, string message)
{
    try { action(); }
    catch (InvalidDataException error) { Check(error.Message.Contains(message), "reject: " + message); return; }
    throw new Exception("Expected rejection: " + message);
}
try
{
    string path = Path.Combine(folder, "dictionary.json");
    var store = new VocabularyStore(path); store.Load();
    Check(store.Words.Count == 0, "new users have an empty personal dictionary");
    Check(store.Add(["  琢言  ", "Codex", "Codex", "", "Image Gen", "ImageGen", "codex"]) == 5,
        "trim, skip blanks, exact deduplication, preserve case and word spacing");
    var reloaded = new VocabularyStore(path); reloaded.Load();
    Check(reloaded.Words.SequenceEqual(store.Words), "edits survive restart");
    var originalOrder = store.Words.ToArray();
    Check(store.Add(["Newest"]) == 1 && store.Words.SequenceEqual(new[] { "Newest" }.Concat(originalOrder)),
        "new word precedes existing words without reversing their order");
    reloaded.Load();
    Check(reloaded.Words.SequenceEqual(store.Words), "newest-first order survives restart");
    var beforeDuplicate = File.ReadAllText(path);
    Check(store.Add(["Codex"]) == 0 && File.ReadAllText(path) == beforeDuplicate,
        "adding an existing word does not move it or rewrite storage");
    var beforeImport = store.Words.ToArray();
    string csv = Path.Combine(folder, "words.CSV");
    File.WriteAllText(csv, "\"新词\"\r\n\nCodex\r\n\"a,b\"\r\n\"say \"\"hello\"\"\"\r\n新词\r\n", new UTF8Encoding(true));
    Check(store.ImportCsv(csv, out int duplicates) == 3 && duplicates == 2,
        "CSV BOM, CRLF, blanks, quotes, escaped quotes and duplicates");
    Check(store.Words.Contains("a,b") && store.Words.Contains("say \"hello\""), "CSV quoted values preserved");
    Check(store.Words.SequenceEqual(new[] { "新词", "a,b", "say \"hello\"" }.Concat(beforeImport)),
        "CSV prepends new words in file order and leaves existing duplicates in place");
    reloaded.Load();
    Check(reloaded.Words.SequenceEqual(store.Words), "import order survives restart");
    string before = File.ReadAllText(path);
    File.WriteAllText(csv, "不能部分保存\nfirst,second\n");
    Reject(() => store.ImportCsv(csv, out _), "第 2 行");
    Check(File.ReadAllText(path) == before && !store.Words.Contains("不能部分保存"), "multi-column import is atomic");
    File.WriteAllText(csv, "不能部分保存\n\"broken quote\n");
    Reject(() => store.ImportCsv(csv, out _), "第 2 行");
    Check(File.ReadAllText(path) == before, "malformed CSV does not change disk");
    File.WriteAllText(csv, "\"two\nlines\"\n");
    Reject(() => store.ImportCsv(csv, out _), "第 1 行");
    Reject(() => store.ImportCsv(Path.Combine(folder, "words.txt"), out _), "CSV 文件");
    File.WriteAllBytes(csv, [0xff, 0x81, 0x80]);
    Reject(() => store.ImportCsv(csv, out _), "UTF-8");
    File.WriteAllText(csv, "UTF16词条\r\n", Encoding.Unicode);
    Check(store.ImportCsv(csv, out _) == 1, "UTF-16 BOM from spreadsheet export");
    Reject(() => store.Add([new string('词', 16)]), "15 个字符");
    Reject(() => store.Add(["one two three four five six seven eight"]), "7 个");
    Reject(() => store.Add(["a\tb"]), "控制字符");
    Check(store.Add([new string('词', 15), "one two three four five six seven"]) == 2, "length boundaries accepted");
    var full = new VocabularyStore(Path.Combine(folder, "full.json"));
    Check(full.Add(Enumerable.Range(0, 2000).Select(i => "term" + i)) == 2000, "2000 terms accepted");
    Check(full.Add(["term0"]) == 0, "duplicates at capacity accepted");
    Reject(() => full.Add(["extra"]), "2000");
    Check(full.Words.Count == 2000, "capacity rejection retains data");
    await using (var fullSession = new DashScopeSession("test-key", true, full.Snapshot(), ["public context"]))
    {
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(fullSession.CreateStartPayload()));
        var sent = payload.RootElement.GetProperty("parameters").GetProperty("vocabulary");
        Check(sent.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(full.Words.Order()),
            "all 2000 dictionary entries sent alongside context without selection");
    }
    var vocabulary = store.Snapshot();
    await using var session = new DashScopeSession("test-key", true, vocabulary);
    vocabulary.Clear(); store.Remove("Codex");
    using var request = JsonDocument.Parse(JsonSerializer.Serialize(session.CreateStartPayload()));
    var parameters = request.RootElement.GetProperty("parameters");
    Check(parameters.GetProperty("vocabulary").GetProperty("Codex").GetInt32() == 4,
        "request uses independent recording-start snapshot with weight 4");
    Check(parameters.GetProperty("disfluency_removal_enabled").GetBoolean() && parameters.GetProperty("intermediate_result_enabled").GetBoolean(),
        "hotwords preserve polish and streaming parameters");
    Check(!store.Snapshot().ContainsKey("Codex"), "deletion applies to the next recording");
    var afterDelete = new VocabularyStore(path); afterDelete.Load();
    Check(!afterDelete.Words.Contains("Codex"), "deletion persists");
    var edits = new VocabularyStore(Path.Combine(folder, "edits.json"));
    edits.Add(["first", "middle", "last"]);
    var beforeEdit = edits.Snapshot();
    edits.Rename("middle", "  renamed  ");
    Check(edits.Words.SequenceEqual(new[] { "first", "renamed", "last" }), "rename trims and preserves position");
    Check(beforeEdit.ContainsKey("middle") && !beforeEdit.ContainsKey("renamed") && edits.Snapshot().ContainsKey("renamed"), "rename only affects subsequent recognition snapshots");
    Reject(() => edits.Rename("renamed", "first"), "已在词典");
    Reject(() => edits.Rename("renamed", "  "), "请输入");
    Reject(() => edits.Rename("renamed", new string('词', 16)), "15 个字符");
    var editReload = new VocabularyStore(Path.Combine(folder, "edits.json")); editReload.Load();
    Check(editReload.Words.SequenceEqual(edits.Words), "rename persists and rejected edits leave data intact");
    edits.RemoveMany(["first", "last"]);
    editReload.Load();
    Check(editReload.Words.SequenceEqual(new[] { "renamed" }), "batch deletion persists only selected removals");
    await using var empty = new DashScopeSession("test-key", false, new Dictionary<string, int>());
    using var emptyRequest = JsonDocument.Parse(JsonSerializer.Serialize(empty.CreateStartPayload()));
    Check(!emptyRequest.RootElement.GetProperty("parameters").TryGetProperty("vocabulary", out _), "empty dictionary omits optional vocabulary");
    string blocked = Path.Combine(folder, "file-not-directory"); File.WriteAllText(blocked, "block");
    var unwritable = new VocabularyStore(Path.Combine(blocked, "dictionary.json"));
    bool failed = false;
    try { unwritable.Add(["unsaved"]); } catch (IOException) { failed = true; }
    Check(failed && unwritable.Words.Count == 0, "save failure does not publish unsaved entries");
    Console.WriteLine($"{checks} checks passed.");
}
finally { Directory.Delete(folder, recursive: true); }
