using Jellyfin.Plugin.SubLoom.Pipeline;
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
}
