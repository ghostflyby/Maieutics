using System.Text;
using System.Text.RegularExpressions;

namespace Maieutics.Frontend;

/// <summary>Strict allowlist sanitizer for plugin-authored HTML/SVG artifact fragments.</summary>
internal static partial class FrontendHtmlSanitizer
{
    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "article", "aside", "b", "blockquote", "br", "caption", "code", "col",
        "colgroup", "dd", "del", "details", "div", "dl", "dt", "em", "figcaption", "figure",
        "footer", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "i", "ins", "kbd", "li",
        "main", "mark", "nav", "ol", "p", "pre", "s", "section", "small", "span", "strong",
        "sub", "summary", "sup", "table", "tbody", "td", "tfoot", "th", "thead", "time", "tr",
        "u", "ul", "svg", "g", "path", "circle", "ellipse", "line", "polygon", "polyline",
        "rect", "text", "tspan", "defs", "symbol", "use", "title", "desc", "clippath",
        "lineargradient", "radialgradient", "stop"
    };

    private static readonly HashSet<string> AllowedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "class", "title", "role", "tabindex", "aria-label", "aria-hidden", "width",
        "height", "viewbox", "xmlns", "xmlns:xlink", "d", "x", "y", "x1", "x2", "y1", "y2",
        "cx", "cy", "r", "rx", "ry", "fill", "stroke", "stroke-width", "stroke-linecap",
        "stroke-linejoin", "transform", "points", "opacity", "offset", "stop-color",
        "clip-path", "preserveaspectratio", "colspan", "rowspan", "scope", "align", "open",
        "hidden", "href", "xlink:href"
    };

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CommentPattern();

    [GeneratedRegex(@"<\s*(script|style|iframe|object|embed|template|noscript|link|meta|base|form|input|button|textarea|select)\b[^>]*>.*?<\s*/\s*\1\s*>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DangerousBlockPattern();

    [GeneratedRegex(@"<\s*(script|style|iframe|object|embed|link|meta|base|form|input)\b[^>]*?/?>",
        RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DangerousVoidPattern();

    [GeneratedRegex(@"<\s*(/?)\s*([A-Za-z][A-Za-z0-9:-]*)([^>]*)>", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"([A-Za-z_:][A-Za-z0-9_.:-]*)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>]+))", RegexOptions.CultureInvariant)]
    private static partial Regex AttributePattern();

    [GeneratedRegex(@"^\s*(?:javascript|vbscript|data\s*:)|url\s*\(\s*['""]?\s*(?:https?:|//|javascript|data\s*:)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeValuePattern();

    internal static string Sanitize(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var text = CommentPattern().Replace(value, string.Empty);
        text = DangerousBlockPattern().Replace(text, string.Empty);
        text = DangerousVoidPattern().Replace(text, string.Empty);
        return TagPattern().Replace(text, static match => SanitizeTag(match));
    }

    private static string SanitizeTag(Match match)
    {
        var closing = match.Groups[1].Value == "/";
        var name = match.Groups[2].Value;
        if (!AllowedTags.Contains(name)) return string.Empty;
        if (closing) return $"</{name}>";
        var attributes = new StringBuilder();
        foreach (Match attribute in AttributePattern().Matches(match.Groups[3].Value))
        {
            var attrName = attribute.Groups[1].Value;
            if (!AllowedAttributes.Contains(attrName)) continue;
            if (attrName.StartsWith("on", StringComparison.OrdinalIgnoreCase)) continue;
            var value = attribute.Groups[2].Success ? attribute.Groups[2].Value
                : attribute.Groups[3].Success ? attribute.Groups[3].Value
                : attribute.Groups[4].Value;
            if (UnsafeValuePattern().IsMatch(value)) continue;
            if (attrName is "href" or "xlink:href")
            {
                var trimmed = value.Trim();
                if (!trimmed.StartsWith('#')) continue;
                value = trimmed;
            }
            if (attrName == "style") continue;
            var escaped = value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
            attributes.Append(' ').Append(attrName).Append("=\"").Append(escaped).Append('"');
        }
        return $"<{name}{attributes}>";
    }
}
