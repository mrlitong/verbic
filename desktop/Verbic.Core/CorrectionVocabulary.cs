using System.IO;
using System.IO.Compression;
using System.Text;

namespace Verbic;

// Request-local recall only: the model still decides whether a similar-sounding word is wrong.
// No user vocabulary is stored here. The immutable readings are derived from Unicode Unihan.
internal static class CorrectionVocabulary
{
    internal const int MixedLimit = 32, TotalLimit = 64;
    const int UnmatchedReserve = 8;
    static readonly Dictionary<Rune, string[]> readings = LoadReadings();

    internal static string[] Select(string transcript, IReadOnlyList<string> vocabulary, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (vocabulary.Count == 0) return [];
        var sounds = transcript.EnumerateRunes().Select(Sounds).ToArray();
        var positions = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < sounds.Length; i++)
            foreach (string sound in sounds[i])
            {
                if (!positions.TryGetValue(sound, out var list)) positions[sound] = list = [];
                list.Add(i);
            }
        bool Matches(Rune[] word)
        {
            var wanted = word.Select(Sounds).ToArray();
            if (wanted.Length == 0) return false;
            foreach (string first in wanted[0])
            {
                if (!positions.TryGetValue(first, out var starts)) continue;
                foreach (int start in starts)
                {
                    token.ThrowIfCancellationRequested();
                    if (start + wanted.Length > sounds.Length) continue;
                    int i = 1;
                    for (; i < wanted.Length; i++)
                        if (!wanted[i].Any(sounds[start + i].Contains)) break;
                    if (i == wanted.Length) return true;
                }
            }
            return false;
        }
        var chinese = new List<(string Word, int Score)>();
        var mixed = new List<(string Word, int Score)>();
        foreach (string word in vocabulary)
        {
            token.ThrowIfCancellationRequested();
            var runes = word.EnumerateRunes().ToArray();
            bool isChinese = runes.All(IsHan);
            int score = transcript.Contains(word, StringComparison.OrdinalIgnoreCase) ? 3 : 0;
            if (score == 0)
            {
                if (isChinese) score = Matches(runes) ? 2 : 0;
                else
                {
                    // Mixed terms can be recalled by any contiguous Chinese component.
                    for (int i = 0; i < runes.Length; i++)
                    {
                        if (!IsHan(runes[i])) continue;
                        int start = i;
                        while (i < runes.Length && IsHan(runes[i])) i++;
                        if (Matches(runes[start..i])) { score = 2; break; }
                    }
                }
            }
            if (!isChinese) mixed.Add((word, score));
            else if (score > 0) chinese.Add((word, score));
        }
        // Small English/mixed dictionaries survive Chinese-only ASR (e.g. sudo -> 速度).
        // Large ones reserve eight slots for that case; ties keep dictionary order.
        var matched = mixed.Where(x => x.Score > 0).OrderByDescending(x => x.Score).ToArray();
        var unmatched = mixed.Where(x => x.Score == 0).ToArray();
        int reserve = Math.Min(UnmatchedReserve, unmatched.Length);
        var selectedMixed = mixed.Count <= MixedLimit ? mixed.Select(x => x.Word).ToArray()
            : matched.Take(MixedLimit - reserve).Concat(unmatched.Take(Math.Max(reserve, MixedLimit - matched.Length)))
                .Select(x => x.Word).ToArray();
        return chinese.OrderByDescending(x => x.Score).ThenByDescending(x => x.Word.Length)
            .Take(TotalLimit - selectedMixed.Length).Select(x => x.Word).Concat(selectedMixed).ToArray();
    }

    static bool IsHan(Rune rune) => rune.Value is >= 0x3400 and <= 0x9fff
        or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x3347f;

    // Unknown characters match only themselves; punctuation stays a sequence boundary.
    static string[] Sounds(Rune rune) => readings.TryGetValue(rune, out var values) ? values : [rune.ToString()];

    static string Fuzzy(string sound)
    {
        if (sound.StartsWith("zh", StringComparison.Ordinal) || sound.StartsWith("ch", StringComparison.Ordinal)
            || sound.StartsWith("sh", StringComparison.Ordinal)) sound = sound.Remove(1, 1);
        if (sound.StartsWith('n')) sound = "l" + sound[1..];
        if (sound.EndsWith("ang", StringComparison.Ordinal) || sound.EndsWith("eng", StringComparison.Ordinal)
            || sound.EndsWith("ing", StringComparison.Ordinal)) sound = sound[..^1];
        return sound;
    }

    static Dictionary<Rune, string[]> LoadReadings()
    {
        using var resource = typeof(CorrectionVocabulary).Assembly.GetManifestResourceStream("Verbic.CorrectionReadings.txt.gz")!;
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        var result = new Dictionary<Rune, string[]>();
        while (reader.ReadLine() is { } line)
        {
            int tab = line.IndexOf('\t');
            var sounds = line[..tab].Split(',').Select(Fuzzy).Distinct(StringComparer.Ordinal).ToArray();
            foreach (var rune in line[(tab + 1)..].EnumerateRunes()) result.Add(rune, sounds);
        }
        return result;
    }
}
