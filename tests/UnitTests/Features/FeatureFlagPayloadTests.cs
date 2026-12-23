using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PostHog;
using UnitTests.Fakes;

namespace FeatureFlagPayloadTests;

public class TheGetFeatureFlagPayloadAsyncMethod
{
    [Fact]
    public async Task ReturnsThePayloadForTheMatchedValue()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "featureFlags": {"checkout": "blue"},
                "featureFlagPayloads": {"checkout": "{\"cta\":\"Try now\"}"}
            }
            """);
        var client = container.Activate<PostHogClient>();

        var payload = await client.GetFeatureFlagPayloadAsync("checkout", "user-1");

        Assert.NotNull(payload);
        Assert.Equal("Try now", payload.RootElement.GetProperty("cta").GetString());
    }

    [Fact]
    public async Task ReturnsNullForAnUnknownFlag()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {}}""");
        var client = container.Activate<PostHogClient>();

        Assert.Null(await client.GetFeatureFlagPayloadAsync("missing-flag", "user-1"));
    }

    [Fact]
    public async Task ReturnsNullForAKnownFlagWithNoPayload()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"checkout": true}}""");
        var client = container.Activate<PostHogClient>();

        Assert.Null(await client.GetFeatureFlagPayloadAsync("checkout", "user-1"));
    }

    [Fact]
    public async Task DoesNotSendAFeatureFlagCalledEvent()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "featureFlags": {"checkout": true},
                "featureFlagPayloads": {"checkout": "{\"enabled\":1}"}
            }
            """);
        var batchHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var payload = await client.GetFeatureFlagPayloadAsync("checkout", "user-1");
        await client.FlushAsync();

        Assert.NotNull(payload);
        Assert.Empty(batchHandler.ReceivedRequests);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ReturnsNullForAMalformedSerializedPayload(string serializedPayload)
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "featureFlags": {"checkout": "blue"},
                "featureFlagPayloads": {"checkout": PAYLOAD}
            }
            """.Replace("PAYLOAD", JsonSerializer.Serialize(serializedPayload), StringComparison.Ordinal));
        var client = container.Activate<PostHogClient>();

        Assert.Null(await client.GetFeatureFlagPayloadAsync("checkout", "user-1"));
    }

    [Theory]
    [InlineData("\"hello\"", "\"hello\"")]
    [InlineData("false", "false")]
    [InlineData("0", "0")]
    [InlineData("null", "null")]
    [InlineData("[1,false]", "[1,false]")]
    public async Task KeepsTheDecodedTypeOfAValidPayload(string serializedPayload, string expected)
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "featureFlags": {"checkout": "blue"},
                "featureFlagPayloads": {"checkout": PAYLOAD}
            }
            """.Replace("PAYLOAD", JsonSerializer.Serialize(serializedPayload), StringComparison.Ordinal));
        var client = container.Activate<PostHogClient>();

        var payload = await client.GetFeatureFlagPayloadAsync("checkout", "user-1");

        Assert.NotNull(payload);
        Assert.Equal(expected, payload.RootElement.GetRawText());
    }

    [Fact]
    public async Task ReadsThePayloadOfALocallyEvaluatedFlag()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {"flags": [
                {"id": 1, "key": "checkout", "active": true,
                 "filters": {"groups": [{"properties": [], "rollout_percentage": 100}],
                             "payloads": {"true": "{\"cta\":\"Try now\"}"}}}
            ]}
            """);
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {}}""");
        var client = container.Activate<PostHogClient>();

        var payload = await client.GetFeatureFlagPayloadAsync("checkout", "user-1");

        Assert.NotNull(payload);
        Assert.Equal("Try now", payload.RootElement.GetProperty("cta").GetString());
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task SuppliedMatchValueReadsThatValuesPayloadWithoutEvaluatingTheFlag()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {"flags": [
                {"id": 1, "key": "checkout", "active": true,
                 "filters": {"groups": [{"properties": [], "rollout_percentage": 100}],
                             "payloads": {"true": "{\"cta\":\"Try now\"}",
                                          "control": "{\"cta\":\"Buy\"}"}}}
            ]}
            """);
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {}}""");
        var client = container.Activate<PostHogClient>();

        var payload = await client.GetFeatureFlagPayloadAsync("checkout", "user-1", matchValue: "control");

        Assert.NotNull(payload);
        Assert.Equal("Buy", payload.RootElement.GetProperty("cta").GetString());
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task SuppliedMatchValueWithNoPayloadInTheDefinitionReturnsNull()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {"flags": [
                {"id": 1, "key": "checkout", "active": true,
                 "filters": {"groups": [{"properties": [], "rollout_percentage": 100}],
                             "payloads": {"true": "{\"cta\":\"Try now\"}"}}}
            ]}
            """);
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {}}""");
        var client = container.Activate<PostHogClient>();

        Assert.Null(await client.GetFeatureFlagPayloadAsync("checkout", "user-1", matchValue: "control"));
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task SuppliedMatchValueFallsBackToEvaluationWhenNoDefinitionIsLoaded()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "featureFlags": {"checkout": "blue"},
                "featureFlagPayloads": {"checkout": "{\"cta\":\"Try now\"}"}
            }
            """);
        var client = container.Activate<PostHogClient>();

        var payload = await client.GetFeatureFlagPayloadAsync("checkout", "user-1", matchValue: "control");

        Assert.NotNull(payload);
        Assert.Equal("Try now", payload.RootElement.GetProperty("cta").GetString());
    }

    [Fact]
    public async Task ReturnsNullWhenTheClientIsDisabled()
    {
        var container = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options =>
            {
                options.ProjectToken = "fake-project-token";
                options.Disabled = true;
            });
        });
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"checkout": true}}""");
        var client = container.Activate<PostHogClient>();

        Assert.Null(await client.GetFeatureFlagPayloadAsync("checkout", "user-1"));
        Assert.Empty(flagsHandler.ReceivedRequests);
    }
}
