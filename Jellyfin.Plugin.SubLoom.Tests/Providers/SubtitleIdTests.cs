using Jellyfin.Plugin.SubLoom.Providers;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Xunit;

namespace Jellyfin.Plugin.SubLoom.Tests.Providers;

public sealed class SubtitleIdTests
{
    [Theory]
    [InlineData("zh-Hans", SubtitleOutputFormat.Srt)]
    [InlineData("zh-Hant", SubtitleOutputFormat.Ass)]
    [InlineData("ja", SubtitleOutputFormat.Srt)]
    public void SubtitleId_RoundTripsItemLanguageAndFormat(string language, SubtitleOutputFormat format)
    {
        var itemId = Guid.NewGuid();
        var encoded = SubLoomSubtitleProvider.EncodeSubtitleId(itemId, language, format);

        var ok = SubLoomSubtitleProvider.TryDecodeSubtitleId(encoded, out var decodedId, out var decodedLang, out var decodedFormat);

        Assert.True(ok);
        Assert.Equal(itemId, decodedId);
        Assert.Equal(language, decodedLang);
        Assert.Equal(format, decodedFormat);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("other:00000000000000000000000000000000:zh-Hans:srt")]
    [InlineData("subloom:not-a-guid:zh-Hans:srt")]
    [InlineData("subloom:00000000000000000000000000000000:zh-Hans:vtt")]
    public void SubtitleId_RejectsMalformedIds(string raw)
    {
        var ok = SubLoomSubtitleProvider.TryDecodeSubtitleId(raw, out _, out _, out _);
        Assert.False(ok);
    }
}
