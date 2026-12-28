using System.Text.Json;
using System.Text.RegularExpressions;

namespace NwsAlertBot.Config;

/// <summary>
/// Checks every config file before anything reads it, so a typo stops the bot with one line that
/// names the file and the line an editor shows, instead of a stack trace. Reads the files the way
/// the bot's loader does: comments and trailing commas allowed, keys compared ignoring case, and a
/// key that appears twice in one object is an error. See docs/TECHNICAL.md "Config files".
/// </summary>
public static class ConfigCheck
{
    private static readonly JsonDocumentOptions Options = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // JsonException messages end with "LineNumber: 86 | BytePositionInLine: 4." (sometimes after
    // "Path: ... |"). The line is reported separately, counted from 1.
    private static readonly Regex Position = new(@"\s*(Path:[^|]*\|\s*)?LineNumber:.*$", RegexOptions.Singleline);

    /// <summary>One message per problem, ready to print; empty when every file is fine.</summary>
    public static List<string> Problems(string? directory = null)
    {
        var problems = new List<string>();
        foreach (var (file, optional) in ConfigFiles.LoadOrder)
        {
            string path = directory == null ? file : Path.Combine(directory, file);
            if (!File.Exists(path))
            {
                if (!optional) problems.Add($"Config: {file} not found in {Path.GetFullPath(directory ?? ".")}.");
                continue;
            }

            string text = File.ReadAllText(path);
            try
            {
                using var doc = JsonDocument.Parse(text, Options);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    problems.Add($"Config: {file} must hold settings inside {{ }}.");
                    continue;
                }
                if (FindDuplicate(doc.RootElement, "") is { } duplicate)
                    problems.Add($"Config: {file} sets \"{duplicate}\" twice. Delete one of them.");
            }
            catch (JsonException ex)
            {
                problems.Add(Describe(file, text, ex));
            }
        }
        return problems;
    }

    private static string Describe(string file, string text, JsonException ex)
    {
        string reason = Position.Replace(ex.Message, "").Trim();
        if (ex.LineNumber is not long zeroBased)
            return $"Config: {file} is not valid JSON: {reason}";

        long line = zeroBased + 1;
        string message = $"Config: {file} line {line} is not valid JSON: {reason}";

        // "invalid after a value" means two values in a row: almost always a missing comma.
        if (!reason.Contains("invalid after a value", StringComparison.Ordinal)) return message;

        // If the error is the first thing on its line, the comma belongs at the end of the line before.
        string[] lines = text.Split('\n');
        long column = ex.BytePositionInLine ?? 0;
        bool atLineStart = line > 1 && zeroBased < lines.Length
            && lines[zeroBased].Take((int)Math.Min(column, lines[zeroBased].Length)).All(char.IsWhiteSpace);
        return atLineStart
            ? $"{message} Usually a missing comma at the end of line {line - 1}."
            : $"{message} Usually a missing comma just before it.";
    }

    // The config loader treats keys as case-insensitive and stops on one it has already seen.
    private static string? FindDuplicate(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                string key = path.Length == 0 ? property.Name : $"{path}:{property.Name}";
                if (!seen.TryAdd(property.Name, property.Name))
                    return path.Length == 0 ? seen[property.Name] : $"{path}:{seen[property.Name]}";
                if (FindDuplicate(property.Value, key) is { } nested) return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var item in element.EnumerateArray())
                if (FindDuplicate(item, $"{path}:{i++}") is { } nested) return nested;
        }
        return null;
    }
}
