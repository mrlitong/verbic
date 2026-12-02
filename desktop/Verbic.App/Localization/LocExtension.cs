using System.Collections.Concurrent;
using System.Globalization;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;

namespace Verbic;

// {local:Loc Key} or {local:Loc Key, Argument={Binding ...}}: a binding to L10n rather than a
// one-time value, so existing windows, templates and menus follow language changes.
public sealed class LocExtension(string key) : MarkupExtension
{
    static readonly ConcurrentDictionary<string, byte> used = new(StringComparer.Ordinal);

    public string Key { get; } = key;
    public BindingBase? Argument { get; set; }

    // Every key resolved through Loc, for the preview report's missing-key check.
    internal static IReadOnlyCollection<string> UsedKeys => used.Keys.ToArray();

    public override object ProvideValue(IServiceProvider serviceProvider) => Bind(Key, Argument);

    // Code-behind equivalent, for example control.Bind(TextBlock.TextProperty, LocExtension.Bind("Key")).
    public static BindingBase Bind(string key, BindingBase? argument = null)
    {
        used.TryAdd(key, 0);
        // L10n raises "Item[]" on language changes; reflection bindings observe it weakly.
        var text = new ReflectionBinding($"[{key}]") { Source = L10n.Instance, Mode = BindingMode.OneWay };
        if (argument is null) return text;
        return new MultiBinding { Bindings = { text, argument }, Converter = FormatConverter.Instance, Mode = BindingMode.OneWay };
    }

    sealed class FormatConverter : IMultiValueConverter
    {
        public static readonly FormatConverter Instance = new();
        public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count == 2 && values[0] is string format ? string.Format(L10n.Culture, format, values[1]) : AvaloniaProperty.UnsetValue;
    }
}
