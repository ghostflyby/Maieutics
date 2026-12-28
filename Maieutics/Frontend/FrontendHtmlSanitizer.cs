using System.Net;
using System.Text;

namespace Maieutics.Frontend;

/// <summary>Strict allowlist sanitizer for plugin-authored HTML/SVG artifact fragments.</summary>
internal static class FrontendHtmlSanitizer
{
    private static readonly Dictionary<string, string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = "a", ["abbr"] = "abbr", ["article"] = "article", ["aside"] = "aside", ["b"] = "b",
        ["blockquote"] = "blockquote", ["br"] = "br", ["caption"] = "caption", ["code"] = "code",
        ["col"] = "col", ["colgroup"] = "colgroup", ["dd"] = "dd", ["del"] = "del",
        ["details"] = "details", ["div"] = "div", ["dl"] = "dl", ["dt"] = "dt", ["em"] = "em",
        ["figcaption"] = "figcaption", ["figure"] = "figure", ["footer"] = "footer", ["h1"] = "h1",
        ["h2"] = "h2", ["h3"] = "h3", ["h4"] = "h4", ["h5"] = "h5", ["h6"] = "h6",
        ["header"] = "header", ["hr"] = "hr", ["i"] = "i", ["ins"] = "ins", ["kbd"] = "kbd",
        ["li"] = "li", ["main"] = "main", ["mark"] = "mark", ["nav"] = "nav", ["ol"] = "ol",
        ["p"] = "p", ["pre"] = "pre", ["s"] = "s", ["section"] = "section", ["small"] = "small",
        ["span"] = "span", ["strong"] = "strong", ["sub"] = "sub", ["summary"] = "summary",
        ["sup"] = "sup", ["table"] = "table", ["tbody"] = "tbody", ["td"] = "td",
        ["tfoot"] = "tfoot", ["th"] = "th", ["thead"] = "thead", ["time"] = "time", ["tr"] = "tr",
        ["u"] = "u", ["ul"] = "ul", ["svg"] = "svg", ["g"] = "g", ["path"] = "path",
        ["circle"] = "circle", ["ellipse"] = "ellipse", ["line"] = "line", ["polygon"] = "polygon",
        ["polyline"] = "polyline", ["rect"] = "rect", ["text"] = "text", ["tspan"] = "tspan",
        ["defs"] = "defs", ["symbol"] = "symbol", ["use"] = "use", ["title"] = "title",
        ["desc"] = "desc", ["clippath"] = "clipPath", ["lineargradient"] = "linearGradient",
        ["radialgradient"] = "radialGradient", ["stop"] = "stop"
    };

    private static readonly Dictionary<string, string> AllowedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["id"] = "id", ["class"] = "class", ["title"] = "title", ["role"] = "role",
        ["tabindex"] = "tabindex", ["aria-label"] = "aria-label", ["aria-hidden"] = "aria-hidden",
        ["width"] = "width", ["height"] = "height", ["viewbox"] = "viewBox", ["xmlns"] = "xmlns",
        ["xmlns:xlink"] = "xmlns:xlink", ["d"] = "d", ["x"] = "x", ["y"] = "y", ["x1"] = "x1",
        ["x2"] = "x2", ["y1"] = "y1", ["y2"] = "y2", ["cx"] = "cx", ["cy"] = "cy", ["r"] = "r",
        ["rx"] = "rx", ["ry"] = "ry", ["fill"] = "fill", ["stroke"] = "stroke",
        ["stroke-width"] = "stroke-width", ["stroke-linecap"] = "stroke-linecap",
        ["stroke-linejoin"] = "stroke-linejoin", ["transform"] = "transform", ["points"] = "points",
        ["opacity"] = "opacity", ["offset"] = "offset", ["stop-color"] = "stop-color",
        ["clip-path"] = "clip-path", ["preserveaspectratio"] = "preserveAspectRatio",
        ["colspan"] = "colspan", ["rowspan"] = "rowspan", ["scope"] = "scope", ["align"] = "align",
        ["open"] = "open", ["hidden"] = "hidden", ["href"] = "href", ["xlink:href"] = "xlink:href"
    };

    private static readonly HashSet<string> DangerousRawTextTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "iframe", "object", "embed", "template", "noscript", "textarea"
    };

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "br", "col", "hr"
    };

    internal static string Sanitize(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var output = new StringBuilder(value.Length);
        var openTags = new Stack<string>();
        var index = 0;
        while (index < value.Length)
        {
            if (value[index] != '<')
            {
                output.Append(value[index++]);
                continue;
            }
            if (index + 3 < value.Length && value.AsSpan(index, 4).SequenceEqual("<!--"))
            {
                var end = value.IndexOf("-->", index + 4, StringComparison.Ordinal);
                if (end < 0) break;
                index = end + 3;
                continue;
            }
            if (index + 1 < value.Length && value[index + 1] is '!' or '?')
            {
                var end = value.IndexOf('>', index + 2);
                if (end < 0) break;
                index = end + 1;
                continue;
            }
            var closing = index + 1 < value.Length && value[index + 1] == '/';
            var cursor = index + (closing ? 2 : 1);
            var nameStart = cursor;
            while (cursor < value.Length &&
                   (char.IsAsciiLetterOrDigit(value[cursor]) || value[cursor] is '-' or ':' or '_'))
                cursor++;
            if (cursor == nameStart)
            {
                output.Append("&lt;");
                index++;
                continue;
            }
            var name = value[nameStart..cursor];
            if (closing)
            {
                var close = value.IndexOf('>', cursor);
                if (close < 0) break;
                if (AllowedTags.TryGetValue(name, out var canonical) &&
                    TryCloseTag(openTags, canonical, out var closingMarkup))
                    output.Append(closingMarkup);
                index = close + 1;
                continue;
            }
            var attributes = new List<(string Name, string Value)>();
            var selfClosing = false;
            while (cursor < value.Length)
            {
                while (cursor < value.Length && char.IsWhiteSpace(value[cursor])) cursor++;
                if (cursor >= value.Length) break;
                if (value[cursor] == '>')
                {
                    cursor++;
                    break;
                }
                if (value[cursor] == '/' && cursor + 1 < value.Length && value[cursor + 1] == '>')
                {
                    selfClosing = true;
                    cursor += 2;
                    break;
                }
                var attrStart = cursor;
                while (cursor < value.Length && !char.IsWhiteSpace(value[cursor]) &&
                       value[cursor] is not ('=' or '>' or '/'))
                    cursor++;
                if (cursor == attrStart)
                {
                    cursor++;
                    continue;
                }
                var attributeName = value[attrStart..cursor];
                while (cursor < value.Length && char.IsWhiteSpace(value[cursor])) cursor++;
                var attributeValue = string.Empty;
                if (cursor < value.Length && value[cursor] == '=')
                {
                    cursor++;
                    while (cursor < value.Length && char.IsWhiteSpace(value[cursor])) cursor++;
                    if (cursor < value.Length && value[cursor] is '"' or '\'')
                    {
                        var quote = value[cursor++];
                        var valueStart = cursor;
                        while (cursor < value.Length && value[cursor] != quote) cursor++;
                        attributeValue = value[valueStart..cursor];
                        if (cursor < value.Length) cursor++;
                    }
                    else
                    {
                        var valueStart = cursor;
                        while (cursor < value.Length && !char.IsWhiteSpace(value[cursor]) &&
                               value[cursor] != '>' &&
                               !(value[cursor] == '/' && cursor + 1 < value.Length &&
                                 value[cursor + 1] == '>'))
                            cursor++;
                        attributeValue = value[valueStart..cursor];
                    }
                }
                attributes.Add((attributeName, attributeValue));
            }
            index = cursor;
            var lowerName = name.ToLowerInvariant();
            if (DangerousRawTextTags.Contains(lowerName))
            {
                if (selfClosing) continue;
                var closingTag = "</" + lowerName;
                var closeStart = value.IndexOf(closingTag, index, StringComparison.OrdinalIgnoreCase);
                if (closeStart < 0)
                {
                    index = value.Length;
                    continue;
                }
                var closeEnd = value.IndexOf('>', closeStart + closingTag.Length);
                index = closeEnd < 0 ? value.Length : closeEnd + 1;
                continue;
            }
            if (!AllowedTags.TryGetValue(name, out var canonicalTag)) continue;
            output.Append('<').Append(canonicalTag);
            foreach (var (attributeName, attributeValue) in attributes)
            {
                var lowerAttribute = attributeName.ToLowerInvariant();
                if (!AllowedAttributes.TryGetValue(lowerAttribute, out var canonicalAttribute)) continue;
                if (lowerAttribute.StartsWith("on", StringComparison.Ordinal) || lowerAttribute == "style")
                    continue;
                var decoded = DecodeAttribute(attributeValue).Trim();
                if (lowerAttribute is "href" or "xlink:href")
                {
                    if (!IsSafeFragmentReference(decoded)) continue;
                }
                else if (IsUnsafeAttributeValue(decoded))
                {
                    continue;
                }
                output.Append(' ').Append(canonicalAttribute).Append("=\"")
                    .Append(EscapeAttribute(decoded)).Append('"');
            }
            var voidElement = VoidTags.Contains(canonicalTag);
            if (voidElement)
            {
                output.Append(" />");
            }
            else if (selfClosing)
            {
                output.Append("></").Append(canonicalTag).Append('>');
            }
            else
            {
                output.Append('>');
                openTags.Push(canonicalTag);
            }
        }
        while (openTags.Count > 0) output.Append("</").Append(openTags.Pop()).Append('>');
        return output.ToString();
    }

    private static bool TryCloseTag(Stack<string> openTags, string canonical, out string markup)
    {
        if (openTags.Contains(canonical))
        {
            var closing = new StringBuilder();
            while (openTags.Count > 0)
            {
                var open = openTags.Pop();
                closing.Append("</").Append(open).Append('>');
                if (open == canonical) break;
            }
            markup = closing.ToString();
            return true;
        }
        markup = string.Empty;
        return false;
    }

    private static string DecodeAttribute(string value)
    {
        var current = value;
        for (var pass = 0; pass < 3; pass++)
        {
            var next = WebUtility.HtmlDecode(current);
            if (next == current) break;
            current = next;
        }
        return current;
    }

    private static bool IsSafeFragmentReference(string value)
    {
        if (value.Length < 2 || value[0] != '#' || value.Any(char.IsControl) ||
            value.Contains('"') || value.Contains('\'') || value.Contains('<') || value.Contains('>'))
            return false;
        return !value.Any(char.IsWhiteSpace);
    }

    private static bool IsUnsafeAttributeValue(string value)
    {
        var compact = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune)) continue;
            compact.Append(rune.ToString());
        }
        var normalized = compact.ToString().ToLowerInvariant();
        if (normalized.Contains("javascript:", StringComparison.Ordinal) ||
            normalized.Contains("vbscript:", StringComparison.Ordinal) ||
            normalized.Contains("data:", StringComparison.Ordinal) ||
            normalized.Contains("expression(", StringComparison.Ordinal))
            return true;
        var index = normalized.IndexOf("url(", StringComparison.Ordinal);
        while (index >= 0)
        {
            var rest = normalized[(index + 4)..].TrimStart('\'', '"');
            if (!rest.StartsWith('#')) return true;
            index = normalized.IndexOf("url(", index + 4, StringComparison.Ordinal);
        }
        return false;
    }

    private static string EscapeAttribute(string value) => value
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal);
}
