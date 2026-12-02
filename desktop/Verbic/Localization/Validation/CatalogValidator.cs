using System.Xml;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Verbic.Localization.Validation;

public static class CatalogValidator
{
    static readonly Regex Han = new(@"[\p{IsCJKUnifiedIdeographs}]");
    static readonly Regex Placeholder = new(@"(?<!\{)\{(\d+)(?:,[-\d ]+)?(?::([^{}]+))?\}(?!\})");
    // WPF and Avalonia names; Avalonia adds ToolTip.Tip, PlaceholderText (Watermark before 12) and TrayIcon.ToolTipText.
    static readonly HashSet<string> TextProperties = new(StringComparer.Ordinal)
    { "Text", "Content", "Header", "Title", "ToolTip", "AutomationProperties.Name", "AutomationProperties.HelpText", "Filter",
      "ToolTip.Tip", "PlaceholderText", "Watermark", "ToolTipText" };
    // Elements whose inner text is displayed, for example <TextBlock>Text</TextBlock>.
    static readonly HashSet<string> TextElements = new(StringComparer.Ordinal)
    { "TextBlock", "Run", "Span", "Bold", "Italic", "Underline", "Label", "Button", "CheckBox", "RadioButton", "ToggleButton",
      "HyperlinkButton", "ComboBoxItem", "ListBoxItem", "MenuItem", "NativeMenuItem", "ToolTip", "TextBox", "SelectableTextBlock", "String" };

    // Roots are project folders: the shared core that embeds the packs, the shared interface and
    // each head or platform layer that uses them. Reported and exempted paths are prefixed with the
    // root folder name (for example "Verbic.App/ShortcutWindow.axaml") so files in different roots stay distinct.
    public static List<string> Check(params string[] roots)
    {
        var errors = new List<string>();
        roots = roots.Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r))).Distinct().ToArray();
        if (roots.Length == 0) { errors.Add("No source roots"); return errors; }
        var packRoots = roots.Where(r => Directory.Exists(Path.Combine(r, "Localization")) && Directory.GetFiles(Path.Combine(r, "Localization"), "*.json").Length > 0).ToArray();
        if (packRoots.Length != 1) { errors.Add($"Language packs must live in exactly one root, found {packRoots.Length}"); return errors; }
        var folder = Path.Combine(packRoots[0], "Localization");
        var packs = new Dictionary<string, Dictionary<string, (string Text, string? Source)>>();
        foreach (string file in Directory.GetFiles(folder, "*.json").Order())
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            string culture = doc.RootElement.GetProperty("culture").GetString()!;
            if (culture != Path.GetFileNameWithoutExtension(file)) errors.Add($"{file}: culture must match filename");
            _ = System.Globalization.CultureInfo.GetCultureInfo(culture);
            if (string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("nativeName").GetString())) errors.Add($"{culture}: nativeName is empty");
            var messages = new Dictionary<string, (string, string?)>();
            foreach (var entry in doc.RootElement.GetProperty("messages").EnumerateObject())
            {
                string text = entry.Value.GetProperty("text").GetString()!;
                string? source = entry.Value.TryGetProperty("source", out var s) ? s.GetString() : null;
                if (!messages.TryAdd(entry.Name, (text, source))) errors.Add($"{culture}: duplicate key {entry.Name}");
                if (string.IsNullOrWhiteSpace(text)) errors.Add($"{culture}/{entry.Name}: empty translation");
                try { CompositeFormat.Parse(text); }
                catch (FormatException) { errors.Add($"{culture}/{entry.Name}: invalid format string"); }
            }
            if (!packs.TryAdd(culture, messages)) errors.Add($"Duplicate culture: {culture}");
        }
        if (!packs.TryGetValue("zh-Hans", out var baseline)) { errors.Add("Missing source pack zh-Hans"); return errors; }
        foreach (var required in new[] { "zh-Hant", "en" })
            if (!packs.ContainsKey(required)) errors.Add($"Missing required pack {required}");
        foreach (var (culture, messages) in packs)
        {
            foreach (var missing in baseline.Keys.Except(messages.Keys)) errors.Add($"{culture}: missing key {missing}");
            foreach (var extra in messages.Keys.Except(baseline.Keys)) errors.Add($"{culture}: extra key {extra}");
            foreach (var (key, value) in messages.Where(e => baseline.ContainsKey(e.Key)))
            {
                if (culture != "zh-Hans" && value.Source != baseline[key].Text) errors.Add($"{culture}/{key}: source changed; review translation and update source");
                if (Signature(value.Text) != Signature(baseline[key].Text)) errors.Add($"{culture}/{key}: format arguments differ");
            }
        }
        void Reference(string key, string file)
        {
            if (!baseline.ContainsKey(key)) errors.Add($"{file}: unknown localization key {key}");
        }
        var exclusions = new Dictionary<string, Dictionary<string, string>>();
        foreach (var exceptions in roots.Select(r => Path.Combine(r, "Localization", "Validation", "literal-exceptions.json")).Where(File.Exists))
            foreach (var (file, values) in JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(exceptions))!)
                if (!exclusions.TryAdd(file, values)) errors.Add($"{exceptions}: duplicate exception file {file}");
        bool Exempt(string file, string text) => exclusions.TryGetValue(file, out var values) && values.TryGetValue(text, out var reason) && !string.IsNullOrWhiteSpace(reason);
        string Relative(string root, string file) => Path.GetRelativePath(Path.GetDirectoryName(root)!, file).Replace('\\', '/');
        // The interface is Avalonia .axaml; a .xaml file (the removed WPF client's format) has the same
        // attribute rules and {local:Loc Key} syntax, so one added later is checked the same way.
        foreach (var (root, file) in roots.SelectMany(r => new[] { "*.xaml", "*.axaml" }.SelectMany(p => Directory.GetFiles(r, p, SearchOption.AllDirectories)).Where(IsSource).Select(f => (r, f))))
        {
            string relative = Relative(root, file);
            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (var t in doc.DescendantNodes().OfType<XText>())
            {
                string value = t.Value.Trim();
                if (value.Length == 0 || t.Parent is not { } element) continue;
                if (Han.IsMatch(value) || TextElements.Contains(element.Name.LocalName) && value.Any(char.IsLetter))
                    if (!Exempt(relative, value)) errors.Add($"{relative}:{((IXmlLineInfo)element).LineNumber}: hardcoded UI text {value}");
            }
            foreach (var a in doc.Descendants().Attributes())
            {
                foreach (Match m in Regex.Matches(a.Value, @"\{local:Loc\s+([\w.]+)")) Reference(m.Groups[1].Value, relative);
                if (a.Value.StartsWith("{local:Loc", StringComparison.Ordinal)) continue;
                bool ui = TextProperties.Contains(a.Name.LocalName) || a.Name.LocalName == "Value" && a.Parent?.Attribute("Property") is { } prop && TextProperties.Contains(prop.Value);
                if (Han.IsMatch(a.Value) || ui && !a.Value.StartsWith('{') && a.Value.Any(char.IsLetter))
                    if (!Exempt(relative, a.Value)) errors.Add($"{relative}:{((IXmlLineInfo)a).LineNumber}: hardcoded UI text {a.Value}");
            }
        }
        foreach (var (root, file) in roots.SelectMany(r => Directory.GetFiles(r, "*.cs", SearchOption.AllDirectories).Where(IsSource).Select(f => (r, f))))
        {
            string relative = Relative(root, file);
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file));
            var syntax = tree.GetRoot();
            foreach (var invocation in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression.ToString() is not ("L10n.Get" or "L10n.Format")) continue;
                foreach (var key in invocation.ArgumentList.Arguments[0].DescendantNodes().OfType<LiteralExpressionSyntax>().Where(l => l.IsKind(SyntaxKind.StringLiteralExpression)))
                    Reference(key.Token.ValueText, relative);
                var arg = invocation.ArgumentList.Arguments[0].Expression;
                if (invocation.Expression.ToString() == "L10n.Format" && arg is LiteralExpressionSyntax literal && baseline.TryGetValue(literal.Token.ValueText, out var entry))
                {
                    try { if (CompositeFormat.Parse(entry.Text).MinimumArgumentCount != invocation.ArgumentList.Arguments.Count - 1) errors.Add($"{relative}: wrong argument count for {literal.Token.ValueText}"); }
                    catch (FormatException) { }
                }
            }
            foreach (var node in syntax.DescendantNodes())
            {
                string? text = node switch
                {
                    LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
                    InterpolatedStringTextSyntax part => part.TextToken.ValueText,
                    _ => null
                };
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (Exempt(relative, text)) continue;
                bool ui = false;
                // Check direct UI assignments and user-facing messages, including English.
                SyntaxNode expression = node is InterpolatedStringTextSyntax ? node.Parent! : node;
                if (expression.Parent is AssignmentExpressionSyntax assignment && assignment.Right == expression)
                    ui = TextProperties.Contains(assignment.Left.ToString().Split('.').Last());
                if (expression.Parent is ArgumentSyntax argument)
                {
                    string target = argument.Parent?.Parent switch
                    {
                        InvocationExpressionSyntax call => call.Expression.ToString().Split('.').Last(),
                        ObjectCreationExpressionSyntax create => create.Type.ToString(),
                        _ => ""
                    };
                    ui |= target is "Message" or "HistoryMessage" or "Retain" or "FailAsync" or "Confirm" or "Complete" or "SetName" or "SetHelpText" or "SetTip"
                        || target.EndsWith("Exception", StringComparison.Ordinal);
                }
                if (Han.IsMatch(text) || ui && text.Any(char.IsLetter))
                    errors.Add($"{relative}:{tree.GetLineSpan(node.Span).StartLinePosition.Line + 1}: hardcoded UI text {text}");
            }
        }
        return errors;
    }
    static string Signature(string text) => string.Join("|", Placeholder.Matches(text).Select(m => m.Groups[1].Value + ":" + m.Groups[2].Value).Distinct().Order());
    static bool IsSource(string path) => !path.Replace('\\', '/').Split('/').Any(p => p is "bin" or "obj" or "Validation")
        && !Path.GetFileName(path).Contains("Diagnostics", StringComparison.Ordinal)
        && Path.GetFileName(path) is not ("L10n.cs" or "LocExtension.cs");
}
