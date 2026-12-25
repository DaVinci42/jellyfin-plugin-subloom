using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubLoom.Llm;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Microsoft.Extensions.AI;

namespace Jellyfin.Plugin.SubLoom.Context;

public sealed class TermFixer
{
    public async Task<(IReadOnlyList<BilingualCue> UpdatedCues, TermFixResult Report)> ApplyAsync(
        IReadOnlyList<BilingualCue> cues,
        IReadOnlyList<TermFixRule> rules,
        TermFixMode mode,
        NormalizedLanguage targetLanguage,
        IChatClient? chatClient = null,
        CancellationToken cancellationToken = default)
    {
        if (cues.Count == 0 || rules.Count == 0)
        {
            return (cues, new TermFixResult(0, 0, 0, Array.Empty<TermFixEntryReport>()));
        }

        var orderedForms = rules
            .SelectMany(static rule => rule.WrongForms
                .Where(static f => !string.IsNullOrWhiteSpace(f))
                .Select(f => (WrongForm: f.Trim(), rule.CorrectTerm)))
            .OrderByDescending(static pair => pair.WrongForm.Length)
            .ToArray();

        var updated = cues.ToArray();
        var reports = new List<TermFixEntryReport>();
        var fixedCount = 0;
        var needsReviewCount = 0;

        if (mode == TermFixMode.Literal || chatClient is null)
        {
            for (var i = 0; i < updated.Length; i++)
            {
                var before = updated[i].TranslatedText;
                var after = ApplyLiteralReplacements(before, orderedForms);
                if (!string.Equals(before, after, StringComparison.Ordinal))
                {
                    updated[i] = updated[i] with { TranslatedText = after };
                    fixedCount++;
                    reports.Add(new TermFixEntryReport(updated[i].Index, before, after, "literal"));
                }
            }

            return (updated, new TermFixResult(fixedCount, fixedCount, 0, reports));
        }

        var matchedIndices = new List<int>();
        for (var i = 0; i < updated.Length; i++)
        {
            if (HasUnfixedWrongForm(updated[i].TranslatedText, orderedForms))
            {
                matchedIndices.Add(i);
            }
        }

        if (matchedIndices.Count == 0)
        {
            return (updated, new TermFixResult(0, 0, 0, Array.Empty<TermFixEntryReport>()));
        }

        var rulesDescription = string.Join(
            "\n",
            rules.Select(static r => $"- Replace [{string.Join(" | ", r.WrongForms)}] with \"{r.CorrectTerm}\""));

        var systemPrompt = $"""
            You are performing targeted terminology correction on already-translated {targetLanguage.DisplayName} subtitles.
            Apply ONLY the requested term replacements and adjust adjacent grammar/particles if needed so the line reads naturally.
            Do NOT rewrite unrelated parts of the sentence.
            Return ONLY a JSON object mapping each input cue id string to its corrected text.
            """;

        const int batchSize = 12;
        for (var offset = 0; offset < matchedIndices.Count; offset += batchSize)
        {
            var batchPositions = matchedIndices.Skip(offset).Take(batchSize).ToArray();
            var payload = batchPositions.ToDictionary(
                pos => updated[pos].Index.ToString(CultureInfo.InvariantCulture),
                pos => updated[pos].TranslatedText
            );

            var userPrompt = $"# RULES\n{rulesDescription}\n\n# LINES\n{JsonSerializer.Serialize(payload)}";

            var response = await chatClient.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, systemPrompt),
                    new ChatMessage(ChatRole.User, userPrompt)
                ],
                new ChatOptions
                {
                    Temperature = 0.1f,
                    ResponseFormat = ChatResponseFormat.Json
                },
                cancellationToken).ConfigureAwait(false);

            LlmJsonParser.TryDeserialize<Dictionary<string, string>>(response.Text ?? string.Empty, out var parsed);

            foreach (var pos in batchPositions)
            {
                var cue = updated[pos];
                var key = cue.Index.ToString(CultureInfo.InvariantCulture);
                if (parsed is not null &&
                    parsed.TryGetValue(key, out var candidate) &&
                    !string.IsNullOrWhiteSpace(candidate) &&
                    !HasUnfixedWrongForm(candidate, orderedForms))
                {
                    var cleaned = SubtitlePostProcessor.CleanTranslatedText(candidate, targetLanguage);
                    updated[pos] = cue with { TranslatedText = cleaned };
                    fixedCount++;
                    reports.Add(new TermFixEntryReport(cue.Index, cue.TranslatedText, cleaned, "fixed"));
                }
                else
                {
                    needsReviewCount++;
                    reports.Add(new TermFixEntryReport(cue.Index, cue.TranslatedText, cue.TranslatedText, "needs_review"));
                }
            }
        }

        return (updated, new TermFixResult(matchedIndices.Count, fixedCount, needsReviewCount, reports));
    }

    private static bool HasUnfixedWrongForm(
        string text,
        IReadOnlyList<(string WrongForm, string CorrectTerm)> orderedForms)
    {
        foreach (var (wrongForm, correctTerm) in orderedForms)
        {
            var candidate = !string.IsNullOrEmpty(correctTerm) &&
                            correctTerm.Contains(wrongForm, StringComparison.OrdinalIgnoreCase)
                ? text.Replace(correctTerm, string.Empty, StringComparison.OrdinalIgnoreCase)
                : text;

            if (ContainsForm(candidate, wrongForm))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsForm(string text, string form) =>
        GlossaryFilter.ContainsCjk(form)
            ? text.Contains(form, StringComparison.Ordinal)
            : Regex.IsMatch(text, GlossaryFilter.BuildWordBoundaryPattern(form), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string ApplyLiteralReplacements(
        string text,
        IReadOnlyList<(string WrongForm, string CorrectTerm)> orderedForms)
    {
        var current = text;
        foreach (var (wrongForm, correctTerm) in orderedForms)
        {
            current = GlossaryFilter.ContainsCjk(wrongForm)
                ? current.Replace(wrongForm, correctTerm, StringComparison.Ordinal)
                : Regex.Replace(current, GlossaryFilter.BuildWordBoundaryPattern(wrongForm), correctTerm, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        return current;
    }
}
