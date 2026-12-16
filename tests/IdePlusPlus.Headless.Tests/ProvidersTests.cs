using System.Net;
using System.Text;
using System.Text.Json;
using IdePlusPlus.Copilot.Core;
using IdePlusPlus.Infrastructure;
using Shouldly;
using Xunit;

namespace IdePlusPlus.Headless.Tests;

public class ProvidersTests
{
    [Fact]
    public void ApiKeys_HostKeyWinsOverTheProvidersOwnVariableAndTheStore()
    {
        var store = TempStore("DeepSeekApiKey", "from-store");
        var variables = new Dictionary<string, string> { ["DEEPSEEK_API_KEY"] = "from-provider-variable" };

        ApiKeys.Resolve("deepseek", variables.GetValueOrDefault, store).Value.ShouldBe("from-provider-variable");

        variables["IDEPP_HEADLESS_API_KEY"] = " from-host ";
        var key = ApiKeys.Resolve("deepseek", variables.GetValueOrDefault, store);
        key.Value.ShouldBe("from-host");
        key.Source.ShouldContain("IDEPP_HEADLESS_API_KEY");

        ApiKeys.Resolve("deepseek", _ => null, store).Value.ShouldBe("from-store");
        ApiKeys.Resolve("openai", _ => null, store).Found.ShouldBeFalse();
    }

    [Fact]
    public async Task OpenAiCompatible_PostsToTheBaseUrlWithTheKeyAndStreamsTheReply()
    {
        var handler = new StubHandler(_ => Sse("""{"choices":[{"delta":{"content":"Hello"}}]}"""));
        var client = new OpenAiCompatibleChatClient(new HttpClient(handler), "https://gateway.example/v1/", "secret");

        var events = await Collect(client.StreamChatAsync([new ChatMessage(ChatRole.User, "hi")], "some-model"));

        handler.Requests.Single().Url.ShouldBe("https://gateway.example/v1/chat/completions");
        handler.Requests.Single().Authorization.ShouldBe("Bearer secret");
        var body = JsonDocument.Parse(handler.Requests.Single().Body).RootElement;
        body.GetProperty("model").GetString().ShouldBe("some-model");
        body.TryGetProperty("tools", out _).ShouldBeFalse("a null field is left out: strict gateways refuse \"tools\": null");
        body.TryGetProperty("reasoning", out _).ShouldBeFalse();
        events.OfType<StreamError>().ShouldBeEmpty();
        events.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task OpenAiCompatible_RetriesWithoutReasoning_WhenTheGatewayRefusesIt()
    {
        var handler = new StubHandler(request => request.Body.Contains("\"reasoning\"")
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"unknown field reasoning"}""") }
            : Sse("""{"choices":[{"delta":{"content":"ok"}}]}"""));
        var client = new OpenAiCompatibleChatClient(new HttpClient(handler), "https://gateway.example/v1", null);

        var events = await Collect(client.StreamChatAsync([new ChatMessage(ChatRole.User, "hi")], "m", effort: ChatEffort.High));

        handler.Requests.Count.ShouldBe(2);
        handler.Requests[0].Authorization.ShouldBeNull();
        events.OfType<StreamError>().ShouldBeEmpty();
    }

    [Fact]
    public async Task OpenAiCompatible_SaysWhereAndWhyWhenTheKeyIsRefused()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("bad key") });
        var client = new OpenAiCompatibleChatClient(new HttpClient(handler), "https://gateway.example/v1", "wrong");

        var error = (await Collect(client.StreamChatAsync([new ChatMessage(ChatRole.User, "hi")], "m"))).OfType<StreamError>().Single();

        error.Message.ShouldContain("https://gateway.example/v1/chat/completions returned 401");
        error.Message.ShouldContain("Check the API key");
    }

    private static SecureSettingsStore TempStore(string name, string value)
    {
        var store = new SecureSettingsStore(Path.Combine(Path.GetTempPath(), $"idepp-test-{Guid.NewGuid():N}.json"));
        store.SetSecret(name, value);
        return store;
    }

    private static HttpResponseMessage Sse(string chunk) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"data: {chunk}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
    };

    private static async Task<List<ChatStreamEvent>> Collect(IAsyncEnumerable<ChatStreamEvent> stream)
    {
        var events = new List<ChatStreamEvent>();
        await foreach (var item in stream)
        {
            events.Add(item);
        }

        return events;
    }

    private sealed record SentRequest(string Url, string? Authorization, string Body);

    private sealed class StubHandler(Func<SentRequest, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var sent = new SentRequest(
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Add(sent);
            return respond(sent);
        }
    }
}
