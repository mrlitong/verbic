using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Verbic;

public sealed record LanguagePack(string Culture, string NativeName, Dictionary<string, LocalizedEntry> Messages)
{
    public override string ToString() => NativeName;
}
public sealed record LocalizedEntry(string Text, string? Source = null);

// Packs are embedded so deployment cannot accidentally omit a language. Missing keys
// are programming errors, never silently replaced by another language's text.
public sealed class L10n : INotifyPropertyChanged
{
    static readonly IReadOnlyList<LanguagePack> packs = LoadPacks();
    public static L10n Instance { get; } = new();
    public static IReadOnlyList<LanguagePack> Languages => packs;
    LanguagePack current = packs.Single(p => p.Culture == "zh-Hans");
    public static string CurrentLanguage => Instance.current.Culture;
    public static CultureInfo Culture => CultureInfo.GetCultureInfo(CurrentLanguage);
    public event PropertyChangedEventHandler? PropertyChanged;
    public string this[string key] => Get(key);

    static IReadOnlyList<LanguagePack> LoadPacks()
    {
        var assembly = typeof(L10n).Assembly;
        return assembly.GetManifestResourceNames().Where(n => n.StartsWith("Verbic.Localization.", StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal).Select(n =>
            {
                using var stream = assembly.GetManifestResourceStream(n)!;
                return JsonSerializer.Deserialize<LanguagePack>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException($"Invalid language pack: {n}");
            }).ToArray();
    }

    public static string ResolveLanguage(string? saved)
    {
        if (packs.Any(p => p.Culture == saved)) return saved!;
        // Existing installations keep Simplified Chinese. Unsupported saved values
        // (for example a backup from a newer version) use the same documented default.
        return "zh-Hans";
    }

    public static void SetLanguage(string? language)
    {
        var pack = packs.Single(p => p.Culture == ResolveLanguage(language));
        if (ReferenceEquals(pack, Instance.current)) return;
        Instance.current = pack;
        Instance.PropertyChanged?.Invoke(Instance, new PropertyChangedEventArgs("Item[]"));
    }
    public static string Get(string key) => Instance.current.Messages.TryGetValue(key, out var entry)
        ? entry.Text : throw new KeyNotFoundException($"Missing localization key: {CurrentLanguage}/{key}");
    public static string Format(string key, params object?[] arguments) => string.Format(Culture, Get(key), arguments);
}
