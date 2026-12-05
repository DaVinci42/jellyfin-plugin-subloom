using Jellyfin.Plugin.SubLoom.Pipeline;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Jellyfin.Plugin.SubLoom.Web;
using Xunit;

namespace Jellyfin.Plugin.SubLoom.Tests.Web;

public sealed class WebUiAndDeliveryTests
{
    [Fact]
    public void InjectScriptTag_InsertsBeforeClosingBodyAndIsIdempotent()
    {
        const string html = "<html><body><div id=\"root\"></div></body></html>";

        var once = WebUiInjectionMiddleware.InjectScriptTag(html, "/SubLoom/client.js");
        Assert.Contains("<script defer src=\"/SubLoom/client.js\" data-subloom-ui=\"1\"></script></body>", once, StringComparison.Ordinal);

        var twice = WebUiInjectionMiddleware.InjectScriptTag(once, "/SubLoom/client.js");
        Assert.Equal(once, twice);
    }

    [Fact]
    public void BuildSidecarPath_AppendsLanguageAndSubLoomTag()
    {
        var path = SubtitleDeliveryService.BuildSidecarPath("/mnt/wd/BT/TV/Show.S01E01.mkv", "zh-Hans");
        Assert.Equal(Path.Combine("/mnt/wd/BT/TV", "Show.S01E01.zh-hans.subloom.srt"), path);
    }

    [Fact]
    public void EvaluateAvailability_DetectsBitmapOnlyPgsAndVobSub()
    {
        var tracks = new[]
        {
            new SubtitleTrackDescriptor("PGSSUB", "eng", IsExternal: false, IsTextSubtitleStream: false),
            new SubtitleTrackDescriptor("dvd_subtitle", "jpn", IsExternal: false, IsTextSubtitleStream: false)
        };

        var result = SourceExtractor.EvaluateAvailability(null, tracks, "zh-Hans");

        Assert.False(result.IsSupported);
        Assert.Equal(SourceAvailabilityKind.BitmapOnly, result.Kind);
        Assert.Equal("bitmap_only", result.ReasonCode);
        Assert.Equal("PGS/VobSub", result.Detail);
    }

    [Fact]
    public void EvaluateAvailability_DetectsTargetLanguageOnlyAndIgnoresGeneratedSidecar()
    {
        var tracks = new[]
        {
            new SubtitleTrackDescriptor("subrip", "chi", IsExternal: false, IsTextSubtitleStream: true),
            new SubtitleTrackDescriptor("srt", "eng", IsExternal: true, Path: "/media/movie.zh-hans.subloom.srt", IsTextSubtitleStream: true)
        };

        var result = SourceExtractor.EvaluateAvailability(null, tracks, "zh-Hans");

        Assert.False(result.IsSupported);
        Assert.Equal(SourceAvailabilityKind.TargetLanguageOnly, result.Kind);
        Assert.Equal("target_only", result.ReasonCode);
    }

    [Fact]
    public void EvaluateAvailability_ReturnsAvailableWhenNonTargetTextTrackOrSidecarExists()
    {
        var embeddedTracks = new[]
        {
            new SubtitleTrackDescriptor("hdmv_pgs_subtitle", "eng", IsExternal: false, IsTextSubtitleStream: false),
            new SubtitleTrackDescriptor("subrip", "eng", IsExternal: false, IsTextSubtitleStream: true)
        };

        Assert.True(SourceExtractor.EvaluateAvailability(null, embeddedTracks, "zh-Hans").IsSupported);

        var tempDir = Path.Combine(Path.GetTempPath(), $"subloom-avail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var videoPath = Path.Combine(tempDir, "Demo.mkv");
            File.WriteAllText(videoPath, string.Empty);
            File.WriteAllText(Path.Combine(tempDir, "Demo.eng.srt"), "1\n00:00:01,000 --> 00:00:02,000\nHi\n");

            var pgsOnly = new[] { new SubtitleTrackDescriptor("PGSSUB", "eng", IsExternal: false, IsTextSubtitleStream: false) };
            Assert.True(SourceExtractor.EvaluateAvailability(videoPath, pgsOnly, "zh-Hans").IsSupported);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AggregateUnsupported_PrioritizesBitmapOverTargetOnlyAndNoSubtitles()
    {
        var (reason, detail) = SubtitleDeliveryService.AggregateUnsupported(
        [
            new SourceAvailability(SourceAvailabilityKind.NoSubtitles),
            new SourceAvailability(SourceAvailabilityKind.TargetLanguageOnly),
            new SourceAvailability(SourceAvailabilityKind.BitmapOnly, "PGS")
        ]);

        Assert.Equal("bitmap_only", reason);
        Assert.Equal("PGS", detail);
    }
}
