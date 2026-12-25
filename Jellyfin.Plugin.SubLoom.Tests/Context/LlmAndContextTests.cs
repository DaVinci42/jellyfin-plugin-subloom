using System.ClientModel;
using Jellyfin.Plugin.SubLoom.Context;
using Jellyfin.Plugin.SubLoom.Llm;
using Jellyfin.Plugin.SubLoom.Storage;
using Jellyfin.Plugin.SubLoom.Subtitles;
using Microsoft.Extensions.AI;
using Xunit;

namespace Jellyfin.Plugin.SubLoom.Tests.Context;

public sealed class LlmAndContextTests
{
    [Fact]
    public async Task RotatingKeyChatClient_FailsOverOn429()
    {
        var calls = new List<string>();
        var failing = new FakeChatClient((msgs, opts) =>
        {
            calls.Add("key1");
            throw new HttpRequestException("rate limited", null, System.Net.HttpStatusCode.TooManyRequests);
        });
        var healthy = new FakeChatClient((msgs, opts) =>
        {
            calls.Add("key2");
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"ok\":true}"));
        });

        using var rotating = new RotatingKeyChatClient([failing, healthy], maxAttemptsPerKey: 2, delayProvider: _ => TimeSpan.Zero);
        var response = await rotating.GetResponseAsync([new ChatMessage(ChatRole.User, "ping")]);

        Assert.Equal("{\"ok\":true}", response.Text);
        Assert.Equal(["key1", "key2"], calls);
    }

    [Fact]
    public void GlossaryFilter_RespectsWordBoundaryCjkAndBuildsStableCastBlock()
    {
        var terms = new[]
        {
            new GlossaryTerm("Fan", "凡", "character", "male"),
            new GlossaryTerm("Helly|Helly R.", "海莉", "character", "female"),
            new GlossaryTerm("铁宗", "Iron Sect", "organization")
        };

        var matched = GlossaryFilter.MatchChunkTerms(terms, "This Fantasy story mentions Helly R. and 铁宗.");

        Assert.Equal(2, matched.Count);
        Assert.DoesNotContain(matched, t => t.Source == "Fan");
        Assert.Contains(matched, t => t.Source == "Helly|Helly R.");
        Assert.Contains(matched, t => t.Source == "铁宗");

        var castBlock = GlossaryFilter.BuildCastBlock(terms);
        Assert.Contains("Fan (凡): male", castBlock, StringComparison.Ordinal);
        Assert.Contains("Helly (海莉): female", castBlock, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GlossaryExtractor_StripsThinkBlocksAndDropsIdentityPairs()
    {
        var fake = new FakeChatClient((_, _) => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            """
            <think>analyzing names</think>
            ```json
            {
              "terms": [
                {"source": "Lumon", "target": "卢蒙", "category": "organization", "gender": null},
                {"source": "Helly", "target": "海莉", "category": "character", "gender": "female"},
                {"source": "OK", "target": "OK", "category": "other", "gender": null}
              ]
            }
            ```
            """)));

        var extractor = new GlossaryExtractor();
        var terms = await extractor.ExtractIncrementalAsync(
            fake,
            new MediaContext(Guid.NewGuid(), Guid.NewGuid(), "Episode 1", SeriesName: "Severance"),
            [new SubtitleCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(2), "Welcome to Lumon, Helly.")],
            LanguageNormalizer.Normalize("en"),
            LanguageNormalizer.Normalize("zh-Hans"),
            Array.Empty<GlossaryTerm>());

        Assert.Equal(2, terms.Count);
        Assert.Equal("卢蒙", terms.Single(t => t.Source == "Lumon").Target);
        Assert.Equal("female", terms.Single(t => t.Source == "Helly").Gender);
    }

    [Fact]
    public async Task TermFixer_AppliesLiteralAndSmartFixes()
    {
        var cues = new[]
        {
            new BilingualCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(2), "Lumon is watching.", "鲁蒙公司在看着我们"),
            new BilingualCue(2, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "Good morning.", "早上好")
        };

        var rules = new[] { new TermFixRule(["鲁蒙公司", "鲁蒙"], "卢蒙工业") };
        var zh = LanguageNormalizer.Normalize("zh-Hans");
        var fixer = new TermFixer();

        var (literalCues, literalReport) = await fixer.ApplyAsync(cues, rules, TermFixMode.Literal, zh);
        Assert.Equal(1, literalReport.FixedCount);
        Assert.Equal("卢蒙工业在看着我们", literalCues[0].TranslatedText);
        Assert.Equal("早上好", literalCues[1].TranslatedText);

        var smartClient = new FakeChatClient((_, _) => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            "{\"1\":\"卢蒙工业一直在盯着我们。\"}")));

        var (smartCues, smartReport) = await fixer.ApplyAsync(cues, rules, TermFixMode.Smart, zh, smartClient);
        Assert.Equal(1, smartReport.FixedCount);
        Assert.Equal("卢蒙工业一直在盯着我们", smartCues[0].TranslatedText);

        var substringCues = new[]
        {
            new BilingualCue(1, TimeSpan.Zero, TimeSpan.FromSeconds(2), "John arrived", "约翰到了")
        };
        var substringRules = new[] { new TermFixRule(["约翰"], "约翰·史密斯") };
        var substringClient = new FakeChatClient((_, _) => new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            "{\"1\":\"约翰·史密斯到了\"}")));
        var (subCues, subReport) = await fixer.ApplyAsync(substringCues, substringRules, TermFixMode.Smart, zh, substringClient);
        Assert.Equal(1, subReport.FixedCount);
        Assert.Equal("约翰·史密斯到了", subCues[0].TranslatedText);
    }

    [Fact]
    public void GlossaryFilter_BuildCastBlock_HandlesMalformedSourceWithoutThrowing()
    {
        var terms = new[]
        {
            new GlossaryTerm("|", "空", "character", "male"),
            new GlossaryTerm("Mark", "马克", "character", "male")
        };

        var block = GlossaryFilter.BuildCastBlock(terms);
        Assert.Contains("Mark (马克): male", block, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LlmConnectionTester_ProbesMainAndDistinctFastModel()
    {
        var probedModels = new List<string>();
        var factory = new DelegateFactory(model =>
        {
            probedModels.Add(model);
            return new FakeChatClient((_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant, "OK")));
        });

        var tester = new LlmConnectionTester(factory);
        var config = new Jellyfin.Plugin.SubLoom.Configuration.PluginConfiguration
        {
            MainModel = "copilot/gemini-4-neon",
            FastModel = "copilot/gemini-3.8-flash"
        };

        var result = await tester.TestAsync(config);

        Assert.True(result.Ok);
        Assert.Equal(["copilot/gemini-4-neon", "copilot/gemini-3.8-flash"], probedModels);
        Assert.Equal(2, result.Results.Count);
        Assert.All(result.Results, r => Assert.True(r.Ok));
    }

    [Fact]
    public async Task LlmConnectionTester_CapturesProviderErrorsCleanly()
    {
        var factory = new DelegateFactory(_ => new FakeChatClient((_, _) =>
            throw new HttpRequestException("401 Unauthorized")));

        var tester = new LlmConnectionTester(factory);
        var config = new Jellyfin.Plugin.SubLoom.Configuration.PluginConfiguration
        {
            MainModel = "bad-model"
        };

        var result = await tester.TestAsync(config);

        Assert.False(result.Ok);
        Assert.Single(result.Results);
        Assert.Contains("401 Unauthorized", result.Results[0].Error);
    }

    private sealed class DelegateFactory(Func<string, IChatClient> builder) : ISubLoomChatClientFactory
    {
        public IChatClient CreateClient(Jellyfin.Plugin.SubLoom.Configuration.PluginConfiguration configuration, string modelName)
            => builder(modelName);
    }

    private sealed class FakeChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, ChatResponse> handler) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(handler(messages, options));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
