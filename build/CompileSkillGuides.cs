using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

public sealed class CompileSkillGuides : Task
{
    [Required] public ITaskItem[] Pages { get; set; }
    [Required] public string Destination { get; set; }
    [Output] public ITaskItem[] Resources { get; set; }

    public override bool Execute()
    {
        Directory.CreateDirectory(Destination);
        var index = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var page in Pages)
        {
            try
            {
                Import(page.ItemSpec, index);
            }
            catch (InvalidDataException error)
            {
                Log.LogError("{0}: {1}", page.ItemSpec, error.Message);
            }
        }

        if (Log.HasLoggedErrors) return false;
        var manifest = Path.Combine(Destination, "index.tsv");
        WriteIfChanged(manifest, string.Concat(index.Values.Select(line => line + Environment.NewLine)));
        Resources = index.Keys.Select(name => name + ".md").Concat(new[] { "index.tsv" })
            .Select(name => new TaskItem(Path.Combine(Destination, name))).ToArray();
        return true;
    }

    private static void WriteIfChanged(string path, string content)
    {
        if (!File.Exists(path) || !string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
            File.WriteAllText(path, content);
    }

    private void Import(string path, IDictionary<string, string> index)
    {
        using var reader = File.OpenText(path);
        if (reader.ReadLine() != "---") return;
        var header = new List<string>();
        string line;
        while ((line = reader.ReadLine()) != "---")
        {
            if (line == null) throw new InvalidDataException("Unclosed frontmatter.");
            header.Add(line.TrimEnd());
        }

        if (!header.Any(item => item.StartsWith("maieutics:", StringComparison.Ordinal))) return;
        var fields = new Dictionary<string, string>();
        var section = false;
        var conditions = false;
        foreach (var item in header)
        {
            var key = item.TrimStart();
            if (key.Length == 0 || key.StartsWith("#", StringComparison.Ordinal)) continue;
            var depth = item.Length - key.Length;
            var colon = key.IndexOf(':');
            if (colon < 1) throw new InvalidDataException("Expected a frontmatter field.");
            var value = key.Substring(colon + 1).Trim();
            key = key.Substring(0, colon);
            if (depth == 0)
            {
                section = key == "maieutics";
                conditions = false;
                if (!section && key != "description") continue;
            }
            else if (!section) continue;
            else if (depth == 2 && (key == "skill" || key == "appliesTo"))
                conditions = key == "appliesTo";
            else if (depth != 4 || !conditions || (key != "tools" && key != "capabilities" && key != "outputTargets"))
                throw new InvalidDataException("Invalid skill field or indentation: " + key);
            if (fields.ContainsKey(key) || ((key == "maieutics" || key == "appliesTo") && value.Length != 0))
                throw new InvalidDataException("Invalid or repeated field: " + key);
            fields.Add(key, value);
        }

        if (fields.ContainsKey("appliesTo") &&
            !fields.ContainsKey("tools") && !fields.ContainsKey("capabilities") && !fields.ContainsKey("outputTargets"))
            throw new InvalidDataException("Empty applicability conditions.");
        var name = Scalar(fields, "skill");
        if (!Regex.IsMatch(name, "^[a-z0-9][a-z0-9-]{0,63}$") || index.ContainsKey(name))
            throw new InvalidDataException("Invalid or duplicate skill name: " + name);
        var description = Scalar(fields, "description");
        if (description.Length > 1024 || description.Any(char.IsControl))
            throw new InvalidDataException("Invalid skill description.");
        var body = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(body) || Encoding.UTF8.GetByteCount(body) > 4 * 1024 * 1024)
            throw new InvalidDataException("Empty or oversized skill body.");
        index.Add(name, string.Join("\t", name, description, List(fields, "tools"),
            List(fields, "capabilities", "StreamingText", "FunctionCalling", "ImageInput", "DocumentInput"),
            List(fields, "outputTargets", "Human", "ParentAgent", "Unattended")));
        WriteIfChanged(Path.Combine(Destination, name + ".md"), body);
    }

    private static string Scalar(Dictionary<string, string> fields, string key)
    {
        if (!fields.TryGetValue(key, out var value)) throw new InvalidDataException("Missing " + key);
        if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[value.Length - 1] == value[0])
            value = value.Substring(1, value.Length - 2);
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Empty " + key);
        return value;
    }

    private static string List(Dictionary<string, string> fields, string key, params string[] allowed)
    {
        if (!fields.TryGetValue(key, out var value)) return "";
        if (!Regex.IsMatch(value, "^\\[\\s*\"[a-zA-Z0-9_.-]+\"(\\s*,\\s*\"[a-zA-Z0-9_.-]+\")*\\s*\\]$"))
            throw new InvalidDataException("Expected a list of quoted names for " + key);
        var names = Regex.Matches(value, "[a-zA-Z0-9_.-]+").Cast<Match>().Select(match => match.Value).ToArray();
        if (allowed.Length != 0 && names.Any(name => !allowed.Contains(name)))
            throw new InvalidDataException("Unknown value in " + key);
        return string.Join(",", names);
    }
}
