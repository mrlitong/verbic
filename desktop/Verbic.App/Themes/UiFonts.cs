using Avalonia.Media;
using SkiaSharp;

namespace Verbic;

// Single source for the UI font list, used by the window and tooltip themes and as the font
// manager default. The platform head supplies the families before Avalonia starts: the theme
// XAML reads Family through {x:Static} and the font manager options are built before any App
// exists, and the headless previews and self-tests configure their own AppBuilder, so the list
// cannot come from an instance. Missing names are skipped, so the order is the preference.
public static class UiFonts
{
    static string? families, fallback;
    static FontFamily? family;
    static bool primeWeights, primed;

    // Read before the head called Configure: a programming error.
    public static string Families => families ?? throw new InvalidOperationException("UiFonts.Configure must run in the platform head before Avalonia starts.");
    public static FontFamily Family => family ??= new(Families);
    // Popups and other top levels without a styled window inherit the same family list. Avalonia does
    // not fall back through the later names of a system family list character by character (WPF did):
    // a missing glyph goes to the system fallback, which follows the text culture (Windows picks Yu
    // Gothic UI for Han text under en-US). A head's fallback family is tried first for such glyphs.
    internal static FontManagerOptions Options => new()
    {
        DefaultFamilyName = Families,
        FontFallbacks = fallback is null ? null : [new FontFallback { FontFamily = new FontFamily(fallback) }],
    };

    // primeVariableWeights: run PrimeWeights (macOS, where the system faces are variable fonts).
    // glyphFallback: the family for glyphs the first family lacks (Windows: Microsoft YaHei UI);
    // macOS pins PingFang SC too: system fallback can cache Hiragino for Chinese at the wrong weight.
    // Calling again with the same values does nothing (Main and the designer entry both call it);
    // other values would leave themes and font manager disagreeing, so they are refused.
    public static void Configure(string families, bool primeVariableWeights, string? glyphFallback = null)
    {
        if (UiFonts.families is null) { UiFonts.families = families; primeWeights = primeVariableWeights; fallback = glyphFallback; return; }
        if (UiFonts.families != families || primeWeights != primeVariableWeights || fallback != glyphFallback)
            throw new InvalidOperationException("UiFonts is already configured with other fonts; the platform head configures it once.");
    }

    // Avalonia 12.1.5 caches each system face under the weight read from its OS/2 table as well
    // as under the requested weight. macOS ships San Francisco and PingFang as variable fonts
    // whose OS/2 table always reports the default instance (400 and 500), so whichever weight
    // is requested first also claims that slot, and later requests for it render another weight.
    // Requesting the default instance first, then every standard weight, fills the cache with
    // faces chosen by CoreText for the exact weight. Call once after the platform is set up and
    // before any text is measured; it does nothing unless the head asked for it.
    public static void PrimeWeights()
    {
        if (!primeWeights || primed) return;
        primed = true;
        foreach (string family in Family.FamilyNames)
        {
            using var native = SKFontManager.Default.MatchFamily(family);
            if (native is null || !string.Equals(native.FamilyName, family, StringComparison.OrdinalIgnoreCase)
                && !(family == "System Font" && native.FamilyName.StartsWith('.'))) continue;
            int defaultWeight = native.TryGetTableData(SKFontTableTag("OS/2"), out byte[] os2) && os2.Length > 6 ? os2[4] << 8 | os2[5] : 400;
            foreach (int weight in new[] { defaultWeight, 100, 200, 300, 350, 400, 500, 600, 700, 800, 900, 950 }.Distinct())
                FontManager.Current.TryGetGlyphTypeface(new Typeface(new FontFamily(family), FontStyle.Normal, (FontWeight)weight), out _);
        }
    }

    static uint SKFontTableTag(string tag) => (uint)(tag[0] << 24 | tag[1] << 16 | tag[2] << 8 | tag[3]);
}
