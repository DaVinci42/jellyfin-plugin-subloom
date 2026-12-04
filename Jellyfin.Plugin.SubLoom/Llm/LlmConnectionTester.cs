using System.Diagnostics;
using Jellyfin.Plugin.SubLoom.Configuration;
using Microsoft.Extensions.AI;

namespace Jellyfin.Plugin.SubLoom.Llm;

public sealed record ModelProbeResult(
    string Slot,
    string Model,
    bool Ok,
    long ElapsedMs,
    string? Error = null);

public sealed record ConnectionTestResult(
    bool Ok,
    IReadOnlyList<ModelProbeResult> Results);

public sealed class LlmConnectionTester
{
    private readonly ISubLoomChatClientFactory _chatClientFactory;

    public LlmConnectionTester(ISubLoomChatClientFactory chatClientFactory)
    {
        _chatClientFactory = chatClientFactory;
    }

    public async Task<ConnectionTestResult> TestAsync(
        PluginConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var tasks = new List<Task<ModelProbeResult>>
        {
            ProbeSlotAsync(configuration, LlmModelSlot.Main, "Main", configuration.MainModel.Trim(), cancellationToken)
        };

        var mainModel = configuration.MainModel.Trim();
        var fastModel = configuration.EffectiveFastModel;
        if (!string.IsNullOrWhiteSpace(fastModel) &&
            !string.Equals(fastModel, mainModel, StringComparison.Ordinal))
        {
            tasks.Add(ProbeSlotAsync(configuration, LlmModelSlot.Fast, "Fast", fastModel, cancellationToken));
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new ConnectionTestResult(results.All(static r => r.Ok), results);
    }

    private async Task<ModelProbeResult> ProbeSlotAsync(
        PluginConfiguration configuration,
        LlmModelSlot slot,
        string slotLabel,
        string modelName,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = _chatClientFactory.CreateClient(configuration, slot);
            var response = await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Reply with OK.")],
                new ChatOptions
                {
                    Temperature = 0f,
                    MaxOutputTokens = 8
                },
                cancellationToken).ConfigureAwait(false);

            sw.Stop();
            var text = response.Text?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                return new ModelProbeResult(slotLabel, modelName, false, sw.ElapsedMilliseconds, "Empty response from provider.");
            }

            return new ModelProbeResult(slotLabel, modelName, true, sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            var message = ex.InnerException?.Message ?? ex.Message;
            return new ModelProbeResult(slotLabel, modelName, false, sw.ElapsedMilliseconds, message);
        }
    }
}
