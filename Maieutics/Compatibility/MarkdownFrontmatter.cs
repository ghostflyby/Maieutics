using System.Text;

namespace Maieutics.Compatibility;

/// <summary>One parsed frontmatter value: a scalar, a boolean, or a sequence of scalars.</summary>
internal sealed record FrontmatterValue(string? Scalar, IReadOnlyList<string>? Items)
{
    internal bool IsList => Items is not null;

    internal bool TryGetBoolean(out bool value)
    {
        value = false;
        if (Scalar is not { } scalar) return false;
        switch (scalar.Trim().ToLowerInvariant())
        {
            case "true":
            case "yes":
                value = true;
                return true;
            case "false":
            case "no":
                value = false;
                return true;
            default:
                return false;
        }
    }

    internal IReadOnlyList<string> AsList() =>
        Items ?? (Scalar is { Length: > 0 } scalar ? [scalar] : []);
}

internal sealed record FrontmatterDocument(IReadOnlyDictionary<string, FrontmatterValue> Fields, string Body);

/// <summary>Restricted non-YAML frontmatter parser for foreign Markdown assets: a leading
/// <c>---</c>-fenced block of scalar, quoted scalar, inline array, block list, and folded or
/// literal block scalar entries. Unknown syntax fails the asset closed instead of being
/// silently reinterpreted.</summary>
internal static class MarkdownFrontmatter
{
    internal const int MaximumDocumentCharacters = 64 * 1024;
    internal const int MaximumFrontmatterLines = 128;

    internal static bool TryParse(string text, out FrontmatterDocument? document, out string error)
    {
        document = null;
        error = string.Empty;
        if (text.Length > MaximumDocumentCharacters)
        {
            error = $"The Markdown asset exceeds {MaximumDocumentCharacters} characters.";
            return false;
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            document = new FrontmatterDocument(new Dictionary<string, FrontmatterValue>(StringComparer.Ordinal), text);
            return true;
        }

        var fields = new Dictionary<string, FrontmatterValue>(StringComparer.Ordinal);
        var index = 1;
        for (; index < lines.Length; index++)
        {
            if (index > MaximumFrontmatterLines)
            {
                error = "The frontmatter block has too many lines.";
                return false;
            }

            var line = lines[index];
            if (line.Trim() == "---")
            {
                var body = string.Join('\n', lines.Skip(index + 1));
                document = new FrontmatterDocument(fields, body);
                return true;
            }

            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')) continue;
            if (char.IsWhiteSpace(line[0]))
            {
                error = $"Unexpected indented frontmatter line {index + 1}.";
                return false;
            }

            var separator = line.IndexOf(':');
            if (separator <= 0)
            {
                error = $"Malformed frontmatter line {index + 1}.";
                return false;
            }

            var key = line[..separator].Trim();
            if (key.Length is 0 or > 64 || fields.ContainsKey(key))
            {
                error = $"Invalid or repeated frontmatter key '{key}'.";
                return false;
            }

            var raw = line[(separator + 1)..].Trim();
            if (raw is "|" or ">")
            {
                var folded = raw == ">";
                var builder = new StringBuilder();
                index++;
                for (; index < lines.Length; index++)
                {
                    if (lines[index].Trim() == "---")
                    {
                        index--;
                        break;
                    }

                    if (lines[index].Length != 0 && !char.IsWhiteSpace(lines[index][0]))
                    {
                        error = $"Block scalar '{key}' is not indented.";
                        return false;
                    }

                    if (builder.Length > 0) builder.Append(folded ? ' ' : '\n');
                    builder.Append(lines[index].Trim());
                }

                if (!TryScalar(builder.ToString(), key, out var blockValue, out error)) return false;
                fields[key] = blockValue!;
                continue;
            }

            if (raw.Length == 0)
            {
                var items = new List<string>();
                while (index + 1 < lines.Length)
                {
                    var next = lines[index + 1];
                    if (next.Trim() == "---") break;
                    if (string.IsNullOrWhiteSpace(next) || next.TrimStart().StartsWith('#'))
                    {
                        index++;
                        continue;
                    }

                    if (!char.IsWhiteSpace(next[0])) break;
                    var trimmed = next.Trim();
                    if (!trimmed.StartsWith("- ", StringComparison.Ordinal))
                    {
                        error = $"Expected a list item for frontmatter key '{key}'.";
                        return false;
                    }

                    var item = trimmed[2..].Trim();
                    if (!TryScalar(item, key, out var scalar, out error)) return false;
                    items.Add(scalar!.Scalar!);
                    index++;
                }

                fields[key] = items.Count == 0
                    ? new FrontmatterValue(string.Empty, null)
                    : new FrontmatterValue(null, items);
                continue;
            }

            if (raw.StartsWith('[') && raw.EndsWith(']'))
            {
                var inner = raw[1..^1].Trim();
                var items = inner.Length == 0
                    ? []
                    : SplitInlineItems(inner, key, out error);
                if (items is null) return false;
                var list = new List<string>(items.Count);
                foreach (var item in items)
                {
                    if (!TryParseInlineScalar(item, key, out var value, out error)) return false;
                    list.Add(value!);
                }

                fields[key] = new FrontmatterValue(null, list);
                continue;
            }

            if (!TryScalar(raw, key, out var scalarValue, out error)) return false;
            fields[key] = scalarValue!;
        }

        error = "The frontmatter block is not closed.";
        return false;
    }

    private static IReadOnlyList<string>? SplitInlineItems(string inner, string key, out string error)
    {
        error = string.Empty;
        var items = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        for (var i = 0; i < inner.Length; i++)
        {
            var character = inner[i];
            if (quote != '\0')
            {
                current.Append(character);
                if (character == '\\' && i + 1 < inner.Length)
                {
                    current.Append(inner[++i]);
                    continue;
                }

                if (character == quote) quote = '\0';
                continue;
            }

            if (character is '\'' or '"')
            {
                quote = character;
                current.Append(character);
                continue;
            }

            if (character == ',')
            {
                items.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }

            current.Append(character);
        }

        if (quote != '\0')
        {
            error = $"Inline array for '{key}' has an unterminated quote.";
            return null;
        }

        items.Add(current.ToString().Trim());
        return items;
    }

    private static bool TryScalar(
        string raw,
        string key,
        out FrontmatterValue? value,
        out string error)
    {
        value = null;
        error = string.Empty;
        if (raw.Length == 0)
        {
            value = new FrontmatterValue(string.Empty, null);
            return true;
        }

        if (!TryParseInlineScalar(raw, key, out var scalar, out error)) return false;
        value = new FrontmatterValue(scalar, null);
        return true;
    }

    private static bool TryParseInlineScalar(
        string raw,
        string key,
        out string? value,
        out string error)
    {
        value = null;
        error = string.Empty;
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            var builder = new StringBuilder(trimmed.Length - 2);
            for (var i = 1; i < trimmed.Length - 1; i++)
            {
                var character = trimmed[i];
                if (character == '\\' && i + 1 < trimmed.Length - 1)
                {
                    var escaped = trimmed[++i];
                    builder.Append(escaped switch
                    {
                        'n' => '\n',
                        't' => '\t',
                        'r' => '\r',
                        _ => escaped
                    });
                    continue;
                }

                builder.Append(character);
            }

            value = builder.ToString();
        }
        else if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
        {
            value = trimmed[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }
        else
        {
            if (trimmed.Any(static character => character is '\u0000' or '\r' or '\n'))
            {
                error = $"Frontmatter field '{key}' contains an invalid character.";
                return false;
            }

            value = trimmed;
        }

        return true;
    }
}
