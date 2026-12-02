using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Verbic;

internal sealed class ToastTextBlock : TextBlock
{
    protected override TextLayout CreateTextLayout(string? text)
    {
        var natural = base.CreateTextLayout(text);
        if (natural.TextLines.Count <= 1 || double.IsPositiveInfinity(natural.MaxWidth) || string.IsNullOrEmpty(text)) return natural;

        double width = natural.MaxWidth;
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        TextLayout Layout(string value, double limit) => new(value, typeface, FontSize, Foreground,
            textWrapping: TextWrapping.Wrap, maxWidth: limit, lineHeight: LineHeight, flowDirection: FlowDirection);

        TextLayout Balance(string paragraph, TextLayout layout)
        {
            int count = layout.TextLines.Count;
            if (count <= 1) return layout;
            layout.Dispose();
            // Find the narrowest native wrap that still fits in the original number of lines.
            double low = 0, high = width;
            while (high - low > 1)
            {
                double middle = (low + high) / 2;
                using var candidate = Layout(paragraph, middle);
                if (candidate.TextLines.Count <= count) high = middle;
                else low = middle;
            }
            return Layout(paragraph, high);
        }

        var paragraphs = text.ReplaceLineEndings("\n").Split('\n');
        if (paragraphs.Length == 1) return Balance(text, natural);

        // Compound errors retain their explicit paragraph breaks and balance each warning separately.
        natural.Dispose();
        var lines = new List<string>();
        foreach (string paragraph in paragraphs)
        {
            using var balanced = Balance(paragraph, Layout(paragraph, width));
            foreach (var line in balanced.TextLines)
                lines.Add(paragraph.Substring(line.FirstTextSourceIndex, line.Length).TrimEnd());
        }
        return Layout(string.Join('\n', lines), width);
    }
}
