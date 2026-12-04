using Jellyfin.Plugin.SubLoom.Subtitles;

namespace Jellyfin.Plugin.SubLoom.Pipeline;

public static class SceneChunker
{
    public static IReadOnlyList<SubtitleChunk> BuildChunks(
        IReadOnlyList<SubtitleCue> cues,
        int targetLines = 40,
        double silenceGapSeconds = 2.5,
        int prevContextCount = 5,
        int nextPreviewCount = 4)
    {
        if (cues.Count == 0)
        {
            return Array.Empty<SubtitleChunk>();
        }

        var safeTarget = Math.Clamp(targetLines, 5, 120);
        var minLinesBeforeSplit = Math.Max(5, (int)(safeTarget * 0.6));
        var hardMaxLines = Math.Max(safeTarget + 10, (int)(safeTarget * 1.4));
        var silenceGap = TimeSpan.FromSeconds(Math.Clamp(silenceGapSeconds, 0.5, 15.0));

        var rawGroups = new List<(int StartOffset, int Count)>();
        var groupStart = 0;

        for (var i = 0; i < cues.Count; i++)
        {
            var currentCount = i - groupStart + 1;
            var isLast = i == cues.Count - 1;
            if (isLast)
            {
                rawGroups.Add((groupStart, currentCount));
                break;
            }

            var gapToNext = cues[i + 1].Start - cues[i].End;
            var shouldSplit =
                currentCount >= hardMaxLines ||
                (currentCount >= minLinesBeforeSplit && gapToNext >= silenceGap) ||
                (currentCount >= safeTarget && gapToNext >= TimeSpan.FromSeconds(1.0));

            if (shouldSplit)
            {
                rawGroups.Add((groupStart, currentCount));
                groupStart = i + 1;
            }
        }

        var chunks = new List<SubtitleChunk>(rawGroups.Count);
        for (var g = 0; g < rawGroups.Count; g++)
        {
            var (start, count) = rawGroups[g];
            var slice = cues.Skip(start).Take(count).ToArray();

            var prevStart = Math.Max(0, start - prevContextCount);
            var prev = cues.Skip(prevStart).Take(start - prevStart).ToArray();

            var nextStart = start + count;
            var next = cues.Skip(nextStart).Take(nextPreviewCount).ToArray();

            chunks.Add(new SubtitleChunk(g, slice, prev, next));
        }

        return chunks;
    }
}
