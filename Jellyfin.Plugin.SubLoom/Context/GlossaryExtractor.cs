using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubLoom.Llm;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Microsoft.Extensions.AI;

namespace Jellyfin.Plugin.SubLoom.Context;

public interface IGlossaryExtractor
{
    Task<IReadOnlyList<GlossaryTerm>> ExtractIncrementalAsync(
        IChatClient chatClient,
        MediaContext mediaContext,
        IReadOnlyList<SubtitleCue> cues,
        NormalizedLanguage sourceLanguage,
        NormalizedLanguage targetLanguage,
        IReadOnlyList<GlossaryTerm> existingTerms,
        CancellationToken cancellationToken = default);
}

public sealed partial class GlossaryExtractor : IGlossaryExtractor
{
    private const int MaxSampleChars = 6000;

    [GeneratedRegex(@"(?<=[\s,;:'""(])([A-Z][a-z]{2,}(?:\s+[A-Z][a-z]{2,})?)")]
    private static partial Regex MidSentenceProperNounRegex();

    public async Task<IReadOnlyList<GlossaryTerm>> ExtractIncrementalAsync(
        IChatClient chatClient,
        MediaContext mediaContext,
        IReadOnlyList<SubtitleCue> cues,
        NormalizedLanguage sourceLanguage,
        NormalizedLanguage targetLanguage,
        IReadOnlyList<GlossaryTerm> existingTerms,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatClient);

        if (cues.Count == 0)
        {
            return Array.Empty<GlossaryTerm>();
        }

        var sample = BuildTargetedSample(cues, MaxSampleChars);
        var systemPrompt = $$"""
            You are a professional subtitle localization terminology extractor.
            Extract recurring proper nouns (characters, locations, organizations, items, titles) from the provided metadata and subtitle excerpts for translation from {{sourceLanguage.DisplayName}} to {{targetLanguage.DisplayName}}.
            Rules:
            - Output ONLY a JSON object with shape: {"terms":[{"source":"...","target":"...","category":"character|location|organization|item|title|other","gender":"male|female|null"}]}
            - For category="character", set gender to "male" or "female" ONLY when clear textual or metadata evidence exists; otherwise null. Never guess from a name alone.
            - Do NOT include ordinary common nouns or verbs.
            - Reuse and keep existing translations if a term is already listed below; only propose new terms or missing genders.
            """;

        var userBuilder = new StringBuilder();
        userBuilder.AppendLine("# MEDIA METADATA");
        userBuilder.Append("Title: ").AppendLine(mediaContext.Title);
        if (!string.IsNullOrWhiteSpace(mediaContext.SeriesName))
        {
            userBuilder.Append("Series: ").AppendLine(mediaContext.SeriesName);
        }

        if (!string.IsNullOrWhiteSpace(mediaContext.SeriesOverview))
        {
            userBuilder.Append("Series Overview: ").AppendLine(mediaContext.SeriesOverview);
        }

        if (!string.IsNullOrWhiteSpace(mediaContext.Overview))
        {
            userBuilder.Append("Episode Overview: ").AppendLine(mediaContext.Overview);
        }

        if (mediaContext.CharacterRoles is { Count: > 0 })
        {
            userBuilder.Append("Known Cast Roles: ").AppendLine(string.Join(", ", mediaContext.CharacterRoles.Take(30)));
        }

        if (existingTerms.Count > 0)
        {
            userBuilder.AppendLine();
            userBuilder.AppendLine("# EXISTING LOCKED GLOSSARY");
            foreach (var term in existingTerms.Take(80))
            {
                userBuilder.Append("- ").Append(term.Source).Append(" -> ").AppendLine(term.Target);
            }
        }

        userBuilder.AppendLine();
        userBuilder.AppendLine("# SUBTITLE EXCERPTS");
        userBuilder.AppendLine(sample);

        var response = await chatClient.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, systemPrompt),
                new ChatMessage(ChatRole.User, userBuilder.ToString())
            ],
            new ChatOptions
            {
                Temperature = 0.1f,
                ResponseFormat = ChatResponseFormat.Json
            },
            cancellationToken).ConfigureAwait(false);

        var raw = response.Text ?? string.Empty;
        var json = LlmJsonParser.ExtractJsonPayload(raw);
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<GlossaryTerm>();
        }

        var parsed = GlossarySerializer.ImportJson(json);
        return parsed
            .Where(static term =>
                !string.IsNullOrWhiteSpace(term.Source) &&
                !string.IsNullOrWhiteSpace(term.Target) &&
                !string.Equals(term.Source, term.Target, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(static term => term.Source, StringComparer.OrdinalIgnoreCase)
            .Take(60)
            .ToArray();
    }

    internal static string BuildTargetedSample(IReadOnlyList<SubtitleCue> cues, int charBudget)
    {
        var fullText = string.Join("\n", cues.Select(static c => c.Text.Replace('\n', ' ')));
        if (fullText.Length <= charBudget)
        {
            return fullText;
        }

        var sb = new StringBuilder(charBudget + 128);
        var uniformBudget = charBudget / 3;
        const int segmentCount = 6;
        var segmentLen = Math.Max(160, uniformBudget / segmentCount);

        for (var i = 0; i < segmentCount; i++)
        {
            var offset = (int)((long)i * (fullText.Length - segmentLen) / Math.Max(1, segmentCount - 1));
            var slice = fullText.Substring(offset, Math.Min(segmentLen, fullText.Length - offset)).Trim();
            if (sb.Length > 0)
            {
                sb.AppendLine("\n[...]");
            }

            sb.Append(slice);
        }

        var recurringNames = MidSentenceProperNounRegex()
            .Matches(fullText)
            .Select(static m => m.Groups[1].Value.Trim())
            .GroupBy(static name => name, StringComparer.Ordinal)
            .Where(static g => g.Count() >= 3)
            .OrderByDescending(static g => g.Count())
            .Select(static g => g.Key)
            .Take(20);

        var uniformSample = sb.ToString();
        var addedSnippets = new List<string>();

        foreach (var name in recurringNames)
        {
            if (sb.Length >= charBudget)
            {
                break;
            }

            if (uniformSample.Contains(name, StringComparison.Ordinal) ||
                addedSnippets.Any(snippet => snippet.Contains(name, StringComparison.Ordinal)))
            {
                continue;
            }

            var idx = fullText.IndexOf(name, StringComparison.Ordinal);
            if (idx < 0)
            {
                continue;
            }

            var start = Math.Max(0, idx - 120);
            var len = Math.Min(260, fullText.Length - start);
            var snippet = fullText.Substring(start, len).Trim();
            addedSnippets.Add(snippet);
            sb.AppendLine("\n[...]");
            sb.Append(snippet);
        }

        return sb.Length > charBudget ? sb.ToString(0, charBudget) : sb.ToString();
    }
}
