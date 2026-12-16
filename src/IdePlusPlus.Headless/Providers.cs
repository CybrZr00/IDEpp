using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IdePlusPlus.Copilot.Anthropic;
using IdePlusPlus.Copilot.Core;
using IdePlusPlus.Copilot.DeepSeek;
using IdePlusPlus.Copilot.OpenRouter;
using IdePlusPlus.Infrastructure;

namespace IdePlusPlus.Headless;

/// <summary>The worker's API key and where it came from. Value is null when there is none.</summary>
internal sealed record ApiKey(string? Value, string Source)
{
    public bool Found => !string.IsNullOrWhiteSpace(Value);
}

/// <summary>
/// Where the worker's API key comes from, first match wins: IDEPP_HEADLESS_API_KEY (what Rosey sets from the user's own
/// choice), the provider's usual environment variable, then IDE++'s DPAPI store (set-key).
/// </summary>
internal static class ApiKeys
{
    public const string HeadlessVariable = "IDEPP_HEADLESS_API_KEY";

    public static string? ProviderVariable(string provider) => provider switch
    {
        "anthropic" => "ANTHROPIC_API_KEY",
        "openrouter" => "OPENROUTER_API_KEY",
        "deepseek" => "DEEPSEEK_API_KEY",
        _ => null,
    };

    public static string SettingName(string provider) => provider switch
    {
        "anthropic" => AnthropicChatClient.ApiKeySettingName,
        "openrouter" => OpenRouterChatClient.ApiKeySettingName,
        "deepseek" => DeepSeekChatClient.ApiKeySettingName,
        _ => "OpenAiCompatibleApiKey",
    };

    public static ApiKey Resolve(string provider, Func<string, string?>? read = null, SecureSettingsStore? saved = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        if (read(HeadlessVariable) is { } fromHost && !string.IsNullOrWhiteSpace(fromHost))
        {
            return new ApiKey(fromHost.Trim(), $"the {HeadlessVariable} environment variable");
        }

        if (ProviderVariable(provider) is { } variable && read(variable) is { } fromProvider && !string.IsNullOrWhiteSpace(fromProvider))
        {
            return new ApiKey(fromProvider.Trim(), $"the {variable} environment variable");
        }

        var stored = (saved ?? new SecureSettingsStore()).GetSecret(SettingName(provider));
        return new ApiKey(string.IsNullOrWhiteSpace(stored) ? null : stored.Trim(),
            "IDE++'s secret store (%LOCALAPPDATA%\\IdePlusPlus\\secrets.json)");
    }

    /// <summary>
    /// The provider clients read their key from a SecureSettingsStore. This gives them one of their own, kept in memory:
    /// the file it writes on SetSecret is deleted at once, so a key that came from the environment never stays on disk.
    /// </summary>
    public static SecureSettingsStore InMemoryStore(string settingName, string? key)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"idepp-headless-{Guid.NewGuid():N}.json");
        var store = new SecureSettingsStore(temp);
        if (!string.IsNullOrWhiteSpace(key))
        {
            store.SetSecret(settingName, key.Trim());
        }

        try
        {
            File.Delete(temp);
        }
        catch (IOException)
        {
            // DPAPI-protected and in the user's own temp folder; nothing more to do.
        }

        return store;
    }
}

internal static class ChatClients
{
    public static IChatClient Create(HeadlessConfig config, ApiKey key)
    {
        // Same shape as the IDE++ app's client: no overall timeout (a long reasoning turn streams for minutes; the
        // providers have their own idle timeouts), but a short connect timeout so a dead network fails fast.
        var http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        var store = ApiKeys.InMemoryStore(ApiKeys.SettingName(config.Provider), key.Value);
        return config.Provider switch
        {
            "openrouter" => new OpenRouterChatClient(http, store),
            "deepseek" => new DeepSeekChatClient(http, store),
            "openai" => new OpenAiCompatibleChatClient(http, config.BaseUrl!, key.Value),
            _ => new AnthropicChatClient(http, store),
        };
    }
}

/// <summary>
/// Any OpenAI-compatible chat endpoint: a company gateway, OpenRouter by its own address, a local server. Posts to
/// <c>{baseUrl}/chat/completions</c> with a bearer key when there is one, and streams the reply.
/// </summary>
internal sealed class OpenAiCompatibleChatClient(HttpClient http, string baseUrl, string? apiKey) : IChatClient
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string ChatCompletionsUrl { get; } = baseUrl.Trim().TrimEnd('/') + "/chat/completions";

    public async IAsyncEnumerable<ChatStreamEvent> StreamChatAsync(
        IReadOnlyList<ChatMessage> messages,
        string model,
        IReadOnlyList<ToolDefinition>? tools = null,
        ChatEffort effort = ChatEffort.None,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (response, error, reasoningRefused) = await SendAsync(messages, model, tools, effort, withReasoning: true, cancellationToken);
        if (reasoningRefused)
        {
            // Not every gateway knows the reasoning field; a 400 that names it gets the same request without it.
            (response, error, _) = await SendAsync(messages, model, tools, effort, withReasoning: false, cancellationToken);
        }

        if (error is not null)
        {
            yield return new StreamError(error);
            yield break;
        }

        using var httpResponse = response!;
        var stream = await httpResponse.Content.ReadAsStreamAsync(cancellationToken);
        await using (stream.ConfigureAwait(false))
        {
            await foreach (var streamEvent in OpenAiCompatibleChat.ReadSseStreamAsync(stream, cancellationToken))
            {
                yield return streamEvent;
            }
        }
    }

    internal string RequestBody(IReadOnlyList<ChatMessage> messages, string model, IReadOnlyList<ToolDefinition>? tools, ChatEffort effort, bool withReasoning) =>
        JsonSerializer.Serialize(new
        {
            model,
            stream = true,
            stream_options = new { include_usage = true },
            messages = messages.Select(OpenAiCompatibleChat.ToRequestMessage),
            tools = tools is { Count: > 0 } ? tools.Select(OpenAiCompatibleChat.ToToolSchema) : null,
            tool_choice = OpenAiCompatibleChat.ToToolChoice(tools),
            reasoning = withReasoning ? OpenAiCompatibleChat.ToReasoningParameter(effort) : null,
        }, Json);

    private async Task<(HttpResponseMessage? Response, string? Error, bool ReasoningRefused)> SendAsync(
        IReadOnlyList<ChatMessage> messages,
        string model,
        IReadOnlyList<ToolDefinition>? tools,
        ChatEffort effort,
        bool withReasoning,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ChatCompletionsUrl)
        {
            Content = new StringContent(RequestBody(messages, model, tools, effort, withReasoning), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        }

        try
        {
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return (response, null, false);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var status = response.StatusCode;
            response.Dispose();
            if (withReasoning && status == HttpStatusCode.BadRequest && body.Contains("reasoning", StringComparison.OrdinalIgnoreCase)
                && OpenAiCompatibleChat.ToReasoningParameter(effort) is not null)
            {
                return (null, null, true);
            }

            var hint = status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? " Check the API key for this provider." : "";
            return (null, $"{ChatCompletionsUrl} returned {(int)status}: {ProcessRunner.Tail(body, 1500)}{hint}", false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, $"The request to {ChatCompletionsUrl} timed out before it started answering.", false);
        }
        catch (HttpRequestException ex)
        {
            return (null, $"Could not reach {ChatCompletionsUrl} ({ex.Message}).", false);
        }
    }
}
