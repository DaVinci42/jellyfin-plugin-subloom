using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubLoom.Llm;

public static partial class LlmJsonParser
{
    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlockRegex();

    [GeneratedRegex(@"```(?:json)?\s*(?<body>[\s\S]*?)```", RegexOptions.IgnoreCase)]
    private static partial Regex CodeFenceRegex();

    public static bool TryDeserialize<T>(string rawResponse, out T? value)
    {
        var json = ExtractJsonPayload(rawResponse);
        if (string.IsNullOrWhiteSpace(json))
        {
            value = default;
            return false;
        }

        try
        {
            value = JsonSerializer.Deserialize<T>(json);
            return value is not null;
        }
        catch (JsonException)
        {
            value = default;
            return false;
        }
    }

    public static string ExtractJsonPayload(string rawResponse)
    {
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            return string.Empty;
        }

        var cleaned = ThinkBlockRegex().Replace(rawResponse, string.Empty).Trim();

        var fence = CodeFenceRegex().Match(cleaned);
        if (fence.Success)
        {
            cleaned = fence.Groups["body"].Value.Trim();
        }

        if (IsValidJson(cleaned))
        {
            return cleaned;
        }

        var firstObj = cleaned.IndexOf('{');
        var firstArr = cleaned.IndexOf('[');
        var start = (firstObj, firstArr) switch
        {
            ( < 0, < 0) => -1,
            ( >= 0, < 0) => firstObj,
            ( < 0, >= 0) => firstArr,
            _ => Math.Min(firstObj, firstArr)
        };

        if (start < 0)
        {
            return string.Empty;
        }

        var openChar = cleaned[start];
        var closeChar = openChar == '{' ? '}' : ']';
        var depth = 0;
        var inString = false;
        var escape = false;

        for (var i = start; i < cleaned.Length; i++)
        {
            var ch = cleaned[i];
            if (escape)
            {
                escape = false;
                continue;
            }

            if (ch == '\\' && inString)
            {
                escape = true;
                continue;
            }

            if (ch == '"')
            {
                inString = !inString;
                continue;
            }

            if (inString)
            {
                continue;
            }

            if (ch == openChar)
            {
                depth++;
            }
            else if (ch == closeChar)
            {
                depth--;
                if (depth == 0)
                {
                    var candidate = cleaned[start..(i + 1)];
                    return IsValidJson(candidate) ? candidate : string.Empty;
                }
            }
        }

        return string.Empty;
    }

    private static bool IsValidJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
