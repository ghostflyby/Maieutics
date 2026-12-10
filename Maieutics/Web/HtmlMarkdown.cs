using System.Net;
using System.Text;

namespace Maieutics.Web;

/// <summary>
///     A small, bounded HTML reader for the web fetch tool. It keeps the structure the model
///     needs — headings, links, inline emphasis, lists, block quotes, and fenced code — while
///     discarding scripts, styles, embedded frames, and other non-content elements. It is not a
///     general HTML parser: malformed input degrades to text, and every output is capped.
/// </summary>
internal static class HtmlMarkdown
{
    private const int MaximumTitleCharacters = 500;

    /// <summary>Converts HTML to Markdown-shaped text, resolving relative links against
    /// <paramref name="baseUri" /> and never emitting script or style content.</summary>
    internal static HtmlMarkdownDocument Convert(string html, Uri baseUri, int maximumCharacters)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumCharacters, 1);
        var writer = new Writer(baseUri, maximumCharacters);
        writer.Parse(html);
        return writer.Finish();
    }

    private sealed class Writer(Uri baseUri, int maximumCharacters)
    {
        private readonly StringBuilder _output = new(Math.Min(4096, maximumCharacters));
        private readonly StringBuilder _title = new();
        private bool _inTitle;
        private bool _pendingSpace;
        private int _preDepth;
        private int _skipDepth;
        private bool _preStarted;
        private string? _preLanguage;
        private readonly Stack<InlineMarker> _markers = new();
        private readonly Stack<ListState> _lists = new();

        internal void Parse(string html)
        {
            var index = 0;
            while (index < html.Length)
            {
                var opening = html.IndexOf('<', index);
                if (opening < 0)
                {
                    AppendText(html.AsSpan(index));
                    break;
                }

                if (opening > index) AppendText(html.AsSpan(index, opening - index));

                if (StartsWith(html, opening, "<!--"))
                {
                    var end = html.IndexOf("-->", opening + 4, StringComparison.Ordinal);
                    index = end < 0 ? html.Length : end + 3;
                    continue;
                }

                if (StartsWith(html, opening, "<!") || StartsWith(html, opening, "<?"))
                {
                    var end = html.IndexOf('>', opening + 1);
                    index = end < 0 ? html.Length : end + 1;
                    continue;
                }

                var tagEnd = FindTagEnd(html, opening + 1);
                if (tagEnd < 0)
                {
                    AppendText(html.AsSpan(opening));
                    break;
                }

                ReadTag(html.AsSpan(opening + 1, tagEnd - opening - 1));
                index = tagEnd + 1;
            }
        }

        internal HtmlMarkdownDocument Finish()
        {
            ClosePendingPre();
            var text = _output.ToString().Trim();
            text = CollapseBlankLines(text);
            var truncated = text.Length > maximumCharacters;
            if (truncated) text = Truncate(text, maximumCharacters) + "\n\n[truncated]";
            var title = _title.ToString().Trim();
            if (title.Length > MaximumTitleCharacters) title = title[..MaximumTitleCharacters];
            return new HtmlMarkdownDocument(string.IsNullOrEmpty(title) ? null : title, text, truncated);
        }

        private static bool IsSkippedElement(string name) => name is
            "script" or "style" or "noscript" or "iframe" or "svg" or "canvas" or "template" or "object" or "embed";

        private static int FindTagEnd(string html, int from)
        {
            var quote = '\0';
            for (var index = from; index < html.Length; index++)
            {
                var current = html[index];
                if (quote != '\0')
                {
                    if (current == quote) quote = '\0';
                    continue;
                }

                if (current is '"' or '\'')
                {
                    quote = current;
                    continue;
                }

                if (current == '>') return index;
            }

            return -1;
        }

        private void ReadTag(ReadOnlySpan<char> body)
        {
            body = body.Trim();
            if (body.IsEmpty) return;

            var closing = body[0] == '/';
            if (closing) body = body[1..].TrimStart();
            var nameEnd = 0;
            while (nameEnd < body.Length &&
                   (char.IsAsciiLetterOrDigit(body[nameEnd]) || body[nameEnd] is '-' or ':'))
                nameEnd++;
            if (nameEnd == 0) return;

            var name = body[..nameEnd].ToString().ToLowerInvariant();
            var attributes = closing ? default : ParseAttributes(body[nameEnd..]);
            if (closing) CloseTag(name);
            else OpenTag(name, attributes, body[nameEnd..].TrimEnd().EndsWith('/'));
        }

        private static AttributeSet ParseAttributes(ReadOnlySpan<char> body)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            while (index < body.Length)
            {
                while (index < body.Length && char.IsWhiteSpace(body[index])) index++;
                if (index >= body.Length || body[index] == '/') break;

                var nameStart = index;
                while (index < body.Length && body[index] is not ('=' or '/' or > '\u007F') &&
                       !char.IsWhiteSpace(body[index]))
                    index++;
                if (index == nameStart)
                {
                    index++;
                    continue;
                }

                var name = body[nameStart..index].ToString();
                while (index < body.Length && char.IsWhiteSpace(body[index])) index++;
                var value = string.Empty;
                if (index < body.Length && body[index] == '=')
                {
                    index++;
                    while (index < body.Length && char.IsWhiteSpace(body[index])) index++;
                    if (index < body.Length && body[index] is '"' or '\'')
                    {
                        var quote = body[index++];
                        var valueStart = index;
                        while (index < body.Length && body[index] != quote) index++;
                        value = body[valueStart..index].ToString();
                        if (index < body.Length) index++;
                    }
                    else
                    {
                        var valueStart = index;
                        while (index < body.Length && !char.IsWhiteSpace(body[index]) && body[index] != '/') index++;
                        value = body[valueStart..index].ToString();
                    }
                }

                values.TryAdd(name, WebUtility.HtmlDecode(value));
            }

            return new AttributeSet(values);
        }

        private void OpenTag(string name, AttributeSet attributes, bool selfClosing)
        {
            if (_skipDepth > 0)
            {
                if (!selfClosing && IsSkippedElement(name)) _skipDepth++;
                return;
            }

            if (IsSkippedElement(name))
            {
                if (!selfClosing) _skipDepth = 1;
                return;
            }

            switch (name)
            {
                case "title":
                    _inTitle = true;
                    return;
                case "h1":
                case "h2":
                case "h3":
                case "h4":
                case "h5":
                case "h6":
                    StartBlock();
                    _output.Append('#', name[1] - '0').Append(' ');
                    return;
                case "p":
                case "div":
                case "section":
                case "article":
                case "header":
                case "footer":
                case "main":
                case "aside":
                case "nav":
                case "figure":
                case "figcaption":
                    StartBlock();
                    return;
                case "blockquote":
                    StartBlock();
                    _output.Append("> ");
                    return;
                case "br":
                    _output.Append('\n');
                    _pendingSpace = false;
                    return;
                case "hr":
                    StartBlock();
                    _output.Append("---");
                    EndBlock();
                    return;
                case "ul":
                case "ol":
                    StartBlock();
                    _lists.Push(new ListState(name == "ol" ? ListKind.Ordered : ListKind.Unordered));
                    return;
                case "li":
                    EnsureNewline();
                    if (_lists.TryPeek(out var list))
                    {
                        list.ItemCount++;
                        _output.Append(list.Kind == ListKind.Ordered ? $"{list.ItemCount}. " : "- ");
                    }
                    else _output.Append("- ");
                    return;
                case "pre":
                    if (selfClosing) return;
                    StartBlock();
                    _preDepth++;
                    _preStarted = false;
                    _preLanguage = null;
                    return;
                case "code":
                    if (_preDepth > 0)
                    {
                        if (attributes.Get("class") is { Length: > 0 } classes)
                        {
                            foreach (var item in classes.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                            {
                                if (!item.StartsWith("language-", StringComparison.OrdinalIgnoreCase)) continue;
                                _preLanguage = item["language-".Length..].Trim();
                                break;
                            }
                        }

                        return;
                    }

                    AppendInline("`");
                    _markers.Push(InlineMarker.Code);
                    return;
                case "a":
                    if (_preDepth > 0) return;
                    if (ResolveLink(attributes.Get("href")) is { } href)
                    {
                        AppendInline("[");
                        _markers.Push(new InlineMarker(InlineKind.Link, href));
                    }
                    else _markers.Push(new InlineMarker(InlineKind.Link));
                    return;
                case "strong":
                case "b":
                    if (_preDepth > 0) return;
                    AppendInline("**");
                    _markers.Push(InlineMarker.Strong);
                    return;
                case "em":
                case "i":
                    if (_preDepth > 0) return;
                    AppendInline("*");
                    _markers.Push(InlineMarker.Emphasis);
                    return;
                case "img":
                    if (_preDepth > 0) return;
                    AppendImage(attributes);
                    return;
                case "tr":
                    EnsureNewline();
                    return;
                case "td":
                case "th":
                    if (_output.Length > 0 && _output[^1] != '\n') _output.Append(" | ");
                    return;
                case "dt":
                    EnsureNewline();
                    return;
                case "dd":
                    EnsureNewline();
                    _output.Append("  ");
                    return;
                case "sup":
                case "sub":
                    return;
            }
        }

        private void CloseTag(string name)
        {
            if (_skipDepth > 0)
            {
                if (IsSkippedElement(name)) _skipDepth--;
                return;
            }

            switch (name)
            {
                case "title":
                    _inTitle = false;
                    return;
                case "h1":
                case "h2":
                case "h3":
                case "h4":
                case "h5":
                case "h6":
                    EndBlock();
                    return;
                case "p":
                case "div":
                case "section":
                case "article":
                case "header":
                case "footer":
                case "main":
                case "aside":
                case "nav":
                case "figure":
                case "figcaption":
                    EndBlock();
                    return;
                case "blockquote":
                    EndBlock();
                    return;
                case "ul":
                case "ol":
                    if (_lists.Count > 0) _lists.Pop();
                    EndBlock();
                    return;
                case "li":
                    EnsureNewline();
                    return;
                case "pre":
                    if (_preDepth == 0) return;
                    _preDepth--;
                    if (!_preStarted) _output.Append("```\n");
                    else _output.Append("\n```");
                    EndBlock();
                    return;
                case "code":
                    if (_preDepth > 0) return;
                    if (PopMarker(InlineKind.Code)) AppendInline("`");
                    return;
                case "a":
                    if (_preDepth > 0) return;
                    if (PopLink(out var href) && href is not null) _output.Append("](").Append(href).Append(')');
                    return;
                case "strong":
                case "b":
                    if (_preDepth > 0) return;
                    if (PopMarker(InlineKind.Strong)) AppendInline("**");
                    return;
                case "em":
                case "i":
                    if (_preDepth > 0) return;
                    if (PopMarker(InlineKind.Emphasis)) AppendInline("*");
                    return;
                case "tr":
                    EnsureNewline();
                    return;
            }
        }

        private void AppendText(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty) return;
            var decoded = WebUtility.HtmlDecode(text.ToString());
            if (decoded.Length == 0) return;

            if (_inTitle)
            {
                _title.Append(decoded);
                return;
            }

            if (_skipDepth > 0) return;

            if (_preDepth > 0)
            {
                EnsurePreStarted();
                _output.Append(decoded.Replace("\r\n", "\n").Replace('\r', '\n'));
                return;
            }

            foreach (var current in decoded)
            {
                if (char.IsWhiteSpace(current))
                {
                    _pendingSpace = true;
                    continue;
                }

                if (_pendingSpace && _output.Length > 0 && _output[^1] is not (' ' or '\n'))
                    _output.Append(' ');
                _pendingSpace = false;
                _output.Append(current);
            }
        }

        private void AppendInline(string value)
        {
            _pendingSpace = false;
            _output.Append(value);
        }

        private void AppendImage(AttributeSet attributes)
        {
            var source = ResolveLink(attributes.Get("src"));
            if (source is null) return;
            var alt = attributes.Get("alt") ?? string.Empty;
            AppendInline($"![{alt.Replace(']', ')')}]({source})");
        }

        private string? ResolveLink(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            if (value.StartsWith('#')) return null;
            if (!Uri.TryCreate(baseUri, value, out var resolved)) return null;
            if (resolved.Scheme is not ("http" or "https")) return null;
            if (!string.IsNullOrEmpty(resolved.UserInfo)) return null;
            return resolved.AbsoluteUri;
        }

        private void StartBlock()
        {
            _pendingSpace = false;
            if (_output.Length == 0) return;
            TrimTrailingSpaces();
            if (_output[^1] != '\n') _output.Append('\n');
            if (_output.Length < 2 || _output[^2] != '\n') _output.Append('\n');
        }

        private void EndBlock()
        {
            _pendingSpace = false;
            if (_output.Length == 0) return;
            TrimTrailingSpaces();
            if (_output[^1] != '\n') _output.Append('\n');
            if (_output.Length < 2 || _output[^2] != '\n') _output.Append('\n');
        }

        private void EnsureNewline()
        {
            _pendingSpace = false;
            if (_output.Length == 0) return;
            TrimTrailingSpaces();
            if (_output[^1] != '\n') _output.Append('\n');
        }

        private void EnsurePreStarted()
        {
            if (_preStarted) return;
            _preStarted = true;
            _output.Append("```");
            if (!string.IsNullOrWhiteSpace(_preLanguage))
                _output.Append(_preLanguage.Trim().Replace("`", string.Empty));
            _output.Append('\n');
        }

        private void ClosePendingPre()
        {
            if (_preDepth == 0 || _preStarted) return;
            _preDepth = 0;
            _output.Append("```\n");
        }

        private void TrimTrailingSpaces()
        {
            while (_output.Length > 0 && _output[^1] == ' ') _output.Length--;
        }

        private bool PopLink(out string? href)
        {
            while (_markers.Count > 0)
            {
                var marker = _markers.Pop();
                if (marker.Kind != InlineKind.Link) continue;
                href = marker.Href;
                return true;
            }

            href = null;
            return false;
        }

        private bool PopMarker(InlineKind kind)
        {
            if (_markers.Count == 0 || _markers.Peek().Kind != kind) return false;
            _markers.Pop();
            return true;
        }

        private static string CollapseBlankLines(string value)
        {
            var builder = new StringBuilder(value.Length);
            var newlineRun = 0;
            foreach (var current in value)
            {
                if (current == '\n')
                {
                    newlineRun++;
                    if (newlineRun <= 2) builder.Append(current);
                    continue;
                }

                newlineRun = 0;
                builder.Append(current);
            }

            return builder.ToString();
        }

        private static string Truncate(string value, int length)
        {
            if (length <= 0) return string.Empty;
            if (length >= value.Length) return value;
            var end = length;
            if (char.IsHighSurrogate(value[end - 1])) end--;
            return value[..end];
        }

        private static bool StartsWith(string value, int index, string prefix)
        {
            return index + prefix.Length <= value.Length &&
                   value.AsSpan(index, prefix.Length).SequenceEqual(prefix);
        }

        private readonly record struct InlineMarker(InlineKind Kind, string? Href = null)
        {
            internal static InlineMarker Strong { get; } = new(InlineKind.Strong);
            internal static InlineMarker Emphasis { get; } = new(InlineKind.Emphasis);
            internal static InlineMarker Code { get; } = new(InlineKind.Code);
        }

        private enum InlineKind
        {
            Link,
            Strong,
            Emphasis,
            Code
        }

        private enum ListKind
        {
            Unordered,
            Ordered
        }

        private sealed class ListState(ListKind kind)
        {
            internal ListKind Kind { get; } = kind;

            internal int ItemCount { get; set; }
        }

        private readonly record struct AttributeSet(Dictionary<string, string> Values)
        {
            internal string? Get(string name) =>
                Values.TryGetValue(name, out var value) ? value : null;
        }
    }
}

/// <summary>The extracted title and Markdown-shaped body of one HTML document.</summary>
internal sealed record HtmlMarkdownDocument(string? Title, string Content, bool Truncated);
