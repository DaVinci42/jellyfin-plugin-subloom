using Jellyfin.Plugin.SubLoom.Providers;
using Xunit;

namespace Jellyfin.Plugin.SubLoom.Tests.Providers;

public sealed class SubtitleIdTests
{
    [Theory]
    [InlineData("zh-Hans", "gpt-4o-mini")]
    [InlineData("zh-Hant", "qwen3:14b")]
    [InlineData("ja", "anthropic/claude-sonnet-4")]
    public void SubtitleId_RoundTripsItemLanguageAndModel(string language, string model)
    {
        var itemId = Guid.NewGuid();
        var encoded = SubLoomSubtitleProvider.EncodeSubtitleId(itemId, language, model);

        var ok = SubLoomSubtitleProvider.TryDecodeSubtitleId(encoded, out var decodedId, out var decodedLang, out var decodedModel);

        Assert.True(ok);
        Assert.Equal(itemId, decodedId);
        Assert.Equal(language, decodedLang);
        Assert.Equal(model, decodedModel);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("other:00000000000000000000000000000000:zh-Hans:bW9kZWw")]
    [InlineData("subloom:not-a-guid:zh-Hans:bW9kZWw")]
    public void SubtitleId_RejectsMalformedIds(string raw)
    {
        var ok = SubLoomSubtitleProvider.TryDecodeSubtitleId(raw, out _, out _, out _);
        Assert.False(ok);
    }
}
