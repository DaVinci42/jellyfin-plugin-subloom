using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubLoom.Storage;

namespace Jellyfin.Plugin.SubLoom.Context;

public static class GlossaryFilter
{
    public const int DefaultMaxChunkEntries = 50;
    public const int DefaultMaxCastEntries = 80;

    public static IReadOnlyList<GlossaryTerm> MatchChunkTerms(
        IReadOnlyList<GlossaryTerm> terms,
        string chunkText,
        int maxEntries = DefaultMaxChunkEntries)
    {
        if (terms.Count == 0 || string.IsNullOrWhiteSpace(chunkText))
        {
            return Array.Empty<GlossaryTerm>();
        }

        var matched = new List<(GlossaryTerm Term, int Frequency, int MaxAltLength)>();

        foreach (var term in terms)
        {
            var alternatives = SplitAlternatives(term.Source);
            var totalHits = 0;
            var maxLen = 0;

            foreach (var alt in alternatives)
            {
                var hits = CountOccurrences(chunkText, alt);
                if (hits > 0)
                {
                    totalHits += hits;
                    if (alt.Length > maxLen)
                    {
                        maxLen = alt.Length;
                    }
                }
            }

            if (totalHits > 0)
            {
                matched.Add((term, totalHits, maxLen));
            }
        }

        if (matched.Count == 0)
        {
            return Array.Empty<GlossaryTerm>();
        }

        var selected = matched.Count > maxEntries
            ? matched
                .OrderByDescending(static m => m.Frequency)
                .ThenByDescending(static m => m.MaxAltLength)
                .Take(maxEntries)
                .ToList()
            : matched;

        return selected
            .OrderByDescending(static m => m.MaxAltLength)
            .ThenBy(static m => m.Term.Source, StringComparer.Ordinal)
            .Select(static m => m.Term)
            .ToArray();
    }

    public static string BuildCastBlock(
        IReadOnlyList<GlossaryTerm> terms,
        int maxCastEntries = DefaultMaxCastEntries)
    {
        var gendered = terms
            .Where(static t => !string.IsNullOrWhiteSpace(t.Gender))
            .OrderBy(static t => t.Source, StringComparer.Ordinal)
            .Take(maxCastEntries)
            .ToArray();

        if (gendered.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# CAST - CHARACTER GENDERS");
        sb.AppendLine("MANDATORY: Each character below has a fixed gender across the entire work.");
        sb.AppendLine("Use matching pronouns and forms of address even when the source omits the subject.");
        foreach (var term in gendered)
        {
            var alternatives = SplitAlternatives(term.Source);
            var primarySource = alternatives.Length > 0 ? alternatives[0] : term.Source.Trim();
            if (string.IsNullOrWhiteSpace(primarySource))
            {
                continue;
            }

            sb.Append("  - ").Append(primarySource).Append(" (").Append(term.Target).Append("): ")
                .AppendLine(term.Gender);
        }

        return sb.ToString().TrimEnd();
    }

    public static string BuildChunkGlossaryBlock(IReadOnlyList<GlossaryTerm> matchedTerms)
    {
        if (matchedTerms.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("# GLOSSARY - REQUIRED TRANSLATIONS");
        sb.AppendLine("MANDATORY: Use these exact renderings whenever the source term appears.");
        foreach (var term in matchedTerms)
        {
            var forms = string.Join(", ", SplitAlternatives(term.Source));
            var hint = string.IsNullOrWhiteSpace(term.Gender)
                ? term.Category
                : $"{term.Category}, {term.Gender}";
            sb.Append("  - ").Append(forms).Append(" -> ").Append(term.Target)
                .Append("  [").Append(hint).AppendLine("]");
        }

        return sb.ToString().TrimEnd();
    }

    public static string[] SplitAlternatives(string source) =>
        source.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static int CountOccurrences(string text, string term)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return 0;
        }

        if (ContainsCjk(term))
        {
            var count = 0;
            var pos = 0;
            while ((pos = text.IndexOf(term, pos, StringComparison.Ordinal)) >= 0)
            {
                count++;
                pos += term.Length;
            }

            return count;
        }

        return Regex.Count(text, BuildWordBoundaryPattern(term), RegexOptions.CultureInvariant);
    }

    internal static string BuildWordBoundaryPattern(string term) =>
        $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(term)}(?![\p{{L}}\p{{N}}_])";

    public static bool ContainsCjk(string value)
    {
        foreach (var ch in value)
        {
            if ((ch >= '\u4E00' && ch <= '\u9FFF') ||
                (ch >= '\u3040' && ch <= '\u30FF') ||
                (ch >= '\uAC00' && ch <= '\uD7AF'))
            {
                return true;
            }
        }

        return false;
    }
}
