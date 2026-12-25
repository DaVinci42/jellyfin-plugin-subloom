using System.ClientModel;
using System.ClientModel.Primitives;
using Jellyfin.Plugin.SubLoom.Configuration;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Jellyfin.Plugin.SubLoom.Llm;

public interface ISubLoomChatClientFactory
{
    IChatClient CreateClient(PluginConfiguration configuration, string modelName);
}

public sealed class SubLoomChatClientFactory : ISubLoomChatClientFactory
{
    public IChatClient CreateClient(PluginConfiguration configuration, string modelName)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var model = modelName?.Trim();
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException("SubLoom LLM model name is not configured.");
        }

        var baseUrl = string.IsNullOrWhiteSpace(configuration.BaseUrl)
            ? "https://api.openai.com/v1"
            : configuration.BaseUrl.Trim();

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpoint))
        {
            throw new InvalidOperationException($"Invalid SubLoom LLM BaseUrl: '{baseUrl}'.");
        }

        var keys = configuration.GetParsedApiKeys();
        if (keys.Count == 0)
        {
            keys = ["no-key"];
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(configuration.TimeoutSeconds, 15, 600));
        var clients = new List<IChatClient>(keys.Count);

        foreach (var key in keys)
        {
            var options = new OpenAIClientOptions
            {
                Endpoint = endpoint,
                NetworkTimeout = timeout,
                RetryPolicy = keys.Count > 1 ? new ClientRetryPolicy(maxRetries: 0) : null
            };

            var openAiClient = new OpenAIClient(new ApiKeyCredential(key), options);
            var chatClient = openAiClient.GetChatClient(model).AsIChatClient();
            clients.Add(chatClient);
        }

        return clients.Count == 1
            ? clients[0]
            : new RotatingKeyChatClient(clients);
    }
}
