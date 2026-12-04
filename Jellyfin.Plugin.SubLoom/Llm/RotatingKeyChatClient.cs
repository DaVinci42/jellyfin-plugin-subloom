using System.ClientModel;
using Microsoft.Extensions.AI;

namespace Jellyfin.Plugin.SubLoom.Llm;

public sealed class RotatingKeyChatClient : IChatClient
{
    private readonly IReadOnlyList<IChatClient> _clients;
    private readonly int _maxAttemptsPerKey;
    private readonly Func<int, TimeSpan> _delayProvider;
    private int _currentIndex = -1;

    public RotatingKeyChatClient(
        IReadOnlyList<IChatClient> clients,
        int maxAttemptsPerKey = 2,
        Func<int, TimeSpan>? delayProvider = null)
    {
        if (clients is null || clients.Count == 0)
        {
            throw new ArgumentException("At least one underlying IChatClient is required.", nameof(clients));
        }

        _clients = clients;
        _maxAttemptsPerKey = Math.Max(1, maxAttemptsPerKey);
        _delayProvider = delayProvider ?? (attempt => TimeSpan.FromMilliseconds(Math.Min(4000, 400 * Math.Pow(2, attempt))));
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var messageList = messages as IList<ChatMessage> ?? messages.ToList();
        var totalAttempts = _clients.Count * _maxAttemptsPerKey;
        Exception? lastException = null;

        for (var attempt = 0; attempt < totalAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var index = (int)((uint)Interlocked.Increment(ref _currentIndex) % (uint)_clients.Count);
            var client = _clients[index];

            try
            {
                return await client.GetResponseAsync(messageList, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRetryable(ex) && attempt + 1 < totalAttempts)
            {
                lastException = ex;
                var delay = _delayProvider(attempt);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        throw lastException ?? new InvalidOperationException("All configured LLM clients failed.");
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var index = (int)((uint)Interlocked.Increment(ref _currentIndex) % (uint)_clients.Count);
        return _clients[index].GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        return serviceType == typeof(RotatingKeyChatClient)
            ? this
            : _clients[0].GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }
    }

    private static bool IsRetryable(Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return false;
        }

        if (ex is ClientResultException clientEx)
        {
            return clientEx.Status is 408 or 429 or >= 500;
        }

        if (ex is HttpRequestException httpEx)
        {
            return httpEx.StatusCode is null
                || (int)httpEx.StatusCode is 408 or 429 or >= 500;
        }

        return ex is TimeoutException;
    }
}
