using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.SubLoom.Storage;

public static class GlossarySerializer
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true
    };

    public static string ExportJson(SeriesGlossary glossary)
    {
        var payload = new
        {
            series_id = glossary.SeriesId,
            name = glossary.SeriesName ?? string.Empty,
            source_lang = glossary.SourceLanguage,
            target_lang = glossary.TargetLanguage,
            terms = glossary.Terms.Select(static term => new
            {
                source = term.Source,
                target = term.Target,
                category = term.Category,
                gender = term.Gender
            })
        };

        return JsonSerializer.Serialize(payload, WriteOptions);
    }

    public static IReadOnlyList<GlossaryTerm> ImportJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<GlossaryTerm>();
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        JsonElement termsArray;

        if (root.ValueKind == JsonValueKind.Array)
        {
            termsArray = root;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("terms", out var nested) &&
                 nested.ValueKind == JsonValueKind.Array)
        {
            termsArray = nested;
        }
        else
        {
            return Array.Empty<GlossaryTerm>();
        }

        var result = new List<GlossaryTerm>();
        foreach (var element in termsArray.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var source = ReadFirstString(element, "source", "source_term");
            var target = ReadFirstString(element, "target", "translated_term", "translation");
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
            {
                continue;
            }

            var category = NormalizeCategory(ReadFirstString(element, "category", "type"));
            var gender = NormalizeGender(ReadFirstString(element, "gender", "sex"));
            result.Add(new GlossaryTerm(source.Trim(), target.Trim(), category, gender));
        }

        return result;
    }

    public static string ExportCsv(IReadOnlyList<GlossaryTerm> terms)
    {
        var sb = new StringBuilder();
        sb.AppendLine("source,target,category,gender");

        foreach (var term in terms)
        {
            sb.Append(EscapeCsv(term.Source)).Append(',')
                .Append(EscapeCsv(term.Target)).Append(',')
                .Append(EscapeCsv(term.Category)).Append(',')
                .AppendLine(EscapeCsv(term.Gender ?? string.Empty));
        }

        return sb.ToString();
    }

    public static IReadOnlyList<GlossaryTerm> ImportCsv(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return Array.Empty<GlossaryTerm>();
        }

        var normalized = csv.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2)
        {
            return Array.Empty<GlossaryTerm>();
        }

        var headers = ParseCsvRow(lines[0]).Select(static h => h.Trim().ToLowerInvariant()).ToArray();
        var sourceIndex = FindHeaderIndex(headers, "source", "source_term");
        var targetIndex = FindHeaderIndex(headers, "target", "translated_term", "translation");
        var categoryIndex = FindHeaderIndex(headers, "category", "type");
        var genderIndex = FindHeaderIndex(headers, "gender", "sex");

        if (sourceIndex < 0 || targetIndex < 0)
        {
            return Array.Empty<GlossaryTerm>();
        }

        var result = new List<GlossaryTerm>();
        for (var i = 1; i < lines.Length; i++)
        {
            var cols = ParseCsvRow(lines[i]);
            if (sourceIndex >= cols.Count || targetIndex >= cols.Count)
            {
                continue;
            }

            var source = cols[sourceIndex].Trim();
            var target = cols[targetIndex].Trim();
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
            {
                continue;
            }

            var category = categoryIndex >= 0 && categoryIndex < cols.Count
                ? NormalizeCategory(cols[categoryIndex])
                : "other";
            var gender = genderIndex >= 0 && genderIndex < cols.Count
                ? NormalizeGender(cols[genderIndex])
                : null;

            result.Add(new GlossaryTerm(source, target, category, gender));
        }

        return result;
    }

    public static string NormalizeCategory(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "other";
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "character" or "person" => "character",
            "location" or "place" => "location",
            "organization" or "org" => "organization",
            "item" => "item",
            "title" => "title",
            _ => "other"
        };
    }

    public static string? NormalizeGender(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "f" or "female" or "woman" or "feminine" => "female",
            "m" or "male" or "man" or "masculine" => "male",
            _ => null
        };
    }

    private static string? ReadFirstString(JsonElement obj, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }

        return null;
    }

    private static int FindHeaderIndex(string[] headers, params string[] aliases)
    {
        for (var i = 0; i < headers.Length; i++)
        {
            if (aliases.Contains(headers[i], StringComparer.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string EscapeCsv(string field)
    {
        if (field.Contains(',', StringComparison.Ordinal) ||
            field.Contains('"', StringComparison.Ordinal) ||
            field.Contains('\n', StringComparison.Ordinal))
        {
            return string.Format(CultureInfo.InvariantCulture, "\"{0}\"", field.Replace("\"", "\"\"", StringComparison.Ordinal));
        }

        return field;
    }

    private static List<string> ParseCsvRow(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }
}
