using Jellyfin.Plugin.SubLoom.Configuration;
using Xunit;

namespace Jellyfin.Plugin.SubLoom.Tests;

public sealed class PluginConfigurationTests
{
    [Fact]
    public void Defaults_MatchDesignDecisions()
    {
        var config = new PluginConfiguration();

        Assert.Equal(BilingualOrder.TargetTop, config.BilingualOrder);
        Assert.Equal("zh-Hans", config.DefaultTargetLanguage);
        Assert.True(config.EnableWebUiIntegration);
        Assert.Equal(3, config.MaxConcurrency);
        Assert.Equal(40, config.ChunkTargetLines);
        Assert.Equal(2.5, config.SilenceGapSeconds);
        Assert.Equal(config.MainModel, config.EffectiveFastModel);
    }

    [Fact]
    public void EffectiveFastModel_UsesFastModelWhenConfigured()
    {
        var config = new PluginConfiguration
        {
            MainModel = "gpt-4o",
            FastModel = "  gpt-4o-mini  "
        };

        Assert.Equal("gpt-4o-mini", config.EffectiveFastModel);
    }

    [Fact]
    public void GetParsedApiKeys_SplitsTrimsAndDeduplicates()
    {
        var config = new PluginConfiguration
        {
            ApiKeys = " key-1 , key-2, , key-1 ,key-3 "
        };

        var keys = config.GetParsedApiKeys();

        Assert.Equal(["key-1", "key-2", "key-3"], keys);
    }

    [Fact]
    public void PluginId_IsStableNonEmptyGuid()
    {
        Assert.NotEqual(Guid.Empty, Plugin.PluginId);
    }
}
