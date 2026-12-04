using Microsoft.Extensions.Logging;
using PostHog;
using UnitTests.Fakes;

namespace RemoteConfigTests;

public class TheGetRemoteConfigPayloadAsyncMethod
{
    [Fact]
    public async Task ReturnsNullForNonExistentKey()
    {
        var container = new TestContainer("fake-personal-api-key");
        var client = container.Activate<PostHogClient>();

        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        var handler = container.FakeHttpMessageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/api/projects/@current/feature_flags/non-existent-key/remote_config?token=fake-project-token"),
            HttpMethod.Get,
            response);

        var result = await client.GetRemoteConfigPayloadAsync("non-existent-key");

        Assert.Null(result);
        Assert.Single(handler.ReceivedRequests);
    }

    [Fact]
    public async Task ReturnsJsonPayloadForKey()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddRemoteConfigResponse(
            "remote-config-key",
            """
            {"foo": "bar","baz": 42}
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetRemoteConfigPayloadAsync("remote-config-key");

        Assert.NotNull(result);
        Assert.Equal("bar", result.RootElement.GetProperty("foo").GetString());
        JsonAssert.Equal("""{"foo": "bar","baz": 42}""", result);
    }

    [Fact]
    public async Task HandlesJsonEncodedInString()
    {
        var container = new TestContainer("fake-personal-api-key");
        // Right now, the endpoint doesn't return JSON. It returns a string that contains JSON.
        container.FakeHttpMessageHandler.AddRemoteConfigResponse(
            "remote-config-key",
            """
            "{\"an encrypted\": \"payload\"}"
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetRemoteConfigPayloadAsync("remote-config-key");

        Assert.NotNull(result);
        Assert.Equal("payload", result.RootElement.GetProperty("an encrypted").GetString());
    }

    [Fact]
    public async Task HandlesJsonStringPayload()
    {
        var container = new TestContainer("fake-personal-api-key");
        // Right now, the endpoint doesn't return JSON. It returns a string that contains JSON.
        container.FakeHttpMessageHandler.AddRemoteConfigResponse(
            "remote-config-key",
            """
            "Valid JSON string"
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetRemoteConfigPayloadAsync("remote-config-key");

        Assert.NotNull(result);
        Assert.Equal("Valid JSON string", result.RootElement.GetString());
    }

    [Fact]
    public async Task HandlesJsonEncodedStringPayload()
    {
        var container = new TestContainer("fake-personal-api-key");
        // Right now, the endpoint doesn't return JSON. It returns a string that contains JSON.
        container.FakeHttpMessageHandler.AddRemoteConfigResponse(
            "remote-config-key",
            """
            "\"Valid JSON string\""
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetRemoteConfigPayloadAsync("remote-config-key");

        Assert.NotNull(result);
        Assert.Equal("Valid JSON string", result.RootElement.GetString());
    }

    [Fact]
    public async Task IncludesProjectTokenInRemoteConfigUrl()
    {
        var container = new TestContainer("fake-personal-api-key");

        // Use the AddResponse method to verify the URL includes the token parameter
        container.FakeHttpMessageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/api/projects/@current/feature_flags/test-flag/remote_config?token=fake-project-token"),
            HttpMethod.Get,
            responseBody: """{"test": "payload"}"""
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetRemoteConfigPayloadAsync("test-flag");

        Assert.NotNull(result);
        Assert.Equal("payload", result.RootElement.GetProperty("test").GetString());
    }

    [Theory]
    [InlineData("a/b?c#d e", "a%2Fb%3Fc%23d%20e")]
    [InlineData("50%", "50%25")]
    [InlineData("a%2Fb", "a%252Fb")]
    [InlineData("café", "caf%C3%A9")]
    [InlineData("../../../users/@me/#", "..%2F..%2F..%2Fusers%2F%40me%2F%23")]
    public async Task KeepsKeyWithinOnePathSegment(string key, string segment)
    {
        var container = new TestContainer("fake-personal-api-key");
        var handler = container.FakeHttpMessageHandler.AddResponse(
            new Uri($"https://us.i.posthog.com/api/projects/@current/feature_flags/{segment}/remote_config?token=fake-project-token"),
            HttpMethod.Get,
            responseBody: """{"test": "payload"}""");
        var client = container.Activate<PostHogClient>();

        var result = await client.GetRemoteConfigPayloadAsync(key);

        Assert.NotNull(result);
        Assert.Equal(
            $"/api/projects/@current/feature_flags/{segment}/remote_config?token=fake-project-token",
            handler.ReceivedRequest.RequestUri!.PathAndQuery);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    public async Task RefusesEmptyAndDotSegmentKeysWithoutSendingRequest(string key)
    {
        var container = new TestContainer("fake-personal-api-key");
        using var responseStream = new MemoryStream("""{"test": "payload"}"""u8.ToArray());
        var anyRequestHandler = container.FakeHttpMessageHandler.AddStreamResponse(
            _ => Task.FromResult(true),
            responseStream);
        var client = container.Activate<PostHogClient>();

        var result = await client.GetRemoteConfigPayloadAsync(key);

        Assert.Null(result);
        Assert.Empty(anyRequestHandler.ReceivedRequests);
        var errorLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Error);
        Assert.Contains(errorLogs, log => log.EventId.Id == 9);
    }
}