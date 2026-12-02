using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;

namespace Verbic;

// Personal data stays outside the application package. Each successful edit is saved immediately.
public sealed class VocabularyStore(string path)
{
    public const int Limit = 2000;
    public const int Weight = 4;
    string[] words = [];
    public event Action? Changed;
    public IReadOnlyList<string> Words => Array.AsReadOnly(words);

    public void Load()
    {
        if (!File.Exists(path)) return;
        var stored = JsonSerializer.Deserialize<string[]>(File.ReadAllText(path))
            ?? throw new InvalidDataException(L10n.Get("VocabularyStore.InvalidFile"));
        words = ValidatedWords(stored);
    }

    internal static string[] ValidatedWords(IEnumerable<string> entries)
    {
        var result = Normalize(entries).Distinct(StringComparer.Ordinal).ToArray();
        CheckCount(result.Length);
        return result;
    }

    public int Add(IEnumerable<string> entries)
    {
        var addedWords = Normalize(entries).Except(words, StringComparer.Ordinal).ToArray();
        var next = addedWords.Concat(words).ToArray();
        CheckCount(next.Length);
        int added = next.Length - words.Length;
        if (added > 0) Save(next);
        return added;
    }

    public void Remove(string word) => Save(words.Where(item => item != word).ToArray());

    public void Rename(string original, string replacement)
    {
        string word = replacement.Trim();
        if (word.Length == 0) throw new InvalidDataException(L10n.Get("VocabularyStore.EnterWord"));
        Validate(word);
        int index = Array.IndexOf(words, original);
        if (index < 0) throw new InvalidDataException(L10n.Get("VocabularyStore.WordGone"));
        if (word == original) return;
        if (words.Contains(word, StringComparer.Ordinal)) throw new InvalidDataException(L10n.Get("VocabularyStore.DuplicateWord"));
        var next = (string[])words.Clone();
        next[index] = word;
        Save(next);
    }

    public void RemoveMany(IEnumerable<string> selected)
    {
        var removed = selected.ToHashSet(StringComparer.Ordinal);
        Save(words.Where(word => !removed.Contains(word)).ToArray());
    }

    public Dictionary<string, int> Snapshot() => words.ToDictionary(word => word, _ => Weight, StringComparer.Ordinal);

    void Save(string[] next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(next, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(path + ".tmp", path, true);
        words = next;
        Changed?.Invoke();
    }

    static void CheckCount(int count)
    {
        if (count > Limit) throw new InvalidDataException(L10n.Format("VocabularyStore.CapacityExceeded", Limit));
    }

    static IEnumerable<string> Normalize(IEnumerable<string> entries)
    {
        foreach (string entry in entries)
        {
            string word = entry.Trim();
            if (word.Length == 0) continue;
            Validate(word);
            yield return word;
        }
    }

    static void Validate(string word)
    {
        if (word.Any(char.IsControl)) throw new InvalidDataException(L10n.Get("VocabularyStore.SingleLineOnly"));
        // DashScope hotword limits: mixed/non-ASCII <= 15 characters; ASCII <= 7 space-separated parts.
        if (word.Any(c => c > 127))
        {
            if (word.EnumerateRunes().Count() > 15) throw new InvalidDataException(L10n.Format("VocabularyStore.NonAsciiTooLong", word));
        }
        else if (word.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 7)
            throw new InvalidDataException(L10n.Format("VocabularyStore.AsciiTooLong", word));
    }

    public int ImportCsv(string csvPath, out int duplicates)
    {
        if (!string.Equals(Path.GetExtension(csvPath), ".csv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L10n.Get("VocabularyStore.SelectCsv"));
        var entries = new List<string>();
        try
        {
            using var stream = File.OpenRead(csvPath);
            using var parser = new TextFieldParser(stream, new UTF8Encoding(false, true), detectEncoding: true);
            parser.TextFieldType = FieldType.Delimited;
            parser.SetDelimiters(",");
            parser.HasFieldsEnclosedInQuotes = true;
            parser.TrimWhiteSpace = true;
            while (!parser.EndOfData)
            {
                long line = parser.LineNumber;
                string[] fields = parser.ReadFields()!;
                if (fields.Length != 1) throw new InvalidDataException(L10n.Format("VocabularyStore.CsvMultipleColumns", line));
                string word = fields[0].Trim();
                if (word.Length == 0) continue;
                try { Validate(word); }
                catch (InvalidDataException error) { throw new InvalidDataException(L10n.Format("VocabularyStore.CsvLineError", line, error.Message), error); }
                entries.Add(word);
            }
        }
        catch (MalformedLineException error) { throw new InvalidDataException(L10n.Format("VocabularyStore.CsvMalformed", error.LineNumber), error); }
        catch (DecoderFallbackException error) { throw new InvalidDataException(L10n.Get("VocabularyStore.CsvEncoding"), error); }
        int added = Add(entries);
        duplicates = entries.Count - added;
        return added;
    }
}
