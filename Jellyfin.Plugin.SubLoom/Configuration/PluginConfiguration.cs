using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SubLoom.Configuration;

public enum BilingualOrder
{
    TargetTop = 0,
    SourceTop = 1
}

public sealed class PluginConfiguration : BasePluginConfiguration
{
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    public string ApiKeys { get; set; } = string.Empty;

    public string MainModel { get; set; } = "gpt-4o-mini";

    public string FastModel { get; set; } = string.Empty;

    public int MaxConcurrency { get; set; } = 3;

    public int TimeoutSeconds { get; set; } = 120;

    public bool EnableRefinePass { get; set; }

    public int ChunkTargetLines { get; set; } = 40;

    public double SilenceGapSeconds { get; set; } = 2.5;

    public BilingualOrder BilingualOrder { get; set; } = BilingualOrder.TargetTop;

    public string AssFontName { get; set; } = string.Empty;

    public int AssPrimaryFontSize { get; set; } = 66;

    public int AssSecondaryFontSize { get; set; } = 42;

    public string AssSecondaryColor { get; set; } = "&H20DCDCDC";

    public string EffectiveFastModel =>
        string.IsNullOrWhiteSpace(FastModel) ? MainModel : FastModel.Trim();

    public IReadOnlyList<string> GetParsedApiKeys()
    {
        if (string.IsNullOrWhiteSpace(ApiKeys))
        {
            return Array.Empty<string>();
        }

        return ApiKeys
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }
}
