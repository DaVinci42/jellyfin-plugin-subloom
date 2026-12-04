using Jellyfin.Plugin.SubLoom.Context;
using Jellyfin.Plugin.SubLoom.Llm;
using Jellyfin.Plugin.SubLoom.Pipeline;
using Jellyfin.Plugin.SubLoom.Providers;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Jellyfin.Plugin.SubLoom.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Subtitles;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SubLoom;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ISubLoomStore>(sp =>
        {
            var paths = sp.GetRequiredService<IApplicationPaths>();
            var dbPath = Path.Combine(paths.PluginConfigurationsPath, "SubLoom", "subloom.db");
            return new SubLoomStore(dbPath);
        });

        serviceCollection.AddSingleton<ISourceExtractor>(sp =>
        {
            var encoder = sp.GetService<IMediaEncoder>();
            return new SourceExtractor(
                () => encoder?.EncoderPath,
                () => encoder?.ProbePath);
        });

        serviceCollection.AddSingleton<ISubLoomChatClientFactory, SubLoomChatClientFactory>();
        serviceCollection.AddSingleton<LlmConnectionTester>();
        serviceCollection.AddSingleton<IGlossaryExtractor, GlossaryExtractor>();
        serviceCollection.AddSingleton<TermFixer>();
        serviceCollection.AddSingleton<MetadataCollector>();
        serviceCollection.AddSingleton<TranslationPipeline>();
        serviceCollection.AddSingleton<JobCoordinator>();
        serviceCollection.AddSingleton<SubtitleDeliveryService>();
        serviceCollection.AddSingleton<ISubtitleProvider, SubLoomSubtitleProvider>();
        serviceCollection.AddSingleton<IStartupFilter, SubLoomWebUiStartupFilter>();
        serviceCollection.AddHostedService<MediaLifecycleCleanupService>();
    }
}
