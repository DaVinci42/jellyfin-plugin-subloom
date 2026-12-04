using System.Diagnostics;
using Jellyfin.Plugin.SubLoom.Configuration;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Xunit;

namespace Jellyfin.Plugin.SubLoom.Tests.Subtitles;

public sealed class SubtitleCoreTests
{
    [Theory]
    [InlineData("chi", "zh-Hans", "Simplified Chinese", true)]
    [InlineData("zh-TW", "zh-Hant", "Traditional Chinese", true)]
    [InlineData("eng", "en", "English", false)]
    [InlineData("jpn", "ja", "Japanese", true)]
    [InlineData("fr-FR", "fr", "French", false)]
    public void LanguageNormalizer_MapsCommonCodes(string raw, string expectedCode, string expectedName, bool expectedCjk)
    {
        var result = LanguageNormalizer.Normalize(raw);

        Assert.Equal(expectedCode, result.CanonicalCode);
        Assert.Equal(expectedName, result.DisplayName);
        Assert.Equal(expectedCjk, result.IsCjk);
    }

    [Fact]
    public void SrtParser_HandlesBomMarkupAndDotTimestamps()
    {
        const string srt = "\uFEFF1\r\n00:00:01,500 --> 00:00:04.250\r\n<i>Hello</i> {\\an8}world!\r\nSecond line\r\n\r\n2\r\n00:00:05,000 --> 00:00:07,000\r\nNext cue\r\n";

        var cues = SrtParser.Parse(srt);

        Assert.Equal(2, cues.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), cues[0].Start);
        Assert.Equal(TimeSpan.FromMilliseconds(4250), cues[0].End);
        Assert.Equal("Hello world!\nSecond line", cues[0].Text);
        Assert.Equal("Next cue", cues[1].Text);
    }

    [Fact]
    public void SrtRenderer_RendersCleanTargetOnTopWithoutHtml()
    {
        var cues = new[]
        {
            new BilingualCue(1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3.5), "Hello\nthere", "你好\n朋友")
        };

        var rendered = SrtRenderer.RenderBilingual(cues, BilingualOrder.TargetTop);

        Assert.Contains("00:00:01,000 --> 00:00:03,500\n你好 朋友\nHello there\n", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("<font", rendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AssRenderer_ProducesDualStylesAndEscapesBraces()
    {
        var cues = new[]
        {
            new BilingualCue(1, TimeSpan.FromMilliseconds(1250), TimeSpan.FromMilliseconds(4890), "Wait {now}", "等等")
        };

        var rendered = AssRenderer.RenderBilingual(cues, new AssStyleOptions());

        Assert.Contains("PlayResX: 1920", rendered, StringComparison.Ordinal);
        Assert.Contains("PlayResY: 1080", rendered, StringComparison.Ordinal);
        Assert.Contains("Style: Primary,Sans-Serif,66,&H00FFFFFF", rendered, StringComparison.Ordinal);
        Assert.Contains("Style: Secondary,Sans-Serif,42,&H20DCDCDC", rendered, StringComparison.Ordinal);
        Assert.Contains("Dialogue: 0,0:00:01.25,0:00:04.89,Secondary,,0,0,0,,Wait ｛now｝", rendered, StringComparison.Ordinal);
        Assert.Contains("Dialogue: 1,0:00:01.25,0:00:04.89,Primary,,0,0,0,,等等", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void PostProcessor_StripsCjkTrailingPeriodAndDetectsUntranslated()
    {
        var zh = LanguageNormalizer.Normalize("zh-CN");
        var en = LanguageNormalizer.Normalize("en");

        Assert.Equal("你好世界", SubtitlePostProcessor.CleanTranslatedText("你好世界。", zh));
        Assert.Equal("真的吗？", SubtitlePostProcessor.CleanTranslatedText("真的吗？", zh));
        Assert.Equal("Hello world.", SubtitlePostProcessor.CleanTranslatedText("Hello world.", en));

        var cues = new[]
        {
            new BilingualCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(2), "We need to leave now.", "我们现在得走了"),
            new BilingualCue(2, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "We need to leave now.", "We need to leave now."),
            new BilingualCue(3, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), "OK", "OK")
        };

        var suspects = SubtitlePostProcessor.FindUntranslatedCueIndices(cues, en, zh);
        Assert.Equal([2], suspects);
    }

    [Fact]
    public async Task SourceExtractor_PrefersSidecarAndFallsBackToEmbeddedMkvSubtitle()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"subloom-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var srtFixturePath = Path.Combine(tempDir, "source.srt");
            await File.WriteAllTextAsync(
                srtFixturePath,
                "1\n00:00:00,100 --> 00:00:00,900\nHello from embedded stream.\n");

            var mkvPath = Path.Combine(tempDir, "episode01.mkv");
            await CreateFixtureMkvWithSubtitleAsync(mkvPath, srtFixturePath);

            var extractor = new SourceExtractor();

            Assert.True(await extractor.HasAvailableSourceAsync(mkvPath, "zh-Hans"));

            var embedded = await extractor.ExtractAsync(mkvPath, "zh-Hans");
            Assert.NotNull(embedded);
            Assert.Equal("en", embedded.LanguageCode);
            Assert.StartsWith("embedded:stream:", embedded.Origin, StringComparison.Ordinal);
            Assert.Single(embedded.Cues);
            Assert.Equal("Hello from embedded stream.", embedded.Cues[0].Text);

            var sidecarPath = Path.Combine(tempDir, "episode01.eng.srt");
            await File.WriteAllTextAsync(
                sidecarPath,
                "1\n00:00:00,200 --> 00:00:00,800\nHello from sidecar.\n");

            var sidecar = await extractor.ExtractAsync(mkvPath, "zh-Hans");
            Assert.NotNull(sidecar);
            Assert.Equal("en", sidecar.LanguageCode);
            Assert.Equal("sidecar:episode01.eng.srt", sidecar.Origin);
            Assert.Equal("Hello from sidecar.", sidecar.Cues[0].Text);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task CreateFixtureMkvWithSubtitleAsync(string mkvPath, string srtPath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in new[]
        {
            "-y",
            "-f", "lavfi", "-i", "color=c=black:s=160x90:d=1",
            "-i", srtPath,
            "-map", "0:v",
            "-map", "1:s",
            "-c:v", "mpeg4",
            "-c:s", "srt",
            "-metadata:s:s:0", "language=eng",
            mkvPath
        })
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        Assert.True(process.ExitCode == 0, $"ffmpeg failed: {stderr}");
    }
}
