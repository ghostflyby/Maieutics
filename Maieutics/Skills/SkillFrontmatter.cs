using System.Text;

namespace Maieutics.Skills;

/// <summary>Parses the restricted <c>SKILL.md</c> frontmatter: one leading <c>---</c>-fenced
/// block of top-level scalar fields. Only <c>name</c> and <c>description</c> are read;
/// unknown keys are ignored so newer skill formats degrade visibly but do not fail. Supports
/// plain single-line scalars, quoted scalars, multi-line plain scalars, and YAML block scalars
/// (<c>&gt;</c>, <c>&gt;-</c>, <c>&gt;+</c>, <c>|</c>, <c>|-</c>, <c>|+</c>) without taking
/// a full YAML dependency (ADR 0039).</summary>
internal static class SkillFrontmatter
{
    /// <summary>Reads the frontmatter block. A file with no leading fence parses as an empty
    /// block (the caller decides whether the required description is missing); a malformed
    /// fence reports <paramref name="error"/>. Line endings normalize to LF first so a
    /// CRLF-authored file (Windows checkouts, Windows authors) parses identically.</summary>
    internal static bool TryRead(string body, out string? name, out string? description, out string? error)
    {
        name = null;
        description = null;
        error = null;
        var lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 0 || !IsFence(lines[0]))
            return true;

        var closingFence = -1;
        for (var index = 1; index < lines.Length; index++)
        {
            if (IsFence(lines[index].TrimEnd('\r')))
            {
                closingFence = index;
                break;
            }
        }

        if (closingFence < 0)
        {
            error = "The frontmatter block is not closed.";
            return false;
        }

        var parsedName = (string?)null;
        var parsedDescription = (string?)null;
        for (var index = 1; index < closingFence; index++)
        {
            var line = lines[index].TrimEnd('\r');
            // Only top-level keys (column 0) populate `name` and `description`; nested keys
            // inside structured blocks (for example `metadata:`) are ignored.
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] == '#') continue;

            var separator = line.IndexOf(':');
            if (separator <= 0) continue;

            var key = line[..separator].Trim();
            var isName = key.Equals("name", StringComparison.OrdinalIgnoreCase);
            var isDescription = key.Equals("description", StringComparison.OrdinalIgnoreCase);
            if (!isName && !isDescription) continue;

            var rawValue = line[(separator + 1)..].Trim();
            string value;
            if (IsBlockScalarHeader(rawValue))
            {
                value = ReadBlockScalar(lines, closingFence, ref index);
            }
            else if (TryUnquote(rawValue, out var unquoted))
            {
                value = unquoted;
            }
            else
            {
                value = ReadPlainScalar(rawValue, lines, closingFence, ref index);
            }

            if (value.Length == 0) continue;

            if (!IsCleanScalar(value))
            {
                error = isName
                    ? "The 'name' value contains control characters."
                    : "The 'description' value contains control characters.";
                return false;
            }

            if (isName)
                parsedName = value;
            else
                parsedDescription = value;
        }

        name = parsedName;
        // Only the description is bounded here; the name's own charset and length
        // rules are a validity question the discovery layer answers.
        description = parsedDescription is null ||
                      parsedDescription.Length <= SkillDescriptor.MaximumDescriptionLength
            ? parsedDescription
            : parsedDescription[..SkillDescriptor.MaximumDescriptionLength];
        return true;
    }

    private static bool IsBlockScalarHeader(string value)
    {
        if (value.Length == 0 || (value[0] != '>' && value[0] != '|')) return false;
        var index = 1;
        var sawChomp = false;
        var sawIndent = false;
        while (index < value.Length)
        {
            var ch = value[index];
            if (!sawChomp && ch is '-' or '+')
            {
                sawChomp = true;
                index++;
            }
            else if (!sawIndent && ch is >= '1' and <= '9')
            {
                sawIndent = true;
                index++;
            }
            else
            {
                break;
            }
        }

        while (index < value.Length && value[index] is ' ' or '\t') index++;
        return index == value.Length || value[index] == '#';
    }

    private static string ReadBlockScalar(string[] lines, int closingFence, ref int index)
    {
        var parts = new List<string>();
        while (index + 1 < closingFence)
        {
            var next = lines[index + 1].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(next))
            {
                index++;
                continue;
            }

            if (next[0] != ' ' && next[0] != '\t') break;

            index++;
            var segment = next.Trim();
            if (segment.Length > 0) parts.Add(segment);
        }

        return string.Join(' ', parts);
    }

    private static string ReadPlainScalar(string firstLine, string[] lines, int closingFence, ref int index)
    {
        var parts = new List<string>();
        if (firstLine.Length > 0) parts.Add(firstLine);
        while (index + 1 < closingFence)
        {
            var next = lines[index + 1].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(next))
            {
                // Advance past the entire blank run once so scanning stays O(n).
                var lookahead = index + 2;
                while (lookahead < closingFence && string.IsNullOrWhiteSpace(lines[lookahead].TrimEnd('\r')))
                    lookahead++;

                index = lookahead - 1;
                if (lookahead >= closingFence) break;

                var candidate = lines[lookahead].TrimEnd('\r');
                if (candidate.Length == 0 || candidate[0] is not (' ' or '\t'))
                    break;
                if (candidate.TrimStart().StartsWith('#'))
                    break;

                continue;
            }

            if (next[0] != ' ' && next[0] != '\t') break;

            var segment = next.Trim();
            if (segment.StartsWith('#'))
            {
                index++;
                if (parts.Count > 0) break;
                continue;
            }

            index++;
            if (segment.Length > 0) parts.Add(segment);
        }

        return string.Join(' ', parts);
    }

    private static bool TryUnquote(string value, out string unquoted)
    {
        unquoted = string.Empty;
        if (value.Length < 2) return false;
        if (value[0] == '\'' && value[^1] == '\'')
        {
            unquoted = value[1..^1].Replace("''", "'", StringComparison.Ordinal).Trim();
            return true;
        }

        if (value[0] != '"' || value[^1] != '"') return false;
        var builder = new StringBuilder(value.Length - 2);
        for (var i = 1; i < value.Length - 1; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length - 1)
            {
                i++;
                builder.Append(value[i] switch
                {
                    'n' or 'r' or 't' => ' ',
                    '"' => '"',
                    '\\' => '\\',
                    _ => value[i]
                });
            }
            else
            {
                builder.Append(value[i]);
            }
        }

        unquoted = builder.ToString().Trim();
        return true;
    }

    /// <summary>A scalar value must be one clean line: interior control characters (CR, NEL,
    /// U+2028/2029) would let untrusted content fake line breaks inside the system
    /// prompt's catalog section, breaking out of the one-line-per-entry framing. Shared
    /// with computed sources (plugin generators) validating their descriptors.</summary>
    internal static bool IsCleanScalar(string value)
    {
        foreach (var character in value)
            if (character < ' ' || character == '\u007f' || character is '\u2028' or '\u2029')
                return false;
        return true;
    }

    private static bool IsFence(string line)
    {
        return line is ['-', '-', '-'];
    }
}
