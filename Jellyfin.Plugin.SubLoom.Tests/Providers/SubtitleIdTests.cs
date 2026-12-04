using Jellyfin.Plugin.SubLoom.Providers;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Xunit;

namespace Jellyfin.Plugin.SubLoom.Tests.Providers;

public sealed class SubtitleIdTests
{
    [Theory]
    [InlineData("zh-Hans", SubtitleOutputFormat.Srt, "gpt-4o-mini")]
    [InlineData("zh-Hant", SubtitleOutputFormat.Ass, "qwen3:14b")]
    [InlineData("ja", SubtitleOutputFormat.Srt, "anthropic/claude-sonnet-4")]
    public void SubtitleId_RoundTripsItemLanguageFormatAndModel(string language, SubtitleOutputFormat format, string model)
    {
        var itemId = Guid.NewGuid();
        var encoded = SubLoomSubtitleProvider.EncodeSubtitleId(itemId, language, format, model);

        var ok = SubLoomSubtitleProvider.TryDecodeSubtitleId(encoded, out var decodedId, out var decodedLang, out var decodedFormat, out var decodedModel);

        Assert.True(ok);
        Assert.Equal(itemId, decodedId);
        Assert.Equal(language, decodedLang);
        Assert.Equal(format, decodedFormat);
        Assert.Equal(model, decodedModel);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("other:00000000000000000000000000000000:zh-Hans:srt:bW9kZWw")]
    [InlineData("subloom:not-a-guid:zh-Hans:srt:bW9kZWw")]
    [InlineData("subloom:00000000000000000000000000000000:zh-Hans:vtt:bW9kZWw")]
    public void SubtitleId_RejectsMalformedIds(string raw)
    {
        var ok = SubLoomSubtitleProvider.TryDecodeSubtitleId(raw, out _, out _, out _, out _);
        Assert.False(ok);
    }
}
