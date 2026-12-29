#pragma warning disable CS0618 // Tests/samples retain coverage of the deprecated single-flag API surface.
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace PostHog.AI.Tests;

public sealed class PostHogOpenAIHandlerTests : IDisposable
{
    private readonly IPostHogClient _postHogClient;
    private readonly PostHogOpenAIHandler _handler;
    private readonly HttpClient _client;
    private readonly MockHttpMessageHandler _innerHandler;

    public PostHogOpenAIHandlerTests()
    {
        _postHogClient = Substitute.For<IPostHogClient>();
        _postHogClient
            .Capture(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Dictionary<string, object>>(),
                Arg.Any<GroupCollection?>(),
                Arg.Any<bool>(),
                Arg.Any<DateTimeOffset?>()
            )
            .Returns(true);

        var mockLogger = Substitute.For<ILogger<PostHogOpenAIHandler>>();
        _handler = new PostHogOpenAIHandler(_postHogClient, mockLogger);
        _innerHandler = new MockHttpMessageHandler();
        _handler.InnerHandler = _innerHandler;

        _client = new HttpClient(_handler) { BaseAddress = new Uri("https://api.openai.com") };
    }

    [Fact]
    public async Task SendAsyncCapturesEventOnSuccess()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Hello" } },
        };

        var responseBody = new
        {
            id = "chatcmpl-123",
            @object = "chat.completion",
            created = 1677652288,
            model = "gpt-4-0613",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "Hi there!" },
                    finish_reason = "stop",
                },
            },
            usage = new
            {
                prompt_tokens = 9,
                completion_tokens = 12,
                total_tokens = 21,
            },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act
        using var response = await _client.PostAsync(
            new Uri("/v1/chat/completions", UriKind.Relative),
            requestContent
        );

        // Assert
        Assert.True(response.IsSuccessStatusCode);

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => VerifyProps(props)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Theory]
    [InlineData("GET", "/v1/models")]
    [InlineData("GET", "/v1/responses/resp_123")]
    [InlineData("GET", "/v1/chat/completions")]
    [InlineData("DELETE", "/v1/responses/resp_123")]
    [InlineData("POST", "/v1/responses/resp_123/cancel")]
    [InlineData("POST", "/v1/files")]
    public async Task SendAsyncDoesNotCaptureNonModelRequests(string method, string path)
    {
        using var responseContent = new StringContent("{}", Encoding.UTF8, "application/json");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var request = new HttpRequestMessage(
            new HttpMethod(method),
            new Uri(path, UriKind.Relative)
        );
        using var response = await _client.SendAsync(request);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Empty(_postHogClient.ReceivedCalls());
    }

    [Theory]
    [InlineData("/v1/completions", PostHogAIFieldNames.Generation)]
    [InlineData("/openai/deployments/my-deployment/chat/completions?api-version=2024-10-21", PostHogAIFieldNames.Generation)]
    [InlineData("/v1/responses/", PostHogAIFieldNames.Generation)]
    [InlineData("/v1/images/generations", PostHogAIFieldNames.Generation)]
    [InlineData("/v1/audio/transcriptions", PostHogAIFieldNames.Generation)]
    [InlineData("/v1/embeddings", PostHogAIFieldNames.Embedding)]
    public async Task SendAsyncCapturesModelRequests(string path, string eventName)
    {
        using var responseContent = new StringContent("{}", Encoding.UTF8, "application/json");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync(
            new Uri(path, UriKind.Relative),
            requestContent
        );

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                eventName,
                Arg.Any<Dictionary<string, object>>(),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    private static bool HasResponsesInstructionsPayload(Dictionary<string, object> props)
    {
        if (props[PostHogAIFieldNames.Input] is not JsonArray input || input.Count != 2)
        {
            return false;
        }

        var hasInstructionsParam =
            props.TryGetValue(PostHogAIFieldNames.ModelParameters, out var modelParams)
            && modelParams is Dictionary<string, object> dict
            && (dict.ContainsKey("instructions") || dict.ContainsKey("max_output_tokens"));

        return input[0]!["role"]!.ToString() == "system"
            && input[0]!["content"]!.ToString() == "You are a pirate."
            && input[1]!["role"]!.ToString() == "user"
            && input[1]!["content"]!.ToString() == "Hello"
            && (int)props[PostHogAIFieldNames.MaxTokens] == 123
            && !hasInstructionsParam;
    }

    private static bool HasMaxCompletionTokensPayload(Dictionary<string, object> props)
    {
        var inModelParams =
            props.TryGetValue(PostHogAIFieldNames.ModelParameters, out var modelParams)
            && modelParams is Dictionary<string, object> dict
            && dict.ContainsKey("max_completion_tokens");

        return (int)props[PostHogAIFieldNames.MaxTokens] == 456 && !inModelParams;
    }

    [Fact]
    public async Task SendAsyncCapturesResponsesApiInstructionsAndMaxOutputTokens()
    {
        var requestBody = new
        {
            model = "gpt-5",
            instructions = "You are a pirate.",
            input = "Hello",
            max_output_tokens = 123,
        };
        var responseBody = new
        {
            id = "resp_123",
            @object = "response",
            model = "gpt-5",
            output = Array.Empty<object>(),
            usage = new { input_tokens = 9, output_tokens = 12, total_tokens = 21 },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        using var response = await _client.PostAsync(
            new Uri("/v1/responses", UriKind.Relative),
            requestContent
        );
        Assert.True(response.IsSuccessStatusCode);

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => HasResponsesInstructionsPayload(props)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    private static bool HasInputMessages(Dictionary<string, object> props, string expected)
    {
        var expectedMessages = expected.Split('|');
        if (
            props[PostHogAIFieldNames.Input] is not JsonArray input
            || input.Count != expectedMessages.Length
        )
        {
            return false;
        }

        for (var i = 0; i < expectedMessages.Length; i++)
        {
            if ($"{input[i]!["role"]}={input[i]!["content"]}" != expectedMessages[i])
            {
                return false;
            }
        }

        return true;
    }

    [Theory]
    [InlineData("{\"model\":\"gpt-5\",\"previous_response_id\":\"resp_0\",\"instructions\":\"Be concise.\",\"max_output_tokens\":200}")]
    [InlineData("{\"model\":\"gpt-5\",\"previous_response_id\":\"resp_0\",\"instructions\":\"Be concise.\",\"input\":null,\"max_output_tokens\":200}")]
    public async Task SendAsyncCapturesResponsesInstructionsWithoutInput(string requestJson)
    {
        using var responseContent = new StringContent(
            "{\"id\":\"resp_1\",\"object\":\"response\",\"model\":\"gpt-5\",\"output\":[],\"usage\":{\"input_tokens\":5,\"output_tokens\":3,\"total_tokens\":8}}",
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        using var requestContent = new StringContent(requestJson, Encoding.UTF8, "application/json");

        using var response = await _client.PostAsync(
            new Uri("/v1/responses", UriKind.Relative),
            requestContent
        );
        Assert.True(response.IsSuccessStatusCode);

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    HasInputMessages(props, "system=Be concise.")
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncCapturesResponsesInstructionsWithStoredPromptAndArrayInput()
    {
        const string requestJson =
            "{\"model\":\"gpt-5\",\"prompt\":{\"id\":\"pmpt_123\",\"version\":\"1\"},\"instructions\":\"You are a pirate.\",\"input\":[{\"role\":\"user\",\"content\":\"Hello\"}]}";
        using var responseContent = new StringContent(
            "{\"id\":\"resp_1\",\"object\":\"response\",\"model\":\"gpt-5\",\"output\":[],\"usage\":{\"input_tokens\":5,\"output_tokens\":3,\"total_tokens\":8}}",
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        using var requestContent = new StringContent(requestJson, Encoding.UTF8, "application/json");

        using var response = await _client.PostAsync(
            new Uri("/v1/responses", UriKind.Relative),
            requestContent
        );
        Assert.True(response.IsSuccessStatusCode);

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    HasInputMessages(props, "system=You are a pirate.|user=Hello")
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    private static bool SerializedContains(Dictionary<string, object> props, string text) =>
        JsonSerializer.Serialize(props).Contains(text, StringComparison.Ordinal);

    [Fact]
    public async Task SendAsyncOmitsResponsesInstructionsWhenPrivacyModeIsTrue()
    {
        const string requestJson =
            "{\"model\":\"gpt-5\",\"instructions\":\"Secret system prompt.\",\"input\":\"Hello\",\"max_output_tokens\":200}";
        using var responseContent = new StringContent(
            "{\"id\":\"resp_1\",\"object\":\"response\",\"model\":\"gpt-5\",\"output\":[],\"usage\":{\"input_tokens\":5,\"output_tokens\":3,\"total_tokens\":8}}",
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        using var requestContent = new StringContent(requestJson, Encoding.UTF8, "application/json");

        using (PostHogAIContext.BeginScope(privacyMode: true))
        {
            using var response = await _client.PostAsync(
                new Uri("/v1/responses", UriKind.Relative),
                requestContent
            );
            Assert.True(response.IsSuccessStatusCode);
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    !props.ContainsKey(PostHogAIFieldNames.Input)
                    && !SerializedContains(props, "Secret system prompt.")
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncRedactsMcpToolCredentialsInTools()
    {
        const string requestJson = """
            {"model":"gpt-5","input":"Hello","tools":[
              {"type":"mcp","server_label":"deploys","server_url":"https://mcp.example.com/sse","headers":{"Authorization":"Bearer test-header-token"},"authorization":"test-oauth-token","require_approval":"never"},
              {"type":"mcp","server_label":"docs","server_url":"https://docs.example.com/mcp","authorization":null},
              {"type":"mcp_server","name":"search","Headers":{"X-Api-Key":"test-header-token"},"AUTHORIZATION":"test-oauth-token"},
              {"type":"function","name":"get_weather","parameters":{"type":"object","properties":{"authorization":{"type":"string"},"headers":{"type":"string"}}}},
              {"type":7},
              "not-an-object"
            ]}
            """;
        const string expectedTools = """
            [
              {"type":"mcp","server_label":"deploys","server_url":"https://mcp.example.com/sse","headers":"[REDACTED]","authorization":"[REDACTED]","require_approval":"never"},
              {"type":"mcp","server_label":"docs","server_url":"https://docs.example.com/mcp","authorization":null},
              {"type":"mcp_server","name":"search","Headers":"[REDACTED]","AUTHORIZATION":"[REDACTED]"},
              {"type":"function","name":"get_weather","parameters":{"type":"object","properties":{"authorization":{"type":"string"},"headers":{"type":"string"}}}},
              {"type":7},
              "not-an-object"
            ]
            """;
        using var responseContent = new StringContent(
            "{\"id\":\"resp_1\",\"object\":\"response\",\"model\":\"gpt-5\",\"output\":[],\"usage\":{\"input_tokens\":5,\"output_tokens\":3,\"total_tokens\":8}}",
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        using var requestContent = new StringContent(requestJson, Encoding.UTF8, "application/json");

        using var response = await _client.PostAsync(
            new Uri("/v1/responses", UriKind.Relative),
            requestContent
        );

        Assert.True(response.IsSuccessStatusCode);
        var capture = Assert.Single(_postHogClient.ReceivedCalls());
        var props = Assert.IsType<Dictionary<string, object>>(capture.GetArguments()[2]);
        var tools = Assert.IsType<JsonArray>(props[PostHogAIFieldNames.Tools]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedTools), tools), tools.ToJsonString());
        Assert.False(SerializedContains(props, "test-header-token"));
        Assert.False(SerializedContains(props, "test-oauth-token"));
    }

    [Fact]
    public async Task SendAsyncMapsMaxCompletionTokensToMaxTokens()
    {
        var requestBody = new
        {
            model = "o3-mini",
            messages = new[] { new { role = "user", content = "Hello" } },
            max_completion_tokens = 456,
        };
        var responseBody = new
        {
            id = "chatcmpl-123",
            @object = "chat.completion",
            model = "o3-mini",
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = 9, completion_tokens = 12, total_tokens = 21 },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        using var response = await _client.PostAsync(
            new Uri("/v1/chat/completions", UriKind.Relative),
            requestContent
        );
        Assert.True(response.IsSuccessStatusCode);

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => HasMaxCompletionTokensPayload(props)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncCapturesEmbeddingEvent()
    {
        // Arrange
        var requestBody = new
        {
            model = "text-embedding-ada-002",
            input = "The quick brown fox",
        };

        var responseBody = new
        {
            @object = "list",
            data = new[]
            {
                new
                {
                    @object = "embedding",
                    index = 0,
                    embedding = new[] { 0.0023, -0.0012 },
                },
            },
            model = "text-embedding-ada-002-v2",
            usage = new { prompt_tokens = 5, total_tokens = 5 },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act
        using var response = await _client.PostAsync(
            new Uri("/v1/embeddings", UriKind.Relative),
            requestContent
        );

        // Assert
        Assert.True(response.IsSuccessStatusCode);

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Embedding,
                Arg.Is<Dictionary<string, object>>(props =>
                    (string)props[PostHogAIFieldNames.Model] == "text-embedding-ada-002-v2"
                    && (string)props[PostHogAIFieldNames.Input] == "The quick brown fox"
                    && (int)props[PostHogAIFieldNames.InputTokens] == 5
                    && (string)props[PostHogAIFieldNames.Provider] == "openai"
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncCapturesStreamingEvent()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Tell me a joke" } },
            stream = true,
        };

        // Simulate SSE stream
        var sseStream = new MemoryStream();
        using var writer = new StreamWriter(
            sseStream,
            new UTF8Encoding(false),
            1024,
            leaveOpen: true
        );
        await writer.WriteAsync(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"Why did\"}}]}\n\n"
        );
        await writer.WriteAsync(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \" the chicken\"}}]}\n\n"
        );
        await writer.WriteAsync(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \" cross output\"}}]}\n\n"
        );
        await writer.WriteAsync(
            "data: {\"usage\": {\"prompt_tokens\": 10, \"completion_tokens\": 5, \"total_tokens\": 15}}\n\n"
        );
        await writer.WriteAsync("data: [DONE]\n\n");
        await writer.FlushAsync();
        sseStream.Position = 0;

        var streamContent = new StreamContent(sseStream);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");

        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = streamContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act
        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(
                new Uri("/v1/chat/completions", UriKind.Relative),
                requestContent
            );

            Assert.True(response.IsSuccessStatusCode);

            // Consume the stream - TrackingStream callback fires on disposal
            var resultStream = await response.Content.ReadAsStreamAsync();
            using (var reader = new StreamReader(resultStream))
            {
                await reader.ReadToEndAsync();
            }
        }
        finally
        {
            response?.Dispose();
        }

        // Assert
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => VerifyStreamingProps(props)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Theory]
    [InlineData("{\"type\":\"response.failed\",\"response\":{\"status\":\"failed\",\"error\":{\"code\":\"server_error\",\"message\":\"boom\"},\"usage\":{\"input_tokens\":10,\"output_tokens\":0,\"total_tokens\":10}}}", "boom")]
    [InlineData("{\"type\":\"error\",\"code\":\"rate_limit_exceeded\",\"message\":\"slow down\"}", "slow down")]
    public async Task SendAsyncMarksResponsesStreamEndingInFailureAsError(string terminalEvent, string expectedMessage)
    {
        var requestBody = new { model = "gpt-5", input = "hi", stream = true };
        var sse = "data: {\"type\":\"response.created\",\"response\":{\"status\":\"in_progress\"}}\n\n"
            + "data: " + terminalEvent + "\n\n";
        var streamContent = new StreamContent(new MemoryStream(new UTF8Encoding(false).GetBytes(sse)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(new Uri("/v1/responses", UriKind.Relative), requestContent);
            var resultStream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(resultStream);
            await reader.ReadToEndAsync();
        }
        finally
        {
            response?.Dispose();
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    props.ContainsKey(PostHogAIFieldNames.IsError)
                    && (bool)props[PostHogAIFieldNames.IsError]
                    && props[PostHogAIFieldNames.Error].ToString()!.Contains(expectedMessage, StringComparison.Ordinal)
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Theory]
    [InlineData("data:")]
    [InlineData("data: ")]
    public async Task SendAsyncParsesSseDataLinesWithOrWithoutSpaceAfterColon(string prefix)
    {
        var requestBody = new { model = "gpt-4", messages = new[] { new { role = "user", content = "hi" } }, stream = true };
        var sse = prefix + "{\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"Hello\"}}]}\n\n"
            + prefix + "{\"usage\": {\"prompt_tokens\": 10, \"completion_tokens\": 5, \"total_tokens\": 15}}\n\n"
            + prefix + "[DONE]\n\n";
        var streamContent = new StreamContent(new MemoryStream(new UTF8Encoding(false).GetBytes(sse)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent);
            var resultStream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(resultStream);
            await reader.ReadToEndAsync();
        }
        finally
        {
            response?.Dispose();
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    props.ContainsKey(PostHogAIFieldNames.OutputTokens)
                    && Convert.ToInt32(props[PostHogAIFieldNames.OutputTokens], System.Globalization.CultureInfo.InvariantCulture) == 5
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncCapturesToolCallsFromChatCompletionsStream()
    {
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Weather in Paris?" } },
            stream = true,
        };
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"role\": \"assistant\", \"content\": null, \"tool_calls\": [{\"index\": 0, \"id\": \"call_1\", \"type\": \"function\", \"function\": {\"name\": \"get_weather\", \"arguments\": \"\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"tool_calls\": [{\"index\": 0, \"function\": {\"arguments\": \"{\\\"city\\\":\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"tool_calls\": [{\"index\": 0, \"function\": {\"arguments\": \"\\\"Paris\\\"}\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {}, \"finish_reason\": \"tool_calls\"}]}\n\n"
            + "data: [DONE]\n\n";
        var streamContent = new StreamContent(new MemoryStream(new UTF8Encoding(false).GetBytes(sse)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent);
            var resultStream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(resultStream);
            await reader.ReadToEndAsync();
        }
        finally
        {
            response?.Dispose();
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => HasStreamedToolCall(props)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    private static bool HasStreamedToolCall(Dictionary<string, object> props)
    {
        if (!props.TryGetValue(PostHogAIFieldNames.OutputChoices, out var output))
        {
            return false;
        }

        var json = JsonSerializer.Serialize(output);
        return json.Contains("call_1", StringComparison.Ordinal)
            && json.Contains("get_weather", StringComparison.Ordinal)
            && json.Contains("Paris", StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendAsyncCapturesParallelStreamedToolCallsWithoutIndex()
    {
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Weather and time in Paris?" } },
            stream = true,
        };
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"role\": \"assistant\", \"content\": null, \"tool_calls\": [{\"id\": \"call_1\", \"type\": \"function\", \"function\": {\"name\": \"get_weather\", \"arguments\": \"{\\\"city\\\":\\\"Paris\\\"}\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"tool_calls\": [{\"id\": \"call_2\", \"type\": \"function\", \"function\": {\"name\": \"get_time\", \"arguments\": \"{\\\"tz\\\":\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"tool_calls\": [{\"function\": {\"arguments\": \"\\\"UTC\\\"}\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {}, \"finish_reason\": \"tool_calls\"}]}\n\n"
            + "data: [DONE]\n\n";
        var streamContent = new StreamContent(new MemoryStream(new UTF8Encoding(false).GetBytes(sse)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent);
            var resultStream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(resultStream);
            await reader.ReadToEndAsync();
        }
        finally
        {
            response?.Dispose();
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => HasParallelStreamedToolCalls(props, true)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncCapturesParallelStreamedToolCallsWithoutIndexOrId()
    {
        var requestBody = new
        {
            model = "llama3",
            messages = new[] { new { role = "user", content = "Weather and time in Paris?" } },
            stream = true,
        };
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"role\": \"assistant\", \"content\": null, \"tool_calls\": [{\"type\": \"function\", \"function\": {\"name\": \"get_weather\", \"arguments\": \"{\\\"city\\\":\\\"Paris\\\"}\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"tool_calls\": [{\"type\": \"function\", \"function\": {\"name\": \"get_time\", \"arguments\": \"{\\\"tz\\\":\\\"UTC\\\"}\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {}, \"finish_reason\": \"tool_calls\"}]}\n\n"
            + "data: [DONE]\n\n";
        var streamContent = new StreamContent(new MemoryStream(new UTF8Encoding(false).GetBytes(sse)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent);
            var resultStream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(resultStream);
            await reader.ReadToEndAsync();
        }
        finally
        {
            response?.Dispose();
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => HasParallelStreamedToolCalls(props, false)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    private static bool HasParallelStreamedToolCalls(Dictionary<string, object> props, bool expectIds)
    {
        if (!props.TryGetValue(PostHogAIFieldNames.OutputChoices, out var output))
        {
            return false;
        }

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(output));
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != 1)
        {
            return false;
        }

        var message = doc.RootElement[0].GetProperty("message");
        var toolCalls = message.GetProperty("tool_calls");
        if (toolCalls.GetArrayLength() != 2)
        {
            return false;
        }

        var first = toolCalls[0];
        var second = toolCalls[1];

        if (expectIds)
        {
            if (first.GetProperty("id").GetString() != "call_1" || second.GetProperty("id").GetString() != "call_2")
            {
                return false;
            }
        }

        return first.GetProperty("function").GetProperty("name").GetString() == "get_weather"
            && first.GetProperty("function").GetProperty("arguments").GetString() == "{\"city\":\"Paris\"}"
            && second.GetProperty("function").GetProperty("name").GetString() == "get_time"
            && second.GetProperty("function").GetProperty("arguments").GetString() == "{\"tz\":\"UTC\"}";
    }

    [Fact]
    public async Task SendAsyncCapturesMixedIndexedAndUnindexedStreamedToolCalls()
    {
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Run a, b, and c" } },
            stream = true,
        };
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"role\": \"assistant\", \"content\": null, \"tool_calls\": [{\"index\": 0, \"id\": \"call_a\", \"type\": \"function\", \"function\": {\"name\": \"tool_a\", \"arguments\": \"{\\\"a\\\":1}\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"tool_calls\": [{\"id\": \"call_b\", \"type\": \"function\", \"function\": {\"name\": \"tool_b\", \"arguments\": \"{\\\"b\\\":2}\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"tool_calls\": [{\"index\": 1, \"id\": \"call_c\", \"type\": \"function\", \"function\": {\"name\": \"tool_c\", \"arguments\": \"{\\\"c\\\":3}\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {}, \"finish_reason\": \"tool_calls\"}]}\n\n"
            + "data: [DONE]\n\n";
        var streamContent = new StreamContent(new MemoryStream(new UTF8Encoding(false).GetBytes(sse)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent);
            var resultStream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(resultStream);
            await reader.ReadToEndAsync();
        }
        finally
        {
            response?.Dispose();
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => HasMixedStreamedToolCalls(props)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    private static bool HasMixedStreamedToolCalls(Dictionary<string, object> props)
    {
        if (!props.TryGetValue(PostHogAIFieldNames.OutputChoices, out var output))
        {
            return false;
        }

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(output));
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != 1)
        {
            return false;
        }

        var toolCalls = doc.RootElement[0].GetProperty("message").GetProperty("tool_calls");
        if (toolCalls.GetArrayLength() != 3)
        {
            return false;
        }

        return toolCalls[0].GetProperty("id").GetString() == "call_a"
            && toolCalls[0].GetProperty("function").GetProperty("name").GetString() == "tool_a"
            && toolCalls[0].GetProperty("function").GetProperty("arguments").GetString() == "{\"a\":1}"
            && toolCalls[1].GetProperty("id").GetString() == "call_b"
            && toolCalls[1].GetProperty("function").GetProperty("name").GetString() == "tool_b"
            && toolCalls[1].GetProperty("function").GetProperty("arguments").GetString() == "{\"b\":2}"
            && toolCalls[2].GetProperty("id").GetString() == "call_c"
            && toolCalls[2].GetProperty("function").GetProperty("name").GetString() == "tool_c"
            && toolCalls[2].GetProperty("function").GetProperty("arguments").GetString() == "{\"c\":3}";
    }

    [Fact]
    public async Task SendAsyncPreservesIdAndNameWhenContinuationDeltaHasEmptyStrings()
    {
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Weather in Paris?" } },
            stream = true,
        };
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"role\": \"assistant\", \"content\": null, \"tool_calls\": [{\"id\": \"call_1\", \"type\": \"function\", \"function\": {\"name\": \"get_weather\", \"arguments\": \"{\\\"city\\\":\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"tool_calls\": [{\"id\": \"\", \"function\": {\"name\": \"\", \"arguments\": \"\\\"Paris\\\"\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"tool_calls\": [{\"id\": \"call_1\", \"function\": {\"arguments\": \"}\"}}]}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {}, \"finish_reason\": \"tool_calls\"}]}\n\n"
            + "data: [DONE]\n\n";
        var streamContent = new StreamContent(new MemoryStream(new UTF8Encoding(false).GetBytes(sse)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent);
            var resultStream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(resultStream);
            await reader.ReadToEndAsync();
        }
        finally
        {
            response?.Dispose();
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => HasSingleWeatherToolCall(props)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    private static bool HasSingleWeatherToolCall(Dictionary<string, object> props)
    {
        if (!props.TryGetValue(PostHogAIFieldNames.OutputChoices, out var output))
        {
            return false;
        }

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(output));
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != 1)
        {
            return false;
        }

        var toolCalls = doc.RootElement[0].GetProperty("message").GetProperty("tool_calls");
        if (toolCalls.GetArrayLength() != 1)
        {
            return false;
        }

        return toolCalls[0].GetProperty("id").GetString() == "call_1"
            && toolCalls[0].GetProperty("function").GetProperty("name").GetString() == "get_weather"
            && toolCalls[0].GetProperty("function").GetProperty("arguments").GetString() == "{\"city\":\"Paris\"}";
    }

    [Fact]
    public async Task SendAsyncMarksChatCompletionsStreamErrorChunkAsError()
    {
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Say hi" } },
            stream = true,
        };
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"Hel\"}}]}\n\n"
            + "data: {\"error\":{\"message\":\"The server had an error\",\"type\":\"server_error\",\"code\":null}}\n\n";
        var streamContent = new StreamContent(new MemoryStream(new UTF8Encoding(false).GetBytes(sse)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent);
            var resultStream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(resultStream);
            await reader.ReadToEndAsync();
        }
        finally
        {
            response?.Dispose();
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    props.ContainsKey(PostHogAIFieldNames.IsError)
                    && (bool)props[PostHogAIFieldNames.IsError]
                    && props[PostHogAIFieldNames.Error].ToString()!.Contains("The server had an error", StringComparison.Ordinal)
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsyncMarksStreamTransportFailureAsErrorAndRethrows(bool useSyncRead)
    {
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"Hel\"}}]}\n\n";
        await ReadFailingStreamAsync<IOException>(sse, () => new IOException("connection reset"), useSyncRead);

        AssertStreamErrorCaptured(props =>
            props[PostHogAIFieldNames.Error] is string message && message == "connection reset"
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsyncMarksStreamTimeoutTaskCanceledExceptionAsErrorAndRethrows(bool useSyncRead)
    {
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"Hel\"}}]}\n\n";
        await ReadFailingStreamAsync<TaskCanceledException>(
            sse,
            () => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException()),
            useSyncRead
        );

        AssertStreamErrorCaptured(props =>
            props[PostHogAIFieldNames.Error] is string message && message.Contains("HttpClient.Timeout", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsyncDistinguishesCallerCancellationFromConcurrentStreamTimeout(bool hasInnerTimeout)
    {
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"Hel\"}}]}\n\n";
        using var cts = new CancellationTokenSource();
        const string message = "Stream read canceled";
        await ReadFailingStreamAsync<OperationCanceledException>(
            sse,
            () =>
            {
                // The stream invokes this factory only after it has delivered the SSE bytes.
                cts.Cancel();
                return new TaskCanceledException(message, hasInnerTimeout ? new TimeoutException() : null, cts.Token);
            },
            useSyncRead: false,
            readToken: cts.Token
        );

        Assert.True(cts.IsCancellationRequested);
        if (hasInnerTimeout)
        {
            AssertStreamErrorCaptured(props => props[PostHogAIFieldNames.Error] is string error && error == message);
            return;
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    !props.ContainsKey(PostHogAIFieldNames.IsError)
                    && !props.ContainsKey(PostHogAIFieldNames.Error)
                    && props.ContainsKey(PostHogAIFieldNames.OutputChoices)
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncKeepsStreamErrorChunkOverLaterTransportFailure()
    {
        var sse = "data: {\"error\": {\"message\": \"upstream boom\"}}\n\n";
        await ReadFailingStreamAsync<IOException>(sse, () => new IOException("connection reset"), useSyncRead: false);

        AssertStreamErrorCaptured(props =>
            props[PostHogAIFieldNames.Error].ToString()!.Contains("upstream boom", StringComparison.Ordinal)
            && !props[PostHogAIFieldNames.Error].ToString()!.Contains("connection reset", StringComparison.Ordinal)
        );
    }

    private async Task ReadFailingStreamAsync<TException>(
        string sse,
        Func<Exception> createException,
        bool useSyncRead,
        CancellationToken readToken = default
    )
        where TException : Exception
    {
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Say hi" } },
            stream = true,
        };
        var streamContent = new StreamContent(
            new FailingAfterBytesStream(new UTF8Encoding(false).GetBytes(sse), createException)
        );
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat/completions", UriKind.Relative))
            {
                Content = requestContent,
            };
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
#if NET5_0_OR_GREATER
            var resultStream = await response.Content.ReadAsStreamAsync(CancellationToken.None);
#else
            var resultStream = await response.Content.ReadAsStreamAsync();
#endif
            var buffer = new byte[4096];
            if (useSyncRead)
            {
                Assert.Throws<TException>(() =>
                {
                    while (resultStream.Read(buffer, 0, buffer.Length) > 0) { }
                });
            }
            else
            {
                await Assert.ThrowsAnyAsync<TException>(async () =>
                {
                    while (await resultStream.ReadAsync(buffer.AsMemory(), readToken) > 0) { }
                });
            }
        }
        finally
        {
            response?.Dispose();
        }
    }

    private void AssertStreamErrorCaptured(Func<Dictionary<string, object>, bool> errorCheck) =>
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    props.ContainsKey(PostHogAIFieldNames.IsError)
                    && (bool)props[PostHogAIFieldNames.IsError]
                    && errorCheck(props)
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );

    private sealed class FailingAfterBytesStream(byte[] bytes, Func<Exception> createException) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position >= Length)
            {
                throw createException();
            }

            return base.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= Length)
            {
                throw createException();
            }

            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task SendAsyncDecodesMultibyteCharactersSplitAcrossStreamReads()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Say hi" } },
            stream = true,
        };

        // Each read returns a single byte, so every multibyte character is split across reads.
        var sseBytes = new UTF8Encoding(false).GetBytes(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"Café \"}}]}\n\n"
                + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"😀 ñ\"}}]}\n\n"
                + "data: [DONE]\n\n"
        );
        var streamContent = new StreamContent(new OneByteAtATimeStream(sseBytes));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");

        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = streamContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act
        HttpResponseMessage? response = null;
        try
        {
            response = await _client.PostAsync(
                new Uri("/v1/chat/completions", UriKind.Relative),
                requestContent
            );

            var resultStream = await response.Content.ReadAsStreamAsync();
            using (var reader = new StreamReader(resultStream))
            {
                await reader.ReadToEndAsync();
            }
        }
        finally
        {
            response?.Dispose();
        }

        // Assert
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props => VerifyMultibyteContent(props)),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    private static bool VerifyMultibyteContent(Dictionary<string, object> props)
    {
        return props.TryGetValue(PostHogAIFieldNames.OutputChoices, out var choicesObj)
            && choicesObj is JsonArray choices
            && choices[0]?["message"]?["content"]?.ToString() == "Café 😀 ñ";
    }

    [Theory]
    [InlineData("completed", false, false)]
    [InlineData("incomplete", false, false)]
    [InlineData("failed", false, false)]
    [InlineData("completed", true, false)]
    [InlineData("completed", false, true)]
    public async Task SendAsyncCapturesUsageAndOutputFromResponsesApiTerminalEvent(
        string status,
        bool privacyMode,
        bool emptyOutput
    )
    {
        var requestBody = new { model = "gpt-4o", input = "Tell me a joke", stream = true };
        var expectedOutput = emptyOutput ? "[]" : """
            [
                {"type":"message","role":"assistant","content":[{"type":"output_text","text":"Why did the chicken","annotations":[]}]},
                {"type":"function_call","id":"fc_123","call_id":"call_123","name":"get_weather","arguments":"{\"city\":\"Paris\"}"}
            ]
            """;
        var terminalEvent = JsonSerializer.Serialize(new
        {
            type = $"response.{status}",
            response = new
            {
                status,
                output = JsonNode.Parse(expectedOutput),
                usage = new { input_tokens = 10, output_tokens = 5, total_tokens = 15 },
            },
        });
        var sse = "data: {\"type\":\"response.created\",\"response\":{\"status\":\"in_progress\",\"output\":[],\"usage\":null}}\n\n"
            + "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Why did\"}\n\n"
            + "data: {\"type\":\"response.output_text.delta\",\"delta\":\" the chicken\"}\n\n"
            + $"event: response.{status}\ndata: {terminalEvent}\n\n";
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        using (PostHogAIContext.BeginScope(privacyMode: privacyMode))
        {
            using var response = await _client.PostAsync(
                new Uri("/v1/responses", UriKind.Relative),
                requestContent
            );
            Assert.Equal(sse, await response.Content.ReadAsStringAsync());
        }

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Any<Dictionary<string, object>>(),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
        var capture = Assert.Single(_postHogClient.ReceivedCalls());
        var props = Assert.IsType<Dictionary<string, object>>(capture.GetArguments()[2]);
        Assert.Equal(10, props[PostHogAIFieldNames.InputTokens]);
        Assert.Equal(5, props[PostHogAIFieldNames.OutputTokens]);
        Assert.Equal(15, props[PostHogAIFieldNames.TotalTokens]);
        if (privacyMode)
        {
            Assert.False(props.ContainsKey(PostHogAIFieldNames.Input));
            Assert.False(props.ContainsKey(PostHogAIFieldNames.OutputChoices));
        }
        else
        {
            var output = Assert.IsType<JsonArray>(props[PostHogAIFieldNames.OutputChoices]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedOutput), output));
        }
    }

    [Fact]
    public async Task SendAsyncTakesModelFromResponsesStreamWhenRequestHasNoModel()
    {
        // A stored prompt carries the model, so the request body has none
        var requestBody = new { prompt = new { id = "pmpt_123" }, input = "Tell me a joke", stream = true };
        var sse = "data: {\"type\":\"response.created\",\"response\":{\"model\":\"gpt-4o-2024-08-06\",\"status\":\"in_progress\",\"output\":[]}}\n\n"
            + "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Why did\"}\n\n"
            + "data: {\"type\":\"response.completed\",\"response\":{\"model\":\"gpt-4o-2024-08-06\",\"status\":\"completed\",\"output\":[],\"usage\":{\"input_tokens\":10,\"output_tokens\":5,\"total_tokens\":15}}}\n\n";
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        using (var response = await _client.PostAsync(new Uri("/v1/responses", UriKind.Relative), requestContent))
        {
            await response.Content.ReadAsStringAsync();
        }

        var capture = Assert.Single(_postHogClient.ReceivedCalls());
        var props = Assert.IsType<Dictionary<string, object>>(capture.GetArguments()[2]);
        Assert.Equal("gpt-4o-2024-08-06", props[PostHogAIFieldNames.Model]);
    }

    [Fact]
    public async Task SendAsyncTakesModelFromChatCompletionStreamChunks()
    {
        var requestBody = new { model = "gpt-4o", messages = new[] { new { role = "user", content = "Hi" } }, stream = true };
        var sse = "data: {\"id\":\"chatcmpl-1\",\"model\":\"gpt-4o-2024-08-06\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"}}]}\n\n"
            + "data: [DONE]\n\n";
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        using (var response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent))
        {
            await response.Content.ReadAsStringAsync();
        }

        var capture = Assert.Single(_postHogClient.ReceivedCalls());
        var props = Assert.IsType<Dictionary<string, object>>(capture.GetArguments()[2]);
        Assert.Equal("gpt-4o-2024-08-06", props[PostHogAIFieldNames.Model]);
    }

    [Fact]
    public async Task SendAsyncKeepsLastCumulativeUsageInChatCompletionStream()
    {
        var requestBody = new { model = "gemini-2.5-flash", messages = new[] { new { role = "user", content = "Hi" } }, stream = true };
        var sse =
            "data: {\"id\":\"chatcmpl-1\",\"model\":\"gemini-2.5-flash\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"}}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":2,\"total_tokens\":12}}\n\n"
            + "data: {\"id\":\"chatcmpl-1\",\"model\":\"gemini-2.5-flash\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\" world\"}}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}\n\n"
            + "data: {\"id\":\"chatcmpl-1\",\"model\":\"gemini-2.5-flash\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"!\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":12,\"total_tokens\":22,\"prompt_tokens_details\":{\"cached_tokens\":4}}}\n\n"
            + "data: {\"id\":\"chatcmpl-1\",\"model\":\"gemini-2.5-flash\",\"choices\":[],\"usage\":null}\n\n"
            + "data: [DONE]\n\n";
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        using (var response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent))
        {
            await response.Content.ReadAsStringAsync();
        }

        var capture = Assert.Single(_postHogClient.ReceivedCalls());
        var props = Assert.IsType<Dictionary<string, object>>(capture.GetArguments()[2]);
        Assert.Equal(10, props[PostHogAIFieldNames.InputTokens]);
        Assert.Equal(12, props[PostHogAIFieldNames.OutputTokens]);
        Assert.Equal(4, props[PostHogAIFieldNames.CacheReadInputTokens]);
    }

    [Fact]
    public async Task SendAsyncIgnoresTrailingEmptyUsageObjectInChatCompletionStream()
    {
        var requestBody = new { model = "gpt-4o", messages = new[] { new { role = "user", content = "Hi" } }, stream = true };
        var sse =
            "data: {\"id\":\"chatcmpl-1\",\"model\":\"gpt-4o\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hello\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}\n\n"
            + "data: {\"id\":\"chatcmpl-1\",\"model\":\"gpt-4o\",\"choices\":[],\"usage\":{}}\n\n"
            + "data: [DONE]\n\n";
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        using (var response = await _client.PostAsync(new Uri("/v1/chat/completions", UriKind.Relative), requestContent))
        {
            await response.Content.ReadAsStringAsync();
        }

        var capture = Assert.Single(_postHogClient.ReceivedCalls());
        var props = Assert.IsType<Dictionary<string, object>>(capture.GetArguments()[2]);
        Assert.Equal(10, props[PostHogAIFieldNames.InputTokens]);
        Assert.Equal(5, props[PostHogAIFieldNames.OutputTokens]);
        Assert.Equal(15, props[PostHogAIFieldNames.TotalTokens]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsyncCapturesOutputFromNonStreamingResponsesApi(bool privacyMode)
    {
        var requestBody = new { model = "gpt-4o", input = "Tell me a joke" };
        const string expectedOutput = """
            [
                {"type":"message","id":"msg_123","status":"completed","role":"assistant","content":[{"type":"output_text","text":"Why did the chicken","annotations":[]}]},
                {"type":"function_call","id":"fc_123","call_id":"call_123","name":"get_weather","arguments":"{\"city\":\"Paris\"}"}
            ]
            """;
        var responseBody = new
        {
            id = "resp_123",
            @object = "response",
            status = "completed",
            model = "gpt-4o",
            output = JsonNode.Parse(expectedOutput),
            usage = new { input_tokens = 10, output_tokens = 5, total_tokens = 15 },
        };
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(responseBody),
                Encoding.UTF8,
                "application/json"
            ),
        };
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        using (PostHogAIContext.BeginScope(privacyMode: privacyMode))
        {
            using var response = await _client.PostAsync(
                new Uri("/v1/responses", UriKind.Relative),
                requestContent
            );
            Assert.True(response.IsSuccessStatusCode);
        }

        var capture = Assert.Single(_postHogClient.ReceivedCalls());
        Assert.Equal(PostHogAIFieldNames.Generation, capture.GetArguments()[1]);
        var props = Assert.IsType<Dictionary<string, object>>(capture.GetArguments()[2]);
        if (privacyMode)
        {
            Assert.False(props.ContainsKey(PostHogAIFieldNames.OutputChoices));
        }
        else
        {
            var output = Assert.IsType<JsonArray>(props[PostHogAIFieldNames.OutputChoices]);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expectedOutput), output));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsyncCapturesRefusalFromChatCompletionsStream(bool privacyMode)
    {
        var requestBody = new
        {
            model = "gpt-4o",
            messages = new[] { new { role = "user", content = "Do something disallowed" } },
            stream = true,
        };
        var sse = "data: {\"choices\": [{\"index\": 0, \"delta\": {\"role\": \"assistant\", \"content\": null, \"refusal\": \"\"}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"refusal\": \"I can't \"}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {\"refusal\": \"help with that.\"}}]}\n\n"
            + "data: {\"choices\": [{\"index\": 0, \"delta\": {}, \"finish_reason\": \"stop\"}]}\n\n"
            + "data: [DONE]\n\n";
        var streamContent = new StreamContent(new MemoryStream(new UTF8Encoding(false).GetBytes(sse)));
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK) { Content = streamContent };
        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        using (PostHogAIContext.BeginScope(privacyMode: privacyMode))
        {
            using var response = await _client.PostAsync(
                new Uri("/v1/chat/completions", UriKind.Relative),
                requestContent
            );
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
            await reader.ReadToEndAsync();
        }

        var capture = Assert.Single(_postHogClient.ReceivedCalls());
        var props = Assert.IsType<Dictionary<string, object>>(capture.GetArguments()[2]);
        if (privacyMode)
        {
            Assert.False(props.ContainsKey(PostHogAIFieldNames.OutputChoices));
        }
        else
        {
            var output = Assert.IsType<JsonArray>(props[PostHogAIFieldNames.OutputChoices]);
            var expected = JsonNode.Parse(
                """[{"message":{"role":"assistant","content":null,"refusal":"I can't help with that."}}]"""
            );
            Assert.True(JsonNode.DeepEquals(expected, output), output.ToJsonString());
        }
    }

    private static bool VerifyStreamingProps(Dictionary<string, object> props)
    {
        if (
            !props.TryGetValue(PostHogAIFieldNames.OutputChoices, out var choicesObj)
            || choicesObj is not JsonArray choices
        )
            return false;

        var content = choices[0]?["message"]?["content"]?.ToString();
        if (content != "Why did the chicken cross output")
            return false;

        if (
            !props.TryGetValue(PostHogAIFieldNames.InputTokens, out var inputTokens)
            || (int)inputTokens != 10
        )
            return false;
        if (
            !props.TryGetValue(PostHogAIFieldNames.OutputTokens, out var outputTokens)
            || (int)outputTokens != 5
        )
            return false;

        return true;
    }

    [Theory]
    [InlineData(
        "/v1/chat/completions",
        "{\"model\":\"gpt-4\",\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":12,\"total_tokens\":112,\"prompt_tokens_details\":{\"cached_tokens\":64}}}"
    )]
    [InlineData(
        "/v1/responses",
        "{\"model\":\"gpt-4\",\"output\":[],\"usage\":{\"input_tokens\":100,\"output_tokens\":12,\"total_tokens\":112,\"input_tokens_details\":{\"cached_tokens\":64}}}"
    )]
    public async Task SendAsyncCapturesOpenAICachedAndResponsesApiTokens(
        string path,
        string responseJson
    )
    {
        using var responseContent = new StringContent(responseJson, Encoding.UTF8, "application/json");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        using var requestContent = new StringContent(
            "{\"model\":\"gpt-4\"}",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await _client.PostAsync(new Uri(path, UriKind.Relative), requestContent);

        Assert.True(response.IsSuccessStatusCode);
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    props.ContainsKey(PostHogAIFieldNames.InputTokens)
                    && (int)props[PostHogAIFieldNames.InputTokens] == 100
                    && (int)props[PostHogAIFieldNames.OutputTokens] == 12
                    && (int)props[PostHogAIFieldNames.CacheReadInputTokens] == 64
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Theory]
    [InlineData(
        "/v1/chat/completions",
        "{\"model\":\"gpt-5.6\",\"choices\":[],\"usage\":{\"prompt_tokens\":100,\"completion_tokens\":12,\"total_tokens\":112,\"prompt_tokens_details\":{\"cache_write_tokens\":32}}}"
    )]
    [InlineData(
        "/v1/responses",
        "{\"model\":\"gpt-5.6\",\"output\":[],\"usage\":{\"input_tokens\":100,\"output_tokens\":12,\"total_tokens\":112,\"input_tokens_details\":{\"cache_write_tokens\":32}}}"
    )]
    public async Task SendAsyncCapturesOpenAICacheWriteTokens(string path, string responseJson)
    {
        using var responseContent = new StringContent(responseJson, Encoding.UTF8, "application/json");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        using var requestContent = new StringContent(
            "{\"model\":\"gpt-5.6\"}",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await _client.PostAsync(new Uri(path, UriKind.Relative), requestContent);

        Assert.True(response.IsSuccessStatusCode);
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    props.ContainsKey(PostHogAIFieldNames.CacheCreationInputTokens)
                    && (int)props[PostHogAIFieldNames.CacheCreationInputTokens] == 32
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Theory]
    [InlineData(
        "/v1/chat/completions",
        "{\"model\":\"o3\",\"choices\":[],\"usage\":{\"prompt_tokens\":50,\"completion_tokens\":300,\"total_tokens\":350,\"completion_tokens_details\":{\"reasoning_tokens\":256}}}"
    )]
    [InlineData(
        "/v1/responses",
        "{\"model\":\"o3\",\"output\":[],\"usage\":{\"input_tokens\":50,\"output_tokens\":300,\"total_tokens\":350,\"output_tokens_details\":{\"reasoning_tokens\":256}}}"
    )]
    public async Task SendAsyncCapturesOpenAIReasoningTokens(string path, string responseJson)
    {
        using var responseContent = new StringContent(responseJson, Encoding.UTF8, "application/json");
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };
        using var requestContent = new StringContent(
            "{\"model\":\"o3\"}",
            Encoding.UTF8,
            "application/json"
        );

        using var response = await _client.PostAsync(new Uri(path, UriKind.Relative), requestContent);

        Assert.True(response.IsSuccessStatusCode);
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    (int)props[PostHogAIFieldNames.OutputTokens] == 300
                    && (int)props[PostHogAIFieldNames.ReasoningTokens] == 256
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    private static bool VerifyProps(Dictionary<string, object> props)
    {
        if (
            !props.TryGetValue(PostHogAIFieldNames.Model, out var model)
            || (string)model != "gpt-4-0613"
        )
            return false;
        if (
            !props.TryGetValue(PostHogAIFieldNames.InputTokens, out var inputTokens)
            || (int)inputTokens != 9
        )
            return false;
        if (
            !props.TryGetValue(PostHogAIFieldNames.OutputTokens, out var outputTokens)
            || (int)outputTokens != 12
        )
            return false;
        if (
            !props.TryGetValue(PostHogAIFieldNames.Provider, out var provider)
            || (string)provider != "openai"
        )
            return false;
        if (
            !props.TryGetValue(PostHogAIFieldNames.Lib, out var library)
            || (string)library != "posthog-ai"
        )
            return false;
        if (
            !props.TryGetValue(PostHogAIFieldNames.LibVersion, out var libraryVersion)
            || (string)libraryVersion
                != typeof(PostHogOpenAIHandler).Assembly.GetName().Version?.ToString(3)
        )
            return false;
        return true;
    }

    [Fact]
    public async Task SendAsyncExcludesInputAndOutputChoicesWhenPrivacyModeIsTrueSimpleMessages()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Hello" } },
        };

        var responseBody = new
        {
            id = "chatcmpl-123",
            @object = "chat.completion",
            created = 1677652288,
            model = "gpt-4-0613",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "Hi there!" },
                    finish_reason = "stop",
                },
            },
            usage = new
            {
                prompt_tokens = 9,
                completion_tokens = 12,
                total_tokens = 21,
            },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act
        using (PostHogAIContext.BeginScope(privacyMode: true))
        {
            using var response = await _client.PostAsync(
                new Uri("/v1/chat/completions", UriKind.Relative),
                requestContent
            );

            Assert.True(response.IsSuccessStatusCode);
        }

        // Assert
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    !props.ContainsKey(PostHogAIFieldNames.Input)
                    && !props.ContainsKey(PostHogAIFieldNames.OutputChoices)
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncIncludesInputAndOutputChoicesWhenPrivacyModeIsFalseSimpleMessages()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Hello" } },
        };

        var responseBody = new
        {
            id = "chatcmpl-123",
            @object = "chat.completion",
            created = 1677652288,
            model = "gpt-4-0613",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "Hi there!" },
                    finish_reason = "stop",
                },
            },
            usage = new
            {
                prompt_tokens = 9,
                completion_tokens = 12,
                total_tokens = 21,
            },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act
        using (PostHogAIContext.BeginScope(privacyMode: false))
        {
            using var response = await _client.PostAsync(
                new Uri("/v1/chat/completions", UriKind.Relative),
                requestContent
            );

            Assert.True(response.IsSuccessStatusCode);
        }

        // Assert
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    HasExpectedMessagePayloads(props)
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncExcludesInputWhenPrivacyModeIsTrueEmbeddings()
    {
        // Arrange
        var requestBody = new
        {
            model = "text-embedding-ada-002",
            input = "The quick brown fox",
        };

        var responseBody = new
        {
            @object = "list",
            data = new[]
            {
                new
                {
                    @object = "embedding",
                    index = 0,
                    embedding = new[] { 0.0023, -0.0012 },
                },
            },
            model = "text-embedding-ada-002-v2",
            usage = new { prompt_tokens = 5, total_tokens = 5 },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act
        using (PostHogAIContext.BeginScope(privacyMode: true))
        {
            using var response = await _client.PostAsync(
                new Uri("/v1/embeddings", UriKind.Relative),
                requestContent
            );

            Assert.True(response.IsSuccessStatusCode);
        }

        // Assert
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Embedding,
                Arg.Is<Dictionary<string, object>>(props =>
                    !props.ContainsKey(PostHogAIFieldNames.Input)
                    && (string)props[PostHogAIFieldNames.Model] == "text-embedding-ada-002-v2"
                    && (int)props[PostHogAIFieldNames.InputTokens] == 5
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncExcludesInputAndOutputChoicesWhenPrivacyModeIsTrueStreaming()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Tell me a joke" } },
            stream = true,
        };

        var sseStream = new MemoryStream();
        using var writer = new StreamWriter(
            sseStream,
            new UTF8Encoding(false),
            1024,
            leaveOpen: true
        );
        await writer.WriteAsync(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"Why did\"}}]}\n\n"
        );
        await writer.WriteAsync(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \" the chicken\"}}]}\n\n"
        );
        await writer.WriteAsync(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \" cross output\"}}]}\n\n"
        );
        await writer.WriteAsync(
            "data: {\"usage\": {\"prompt_tokens\": 10, \"completion_tokens\": 5, \"total_tokens\": 15}}\n\n"
        );
        await writer.WriteAsync("data: [DONE]\n\n");
        await writer.FlushAsync();
        sseStream.Position = 0;

        var streamContent = new StreamContent(sseStream);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");

        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = streamContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act - Context is captured eagerly in SendAsync, so scope can be exited before stream disposal
        HttpResponseMessage? response = null;
        using (PostHogAIContext.BeginScope(privacyMode: true))
        {
            try
            {
                response = await _client.PostAsync(
                    new Uri("/v1/chat/completions", UriKind.Relative),
                    requestContent
                );

                Assert.True(response.IsSuccessStatusCode);

                var resultStream = await response.Content.ReadAsStreamAsync();
                using (var reader = new StreamReader(resultStream))
                {
                    await reader.ReadToEndAsync();
                }
            }
            finally
            {
                response?.Dispose();
            }
        }

        // Assert
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    !props.ContainsKey(PostHogAIFieldNames.Input)
                    && !props.ContainsKey(PostHogAIFieldNames.OutputChoices)
                    && (int)props[PostHogAIFieldNames.InputTokens] == 10
                    && (int)props[PostHogAIFieldNames.OutputTokens] == 5
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncRespectsPrivacyModeWhenStreamConsumedOutsideScope()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Tell me a joke" } },
            stream = true,
        };

        var sseStream = new MemoryStream();
        using var writer = new StreamWriter(
            sseStream,
            new UTF8Encoding(false),
            1024,
            leaveOpen: true
        );
        await writer.WriteAsync(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \"Why did\"}}]}\n\n"
        );
        await writer.WriteAsync(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \" the chicken\"}}]}\n\n"
        );
        await writer.WriteAsync(
            "data: {\"choices\": [{\"index\": 0, \"delta\": {\"content\": \" cross output\"}}]}\n\n"
        );
        await writer.WriteAsync(
            "data: {\"usage\": {\"prompt_tokens\": 10, \"completion_tokens\": 5, \"total_tokens\": 15}}\n\n"
        );
        await writer.WriteAsync("data: [DONE]\n\n");
        await writer.FlushAsync();
        sseStream.Position = 0;

        var streamContent = new StreamContent(sseStream);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");

        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = streamContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act - Make the request inside the scope, but consume the stream outside it.
        // This is the critical scenario: the scope exits before the stream is consumed/disposed,
        // so the AsyncLocal context would be lost if not captured eagerly at request time.
        HttpResponseMessage? response = null;
        try
        {
            using (PostHogAIContext.BeginScope(distinctId: "request-user", traceId: "request-trace", privacyMode: true))
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/v1/chat/completions", UriKind.Relative))
                {
                    Content = requestContent
                };
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                Assert.True(response.IsSuccessStatusCode);
                Assert.Empty(_postHogClient.ReceivedCalls());
            }

            using (PostHogAIContext.BeginScope(distinctId: "other-user", traceId: "other-trace", privacyMode: false))
            {
                var resultStream = await response.Content.ReadAsStreamAsync();
                using var reader = new StreamReader(resultStream);
                Assert.Equal(Encoding.UTF8.GetString(sseStream.ToArray()), await reader.ReadToEndAsync());
                Assert.Empty(_postHogClient.ReceivedCalls());
            }
        }
        finally
        {
            response?.Dispose();
        }

        // Assert
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    !props.ContainsKey(PostHogAIFieldNames.Input)
                    && !props.ContainsKey(PostHogAIFieldNames.OutputChoices)
                    && (int)props[PostHogAIFieldNames.InputTokens] == 10
                    && (int)props[PostHogAIFieldNames.OutputTokens] == 5
                    && (string)props[PostHogAIFieldNames.TraceId] == "request-trace"
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
        Assert.Equal("request-user", Assert.Single(_postHogClient.ReceivedCalls()).GetArguments()[0]);
    }

    [Fact]
    public async Task SendAsyncIncludesInputAndOutputChoicesWhenPrivacyModeIsNullSimpleMessages()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Hello" } },
        };

        var responseBody = new
        {
            id = "chatcmpl-123",
            @object = "chat.completion",
            created = 1677652288,
            model = "gpt-4-0613",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "Hi there!" },
                    finish_reason = "stop",
                },
            },
            usage = new
            {
                prompt_tokens = 9,
                completion_tokens = 12,
                total_tokens = 21,
            },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act - No privacy mode scope
        using var response = await _client.PostAsync(
            new Uri("/v1/chat/completions", UriKind.Relative),
            requestContent
        );

        Assert.True(response.IsSuccessStatusCode);

        // Assert
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    HasExpectedMessagePayloads(props)
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    static bool HasExpectedMessagePayloads(Dictionary<string, object> properties)
        => JsonNode.DeepEquals(
               JsonNode.Parse("""[{"role":"user","content":"Hello"}]"""),
               properties[PostHogAIFieldNames.Input] as JsonNode)
           && JsonNode.DeepEquals(
               JsonNode.Parse("""[{"index":0,"message":{"role":"assistant","content":"Hi there!"},"finish_reason":"stop"}]"""),
               properties[PostHogAIFieldNames.OutputChoices] as JsonNode);

    [Fact]
    public async Task SendAsyncCapturesErrorEventOnNetworkException()
    {
        // Arrange
        _innerHandler.ExceptionToThrow = new HttpRequestException("Connection refused");

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(
                new
                {
                    model = "gpt-4",
                    messages = new[] { new { role = "user", content = "Hello" } },
                }
            ),
            Encoding.UTF8,
            "application/json"
        );

        // Act & Assert - should rethrow the exception
        await Assert.ThrowsAsync<HttpRequestException>(
            () =>
                _client.PostAsync(
                    new Uri("/v1/chat/completions", UriKind.Relative),
                    requestContent
                )
        );

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    (bool)props[PostHogAIFieldNames.IsError] == true
                    && (string)props[PostHogAIFieldNames.Error] == "Connection refused"
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncCapturesErrorPropertiesOnHttp429()
    {
        // Arrange
        var errorResponse = new
        {
            error = new { message = "Rate limit exceeded", type = "rate_limit_error" },
        };
        using var responseContent = new StringContent(
            JsonSerializer.Serialize(errorResponse),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage((HttpStatusCode)429)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(
                new
                {
                    model = "gpt-4",
                    messages = new[] { new { role = "user", content = "Hello" } },
                }
            ),
            Encoding.UTF8,
            "application/json"
        );

        // Act
        using var response = await _client.PostAsync(
            new Uri("/v1/chat/completions", UriKind.Relative),
            requestContent
        );

        // Assert
        Assert.Equal((HttpStatusCode)429, response.StatusCode);

        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    (bool)props[PostHogAIFieldNames.IsError] == true
                    && (int)props[PostHogAIFieldNames.HttpStatus] == 429
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncHandlesGracefullyOnMalformedJsonResponse()
    {
        // Arrange
        using var responseContent = new StringContent(
            "this is not json {{{{",
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(
                new
                {
                    model = "gpt-4",
                    messages = new[] { new { role = "user", content = "Hello" } },
                }
            ),
            Encoding.UTF8,
            "application/json"
        );

        // Act - should not throw; handler should gracefully handle malformed JSON
        using var response = await _client.PostAsync(
            new Uri("/v1/chat/completions", UriKind.Relative),
            requestContent
        );

        Assert.True(response.IsSuccessStatusCode);

        Assert.Equal("this is not json {{{{", await response.Content.ReadAsStringAsync());

        // Event should still be captured (with whatever properties could be extracted)
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    (string)props[PostHogAIFieldNames.Model] == "gpt-4"
                    && (string)props[PostHogAIFieldNames.Provider] == "openai"
                    && (int)props[PostHogAIFieldNames.HttpStatus] == 200),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncPassesGroupsToCaptureWhenContextHasGroups()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Hello" } },
        };

        var responseBody = new
        {
            id = "chatcmpl-123",
            @object = "chat.completion",
            created = 1677652288,
            model = "gpt-4-0613",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "Hi!" },
                    finish_reason = "stop",
                },
            },
            usage = new
            {
                prompt_tokens = 9,
                completion_tokens = 3,
                total_tokens = 12,
            },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act - set groups in context
        using (
            PostHogAIContext.BeginScope(
                groups: new Dictionary<string, object> { { "company", "acme-corp" } }
            )
        )
        {
            using var response = await _client.PostAsync(
                new Uri("/v1/chat/completions", UriKind.Relative),
                requestContent
            );

            Assert.True(response.IsSuccessStatusCode);
        }

        // Assert - groups should be passed as GroupCollection
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Any<Dictionary<string, object>>(),
                Arg.Is<GroupCollection>(g => g != null && g.Count == 1
                    && g.Single().GroupType == "company" && g.Single().GroupKey == "acme-corp"),
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    [Fact]
    public async Task SendAsyncContextPropertiesOverrideEventProperties()
    {
        // Arrange
        var requestBody = new
        {
            model = "gpt-4",
            messages = new[] { new { role = "user", content = "Hello" } },
        };

        var responseBody = new
        {
            id = "chatcmpl-123",
            @object = "chat.completion",
            created = 1677652288,
            model = "gpt-4-0613",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = "Hi!" },
                    finish_reason = "stop",
                },
            },
            usage = new
            {
                prompt_tokens = 9,
                completion_tokens = 3,
                total_tokens = 12,
            },
        };

        using var responseContent = new StringContent(
            JsonSerializer.Serialize(responseBody),
            Encoding.UTF8,
            "application/json"
        );
        _innerHandler.Response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = responseContent,
        };

        using var requestContent = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json"
        );

        // Act - set custom properties via context
        using (
            PostHogAIContext.BeginScope(
                properties: new Dictionary<string, object>
                {
                    { "custom_prop", "custom_value" },
                    { PostHogAIFieldNames.Model, "context-model" },
                }
            )
        )
        {
            using var response = await _client.PostAsync(
                new Uri("/v1/chat/completions", UriKind.Relative),
                requestContent
            );

            Assert.True(response.IsSuccessStatusCode);
        }

        // Assert - properties should be merged without throwing
        _postHogClient
            .Received(1)
            .Capture(
                Arg.Any<string>(),
                PostHogAIFieldNames.Generation,
                Arg.Is<Dictionary<string, object>>(props =>
                    (string)props["custom_prop"] == "custom_value"
                    && (string)props[PostHogAIFieldNames.Model] == "context-model"
                    && (int)props[PostHogAIFieldNames.InputTokens] == 9
                ),
                null,
                false,
                Arg.Any<DateTimeOffset?>()
            );
    }

    public void Dispose()
    {
        _client.Dispose();
        _handler.Dispose();
        _innerHandler.Dispose();
        _postHogClient.Dispose();
    }

    private sealed class OneByteAtATimeStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, Math.Min(count, 1));

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => base.ReadAsync(buffer, offset, Math.Min(count, 1), cancellationToken);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
    }

    private sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        public HttpResponseMessage Response { get; set; } = new(HttpStatusCode.OK);
        public Exception? ExceptionToThrow { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (ExceptionToThrow != null)
            {
                throw ExceptionToThrow;
            }

            return Task.FromResult(Response);
        }
    }
}
