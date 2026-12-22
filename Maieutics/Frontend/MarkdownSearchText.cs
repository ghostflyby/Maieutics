using System.Net;
using System.Text;

namespace Maieutics.Frontend;

/// <summary>Projects Markdown to the visible text rendered by the shared Markdown-it renderer.</summary>
internal static class MarkdownSearchText
{
    private const string AsciiPunctuation = "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";

    internal static string Project(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var output = new StringBuilder(markdown.Length);
        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index];
            if (string.IsNullOrWhiteSpace(line))
            {
                index++;
                continue;
            }
            if (TryFence(line, out var fenceChar, out var fenceLength, out var indent))
            {
                index++;
                while (index < lines.Length &&
                    !IsClosingFence(lines[index], fenceChar, fenceLength))
                {
                    AppendBlock(output, RemoveIndent(lines[index], indent));
                    index++;
                }
                if (index < lines.Length) index++;
                continue;
            }
            if (IsThematicBreak(line) || IsLinkReferenceDefinition(line))
            {
                index++;
                continue;
            }
            if (TryTable(lines, index, output, out var next))
            {
                index = next;
                continue;
            }
            if (TryAtxHeading(line, out var heading))
            {
                AppendBlock(output, ProjectInline(heading));
                index++;
                continue;
            }
            if (index + 1 < lines.Length && IsSetextUnderline(lines[index + 1]))
            {
                AppendBlock(output, ProjectInline(TrimUpToThreeSpaces(line)));
                index += 2;
                continue;
            }
            if (TryBlockquote(line, out var quote))
            {
                if (!string.IsNullOrWhiteSpace(quote)) AppendBlock(output, Project(quote));
                index++;
                continue;
            }
            if (TryListMarker(line, out var listContent))
            {
                if (!string.IsNullOrWhiteSpace(listContent))
                    AppendBlock(output, Project(listContent));
                index++;
                continue;
            }
            var paragraph = new StringBuilder();
            while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]) &&
                !StartsBlock(lines, index))
            {
                if (paragraph.Length > 0) paragraph.Append('\n');
                paragraph.Append(TrimUpToThreeSpaces(lines[index]));
                index++;
            }
            if (paragraph.Length == 0)
            {
                paragraph.Append(TrimUpToThreeSpaces(lines[index]));
                index++;
            }
            AppendBlock(output, ProjectInline(paragraph.ToString()));
        }
        return output.ToString().Trim('\n');
    }

    private static void AppendBlock(StringBuilder output, string text)
    {
        if (text.Length == 0) return;
        if (output.Length > 0 && output[^1] != '\n') output.Append('\n');
        output.Append(text);
        output.Append('\n');
    }

    private static bool StartsBlock(string[] lines, int index)
    {
        var line = lines[index];
        return TryFence(line, out _, out _, out _) || IsThematicBreak(line) ||
            IsLinkReferenceDefinition(line) || TryAtxHeading(line, out _) ||
            TryBlockquote(line, out _) || TryListMarker(line, out _) ||
            (index + 1 < lines.Length && IsSetextUnderline(lines[index + 1])) ||
            (index + 1 < lines.Length && line.Contains('|') &&
                IsTableDelimiter(lines[index + 1]));
    }

    private static bool TryFence(string line, out char fenceChar, out int fenceLength,
        out int indent)
    {
        fenceChar = '\0';
        fenceLength = 0;
        indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        if (indent > 3 || indent >= line.Length || line[indent] is not ('`' or '~')) return false;
        fenceChar = line[indent];
        fenceLength = CountRun(line, indent, fenceChar);
        return fenceLength >= 3;
    }

    private static bool IsClosingFence(string line, char fenceChar, int fenceLength)
    {
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        if (indent > 3 || indent >= line.Length || line[indent] != fenceChar) return false;
        var run = CountRun(line, indent, fenceChar);
        if (run < fenceLength) return false;
        for (var index = indent + run; index < line.Length; index++)
            if (!char.IsWhiteSpace(line[index])) return false;
        return true;
    }

    private static string RemoveIndent(string line, int indent)
    {
        var removed = 0;
        while (removed < indent && removed < line.Length && line[removed] == ' ') removed++;
        return line[removed..];
    }

    private static bool IsThematicBreak(string line)
    {
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        if (indent > 3 || indent >= line.Length || line[indent] is not ('*' or '-' or '_'))
            return false;
        var marker = line[indent];
        var count = 0;
        for (var index = indent; index < line.Length; index++)
        {
            if (line[index] == marker) count++;
            else if (!char.IsWhiteSpace(line[index])) return false;
        }
        return count >= 3;
    }

    private static bool IsLinkReferenceDefinition(string line)
    {
        var content = TrimUpToThreeSpaces(line);
        if (content.Length < 4 || content[0] != '[') return false;
        var close = content.IndexOf(']');
        if (close < 1 || close + 1 >= content.Length || content[close + 1] != ':') return false;
        var destination = content[(close + 2)..].TrimStart();
        return destination.Length > 0;
    }

    private static bool TryAtxHeading(string line, out string heading)
    {
        heading = "";
        var indent = 0;
        while (indent < line.Length && indent < 4 && line[indent] == ' ') indent++;
        if (indent > 3 || indent >= line.Length || line[indent] != '#') return false;
        var hashes = CountRun(line, indent, '#');
        if (hashes > 6) return false;
        var contentStart = indent + hashes;
        if (contentStart < line.Length && line[contentStart] is not (' ' or '\t')) return false;
        var content = line[contentStart..].Trim();
        var trailing = content.Length;
        while (trailing > 0 && content[trailing - 1] == '#') trailing--;
        if (trailing < content.Length &&
            (trailing == 0 || char.IsWhiteSpace(content[trailing - 1])))
            content = content[..trailing].TrimEnd();
        heading = content;
        return true;
    }

    private static bool IsSetextUnderline(string line)
    {
        var content = TrimUpToThreeSpaces(line).TrimEnd();
        if (content.Length == 0 || content[0] is not ('=' or '-')) return false;
        for (var index = 1; index < content.Length; index++)
            if (content[index] != content[0]) return false;
        return true;
    }

    private static bool TryBlockquote(string line, out string content)
    {
        content = TrimUpToThreeSpaces(line);
        if (!content.StartsWith('>')) return false;
        while (content.StartsWith('>'))
        {
            content = content[1..];
            if (content.StartsWith(' ')) content = content[1..];
        }
        return true;
    }

    private static bool TryListMarker(string line, out string content)
    {
        content = "";
        var index = 0;
        while (index < line.Length && line[index] is ' ' or '\t') index++;
        if (index >= line.Length) return false;
        if (line[index] is '-' or '+' or '*')
        {
            if (index + 1 >= line.Length || line[index + 1] is not (' ' or '\t')) return false;
            content = line[(index + 1)..].TrimStart();
            return true;
        }
        var digits = 0;
        while (index + digits < line.Length && char.IsAsciiDigit(line[index + digits])) digits++;
        if (digits == 0 || index + digits >= line.Length ||
            line[index + digits] is not ('.' or ')')) return false;
        var after = index + digits + 1;
        if (after >= line.Length || line[after] is not (' ' or '\t')) return false;
        content = line[after..].TrimStart();
        return true;
    }

    private static bool TryTable(string[] lines, int index, StringBuilder output, out int next)
    {
        next = index;
        if (index + 1 >= lines.Length || !lines[index].Contains('|') ||
            !IsTableDelimiter(lines[index + 1])) return false;
        foreach (var cell in SplitTableRow(lines[index]))
            AppendBlock(output, ProjectInline(cell.Trim()));
        index += 2;
        while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]) &&
            lines[index].Contains('|'))
        {
            foreach (var cell in SplitTableRow(lines[index]))
                AppendBlock(output, ProjectInline(cell.Trim()));
            index++;
        }
        next = index;
        return true;
    }

    private static bool IsTableDelimiter(string line)
    {
        if (!line.Contains('|')) return false;
        var cells = SplitTableRow(line);
        return cells.Count > 0 && cells.All(IsDelimiterCell);
    }

    private static bool IsDelimiterCell(string cell)
    {
        var value = cell.Trim();
        if (value.Length == 0) return false;
        var start = value[0] == ':' ? 1 : 0;
        var end = value[^1] == ':' ? value.Length - 1 : value.Length;
        if (end <= start) return false;
        for (var index = start; index < end; index++)
            if (value[index] != '-') return false;
        return true;
    }

    private static List<string> SplitTableRow(string line)
    {
        var value = line.Trim();
        if (value.StartsWith('|')) value = value[1..];
        if (value.EndsWith('|') && !IsEscaped(value, value.Length - 1)) value = value[..^1];
        var cells = new List<string>();
        var cell = new StringBuilder();
        var codeRun = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character == '\\' && index + 1 < value.Length)
            {
                cell.Append(character).Append(value[++index]);
                continue;
            }
            if (character == '`')
            {
                var run = CountRun(value, index, '`');
                if (codeRun == 0) codeRun = run;
                else if (codeRun == run) codeRun = 0;
                cell.Append('`', run);
                index += run - 1;
                continue;
            }
            if (character == '|' && codeRun == 0)
            {
                cells.Add(cell.ToString());
                cell.Clear();
                continue;
            }
            cell.Append(character);
        }
        cells.Add(cell.ToString());
        return cells;
    }

    private static string ProjectInline(string text)
    {
        var output = new StringBuilder(text.Length);
        var skippedDelimiters = new HashSet<int>();
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (character == '`')
            {
                var run = CountRun(text, index, '`');
                var close = FindClosingBackticks(text, index + run, run);
                if (close >= 0)
                {
                    AppendCodeSpan(output, text[(index + run)..close]);
                    index = close + run;
                    continue;
                }
                output.Append('`', run);
                index += run;
                continue;
            }
            if (character == '\\')
            {
                if (index + 1 < text.Length)
                {
                    var next = text[index + 1];
                    if (next == '\n')
                    {
                        output.Append('\n');
                        index += 2;
                        continue;
                    }
                    if (IsAsciiPunctuation(next))
                    {
                        output.Append(next);
                        index += 2;
                        continue;
                    }
                }
                output.Append('\\');
                index++;
                continue;
            }
            if (character == '!' && index + 1 < text.Length && text[index + 1] == '[')
            {
                if (TryLink(text, index + 1, out _, out var end))
                {
                    index = end;
                    continue;
                }
                output.Append('!');
                index++;
                continue;
            }
            if (character == '[')
            {
                if (TryLink(text, index, out var label, out var end))
                {
                    output.Append(ProjectInline(label));
                    index = end;
                    continue;
                }
                output.Append('[');
                index++;
                continue;
            }
            if (character == '<')
            {
                if (TryAutolink(text, index, out var visible, out var end))
                {
                    output.Append(visible);
                    index = end;
                    continue;
                }
                output.Append('<');
                index++;
                continue;
            }
            if (character == '&')
            {
                if (TryEntity(text, index, out var decoded, out var end))
                {
                    output.Append(decoded);
                    index = end;
                    continue;
                }
                output.Append('&');
                index++;
                continue;
            }
            if (character is '*' or '~' or '_')
            {
                var run = CountRun(text, index, character);
                if (character == '~' && run < 2)
                {
                    output.Append(character, run);
                    index += run;
                    continue;
                }
                if (skippedDelimiters.Contains(index))
                {
                    index += run;
                    continue;
                }
                var close = FindClosingDelimiter(text, index + run, character, run);
                if (CanOpenDelimiter(text, index, run, character) && close >= 0)
                {
                    skippedDelimiters.Add(close);
                    index += run;
                    continue;
                }
                output.Append(character, run);
                index += run;
                continue;
            }
            output.Append(character);
            index++;
        }
        return output.ToString();
    }

    private static int FindClosingDelimiter(string text, int start, char character, int length)
    {
        var index = start;
        while (index < text.Length)
        {
            if (text[index] != character)
            {
                index++;
                continue;
            }
            var run = CountRun(text, index, character);
            if (run >= length && CanCloseDelimiter(text, index, run, character)) return index;
            index += run;
        }
        return -1;
    }

    private static bool CanOpenDelimiter(string text, int index, int run, char character)
    {
        var previous = index > 0 ? text[index - 1] : '\0';
        var next = index + run < text.Length ? text[index + run] : '\0';
        if (IsDelimiterWhitespace(next) ||
            (IsWordCharacter(previous) && IsWordCharacter(next) && character == '_')) return false;
        return !IsDelimiterPunctuation(next) || IsDelimiterWhitespace(previous) ||
            IsDelimiterPunctuation(previous);
    }

    private static bool CanCloseDelimiter(string text, int index, int run, char character)
    {
        var previous = index > 0 ? text[index - 1] : '\0';
        var next = index + run < text.Length ? text[index + run] : '\0';
        if (IsDelimiterWhitespace(previous) ||
            (IsWordCharacter(previous) && IsWordCharacter(next) && character == '_')) return false;
        return !IsDelimiterPunctuation(previous) || IsDelimiterWhitespace(next) ||
            IsDelimiterPunctuation(next);
    }

    private static bool IsDelimiterWhitespace(char character) =>
        character == '\0' || char.IsWhiteSpace(character);

    private static bool IsDelimiterPunctuation(char character) =>
        character != '\0' && (char.IsPunctuation(character) || char.IsSymbol(character));

    private static void AppendCodeSpan(StringBuilder output, string content)
    {
        var value = content.Replace('\n', ' ');
        if (value.Length >= 2 && value[0] == ' ' && value[^1] == ' ' &&
            value.Any(character => character != ' '))
            value = value[1..^1];
        output.Append(value);
    }

    private static int FindClosingBackticks(string text, int start, int length)
    {
        var index = start;
        while (index < text.Length)
        {
            if (text[index] != '`')
            {
                index++;
                continue;
            }
            var run = CountRun(text, index, '`');
            if (run == length) return index;
            index += run;
        }
        return -1;
    }

    private static bool TryLink(string text, int opening, out string label, out int end)
    {
        label = "";
        end = opening;
        var close = FindClosingBracket(text, opening);
        if (close < 0) return false;
        label = text[(opening + 1)..close];
        var after = close + 1;
        if (after < text.Length && text[after] == '(')
        {
            var closingParen = FindClosingParen(text, after + 1);
            if (closingParen < 0) return false;
            end = closingParen + 1;
            return true;
        }
        if (after < text.Length && text[after] == '[')
        {
            var reference = FindUnescaped(text, after + 1, ']');
            if (reference < 0) return false;
            end = reference + 1;
            return true;
        }
        return false;
    }

    private static int FindClosingBracket(string text, int opening)
    {
        var depth = 0;
        for (var index = opening; index < text.Length; index++)
        {
            if (text[index] == '\\')
            {
                index++;
                continue;
            }
            if (text[index] == '[') depth++;
            else if (text[index] == ']' && --depth == 0) return index;
        }
        return -1;
    }

    private static int FindClosingParen(string text, int start)
    {
        var depth = 1;
        var quote = '\0';
        for (var index = start; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '\\')
            {
                index++;
                continue;
            }
            if (quote != '\0')
            {
                if (character == quote) quote = '\0';
                continue;
            }
            if (character is '"' or '\'')
            {
                quote = character;
                continue;
            }
            if (character == '(') depth++;
            else if (character == ')' && --depth == 0) return index;
        }
        return -1;
    }

    private static int FindUnescaped(string text, int start, char target)
    {
        for (var index = start; index < text.Length; index++)
        {
            if (text[index] == '\\')
            {
                index++;
                continue;
            }
            if (text[index] == target) return index;
        }
        return -1;
    }

    private static bool TryAutolink(string text, int opening, out string visible, out int end)
    {
        visible = "";
        end = opening;
        var close = text.IndexOf('>', opening + 1);
        if (close < 0 || close - opening > 2048) return false;
        var value = text[(opening + 1)..close];
        if (value.Length == 0 || value.Any(char.IsWhiteSpace) ||
            !(HasUriScheme(value) || IsEmail(value))) return false;
        visible = value;
        end = close + 1;
        return true;
    }

    private static bool HasUriScheme(string value)
    {
        if (value.Length < 3 || !char.IsAsciiLetter(value[0])) return false;
        var colon = value.IndexOf(':');
        if (colon is < 2 or > 32 || colon == value.Length - 1) return false;
        for (var index = 1; index < colon; index++)
        {
            var character = value[index];
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('+' or '-' or '.'))
                return false;
        }
        return true;
    }

    private static bool IsEmail(string value)
    {
        var at = value.IndexOf('@');
        return at > 0 && at < value.Length - 1 && value.IndexOf('.', at + 1) > at + 1;
    }

    private static bool TryEntity(string text, int start, out string decoded, out int end)
    {
        decoded = "";
        end = start;
        var semicolon = text.IndexOf(';', start + 1);
        if (semicolon < 0 || semicolon - start > 32) return false;
        var body = text[(start + 1)..semicolon];
        if (body.Length == 0) return false;
        if (body[0] == '#')
        {
            var hex = body.Length > 1 && body[1] is 'x' or 'X';
            var digits = body[(hex ? 2 : 1)..];
            if (digits.Length == 0 ||
                !digits.All(character => hex ? char.IsAsciiHexDigit(character) : char.IsAsciiDigit(character)))
                return false;
        }
        else if (!char.IsLetter(body[0]) || !body.All(char.IsLetterOrDigit))
        {
            return false;
        }
        var entity = text[start..(semicolon + 1)];
        var value = WebUtility.HtmlDecode(entity);
        if (value == entity) return false;
        decoded = value;
        end = semicolon + 1;
        return true;
    }

    private static string TrimUpToThreeSpaces(string line)
    {
        var count = 0;
        while (count < line.Length && count < 3 && line[count] == ' ') count++;
        return line[count..];
    }

    private static int CountRun(string text, int start, char character)
    {
        var count = 0;
        while (start + count < text.Length && text[start + count] == character) count++;
        return count;
    }

    private static bool IsEscaped(string text, int index)
    {
        var slashes = 0;
        for (var cursor = index - 1; cursor >= 0 && text[cursor] == '\\'; cursor--) slashes++;
        return slashes % 2 == 1;
    }

    private static bool IsAsciiPunctuation(char character) =>
        AsciiPunctuation.Contains(character, StringComparison.Ordinal);

    private static bool IsWordCharacter(char character) =>
        char.IsLetterOrDigit(character) || character == '_';
}
