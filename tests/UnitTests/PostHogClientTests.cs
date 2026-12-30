#pragma warning disable CS0618 // Tests/samples retain coverage of the deprecated single-flag API surface.
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostHog;
using PostHog.Sdk;
using PostHog.Versioning;
using UnitTests.Fakes;

#pragma warning disable CA2000
namespace PostHogClientTests;

public class TheIdentifyPersonAsyncMethod
{
    [Fact] // Similar to PostHog/posthog-python test_basic_identify
    public async Task SendsCorrectPayload()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.IdentifyAsync("some-distinct-id");

        Assert.Equal(1, result.Status);
        var received = requestHandler.GetReceivedRequestBody(indented: true);
        Assert.Equal($$"""
                       {
                         "event": "$identify",
                         "distinct_id": "some-distinct-id",
                         "properties": {
                           "$lib": "posthog-dotnet",
                           "$lib_version": "{{VersionConstants.Version}}",
                           "$os": "{{RuntimeInformation.OSDescription}}",
                           "$framework": "{{RuntimeInformation.FrameworkDescription}}",
                           "$arch": "{{RuntimeInformation.ProcessArchitecture}}",
                           "$geoip_disable": true,
                           "$is_server": true
                         },
                         "api_key": "fake-project-token",
                         "timestamp": "2024-01-21T19:08:23\u002B00:00"
                       }
                       """, received);
    }

    [Fact]
    public async Task OmitsIsServerWhenIsServerOptionIsFalse()
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.ProjectToken = "fake-project-token";
            options.EnableCompression = false;
            options.IsServer = false;
        }));
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.IdentifyAsync("some-distinct-id");

        Assert.Equal(1, result.Status);
        var received = requestHandler.GetReceivedRequestBody(indented: true);
        Assert.DoesNotContain("$is_server", received, StringComparison.Ordinal);
        Assert.Equal($$"""
                       {
                         "event": "$identify",
                         "distinct_id": "some-distinct-id",
                         "properties": {
                           "$lib": "posthog-dotnet",
                           "$lib_version": "{{VersionConstants.Version}}",
                           "$os": "{{RuntimeInformation.OSDescription}}",
                           "$framework": "{{RuntimeInformation.FrameworkDescription}}",
                           "$arch": "{{RuntimeInformation.ProcessArchitecture}}",
                           "$geoip_disable": true
                         },
                         "api_key": "fake-project-token",
                         "timestamp": "2024-01-21T19:08:23\u002B00:00"
                       }
                       """, received);
    }

    [Fact] // Similar to PostHog/posthog-python test_basic_identify
    public async Task SendsCorrectPayloadWithGeoIpEnabled()
    {
        var container = new TestContainer(false);
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.IdentifyAsync("some-distinct-id");

        Assert.Equal(1, result.Status);
        var received = requestHandler.GetReceivedRequestBody(indented: true);
        Assert.Equal($$"""
                       {
                         "event": "$identify",
                         "distinct_id": "some-distinct-id",
                         "properties": {
                           "$lib": "posthog-dotnet",
                           "$lib_version": "{{VersionConstants.Version}}",
                           "$os": "{{RuntimeInformation.OSDescription}}",
                           "$framework": "{{RuntimeInformation.FrameworkDescription}}",
                           "$arch": "{{RuntimeInformation.ProcessArchitecture}}",
                           "$geoip_disable": false,
                           "$is_server": true
                         },
                         "api_key": "fake-project-token",
                         "timestamp": "2024-01-21T19:08:23\u002B00:00"
                       }
                       """, received);
    }

    [Fact]
    public async Task SendsCorrectPayloadWithPersonProperties()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();
        var personPropertiesToSet = new Dictionary<string, object> { ["age"] = 36 };
        var personPropertiesToSetOnce = new Dictionary<string, object> { ["join_date"] = "2024-01-21" };

        var result = await client.IdentifyAsync(
            distinctId: "some-distinct-id",
            email: "wildling-lover@example.com",
            name: "Jon Snow",
            personPropertiesToSet,
            personPropertiesToSetOnce,
            CancellationToken.None);

        Assert.Equal(1, result.Status);
        Assert.Equal(new Dictionary<string, object> { ["age"] = 36 }, personPropertiesToSet);
        Assert.Equal(new Dictionary<string, object> { ["join_date"] = "2024-01-21" }, personPropertiesToSetOnce);
        var received = requestHandler.GetReceivedRequestBody(indented: true);
        Assert.Equal($$"""
                       {
                         "event": "$identify",
                         "distinct_id": "some-distinct-id",
                         "properties": {
                           "$set": {
                             "age": 36,
                             "email": "wildling-lover@example.com",
                             "name": "Jon Snow"
                           },
                           "$set_once": {
                             "join_date": "2024-01-21"
                           },
                           "$lib": "posthog-dotnet",
                           "$lib_version": "{{VersionConstants.Version}}",
                           "$os": "{{RuntimeInformation.OSDescription}}",
                           "$framework": "{{RuntimeInformation.FrameworkDescription}}",
                           "$arch": "{{RuntimeInformation.ProcessArchitecture}}",
                           "$geoip_disable": true,
                           "$is_server": true
                         },
                         "api_key": "fake-project-token",
                         "timestamp": "2024-01-21T19:08:23\u002B00:00"
                       }
                       """, received);
    }

    [Fact] // Ported from PostHog/posthog-python test_basic_super_properties
    public async Task SendsCorrectPayloadWithSuperProperties()
    {
        var container = new TestContainer(sp =>
        {
            sp.AddSingleton<IOptions<PostHogOptions>>(new PostHogOptions
            {
                ProjectToken = "fake-project-token",
                SuperProperties = new Dictionary<string, object> { ["source"] = "repo-name" },
                EnableCompression = false // Disable for tests to avoid gzip handling in fake handler
            });
        });
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.IdentifyAsync("some-distinct-id");

        Assert.Equal(1, result.Status);
        var received = requestHandler.GetReceivedRequestBody(indented: true);
        Assert.Equal($$"""
                       {
                         "event": "$identify",
                         "distinct_id": "some-distinct-id",
                         "properties": {
                           "$lib": "posthog-dotnet",
                           "$lib_version": "{{VersionConstants.Version}}",
                           "$os": "{{RuntimeInformation.OSDescription}}",
                           "$framework": "{{RuntimeInformation.FrameworkDescription}}",
                           "$arch": "{{RuntimeInformation.ProcessArchitecture}}",
                           "$geoip_disable": true,
                           "source": "repo-name",
                           "$is_server": true
                         },
                         "api_key": "fake-project-token",
                         "timestamp": "2024-01-21T19:08:23\u002B00:00"
                       }
                       """, received);
    }
}

public class TheIdentifyGroupAsyncMethod
{
    [Fact] // Ported from PostHog/posthog-python test_basic_group_identify
    public async Task SendsCorrectPayload()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GroupIdentifyAsync(type: "organization", key: "id:5", "PostHog");

        Assert.Equal(1, result.Status);
        var received = requestHandler.GetReceivedRequestBody(indented: true);
        Assert.Equal($$"""
                       {
                         "event": "$groupidentify",
                         "distinct_id": "$organization_id:5",
                         "properties": {
                           "$group_type": "organization",
                           "$group_key": "id:5",
                           "$group_set": {
                             "name": "PostHog"
                           },
                           "$lib": "posthog-dotnet",
                           "$lib_version": "{{VersionConstants.Version}}",
                           "$os": "{{RuntimeInformation.OSDescription}}",
                           "$framework": "{{RuntimeInformation.FrameworkDescription}}",
                           "$arch": "{{RuntimeInformation.ProcessArchitecture}}",
                           "$geoip_disable": true,
                           "$is_server": true
                         },
                         "api_key": "fake-project-token",
                         "timestamp": "2024-01-21T19:08:23\u002B00:00"
                       }
                       """, received);
    }

    [Fact]
    public async Task CancellationTokenOverloadDoesNotOverwriteInputNameProperty()
    {
        var container = new TestContainer();
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();
        var properties = new Dictionary<string, object>
        {
            ["name"] = "Old Name",
            ["tier"] = "enterprise"
        };

        var result = await client.GroupIdentifyAsync(
            type: "organization",
            key: "id:5",
            name: "PostHog",
            properties,
            CancellationToken.None);

        Assert.Equal(1, result.Status);
        Assert.Equal("Old Name", properties["name"]);
        using var document = JsonDocument.Parse(requestHandler.GetReceivedRequestBody(indented: false));
        var root = document.RootElement;
        var groupSet = root.GetProperty("properties").GetProperty("$group_set");
        Assert.Equal("$organization_id:5", root.GetProperty("distinct_id").GetString());
        Assert.Equal("PostHog", groupSet.GetProperty("name").GetString());
        Assert.Equal("enterprise", groupSet.GetProperty("tier").GetString());
    }

    [Fact]
    public async Task DistinctIdCancellationTokenOverloadDoesNotOverwriteInputNameProperty()
    {
        var container = new TestContainer();
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();
        var properties = new Dictionary<string, object>
        {
            ["name"] = "Old Name",
            ["tier"] = "enterprise"
        };

        var result = await client.GroupIdentifyAsync(
            distinctId: "custom_distinct_id",
            type: "organization",
            key: "id:5",
            name: "PostHog",
            properties,
            CancellationToken.None);

        Assert.Equal(1, result.Status);
        Assert.Equal("Old Name", properties["name"]);
        using var document = JsonDocument.Parse(requestHandler.GetReceivedRequestBody(indented: false));
        var root = document.RootElement;
        var groupSet = root.GetProperty("properties").GetProperty("$group_set");
        Assert.Equal("custom_distinct_id", root.GetProperty("distinct_id").GetString());
        Assert.Equal("PostHog", groupSet.GetProperty("name").GetString());
        Assert.Equal("enterprise", groupSet.GetProperty("tier").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public async Task DropsEventWithEmptyGroupKey(string? key)
    {
        var container = new TestContainer();
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GroupIdentifyAsync(type: "organization", key: key!, "PostHog");

        Assert.Equal(0, result.Status);
        Assert.Empty(requestHandler.ReceivedRequests);
        AssertEmptyGroupTypeOrKeyLog(container);
    }

    [Fact]
    public async Task DropsEventWithUnsetGroupKey()
    {
        var container = new TestContainer();
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GroupIdentifyAsync(
            type: "organization",
            key: default,
            name: "PostHog",
            properties: null,
            CancellationToken.None);

        Assert.Equal(0, result.Status);
        Assert.Empty(requestHandler.ReceivedRequests);
        AssertEmptyGroupTypeOrKeyLog(container);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public async Task DropsEventWithEmptyGroupType(string? type)
    {
        var container = new TestContainer();
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GroupIdentifyAsync(type: type!, key: "id:5", "PostHog");

        Assert.Equal(0, result.Status);
        Assert.Empty(requestHandler.ReceivedRequests);
        AssertEmptyGroupTypeOrKeyLog(container);
    }

    [Fact]
    public async Task SendsEventWithNumericGroupKey()
    {
        var container = new TestContainer();
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GroupIdentifyAsync(
            type: "organization",
            key: 0,
            name: "PostHog",
            properties: null,
            CancellationToken.None);

        Assert.Equal(1, result.Status);
        using var document = JsonDocument.Parse(requestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement.GetProperty("properties");
        Assert.Equal("organization", properties.GetProperty("$group_type").GetString());
        Assert.Equal(0, properties.GetProperty("$group_key").GetInt32());
    }

    [Fact] // Ported from PostHog/posthog-python test_basic_group_identify
    public async Task SendsCorrectPayloadWithUserProvidedDistinctId()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GroupIdentifyAsync("custom_distinct_id", type: "organization", key: "id:5", "PostHog");

        Assert.Equal(1, result.Status);
        var received = requestHandler.GetReceivedRequestBody(indented: true);
        Assert.Equal($$"""
                       {
                         "event": "$groupidentify",
                         "distinct_id": "custom_distinct_id",
                         "properties": {
                           "$group_type": "organization",
                           "$group_key": "id:5",
                           "$group_set": {
                             "name": "PostHog"
                           },
                           "$lib": "posthog-dotnet",
                           "$lib_version": "{{VersionConstants.Version}}",
                           "$os": "{{RuntimeInformation.OSDescription}}",
                           "$framework": "{{RuntimeInformation.FrameworkDescription}}",
                           "$arch": "{{RuntimeInformation.ProcessArchitecture}}",
                           "$geoip_disable": true,
                           "$is_server": true
                         },
                         "api_key": "fake-project-token",
                         "timestamp": "2024-01-21T19:08:23\u002B00:00"
                       }
                       """, received);
    }

    static void AssertEmptyGroupTypeOrKeyLog(TestContainer container)
    {
        var warningLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning);
        Assert.Contains(warningLogs, log => log.EventId.Id == 29);
    }
}

public class TheCapturePageViewMethod
{
    [Fact]
    public async Task SendFeatureFlagsFalseUsesPageViewPayloadWithoutFeatureFlagProperties()
    {
        var container = new TestContainer();
        var batchHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var captured = client.CapturePageView(
            distinctId: "distinct-id",
            pagePath: "/pricing",
            properties: new Dictionary<string, object> { ["source"] = "test" },
            sendFeatureFlags: false);

        Assert.True(captured);
        await client.FlushAsync();
        var batchItem = GetOnlyBatchItem(batchHandler);
        var properties = batchItem.GetProperty("properties");
        Assert.Equal("$pageview", batchItem.GetProperty("event").GetString());
        Assert.Equal("distinct-id", batchItem.GetProperty("distinct_id").GetString());
        Assert.Equal("/pricing", properties.GetProperty("$current_url").GetString());
        Assert.Equal("test", properties.GetProperty("source").GetString());
        Assert.False(properties.TryGetProperty("$active_feature_flags", out _));
        Assert.False(properties.TryGetProperty("$feature/flag1", out _));
    }

    [Fact]
    public async Task SendFeatureFlagsTrueAddsFeatureFlagPropertiesToPageViewPayload()
    {
        var container = new TestContainer();
        var batchHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "featureFlags": {
                    "flag1": true,
                    "flag2": false,
                    "flag3": "variant"
                }
            }
            """);
        var client = container.Activate<PostHogClient>();

        var captured = client.CapturePageView(
            distinctId: "distinct-id",
            pagePath: "/pricing",
            properties: new Dictionary<string, object> { ["source"] = "test" },
            sendFeatureFlags: true);

        Assert.True(captured);
        await client.FlushAsync();
        Assert.Single(flagsHandler.ReceivedRequests);
        var properties = GetOnlyBatchItem(batchHandler).GetProperty("properties");
        Assert.Equal("/pricing", properties.GetProperty("$current_url").GetString());
        Assert.True(properties.GetProperty("$feature/flag1").GetBoolean());
        Assert.False(properties.GetProperty("$feature/flag2").GetBoolean());
        Assert.Equal("variant", properties.GetProperty("$feature/flag3").GetString());
        Assert.Contains(
            properties.GetProperty("$active_feature_flags").EnumerateArray(),
            flag => flag.GetString() == "flag1");
        Assert.Contains(
            properties.GetProperty("$active_feature_flags").EnumerateArray(),
            flag => flag.GetString() == "flag3");
    }

    static JsonElement GetOnlyBatchItem(FakeHttpMessageHandler.RequestHandler batchHandler)
    {
        using var document = JsonDocument.Parse(batchHandler.GetReceivedRequestBody(indented: false));
        return document.RootElement.GetProperty("batch").EnumerateArray().Single().Clone();
    }
}

public class TheCaptureMethod
{
    [Theory]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    [InlineData(double.NegativeInfinity, false)]
    [InlineData(float.NaN, false)]
    [InlineData(float.PositiveInfinity, false)]
    [InlineData(float.NegativeInfinity, false)]
    [InlineData(double.NaN, true)]
    [InlineData(double.PositiveInfinity, true)]
    [InlineData(double.NegativeInfinity, true)]
    [InlineData(float.NaN, true)]
    [InlineData(float.PositiveInfinity, true)]
    [InlineData(float.NegativeInfinity, true)]
    public async Task SendsNonFinitePropertiesAsNullWithNeighboringEvent(object value, bool enableCompression)
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.EnableCompression = enableCompression;
        }));
        string? body = null;
        using var response = new MemoryStream(Encoding.UTF8.GetBytes("{\"status\":1}"));
        var requestHandler = container.FakeHttpMessageHandler.AddStreamResponse(async request =>
        {
            Assert.Equal("/batch", request.RequestUri!.AbsolutePath);
            Assert.Equal(enableCompression, request.Content!.Headers.ContentEncoding.Contains("gzip"));
            using var stream = new MemoryStream(await request.Content.ReadAsByteArrayAsync());
            using Stream decoded = enableCompression ? new GZipStream(stream, CompressionMode.Decompress) : stream;
            using var reader = new StreamReader(decoded);
            body = await reader.ReadToEndAsync();
            return true;
        }, response);
        using var client = container.Activate<PostHogClient>();
        var nested = new Dictionary<string, object> { ["value"] = value, ["finite"] = 2.5 };
        var array = new object[] { 1, value, new { Value = value, Finite = 3.5f }, "NaN", null! };
        var properties = new Dictionary<string, object>
        {
            ["value"] = value,
            ["nested"] = nested,
            ["array"] = array,
            ["finiteDouble"] = 1.25,
            ["finiteSingle"] = 1.5f,
            ["enabled"] = true,
            ["nothing"] = null!,
            ["literal"] = "Infinity",
            ["model"] = new JsonSerializerHelperTests.TheSerializeToCamelCaseJsonMethod.StringNumberModel { Measurement = 1.25, Score = 2.5f }
        };

        Assert.True(client.Capture("test-user", "non-finite", properties));
        Assert.True(client.Capture("test-user", "neighbor", new Dictionary<string, object> { ["finite"] = 42 }));
        await client.FlushAsync();

        Assert.Single(requestHandler.ReceivedRequests);
        Assert.NotNull(body);
        using var document = JsonDocument.Parse(body);
        var batch = document.RootElement.GetProperty("batch");
        Assert.Equal(2, batch.GetArrayLength());
        Assert.Equal("non-finite", batch[0].GetProperty("event").GetString());
        var sent = batch[0].GetProperty("properties");
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("value").ValueKind);
        JsonAssert.Equal("""{"value":null,"finite":2.5}""", sent.GetProperty("nested").GetRawText());
        JsonAssert.Equal("""[1,null,{"value":null,"finite":3.5},"NaN",null]""", sent.GetProperty("array").GetRawText());
        Assert.Equal(1.25, sent.GetProperty("finiteDouble").GetDouble());
        Assert.Equal(1.5f, sent.GetProperty("finiteSingle").GetSingle());
        Assert.True(sent.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("nothing").ValueKind);
        Assert.Equal("Infinity", sent.GetProperty("literal").GetString());
        JsonAssert.Equal("""{"measurement":1.25,"score":2.5}""", sent.GetProperty("model").GetRawText());
        Assert.Equal("neighbor", batch[1].GetProperty("event").GetString());
        Assert.Equal(42, batch[1].GetProperty("properties").GetProperty("finite").GetInt32());
        Assert.Same(value, properties["value"]);
        Assert.Same(value, nested["value"]);
        Assert.Same(value, array[1]);
        Assert.Equal(new { Value = value, Finite = 3.5f }, array[2]);
        Assert.Equal(5, array.Length);
        Assert.Null(array[4]);
    }

    [Fact]
    public async Task DoesNotMutateOrRetainProvidedProperties()
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.SuperProperties["super"] = "property";
        }));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();
        var timestamp = new DateTimeOffset(2024, 1, 21, 19, 8, 23, TimeSpan.Zero);
        var properties = new Dictionary<string, object> { ["source"] = "before" };
        var groups = new GroupCollection { new Group("company", "acme") };

        Assert.True(client.Capture("test-user", "test-event", properties, groups, flags: null, timestamp));
        Assert.Equal(new Dictionary<string, object> { ["source"] = "before" }, properties);

        properties["source"] = "after";
        await client.FlushAsync();

        using var document = JsonDocument.Parse(requestHandler.GetReceivedRequestBody(indented: false));
        var capturedProperties = document.RootElement.GetProperty("batch")[0].GetProperty("properties");
        Assert.Equal("before", capturedProperties.GetProperty("source").GetString());
        Assert.Equal("property", capturedProperties.GetProperty("super").GetString());
        Assert.Equal("acme", capturedProperties.GetProperty("$groups").GetProperty("company").GetString());
        Assert.True(capturedProperties.GetProperty("$is_server").GetBoolean());
        Assert.Equal(timestamp, capturedProperties.GetProperty("timestamp").GetDateTimeOffset());
    }

    [Fact]
    public async Task BeforeSendCanModifyFullyEnrichedEventBeforeUpload()
    {
        var sawFullyEnrichedEvent = false;
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.SuperProperties["source"] = "super";
            options.BeforeSend = capturedEvent =>
            {
                sawFullyEnrichedEvent = capturedEvent.Properties.ContainsKey("$lib")
                    && capturedEvent.Properties.ContainsKey("$lib_version")
                    && capturedEvent.Properties.ContainsKey("$is_server")
                    && capturedEvent.Properties.TryGetValue("source", out var source)
                    && (string)source == "super"
                    && capturedEvent.Properties.TryGetValue("$feature/flag1", out var flag)
                    && flag is true
                    && capturedEvent.Properties["$active_feature_flags"] is string[] activeFlags
                    && activeFlags.SequenceEqual(["flag1"]);
                capturedEvent.Properties.Remove("secret");
                capturedEvent.Properties["before_send"] = true;
                return capturedEvent;
            };
        }));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();
        var inputProperties = new Dictionary<string, object> { ["secret"] = "remove-me" };
        container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags":{"flag1":true}}""");

        client.Capture("test-user", "before-send-event", inputProperties, groups: null, sendFeatureFlags: true);
        await client.FlushAsync();

        Assert.Equal("remove-me", inputProperties["secret"]);

        using var document = JsonDocument.Parse(requestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement
            .GetProperty("batch")[0]
            .GetProperty("properties");

        Assert.True(sawFullyEnrichedEvent);
        Assert.True(properties.GetProperty("before_send").GetBoolean());
        Assert.False(properties.TryGetProperty("secret", out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeforeSendCanDropEventBeforeUpload(bool throws)
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.BeforeSend = throws
                ? _ => throw new InvalidOperationException("before send failed")
                : _ => null;
        }));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(client.Capture("test-user", "drop-me"));
        await client.FlushAsync();

        Assert.Empty(requestHandler.ReceivedRequests);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task DropsEventWithEmptyEventName(string? eventName)
    {
        var container = new TestContainer();
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.False(client.Capture("test-user", eventName!));
        await client.FlushAsync();

        Assert.Empty(requestHandler.ReceivedRequests);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CapturePropertiesOverrideConfiguredGeoIpDisable(bool superValue, bool perCaptureValue)
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.SuperProperties["$geoip_disable"] = superValue;
        }));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        client.Capture(
            "test-user",
            "geoip-event",
            new Dictionary<string, object>
            {
                ["$geoip_disable"] = perCaptureValue,
                ["$ip"] = "203.0.113.42"
            });
        await client.FlushAsync();

        using var document = JsonDocument.Parse(requestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement
            .GetProperty("batch")[0]
            .GetProperty("properties");

        Assert.Equal(perCaptureValue, properties.GetProperty("$geoip_disable").GetBoolean());
        Assert.Equal("203.0.113.42", properties.GetProperty("$ip").GetString());
    }

    [Fact]
    public async Task SendsEnrichedCapturedEventsWhenSendFeatureFlagsTrueButDoesNotMakeSameDecideCallTwice()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddCaptureResponse();
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        // Only need three responses to cover the three events
        container.FakeHttpMessageHandler.AddRepeatedFlagsResponse(3, i =>
            $$"""
            {"featureFlags": {"flag1":true, "flag2":false, "flag3":"variant-{{i}}"} }
            """
        );
        var client = container.Activate<PostHogClient>();

        client.Capture("some-distinct-id", "some-event", sendFeatureFlags: true);
        client.Capture("some-distinct-id", "some-event", sendFeatureFlags: true);
        client.Capture("another-distinct-id", "some-event", sendFeatureFlags: true);
        client.Capture("some-distinct-id", "some-event", sendFeatureFlags: true);
        client.Capture("some-distinct-id", "some-event", sendFeatureFlags: true);
        client.Capture("another-distinct-id", "some-event", sendFeatureFlags: true);
        client.Capture("third-distinct-id", "some-event", sendFeatureFlags: true);
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "some-event",
                           "distinct_id": "some-distinct-id",
                           "properties": {
                             "distinct_id": "some-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true,
                             "$feature/flag1": true,
                             "$feature/flag2": false,
                             "$feature/flag3": "variant-0",
                             "$active_feature_flags": [
                               "flag1",
                               "flag3"
                             ]
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         },
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "some-event",
                           "distinct_id": "some-distinct-id",
                           "properties": {
                             "distinct_id": "some-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true,
                             "$feature/flag1": true,
                             "$feature/flag2": false,
                             "$feature/flag3": "variant-0",
                             "$active_feature_flags": [
                               "flag1",
                               "flag3"
                             ]
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         },
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "some-event",
                           "distinct_id": "another-distinct-id",
                           "properties": {
                             "distinct_id": "another-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true,
                             "$feature/flag1": true,
                             "$feature/flag2": false,
                             "$feature/flag3": "variant-1",
                             "$active_feature_flags": [
                               "flag1",
                               "flag3"
                             ]
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         },
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "some-event",
                           "distinct_id": "some-distinct-id",
                           "properties": {
                             "distinct_id": "some-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true,
                             "$feature/flag1": true,
                             "$feature/flag2": false,
                             "$feature/flag3": "variant-0",
                             "$active_feature_flags": [
                               "flag1",
                               "flag3"
                             ]
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         },
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "some-event",
                           "distinct_id": "some-distinct-id",
                           "properties": {
                             "distinct_id": "some-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true,
                             "$feature/flag1": true,
                             "$feature/flag2": false,
                             "$feature/flag3": "variant-0",
                             "$active_feature_flags": [
                               "flag1",
                               "flag3"
                             ]
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         },
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "some-event",
                           "distinct_id": "another-distinct-id",
                           "properties": {
                             "distinct_id": "another-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true,
                             "$feature/flag1": true,
                             "$feature/flag2": false,
                             "$feature/flag3": "variant-1",
                             "$active_feature_flags": [
                               "flag1",
                               "flag3"
                             ]
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         },
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "some-event",
                           "distinct_id": "third-distinct-id",
                           "properties": {
                             "distinct_id": "third-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true,
                             "$feature/flag1": true,
                             "$feature/flag2": false,
                             "$feature/flag3": "variant-2",
                             "$active_feature_flags": [
                               "flag1",
                               "flag3"
                             ]
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureWithCustomTimestampConvertsToUtc()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var customTimestamp = new DateTimeOffset(2023, 12, 25, 10, 30, 45, TimeSpan.FromHours(5.5));
        client.Capture("test-user", "custom-timestamp-event", customTimestamp);
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);

        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "custom-timestamp-event",
                           "distinct_id": "test-user",
                           "properties": {
                             "timestamp": "2023-12-25T05:00:45\u002B00:00",
                             "distinct_id": "test-user",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true
                           },
                           "timestamp": "2023-12-25T05:00:45\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureWithTimestampAndPropertiesUsesProvidedTimestamp()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var customTimestamp = new DateTimeOffset(2023, 12, 25, 10, 30, 45, TimeSpan.Zero);
        var properties = new Dictionary<string, object> { ["custom_prop"] = "custom_value" };
        client.Capture("test-user", "custom-timestamp-with-props", customTimestamp, properties);
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "custom-timestamp-with-props",
                           "distinct_id": "test-user",
                           "properties": {
                             "custom_prop": "custom_value",
                             "timestamp": "2023-12-25T10:30:45\u002B00:00",
                             "distinct_id": "test-user",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true
                           },
                           "timestamp": "2023-12-25T10:30:45\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureWithTimestampAndGroupsUsesProvidedTimestamp()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var customTimestamp = new DateTimeOffset(2023, 12, 25, 10, 30, 45, TimeSpan.Zero);
        var groups = new GroupCollection { { "company", "acme-corp" } };
        client.Capture("test-user", "custom-timestamp-with-groups", customTimestamp, groups);
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "custom-timestamp-with-groups",
                           "distinct_id": "test-user",
                           "properties": {
                             "timestamp": "2023-12-25T10:30:45\u002B00:00",
                             "distinct_id": "test-user",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$groups": {
                               "company": "acme-corp"
                             },
                             "$is_server": true
                           },
                           "timestamp": "2023-12-25T10:30:45\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureWithTimestampAndFeatureFlagsUsesProvidedTimestamp()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"test-flag": true}}""");
        var client = container.Activate<PostHogClient>();

        var customTimestamp = new DateTimeOffset(2023, 12, 25, 10, 30, 45, TimeSpan.Zero);
        client.Capture("test-user", "custom-timestamp-with-flags", customTimestamp, sendFeatureFlags: true);
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "custom-timestamp-with-flags",
                           "distinct_id": "test-user",
                           "properties": {
                             "timestamp": "2023-12-25T10:30:45\u002B00:00",
                             "distinct_id": "test-user",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true,
                             "$feature/test-flag": true,
                             "$active_feature_flags": [
                               "test-flag"
                             ]
                           },
                           "timestamp": "2023-12-25T10:30:45\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureWithTimestampPropertiesAndGroupsUsesProvidedTimestamp()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var customTimestamp = new DateTimeOffset(2023, 12, 25, 10, 30, 45, TimeSpan.Zero);
        var properties = new Dictionary<string, object> { ["custom_prop"] = "custom_value" };
        var groups = new GroupCollection { { "company", "acme-corp" } };
        client.Capture("test-user", "custom-timestamp-full", customTimestamp, properties, groups);
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "custom-timestamp-full",
                           "distinct_id": "test-user",
                           "properties": {
                             "custom_prop": "custom_value",
                             "timestamp": "2023-12-25T10:30:45\u002B00:00",
                             "distinct_id": "test-user",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$groups": {
                               "company": "acme-corp"
                             },
                             "$is_server": true
                           },
                           "timestamp": "2023-12-25T10:30:45\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureWithAllParametersAndTimestampUsesProvidedTimestamp()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"test-flag": true}}""");
        var client = container.Activate<PostHogClient>();

        var customTimestamp = new DateTimeOffset(2023, 12, 25, 10, 30, 45, TimeSpan.Zero);
        var properties = new Dictionary<string, object> { ["custom_prop"] = "custom_value" };
        var groups = new GroupCollection { { "company", "acme-corp" } };
        client.Capture("test-user", "custom-timestamp-all-params", customTimestamp, properties, groups, sendFeatureFlags: true);
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "custom-timestamp-all-params",
                           "distinct_id": "test-user",
                           "properties": {
                             "custom_prop": "custom_value",
                             "timestamp": "2023-12-25T10:30:45\u002B00:00",
                             "distinct_id": "test-user",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$groups": {
                               "company": "acme-corp"
                             },
                             "$is_server": true,
                             "$feature/test-flag": true,
                             "$active_feature_flags": [
                               "test-flag"
                             ]
                           },
                           "timestamp": "2023-12-25T10:30:45\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureWithTimestampParameterOverridesTimestampInProperties()
    {
        var container = new TestContainer();
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var customTimestamp = new DateTimeOffset(2023, 12, 25, 10, 30, 45, TimeSpan.Zero);
        var existingTimestamp = new DateTimeOffset(2023, 11, 15, 14, 22, 33, TimeSpan.Zero);
        var properties = new Dictionary<string, object>
        {
            ["custom_prop"] = "custom_value",
            ["timestamp"] = existingTimestamp // This gets overridden by timestamp parameter
        };
        client.Capture("test-user", "timestamp-override", customTimestamp, properties);
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "timestamp-override",
                           "distinct_id": "test-user",
                           "properties": {
                             "custom_prop": "custom_value",
                             "timestamp": "2023-12-25T10:30:45\u002B00:00",
                             "distinct_id": "test-user",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true
                           },
                           "timestamp": "2023-12-25T10:30:45\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureWithSendFeatureFlagsTrueAndLocalEvaluationEnabledUsesLocallyEvaluatedFlags()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
                "flags": [
                    {
                        "id": 1,
                        "name": "Local Flag",
                        "key": "local-flag",
                        "active": true,
                        "rollout_percentage": 100,
                        "filters": {
                            "groups": [
                                {
                                    "properties": [],
                                    "rollout_percentage": 100
                                }
                            ]
                        }
                    },
                    {
                        "id": 2,
                        "name": "Another Local Flag",
                        "key": "another-local-flag",
                        "active": true,
                        "rollout_percentage": 100,
                        "filters": {
                            "groups": [
                                {
                                    "properties": [],
                                    "rollout_percentage": 100
                                }
                            ]
                        }
                    }
                ]
            }
            """
        );

        var batchHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        // Preload local flags to ensure they are available
        await client.GetAllFeatureFlagsAsync("preload-user", options: null, CancellationToken.None);
        client.Capture("test-distinct-id", "test-event", sendFeatureFlags: true);
        await client.FlushAsync();

        var received = batchHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "test-event",
                           "distinct_id": "test-distinct-id",
                           "properties": {
                             "distinct_id": "test-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true,
                             "$feature/local-flag": true,
                             "$feature/another-local-flag": true,
                             "$active_feature_flags": [
                               "local-flag",
                               "another-local-flag"
                             ]
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureWithSendFeatureFlagsFalseDoesNotAddFeatureFlagsEvenWhenLocalEvaluationEnabled()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
                "flags": [
                    {
                        "id": 1,
                        "name": "Local Flag",
                        "key": "local-flag",
                        "active": true,
                        "rollout_percentage": 100,
                        "filters": {
                            "groups": [
                                {
                                    "properties": [],
                                    "rollout_percentage": 100
                                }
                            ]
                        }
                    }
                ]
            }
            """
        );

        var batchHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        // Preload local flags to ensure they are available
        await client.GetAllFeatureFlagsAsync("preload-user", options: null, CancellationToken.None);

        client.Capture("test-distinct-id", "test-event", sendFeatureFlags: false);
        await client.FlushAsync();

        var received = batchHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "test-event",
                           "distinct_id": "test-distinct-id",
                           "properties": {
                             "distinct_id": "test-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }

    [Fact]
    public async Task CaptureDefaultsToNotSendingFeatureFlagsEvenWhenLocalEvaluationEnabled()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeTimeProvider.SetUtcNow(new DateTimeOffset(2024, 1, 21, 19, 08, 23, TimeSpan.Zero));
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
                "flags": [
                    {
                        "id": 1,
                        "name": "Local Flag",
                        "key": "local-flag",
                        "active": true,
                        "rollout_percentage": 100,
                        "filters": {
                            "groups": [
                                {
                                    "properties": [],
                                    "rollout_percentage": 100
                                }
                            ]
                        }
                    }
                ]
            }
            """
        );

        var batchHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        // Preload local flags to ensure they are available
        await client.GetAllFeatureFlagsAsync("preload-user", options: null, CancellationToken.None);

        // Capture event WITHOUT specifying sendFeatureFlags (should default to false)
        client.Capture("test-distinct-id", "test-event");
        await client.FlushAsync();

        var received = batchHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                     {
                       "api_key": "fake-project-token",
                       "historical_migration": false,
                       "batch": [
                         {
                           "uuid": "00000000-0000-0000-0000-000000000000",
                           "event": "test-event",
                           "distinct_id": "test-distinct-id",
                           "properties": {
                             "distinct_id": "test-distinct-id",
                             "$lib": "posthog-dotnet",
                             "$lib_version": "{{VersionConstants.Version}}",
                             "$geoip_disable": true,
                             "$is_server": true
                           },
                           "timestamp": "2024-01-21T19:08:23\u002B00:00"
                         }
                       ]
                     }
                     """, received);
    }
}

public class TheCaptureExceptionMethod
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task CapturesActiveTraceContext(bool sampled, bool overrideTraceId, bool overrideSpanId)
    {
        var (_, requestHandler, client) = CreateClient();
        const string traceId = "00000000000000000000000000000abc";
        using var activity = new Activity("capture-exception")
            .SetIdFormat(ActivityIdFormat.W3C)
            .SetParentId(ActivityTraceId.CreateFromString(traceId.AsSpan()),
                ActivitySpanId.CreateFromString("0000000000000002".AsSpan()))
            .Start();
        activity.ActivityTraceFlags = sampled ? ActivityTraceFlags.Recorded : ActivityTraceFlags.None;
        var properties = new Dictionary<string, object>();
        if (overrideTraceId)
        {
            properties["$trace_id"] = "caller-trace";
        }
        if (overrideSpanId)
        {
            properties["$span_id"] = "caller-span";
        }

        Assert.True(client.CaptureException(new InvalidOperationException("boom"), "some-distinct-id", properties));
        activity.Stop();
        await client.FlushAsync();

        var (_, batchItem, capturedProperties) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        Assert.Equal("$exception", batchItem.GetProperty("event").GetString());
        Assert.Equal(overrideTraceId ? "caller-trace" : traceId, capturedProperties.GetProperty("$trace_id").GetString());
        Assert.Equal(overrideSpanId ? "caller-span" : activity.SpanId.ToHexString(), capturedProperties.GetProperty("$span_id").GetString());
        Assert.Matches("^[0-9a-f]{16}$", activity.SpanId.ToHexString());
        Assert.Equal(overrideTraceId, properties.ContainsKey("$trace_id"));
        Assert.Equal(overrideSpanId, properties.ContainsKey("$span_id"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CapturesWithoutValidTraceContext(bool hierarchical, bool callerProperties)
    {
        var (_, requestHandler, client) = CreateClient();
        var previousActivity = Activity.Current;
        using var activity = hierarchical
            ? new Activity("hierarchical").SetIdFormat(ActivityIdFormat.Hierarchical).Start()
            : null;
        var properties = callerProperties
            ? new Dictionary<string, object> { ["$trace_id"] = "caller-trace", ["$span_id"] = "caller-span" }
            : null;
        try
        {
            Activity.Current = activity;
            Assert.Same(activity, Activity.Current);
            Assert.True(client.CaptureException(new InvalidOperationException("boom"), "some-distinct-id", properties));
        }
        finally
        {
            Activity.Current = previousActivity;
        }
        await client.FlushAsync();

        var (_, batchItem, capturedProperties) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        Assert.Equal("$exception", batchItem.GetProperty("event").GetString());
        Assert.Equal(callerProperties, capturedProperties.TryGetProperty("$trace_id", out var traceId));
        Assert.Equal(callerProperties, capturedProperties.TryGetProperty("$span_id", out var spanId));
        if (callerProperties)
        {
            Assert.Equal("caller-trace", traceId.GetString());
            Assert.Equal("caller-span", spanId.GetString());
        }
    }

    [Fact]
    public async Task KeepsTraceContextIsolatedAcrossAsyncCaptures()
    {
        var (_, requestHandler, client) = CreateClient();
        var previousActivity = Activity.Current;
        var traceIds = new[] { "00000000000000000000000000000abc", "00000000000000000000000000000def" };

        await Task.WhenAll(traceIds.Select(CaptureInActivityAsync));
        Assert.Same(previousActivity, Activity.Current);
        await client.FlushAsync();

        using var document = JsonDocument.Parse(requestHandler.GetReceivedRequestBody(indented: false));
        var events = document.RootElement.GetProperty("batch").EnumerateArray().ToList();
        Assert.Equal(traceIds.Length, events.Count);
        foreach (var capturedEvent in events)
        {
            var properties = capturedEvent.GetProperty("properties");
            Assert.Equal(capturedEvent.GetProperty("distinct_id").GetString(), properties.GetProperty("$trace_id").GetString());
        }

        async Task CaptureInActivityAsync(string traceId)
        {
            using var activity = new Activity("async-capture")
                .SetIdFormat(ActivityIdFormat.W3C)
                .SetParentId(ActivityTraceId.CreateFromString(traceId.AsSpan()),
                    ActivitySpanId.CreateFromString("0000000000000002".AsSpan()))
                .Start();
            await Task.Yield();
            Assert.True(client.CaptureException(new InvalidOperationException("boom"), traceId));
        }
    }

    [Fact]
    public async Task DoesNotMutateProvidedProperties()
    {
        var (_, requestHandler, client) = CreateClient();
        var properties = new Dictionary<string, object> { ["source"] = "test" };

        Assert.True(client.CaptureException(
            new InvalidOperationException("boom"),
            "some-distinct-id",
            properties,
            groups: null,
            flags: null,
            timestamp: DateTimeOffset.UtcNow));
        Assert.Equal(new Dictionary<string, object> { ["source"] = "test" }, properties);

        await client.FlushAsync();
        var (_, _, capturedProperties) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        Assert.Equal("test", capturedProperties.GetProperty("source").GetString());
        Assert.Equal("System.InvalidOperationException", capturedProperties.GetProperty("$exception_type").GetString());
    }

    [Fact]
    public async Task CaptureExceptionWithCustomTimestampConvertsItToUtc()
    {
        var (_, requestHandler, client) = CreateClient();
        var customTimestamp = new DateTimeOffset(2023, 12, 25, 10, 30, 45, TimeSpan.FromHours(-7));

        client.CaptureException(
            new InvalidOperationException("boom"),
            "some-distinct-id",
            properties: null,
            groups: null,
            flags: null,
            timestamp: customTimestamp);
        await client.FlushAsync();

        var (_, batchItem, properties) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        Assert.Equal("2023-12-25T17:30:45+00:00", batchItem.GetProperty("timestamp").GetString());
        Assert.Equal("2023-12-25T17:30:45+00:00", properties.GetProperty("timestamp").GetString());
    }

    [Fact]
    public async Task CaptureExceptionWithDivideByZeroException() // based on PostHog/posthog-python test_exception_capture
    {
        var (container, requestHandler, client) = CreateClient();

        try
        {
            // Deliberately cause a divide by zero exception
            var zero = 0;
            var result = 1 / zero;
        }
        catch (DivideByZeroException ex)
        {
            client.CaptureException(ex, "some-distinct-id");
            await client.FlushAsync();

            var received = requestHandler.GetReceivedRequestBody(indented: true);
            var (_, batchItem, props) = ParseSingleEvent(received);

            Assert.Equal("$exception", batchItem.GetProperty("event").GetString());
            Assert.Equal("System.DivideByZeroException", props.GetProperty("$exception_type").GetString());
            Assert.Contains("divide by zero", props.GetProperty("$exception_message").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("posthog-dotnet", props.GetProperty("$lib").GetString());
            Assert.True(props.GetProperty("$is_server").GetBoolean());
            Assert.Equal(VersionConstants.Version, props.GetProperty("$lib_version").GetString());

            var firstException = GetFirstException(props);
            Assert.Equal("System.DivideByZeroException", firstException.GetProperty("type").GetString());
            Assert.Contains("divide by zero", firstException.GetProperty("value").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("generic", firstException.GetProperty("mechanism").GetProperty("type").GetString());
            Assert.True(firstException.GetProperty("mechanism").GetProperty("handled").GetBoolean());

            var stacktrace = firstException.GetProperty("stacktrace");
            Assert.Equal("raw", stacktrace.GetProperty("type").GetString());

            var frames = GetStackFrames(firstException);
            Assert.NotEmpty(frames);

            // Source file paths and context lines may be absent in Release builds
            // due to JIT optimizations stripping debug info from async state machines.
            var hasSourceInfo = frames.Any(f =>
                f.TryGetProperty("filename", out var fn) &&
                !string.IsNullOrEmpty(fn.GetString()));
            if (hasSourceInfo)
            {
                Assert.Contains(frames, f =>
                    f.TryGetProperty("filename", out var fn) &&
                    fn.GetString()!.EndsWith(".cs", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(frames, f =>
                    f.TryGetProperty("context_line", out var cl) &&
                    cl.GetString()!.Contains("var result = 1 / zero;", StringComparison.OrdinalIgnoreCase));
            }

            Assert.Equal("2024-01-21T19:08:23+00:00", batchItem.GetProperty("timestamp").GetString());
        }
    }

    [Fact]
    public async Task CaptureExceptionUsesLogicalAsyncMethodName()
    {
        var (_, requestHandler, client) = CreateClient();
        var exception = await CreateExceptionAfterAwaitAsync();

        client.CaptureException(exception, "some-distinct-id");
        await client.FlushAsync();

        var (_, _, properties) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        var frames = GetStackFrames(GetFirstException(properties));

        Assert.Contains(frames, frame =>
            frame.GetProperty("function").GetString() == nameof(CreateExceptionAfterAwaitAsync) &&
            frame.GetProperty("module").GetString() == typeof(TheCaptureExceptionMethod).FullName);
        Assert.DoesNotContain(frames, frame => frame.GetProperty("function").GetString() == "MoveNext");
    }

    [Fact]
    public async Task CaptureExceptionUsesLogicalAsyncIteratorMethodName()
    {
        var (_, requestHandler, client) = CreateClient();
        var exception = await CreateExceptionFromAsyncIteratorAsync();

        client.CaptureException(exception, "some-distinct-id");
        await client.FlushAsync();

        var (_, _, properties) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        var frames = GetStackFrames(GetFirstException(properties));

        Assert.Contains(frames, frame =>
            frame.GetProperty("function").GetString() == nameof(ThrowFromAsyncIteratorAfterAwait) &&
            frame.GetProperty("module").GetString() == typeof(TheCaptureExceptionMethod).FullName);
        Assert.DoesNotContain(frames, frame => frame.GetProperty("function").GetString() == "MoveNext");
    }

#if NET8_0_OR_GREATER
    [Fact]
    public async Task CaptureExceptionOmitsStackTraceHiddenFrames()
    {
        var (_, requestHandler, client) = CreateClient();
        var exception = CreateExceptionThroughHiddenMethod();
        Assert.Contains(new System.Diagnostics.StackTrace(exception, true).GetFrames(),
            frame => frame.GetMethod()?.Name == nameof(ThrowFromHiddenMethod));

        client.CaptureException(exception, "some-distinct-id");
        await client.FlushAsync();

        var (_, _, properties) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        var frames = GetStackFrames(GetFirstException(properties));

        Assert.Contains(frames, frame =>
            frame.GetProperty("function").GetString() == nameof(CreateExceptionThroughHiddenMethod));
        Assert.DoesNotContain(frames, frame =>
            frame.GetProperty("function").GetString() == nameof(ThrowFromHiddenMethod));
    }
#endif

    [Fact]
    public async Task CaptureExceptionThrownThroughReflectionInvoke()
    {
        var (_, requestHandler, client) = CreateClient();
        var method = typeof(TheCaptureExceptionMethod).GetMethod(
            nameof(ThrowFromReflectionInvokedMethod), BindingFlags.NonPublic | BindingFlags.Static)!;
        Exception? exception = null;
        // The runtime switches from the interpreted invoke path to an emitted invoke stub after the
        // first call, and the stub frame's method doesn't implement GetCustomAttributesData.
        for (var i = 0; i < 3; i++)
        {
            try
            {
                method.Invoke(null, null);
            }
            catch (TargetInvocationException e)
            {
                exception = e.InnerException;
            }
        }
#if NET8_0_OR_GREATER
        Assert.Contains(new System.Diagnostics.StackTrace(exception!, true).GetFrames(),
            frame => frame.GetMethod()?.Name.StartsWith("InvokeStub_", StringComparison.Ordinal) == true);
#endif

        Assert.True(client.CaptureException(exception!, "some-distinct-id"));
        await client.FlushAsync();

        var (_, _, properties) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        var frames = GetStackFrames(GetFirstException(properties));
        Assert.Contains(frames, frame =>
            frame.GetProperty("function").GetString() == nameof(ThrowFromReflectionInvokedMethod));
    }

    [Fact]
    public async Task CaptureExceptionWithAggregateException()
    {
        var (container, requestHandler, client) = CreateClient();

        try
        {
            var exceptions = new List<Exception>();

            try
            {
                var zero = 0;
                var result = 1 / zero;
            }
            catch (DivideByZeroException ex)
            {
                exceptions.Add(ex);
            }

            try
            {
                var list = new List<int> { 1, 2, 3 };
                var invalid = list[5];
            }
            catch (ArgumentOutOfRangeException ex)
            {
                exceptions.Add(ex);
            }

            throw new AggregateException("Multiple errors occurred", exceptions);
        }
        catch (AggregateException ex)
        {
            client.CaptureException(ex, "some-distinct-id");
            await client.FlushAsync();

            var received = requestHandler.GetReceivedRequestBody(indented: true);
            var (_, batchItem, props) = ParseSingleEvent(received);

            Assert.Equal("$exception", batchItem.GetProperty("event").GetString());
            Assert.Equal("System.AggregateException", props.GetProperty("$exception_type").GetString());
            Assert.Contains("multiple errors occurred", props.GetProperty("$exception_message").GetString(),
                StringComparison.OrdinalIgnoreCase);

            var exceptionsList = GetExceptionList(props);
            Assert.Equal(3, exceptionsList.Count);
            Assert.Equal("System.AggregateException", exceptionsList[0].GetProperty("type").GetString());

            var divideByZeroException = GetExceptionOfType(props, "System.DivideByZeroException");
            Assert.Contains("divide by zero", divideByZeroException.GetProperty("value").GetString(),
                StringComparison.OrdinalIgnoreCase);

            var argumentOutOfRangeException = GetExceptionOfType(props, "System.ArgumentOutOfRangeException");
            Assert.Contains("index was out of range", argumentOutOfRangeException.GetProperty("value").GetString(),
                StringComparison.OrdinalIgnoreCase);

            var frames = GetStackFrames(argumentOutOfRangeException);

            // Should have a frame with no filename because it's from a system library
            Assert.Contains(frames, f =>
                f.TryGetProperty("filename", out var fn) &&
                string.IsNullOrEmpty(fn.GetString()));

            var hasSourceInfo = frames.Any(f =>
                f.TryGetProperty("filename", out var fn) &&
                !string.IsNullOrEmpty(fn.GetString()));
            if (hasSourceInfo)
            {
                Assert.Contains(frames, f =>
                    f.TryGetProperty("context_line", out var cl) &&
                    cl.GetString()!.Contains("var invalid = list[5];", StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public async Task CaptureExceptionWithInnerExceptions()
    {
        var (container, requestHandler, client) = CreateClient();

        try
        {
            try
            {
                var zero = 0;
                var result = 1 / zero;
            }
            catch (DivideByZeroException ex)
            {
                throw new InvalidOperationException("Higher level exception", ex);
            }
        }
        catch (InvalidOperationException ex)
        {
            client.CaptureException(ex, "some-distinct-id");
            await client.FlushAsync();

            var received = requestHandler.GetReceivedRequestBody(indented: true);
            var (_, batchItem, props) = ParseSingleEvent(received);

            Assert.Equal("$exception", batchItem.GetProperty("event").GetString());
            Assert.Equal("System.InvalidOperationException", props.GetProperty("$exception_type").GetString());
            Assert.Contains("higher level exception", props.GetProperty("$exception_message").GetString(),
                StringComparison.OrdinalIgnoreCase);

            var exceptionsList = GetExceptionList(props);
            Assert.Equal(2, exceptionsList.Count);
            Assert.Equal("System.InvalidOperationException", exceptionsList[0].GetProperty("type").GetString());
            Assert.Contains("higher level exception", exceptionsList[0].GetProperty("value").GetString(),
                StringComparison.OrdinalIgnoreCase);

            var divideByZeroException = GetExceptionOfType(props, "System.DivideByZeroException");
            Assert.Contains("divide by zero", divideByZeroException.GetProperty("value").GetString(),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CaptureExceptionLinksEachInnerExceptionToTheExceptionItCaused()
    {
        var (_, requestHandler, client) = CreateClient();
        var exception = new InvalidOperationException(
            "outer",
            new InvalidOperationException("middle", new ArgumentException("inner")));

        client.CaptureException(exception, "some-distinct-id");
        await client.FlushAsync();

        var (_, _, props) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        Assert.Equal(
            [
                ("outer", 0, null, null),
                ("middle", 1, 0, "cause"),
                ("inner", 2, 1, "cause"),
            ],
            GetExceptionLinks(props));
    }

    [Fact]
    public async Task CaptureExceptionLinksAggregateMembersToTheAggregate()
    {
        var (_, requestHandler, client) = CreateClient();
        // The first member has a cause of its own, so the second member follows an entry that is not its parent.
        var aggregate = new AggregateException(
            new InvalidOperationException("first", new ArgumentException("cause of first")),
            new NotSupportedException("second"));

        client.CaptureException(aggregate, "some-distinct-id");
        await client.FlushAsync();

        var (_, _, props) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
        Assert.Equal(
            [
                (aggregate.Message, 0, null, null),
                ("first", 1, 0, "member"),
                ("cause of first", 2, 1, "cause"),
                ("second", 3, 0, "member"),
            ],
            GetExceptionLinks(props));
    }

    [Fact]
    public async Task CaptureExceptionWhenNoStackTrace()
    {
        var (container, requestHandler, client) = CreateClient();

#pragma warning disable CA2201 // Do not raise reserved exception types
        var ex = new Exception("Test exception without stack trace");
#pragma warning restore CA2201
        client.CaptureException(ex, "some-distinct-id");
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        var (_, batchItem, props) = ParseSingleEvent(received);

        Assert.Equal("$exception", batchItem.GetProperty("event").GetString());
        Assert.Equal("System.Exception", props.GetProperty("$exception_type").GetString());
        Assert.Contains("test exception without stack trace", props.GetProperty("$exception_message").GetString(),
            StringComparison.OrdinalIgnoreCase);

        var exceptionsList = GetExceptionList(props);
        Assert.Single(exceptionsList);
        Assert.Equal("System.Exception", exceptionsList[0].GetProperty("type").GetString());
        Assert.Equal("[]", exceptionsList[0].GetProperty("stacktrace").GetProperty("frames").ToString());
    }

    [Fact]
    public async Task CaptureExceptionCauseIOFailureEmptyContext()
    {
        var (container, requestHandler, client) = CreateClient();
        var compiledThrower = await CreateDivideByZeroExceptionWithTempSourceFileAsync();

        try
        {
            client.CaptureException(compiledThrower.Exception, "some-distinct-id");
            await client.FlushAsync();
            var (_, _, readableProperties) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: false));
            var readableFrame = Assert.Single(GetStackFrames(GetFirstException(readableProperties)),
                frame => frame.GetProperty("abs_path").GetString() == compiledThrower.SourcePath);
            Assert.Equal("var _ = 1 / zero;", readableFrame.GetProperty("context_line").GetString()!.Trim());
            requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();

            // Lock the source file exclusively so File.ReadAllLines(sourcePath) will throw IOException
            // and as result frames will not contain source code context. Use a temp file so parallel
            // target-framework test runs do not contend over this test source file.
            await using var lockHandle = new FileStream(
                compiledThrower.SourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None);
            Assert.Throws<IOException>(() => File.ReadAllLines(compiledThrower.SourcePath));

            client.CaptureException(compiledThrower.Exception, "some-distinct-id");
            await client.FlushAsync();

            var (_, batchItem, props) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: true));
            var divideByZeroException = GetExceptionOfType(props, "System.DivideByZeroException");
            var frames = GetStackFrames(divideByZeroException);

            Assert.True(File.Exists(compiledThrower.SourcePath));
            Assert.Equal("$exception", batchItem.GetProperty("event").GetString());

            var sourceFrame = Assert.Single(frames, f =>
                f.TryGetProperty("abs_path", out var absPath) &&
                string.Equals(absPath.GetString(), compiledThrower.SourcePath, StringComparison.Ordinal));

            Assert.Equal("Boom", sourceFrame.GetProperty("function").GetString());
            AssertContextEmpty(sourceFrame);
        }
        finally
        {
            compiledThrower.LoadContext.Unload();
            File.Delete(compiledThrower.SourcePath);
        }
    }

    private static async Task<(string SourcePath, DivideByZeroException Exception, AssemblyLoadContext LoadContext)>
        CreateDivideByZeroExceptionWithTempSourceFileAsync()
    {
        var sourcePath = Path.Combine(Path.GetTempPath(), $"PostHogClientTests-{Guid.NewGuid():N}.cs");
        var code =
            """
            using System;
            public static class Thrower
            {
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                public static void Boom()
                {
                    int zero = 0;
                    var _ = 1 / zero;
                }
            }
            """;

        await File.WriteAllTextAsync(sourcePath, code, Encoding.UTF8);

        var shouldDeleteSource = true;
        try
        {
            var parse = CSharpParseOptions.Default;
            var tree = CSharpSyntaxTree.ParseText(SourceText.From(code, Encoding.UTF8), parse, path: sourcePath);
            var trustedPlatformAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);

            var refs = trustedPlatformAssemblies
                .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Select(g => MetadataReference.CreateFromFile(g.First()));

            var comp = CSharpCompilation.Create(
                $"ThrowerAsm{Guid.NewGuid():N}",
                [tree],
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));

            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var emit = comp.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));

            pe.Position = 0;
            pdb.Position = 0;

            var assemblyLoadContext = new AssemblyLoadContext($"ThrowerCtx{Guid.NewGuid():N}", isCollectible: true);
            var assembly = assemblyLoadContext.LoadFromStream(pe, pdb);
            var boom = assembly.GetType("Thrower")!.GetMethod("Boom", BindingFlags.Public | BindingFlags.Static)!;

            try
            {
                boom.Invoke(null, null);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is DivideByZeroException ex)
            {
                Assert.Contains(new System.Diagnostics.StackTrace(ex, true).GetFrames(),
                    frame => frame?.GetFileName() == sourcePath && frame.GetFileLineNumber() > 0);
                shouldDeleteSource = false;
                return (sourcePath, ex, assemblyLoadContext);
            }

            throw new InvalidOperationException("Expected Thrower.Boom to throw a DivideByZeroException.");
        }
        finally
        {
            if (shouldDeleteSource)
            {
                File.Delete(sourcePath);
            }
        }
    }

    private static async Task<InvalidOperationException> CreateExceptionAfterAwaitAsync()
    {
        try
        {
            await Task.Yield();
            throw new InvalidOperationException("Async exception");
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    private static async Task<InvalidOperationException> CreateExceptionFromAsyncIteratorAsync()
    {
        try
        {
            await foreach (var _ in ThrowFromAsyncIteratorAfterAwait())
            {
            }

            throw new InvalidOperationException("Unreachable");
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    private static async IAsyncEnumerable<int> ThrowFromAsyncIteratorAfterAwait()
    {
        await Task.Yield();
        if (DateTime.UtcNow.Year == 1)
        {
            yield return 0;
        }

        throw new InvalidOperationException("Async iterator exception");
    }

#if NET8_0_OR_GREATER
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static InvalidOperationException CreateExceptionThroughHiddenMethod()
    {
        try
        {
            ThrowFromHiddenMethod();
            throw new InvalidOperationException("Unreachable");
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    [System.Diagnostics.StackTraceHidden]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ThrowFromHiddenMethod()
        => throw new InvalidOperationException("Hidden exception");
#endif

    // This test is pretty expensive because it dynamically compiles and loads an assembly.
    // Consider alternatives.
    [Fact]
    public async Task CaptureExceptionWithInvalidFilePathInStackFrame()
    {
        var (_, requestHandler, client) = CreateClient();
        var compiledThrower = await CreateDivideByZeroExceptionWithTempSourceFileAsync();
        try
        {
            File.Delete(compiledThrower.SourcePath);
            Assert.False(File.Exists(compiledThrower.SourcePath));

            client.CaptureException(compiledThrower.Exception, "some-distinct-id");
            await client.FlushAsync();

            var (_, batchItem, props) = ParseSingleEvent(requestHandler.GetReceivedRequestBody(indented: true));
            var divideByZeroException = GetExceptionOfType(props, "System.DivideByZeroException");
            var frames = GetStackFrames(divideByZeroException);
            var sourceFrame = Assert.Single(frames, f =>
                f.TryGetProperty("abs_path", out var absPath) &&
                string.Equals(absPath.GetString(), compiledThrower.SourcePath, StringComparison.Ordinal));

            Assert.Equal("$exception", batchItem.GetProperty("event").GetString());
            Assert.Equal(Path.GetFileName(compiledThrower.SourcePath), sourceFrame.GetProperty("filename").GetString());
            AssertContextEmpty(sourceFrame);
        }
        finally
        {
            compiledThrower.LoadContext.Unload();
            File.Delete(compiledThrower.SourcePath);
        }
    }

    [Fact]
    public async Task CaptureExceptionWithDeepNesting()
    {
        var (container, requestHandler, client) = CreateClient();

        Exception CreateNestedException(int level)
        {
            if (level <= 1)
            {
                return new InvalidOperationException($"Innermost exception at level {level}");
            }
            try
            {
                throw CreateNestedException(level - 1);
            }
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex)
#pragma warning restore CA1031
            {
                return new InvalidOperationException($"Nested exception at level {level}", ex);
            }
        }

        var deepException = CreateNestedException(15);
        client.CaptureException(deepException, "some-distinct-id");
        await client.FlushAsync();
        var received = requestHandler.GetReceivedRequestBody(indented: true);
        var (_, _, props) = ParseSingleEvent(received);
        var exceptionsList = GetExceptionList(props);

        Assert.Equal(15, deepException.ToString().Split([" ---> "], StringSplitOptions.None).Length);
        // Check that we capture up to configured max depth + one top level exception
        Assert.Equal(5, exceptionsList.Count);
    }

    [Fact]
    public async Task CaptureExceptionWithCircularInnerReference()
    {
        var (_, requestHandler, client) = CreateClient();

        var ex1 = new InvalidOperationException("ex1");
        var ex2 = new InvalidOperationException("ex2", ex1);

        var fld = typeof(Exception).GetField("_innerException", BindingFlags.NonPublic | BindingFlags.Instance)
               ?? typeof(Exception).GetField("m_innerException", BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotNull(fld);
        fld.SetValue(ex1, ex2);
        Assert.Same(ex1, ex2.InnerException);
        Assert.Same(ex2, ex1.InnerException);

        client.CaptureException(ex1, "some-distinct-id");
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        var (_, _, props) = ParseSingleEvent(received);
        var exceptionsList = GetExceptionList(props);

        Assert.Equal(["ex1", "ex2"], exceptionsList.Select(item => item.GetProperty("value").GetString()));
    }

    [Fact]
    public async Task CaptureExceptionWithLargeAggregateException()
    {
        var (container, requestHandler, client) = CreateClient();
        var innerExceptions = new List<Exception>();

        for (int i = 0; i < 150; i++)
        {
            innerExceptions.Add(new InvalidOperationException($"Inner exception {i + 1}"));
        }

        var aggEx = new AggregateException("Aggregate with many inner exceptions", innerExceptions);
        client.CaptureException(aggEx, "some-distinct-id");
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        var (_, _, props) = ParseSingleEvent(received);
        var exceptionsList = GetExceptionList(props);

        // Check that we capture up to configured max exceptions + one top level exception
        Assert.Equal(51, exceptionsList.Count);
    }

    [Fact]
    public async Task CaptureExceptionWithLargeStackTrace()
    {
        Exception CreateDeepStack(int depth)
        {
            try
            {
                Frame(depth);
                throw new InvalidOperationException("Unreachable");
            }
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex)
#pragma warning restore CA1031
            {
                return ex;
            }

            static void Frame(int n)
            {
                if (n == 0)
                {
                    ThrowLeaf();
                }
                else
                {
                    Frame(n - 1);
                }
            }

            static void ThrowLeaf() =>
                throw new InvalidOperationException("Deep stack reached");
        }

        var (container, requestHandler, client) = CreateClient();

        var deepException = CreateDeepStack(300);
        client.CaptureException(deepException, "some-distinct-id");
        await client.FlushAsync();

        var received = requestHandler.GetReceivedRequestBody(indented: true);
        var (_, _, props) = ParseSingleEvent(received);
        var firstException = GetFirstException(props);
        var frames = GetStackFrames(firstException);

        // Check that we capture up to configured max stack frames
        Assert.Equal(50, frames.Count);
    }

    private static (TestContainer container, FakeHttpMessageHandler.RequestHandler requestHandler, PostHogClient client)
        CreateClient(DateTimeOffset? now = null)
    {
        var container = new TestContainer();

        if (now is DateTimeOffset dt)
        {
            container.FakeTimeProvider.SetUtcNow(dt);
        }

        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        return (container, requestHandler, client);
    }

    private static (JsonElement root, JsonElement batchItem, JsonElement props)
        ParseSingleEvent(string jsonString)
    {
        var doc = JsonDocument.Parse(jsonString);
        var root = doc.RootElement;
        var batchItem = root.GetProperty("batch").EnumerateArray().Single();
        var props = batchItem.GetProperty("properties");

        return (root, batchItem, props);
    }

    private static List<JsonElement> GetExceptionList(JsonElement props)
        => [.. props.GetProperty("$exception_list").EnumerateArray()];

    private static JsonElement GetFirstException(JsonElement props)
        => GetExceptionList(props).First();

    private static JsonElement GetExceptionOfType(JsonElement props, string type)
        => GetExceptionList(props).First(e => e.GetProperty("type").GetString() == type);

    private static List<(string? Value, int? Id, int? ParentId, string? Source)> GetExceptionLinks(JsonElement props)
        => [.. GetExceptionList(props).Select(e =>
        {
            var mechanism = e.GetProperty("mechanism");
            return (
                e.GetProperty("value").GetString(),
                mechanism.TryGetProperty("exception_id", out var id) ? id.GetInt32() : (int?)null,
                mechanism.TryGetProperty("parent_id", out var parentId) ? parentId.GetInt32() : (int?)null,
                mechanism.TryGetProperty("source", out var source) ? source.GetString() : null);
        })];

    private static List<JsonElement> GetStackFrames(JsonElement exceptionObj)
        => [.. exceptionObj.GetProperty("stacktrace").GetProperty("frames").EnumerateArray()];

    private static void AssertContextEmpty(JsonElement frame)
    {
        Assert.Equal("[]", frame.GetProperty("pre_context").ToString());
        Assert.Equal("", frame.GetProperty("context_line").GetString());
        Assert.Equal("[]", frame.GetProperty("post_context").ToString());
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ThrowFromReflectionInvokedMethod() => throw new InvalidOperationException("boom");
}

public class TheNoOpPostHogClient
{
    [Fact]
    public async Task RefactoredApiMethodsReturnNoOpResults()
    {
        var client = NoOpPostHogClient.Instance;

        var aliasResult = await client.AliasAsync("previous-id", "new-id", CancellationToken.None);
        var identifyResult = await client.IdentifyAsync("distinct-id", null, null, CancellationToken.None);
        var groupResult = await client.GroupIdentifyAsync("organization", "id:5", null, CancellationToken.None);
        var groupWithDistinctIdResult = await client.GroupIdentifyAsync("distinct-id", "organization", "id:5", null, CancellationToken.None);

        Assert.Equal(0, aliasResult.Status);
        Assert.Equal(0, identifyResult.Status);
        Assert.Equal(0, groupResult.Status);
        Assert.Equal(0, groupWithDistinctIdResult.Status);
    }

    [Fact]
    public void RefactoredCaptureMethodsReturnFalseWithoutThrowing()
    {
        var client = NoOpPostHogClient.Instance;

        var capturedWithBooleanFlags = client.Capture(
            "distinct-id",
            "event-name",
            properties: null,
            groups: null,
            sendFeatureFlags: true);
        var capturedWithSnapshot = client.Capture(
            "distinct-id",
            "event-name",
            properties: null,
            groups: null,
            flags: null);
        var capturedExceptionWithBooleanFlags = client.CaptureException(
            null!,
            "distinct-id",
            properties: null,
            groups: null,
            sendFeatureFlags: true);
        var capturedExceptionWithSnapshot = client.CaptureException(
            null!,
            "distinct-id",
            properties: null,
            groups: null,
            flags: null);

        Assert.False(capturedWithBooleanFlags);
        Assert.False(capturedWithSnapshot);
        Assert.False(capturedExceptionWithBooleanFlags);
        Assert.False(capturedExceptionWithSnapshot);
    }
}

public class TheDisabledClient
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\t ")]
    // NullIfEmpty uses string.Trim(), so char.IsWhiteSpace characters like NBSP are treated as missing.
    // ZWSP (U+200B) is intentionally treated as a real token because it is not whitespace for string.Trim().
    [InlineData("\u00A0")]
    public async Task NoOpsWhenProjectTokenIsMissingEmptyOrWhitespace(string? projectToken)
    {
        var container = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options =>
            {
                options.ProjectToken = projectToken;
                options.SecretKey = "fake-personal-api-key";
            });
        });
        var captureHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var batchHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"flag-key": true}}""");
        var localEvaluationHandler = container.FakeHttpMessageHandler.AddLocalEvaluationResponse("""{"flags": []}""");
        var client = container.Activate<PostHogClient>();

        var aliasResult = await client.AliasAsync("previous-id", "new-id", CancellationToken.None);
        var identifyResult = await client.IdentifyAsync("distinct-id");
        var groupResult = await client.GroupIdentifyAsync("organization", "id:5", null, CancellationToken.None);
        var groupWithDistinctIdResult = await client.GroupIdentifyAsync("distinct-id", "organization", "id:5", null, CancellationToken.None);
        var captured = client.Capture("distinct-id", "some-event");
        var capturedException = client.CaptureException(new InvalidOperationException("boom"), "distinct-id");
        await client.FlushAsync();
#pragma warning disable CS0618
        var isFeatureEnabled = await client.IsFeatureEnabledAsync("flag-key", "distinct-id");
        var featureFlag = await client.GetFeatureFlagAsync("flag-key", "distinct-id", null, CancellationToken.None);
#pragma warning restore CS0618
        var remoteConfigPayload = await client.GetRemoteConfigPayloadAsync("config-key", CancellationToken.None);
        var flagEvaluations = await client.EvaluateFlagsAsync("distinct-id", null, CancellationToken.None);
        var allFlags = await client.GetAllFeatureFlagsAsync("distinct-id", null, CancellationToken.None);
        await client.LoadFeatureFlagsAsync();

        Assert.Equal(0, aliasResult.Status);
        Assert.Equal(0, identifyResult.Status);
        Assert.Equal(0, groupResult.Status);
        Assert.Equal(0, groupWithDistinctIdResult.Status);
        Assert.False(captured);
        Assert.False(capturedException);
        Assert.False(isFeatureEnabled);
        Assert.Null(featureFlag);
        Assert.Null(remoteConfigPayload);
        Assert.Empty(flagEvaluations.Keys);
        Assert.Empty(allFlags);
        Assert.Empty(captureHandler.ReceivedRequests);
        Assert.Empty(batchHandler.ReceivedRequests);
        Assert.Empty(flagsHandler.ReceivedRequests);
        Assert.Empty(localEvaluationHandler.ReceivedRequests);
        AssertDisabledLog(container, nameof(PostHogClient.AliasAsync));
        AssertDisabledLog(container, nameof(PostHogClient.IdentifyAsync));
        AssertDisabledLog(container, nameof(PostHogClient.GroupIdentifyAsync), expectedCount: 2);
        AssertDisabledLog(container, nameof(PostHogClient.Capture));
        AssertDisabledLog(container, nameof(PostHogClient.CaptureException));
        AssertDisabledLog(container, nameof(PostHogClient.FlushAsync));
        AssertDisabledLog(container, nameof(PostHogClient.IsFeatureEnabledAsync));
        AssertDisabledLog(container, nameof(PostHogClient.GetFeatureFlagAsync));
        AssertDisabledLog(container, nameof(PostHogClient.GetRemoteConfigPayloadAsync));
        AssertDisabledLog(container, nameof(PostHogClient.EvaluateFlagsAsync));
        AssertDisabledLog(container, nameof(PostHogClient.GetAllFeatureFlagsAsync));
        AssertDisabledLog(container, nameof(PostHogClient.LoadFeatureFlagsAsync));
        AssertProjectTokenRequiredLog(container);

        var options = ((IOptions<PostHogOptions>)((IServiceProvider)container).GetService(typeof(IOptions<PostHogOptions>))!).Value;
        Assert.Null(options.ProjectToken);
        Assert.False(options.Disabled);
    }

    [Fact]
    public async Task FlushAsyncNoOpsWhenExplicitlyDisabled()
    {
        var container = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options =>
            {
                options.ProjectToken = "fake-project-token";
                options.Disabled = true;
            });
        });
        var batchHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        await client.FlushAsync();

        Assert.Empty(batchHandler.ReceivedRequests);
        AssertDisabledLog(container, nameof(PostHogClient.FlushAsync));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \n\t ")]
    public void DoesNotLogProjectTokenRequiredWhenExplicitlyDisabledAndProjectTokenIsMissing(string? projectToken)
    {
        var container = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options =>
            {
                options.ProjectToken = projectToken;
                options.Disabled = true;
            });
        });
        var client = container.Activate<PostHogClient>();

        var captured = client.Capture("distinct-id", "some-event");

        Assert.False(captured);
        AssertDisabledLog(container, nameof(PostHogClient.Capture));
        AssertNoProjectTokenRequiredLog(container);

        var options = ((IOptions<PostHogOptions>)((IServiceProvider)container).GetService(typeof(IOptions<PostHogOptions>))!).Value;
        Assert.Null(options.ProjectToken);
        Assert.True(options.Disabled);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n\t ")]
    public async Task NoOpsWhenLegacyProjectApiKeyIsEmptyOrWhitespace(string projectApiKey)
    {
        var container = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options =>
            {
                options.ProjectToken = null;
                options.SecretKey = "fake-personal-api-key";
#pragma warning disable CS0618
                options.ProjectApiKey = projectApiKey;
#pragma warning restore CS0618
            });
        });
        var captureHandler = container.FakeHttpMessageHandler.AddCaptureResponse();
        var batchHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"flag-key": true}}""");
        var localEvaluationHandler = container.FakeHttpMessageHandler.AddLocalEvaluationResponse("""{"flags": []}""");
        var client = container.Activate<PostHogClient>();

        var identifyResult = await client.IdentifyAsync("distinct-id");
        var captured = client.Capture("distinct-id", "some-event");
        await client.FlushAsync();
#pragma warning disable CS0618
        var isFeatureEnabled = await client.IsFeatureEnabledAsync("flag-key", "distinct-id");
#pragma warning restore CS0618
        var allFlags = await client.GetAllFeatureFlagsAsync("distinct-id", null, CancellationToken.None);
        await client.LoadFeatureFlagsAsync();

        Assert.Equal(0, identifyResult.Status);
        Assert.False(captured);
        Assert.False(isFeatureEnabled);
        Assert.Empty(allFlags);
        Assert.Empty(captureHandler.ReceivedRequests);
        Assert.Empty(batchHandler.ReceivedRequests);
        Assert.Empty(flagsHandler.ReceivedRequests);
        Assert.Empty(localEvaluationHandler.ReceivedRequests);
        AssertDisabledLog(container, nameof(PostHogClient.IdentifyAsync));
        AssertDisabledLog(container, nameof(PostHogClient.Capture));
        AssertDisabledLog(container, nameof(PostHogClient.FlushAsync));
        AssertDisabledLog(container, nameof(PostHogClient.IsFeatureEnabledAsync));
        AssertDisabledLog(container, nameof(PostHogClient.GetAllFeatureFlagsAsync));
        AssertDisabledLog(container, nameof(PostHogClient.LoadFeatureFlagsAsync));

        var options = ((IOptions<PostHogOptions>)((IServiceProvider)container).GetService(typeof(IOptions<PostHogOptions>))!).Value;
        Assert.Null(options.ProjectToken);
        Assert.False(options.Disabled);
    }

    static void AssertDisabledLog(TestContainer container, string methodName, int expectedCount = 1)
    {
        var warningLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning);
        var matches = warningLogs.Count(log =>
            log.EventId.Id == 20
            && log.Message == $"PostHog SDK is disabled; {methodName} is a no-op.");
        Assert.Equal(expectedCount, matches);
    }

    static void AssertProjectTokenRequiredLog(TestContainer container)
    {
        var errorLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Error);
        Assert.Contains(errorLogs, log => log.EventId.Id == 14);
    }

    static void AssertNoProjectTokenRequiredLog(TestContainer container)
    {
        var errorLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Error);
        Assert.DoesNotContain(errorLogs, log => log.EventId.Id == 14);
    }
}

public class TheApiFailureNoOpBehavior
{
    [Fact]
    public async Task DirectIngestionMethodsReturnNoOpResultOnApiError()
    {
        var container = new TestContainer();
        var aliasHandler = container.FakeHttpMessageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/capture"),
            HttpMethod.Post,
            UnauthorizedResponse());
        var identifyHandler = container.FakeHttpMessageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/capture"),
            HttpMethod.Post,
            UnauthorizedResponse());
        var groupHandler = container.FakeHttpMessageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/capture"),
            HttpMethod.Post,
            UnauthorizedResponse());
        var groupWithDistinctIdHandler = container.FakeHttpMessageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/capture"),
            HttpMethod.Post,
            UnauthorizedResponse());
        var client = container.Activate<PostHogClient>();

        var aliasResult = await client.AliasAsync("previous-id", "new-id", CancellationToken.None);
        var identifyResult = await client.IdentifyAsync("distinct-id");
        var groupResult = await client.GroupIdentifyAsync("organization", "id:5", null, CancellationToken.None);
        var groupWithDistinctIdResult = await client.GroupIdentifyAsync("distinct-id", "organization", "id:5", null, CancellationToken.None);

        Assert.Equal(0, aliasResult.Status);
        Assert.Equal(0, identifyResult.Status);
        Assert.Equal(0, groupResult.Status);
        Assert.Equal(0, groupWithDistinctIdResult.Status);
        Assert.Single(aliasHandler.ReceivedRequests);
        Assert.Single(identifyHandler.ReceivedRequests);
        Assert.Single(groupHandler.ReceivedRequests);
        Assert.Single(groupWithDistinctIdHandler.ReceivedRequests);
    }

    [Fact]
    public async Task FlushAsyncDoesNotThrowOnApiError()
    {
        var container = new TestContainer();
        var batchHandler = container.FakeHttpMessageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/batch"),
            HttpMethod.Post,
            UnauthorizedResponse());
        var client = container.Activate<PostHogClient>();

        Assert.True(client.Capture("distinct-id", "some-event"));
        await client.FlushAsync();

        Assert.Single(batchHandler.ReceivedRequests);
    }

    [Fact]
    public async Task LoadFeatureFlagsAsyncDoesNotThrowOnApiError()
    {
        var container = new TestContainer("fake-personal-api-key");
        var localEvaluationHandler = container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            UnauthorizedResponse());
        var client = container.Activate<PostHogClient>();

        await client.LoadFeatureFlagsAsync();

        Assert.Single(localEvaluationHandler.ReceivedRequests);
    }

    static HttpResponseMessage UnauthorizedResponse() => new(HttpStatusCode.Unauthorized)
    {
        Content = new StringContent("""
            {"detail":"Invalid project token"}
            """, Encoding.UTF8, "application/json")
    };
}

public class ThePersonalApiKeyProtectedMethods
{
    [Fact]
    public async Task NoOpWhenPersonalApiKeyIsMissing()
    {
        var container = new TestContainer();
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"flag-key": true}}""");
        var localEvaluationHandler = container.FakeHttpMessageHandler.AddLocalEvaluationResponse("""{"flags": []}""");
        var remoteConfigHandler = container.FakeHttpMessageHandler.AddRemoteConfigResponse("config-key", """{"enabled": true}""");
        var client = container.Activate<PostHogClient>();

        var onlyEvaluateLocally = new FeatureFlagOptions { OnlyEvaluateLocally = true };
#pragma warning disable CS0618
        var isFeatureEnabled = await client.IsFeatureEnabledAsync("flag-key", "distinct-id", onlyEvaluateLocally, CancellationToken.None);
        var featureFlag = await client.GetFeatureFlagAsync("flag-key", "distinct-id", onlyEvaluateLocally, CancellationToken.None);
#pragma warning restore CS0618
        var flagEvaluations = await client.EvaluateFlagsAsync("distinct-id", onlyEvaluateLocally, CancellationToken.None);
        var allFlags = await client.GetAllFeatureFlagsAsync("distinct-id", onlyEvaluateLocally, CancellationToken.None);
        var remoteConfigPayload = await client.GetRemoteConfigPayloadAsync("config-key", CancellationToken.None);
        await client.LoadFeatureFlagsAsync();

        Assert.False(isFeatureEnabled);
        Assert.Null(featureFlag);
        Assert.Empty(flagEvaluations.Keys);
        Assert.Empty(allFlags);
        Assert.Null(remoteConfigPayload);
        Assert.Empty(flagsHandler.ReceivedRequests);
        Assert.Empty(localEvaluationHandler.ReceivedRequests);
        Assert.Empty(remoteConfigHandler.ReceivedRequests);
        AssertPersonalApiKeyMissingLog(container, nameof(PostHogClient.IsFeatureEnabledAsync));
        AssertPersonalApiKeyMissingLog(container, nameof(PostHogClient.GetFeatureFlagAsync));
        AssertPersonalApiKeyMissingLog(container, nameof(PostHogClient.EvaluateFlagsAsync));
        AssertPersonalApiKeyMissingLog(container, nameof(PostHogClient.GetAllFeatureFlagsAsync));
        AssertPersonalApiKeyMissingLog(container, nameof(PostHogClient.GetRemoteConfigPayloadAsync));
        AssertPersonalApiKeyMissingLog(container, nameof(PostHogClient.LoadFeatureFlagsAsync));
    }

    static void AssertPersonalApiKeyMissingLog(TestContainer container, string methodName)
    {
        var warningLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning);
        var matches = warningLogs.Count(log =>
            log.EventId.Id == 21
            && log.Message == $"PostHog secret_key is not configured; {methodName} is a no-op.");
        Assert.Equal(1, matches);
    }
}

public class TheLoadFeatureFlagsAsyncMethod
{
    [Fact]
    public async Task LoadsFeatureFlagsSuccessfully()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var initialResponse = container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """{"flags": [{"key":"reload-flag","active":true,"filters":{"groups":[{"properties":[],"rollout_percentage":100}]}}]}""");
        var client = container.Activate<PostHogClient>();
        var options = new FeatureFlagOptions { OnlyEvaluateLocally = true, SendFeatureFlagEvents = false };

        await client.LoadFeatureFlagsAsync();
        Assert.Single(initialResponse.ReceivedRequests);
        var initialFlag = (await client.EvaluateFlagsAsync("user", options)).GetFlag("reload-flag");
        Assert.NotNull(initialFlag);
        Assert.True(initialFlag.IsEnabled);

        var refreshedResponse = container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """{"flags": [{"key":"reload-flag","active":false,"filters":{"groups":[{"properties":[],"rollout_percentage":100}]}}]}""");
        await client.LoadFeatureFlagsAsync();
        Assert.Single(refreshedResponse.ReceivedRequests);
        var refreshedFlag = (await client.EvaluateFlagsAsync("user", options)).GetFlag("reload-flag");
        Assert.NotNull(refreshedFlag);
        Assert.False(refreshedFlag.IsEnabled);

        // Verify info log was recorded
        var infoLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Information);
        Assert.Contains(infoLogs, log => log.Message?.Contains("Loading feature flags for local evaluation", StringComparison.Ordinal) == true);

        // Verify debug log was recorded
        var debugLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Debug);
        Assert.Contains(debugLogs, log => log.Message?.Contains("Feature flags loaded successfully", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task LogsWarningWhenPersonalApiKeyIsNull()
    {
        var container = new TestContainer(); // No personal API key
        var client = container.Activate<PostHogClient>();

        await client.LoadFeatureFlagsAsync();

        var warningLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning);
        Assert.Contains(warningLogs, log =>
            log.Message?.Contains("secret_key is not configured", StringComparison.Ordinal) == true
            && log.Message.Contains(nameof(PostHogClient.LoadFeatureFlagsAsync), StringComparison.Ordinal));
    }

    [Fact]
    public async Task LogsWarningWhenPersonalApiKeyIsBlankAfterTrimmingWhitespace()
    {
        var container = new TestContainer(personalApiKey: " \n\t ");
        var client = container.Activate<PostHogClient>();

        await client.LoadFeatureFlagsAsync();

        var warningLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning);
        Assert.Contains(warningLogs, log =>
            log.Message?.Contains("secret_key is not configured", StringComparison.Ordinal) == true
            && log.Message.Contains(nameof(PostHogClient.LoadFeatureFlagsAsync), StringComparison.Ordinal));
    }

    [Fact]
    public void LogsWarningWhenProjectApiKeyIsUsed()
    {
        var container = new TestContainer(services =>
        {
#pragma warning disable CS0618
            services.Configure<PostHogOptions>(options => options.ProjectApiKey = "fake-project-token");
#pragma warning restore CS0618
        });

        _ = container.Activate<PostHogClient>();

        var warningLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning);
        Assert.Contains(warningLogs, log =>
            log.Message?.Contains("ProjectApiKey is deprecated", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void LogsErrorWhenProjectTokenIsMissing()
    {
        var container = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options => options.ProjectToken = " \n\t ");
        });

        _ = container.Activate<PostHogClient>();

        var errorLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Error);
        Assert.Contains(errorLogs, log =>
            log.Message?.Contains("Either ProjectToken or ProjectApiKey must be provided", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void DefaultsHostUrlWhenConfiguredHostIsNullOrInvalid()
    {
        var nullHostContainer = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options => options.HostUrl = null!);
        });

        _ = nullHostContainer.Activate<PostHogClient>();

        var nullHostOptions = ((IOptions<PostHogOptions>)((IServiceProvider)nullHostContainer).GetService(typeof(IOptions<PostHogOptions>))!).Value;
        Assert.Equal(new Uri("https://us.i.posthog.com"), nullHostOptions.HostUrl);

        var invalidHostContainer = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options =>
                options.HostUrl = new Uri(" \n\t ", UriKind.RelativeOrAbsolute));
        });

        _ = invalidHostContainer.Activate<PostHogClient>();

        var invalidHostOptions = ((IOptions<PostHogOptions>)((IServiceProvider)invalidHostContainer).GetService(typeof(IOptions<PostHogOptions>))!).Value;
        Assert.Equal(new Uri("https://us.i.posthog.com"), invalidHostOptions.HostUrl);
    }

    [Fact]
    public async Task LogsDebugWhenFlagsLoadedSuccessfully()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse("""{"flags": []}""");
        var client = container.Activate<PostHogClient>();

        await client.LoadFeatureFlagsAsync();

        // Verify debug log was recorded
        var debugLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Debug);
        Assert.Contains(debugLogs, log => log.Message?.Contains("Feature flags loaded successfully", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task RespectsCancellationToken()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        // Add a handler that will throw OperationCanceledException
        var uri = FakeHttpMessageHandlerExtensions.LocalEvaluationUrl;
        container.FakeHttpMessageHandler.AddResponseException(uri, HttpMethod.Get, new OperationCanceledException());
        var client = container.Activate<PostHogClient>();

        using var cts = new CancellationTokenSource();
#pragma warning disable CA1849 // Call async methods when available
        cts.Cancel();
#pragma warning restore CA1849

        // Should throw OperationCanceledException
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.LoadFeatureFlagsAsync(cts.Token));
    }

    [Fact]
    public async Task DoesNotLogErrorForCancellation()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        // Add a handler that will throw OperationCanceledException
        var uri = FakeHttpMessageHandlerExtensions.LocalEvaluationUrl;
        container.FakeHttpMessageHandler.AddResponseException(uri, HttpMethod.Get, new OperationCanceledException());
        var client = container.Activate<PostHogClient>();

        using var cts = new CancellationTokenSource();
#pragma warning disable CA1849 // Call async methods when available
        cts.Cancel();
#pragma warning restore CA1849

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.LoadFeatureFlagsAsync(cts.Token));

        Assert.Empty(container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Error));
    }

    [Fact]
    public async Task LogsErrorAndKeepsCachedFlagsWhenRequestTimesOut()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """{"flags": [{"id": 1, "key": "cached-flag", "active": true, "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}]}""");
        var client = container.Activate<PostHogClient>();
        await client.LoadFeatureFlagsAsync(CancellationToken.None);
        container.FakeHttpMessageHandler.AddResponseException(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            new TaskCanceledException("The request timed out."));

        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        var errorLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Error);
        Assert.Contains(errorLogs, log =>
            log.Message?.Contains("Unable to get feature flags and payloads", StringComparison.Ordinal) == true);
        var flags = await client.EvaluateFlagsAsync(
            "user-1",
            new AllFeatureFlagsOptions { OnlyEvaluateLocally = true },
            CancellationToken.None);
        Assert.True(flags.IsEnabled("cached-flag"));
    }
}

public class TheProcessExitHandler
{
    [Fact]
    public async Task FlushesQueuedEventsWhenTheClientIsNeverDisposed()
    {
        var container = new TestContainer();
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();
        client.Capture("some-distinct-id", "some-event");

        client.OnProcessExit(this, EventArgs.Empty);

        // No explicit flush: the handler itself must have delivered the event before returning.
        using var document = JsonDocument.Parse(requestHandler.GetReceivedRequestBody(indented: false));
        var item = Assert.Single(document.RootElement.GetProperty("batch").EnumerateArray());
        Assert.Equal("some-event", item.GetProperty("event").GetString());
        await client.DisposeAsync();
    }

    [Fact]
    public async Task LogsAWarningWhenTheFlushExceedsItsDeadline()
    {
        var container = new TestContainer();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        container.FakeHttpMessageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/batch"),
            HttpMethod.Post,
            async () =>
            {
                await release.Task;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":1}", Encoding.UTF8, "application/json")
                };
            });
        var client = container.Activate<PostHogClient>();
        client.Capture("some-distinct-id", "some-event");

        client.FlushOnProcessExit(TimeSpan.FromMilliseconds(50));

        var warningLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning);
        Assert.Single(warningLogs, log => log.EventId.Id == 27);
        release.SetResult(true);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task FlushWithinTheDeadlineLogsNoWarning()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();
        client.Capture("some-distinct-id", "some-event");

        client.OnProcessExit(this, EventArgs.Empty);

        var warningLogs = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning);
        Assert.DoesNotContain(warningLogs, log => log.EventId.Id == 27);
        await client.DisposeAsync();
    }

    [Fact]
    public async Task DoesNothingAfterTheClientIsDisposed()
    {
        var container = new TestContainer();
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();
        client.Capture("some-distinct-id", "some-event");
        await client.DisposeAsync();
        Assert.Single(requestHandler.ReceivedRequests);

        client.OnProcessExit(this, EventArgs.Empty);

        Assert.Single(requestHandler.ReceivedRequests);
    }
}
