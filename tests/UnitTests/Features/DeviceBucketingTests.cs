using System.Text.Json;
using PostHog;
using PostHog.Api;
using PostHog.Exceptions;
using PostHog.Features;
using PostHog.Json;
using UnitTests.Fakes;

namespace DeviceBucketingTests;

// Flags whose bucketing_identifier is "device_id" hash the device id for person-aggregated conditions, as the flags
// service does. Hashes used below (SHA-1 of "<key>.<id><salt>"):
//   device-rollout: user ≈ 0.869, device-1 ≈ 0.854, device-2 ≈ 0.451
//   device-variant (salt "variant"): user ≈ 0.192 (control), device-3 ≈ 0.728 (test)
//   device-group: acme ≈ 0.930, beta ≈ 0.106, device-3 ≈ 0.297
//   device-mixed: user-5 ≈ 0.121
//   filters-rollout: user ≈ 0.530, device-2 ≈ 0.307
//   device-dep-base: user ≈ 0.350, device-1 ≈ 0.523, device-2 ≈ 0.089
//   holdout-<id>: user-1 ≈ 0.178, user-5 ≈ 0.656
static class DeviceFlags
{
    public const string Definitions = """
        {"flags": [
            {"key": "device-rollout", "active": true, "bucketing_identifier": "device_id", "filters": {
                "groups": [{"properties": [], "rollout_percentage": 50}]}},
            {"key": "device-variant", "active": true, "bucketing_identifier": "device_id", "filters": {
                "groups": [{"properties": [], "rollout_percentage": 100}],
                "multivariate": {"variants": [{"key": "control", "rollout_percentage": 50}, {"key": "test", "rollout_percentage": 50}]}}},
            {"key": "device-group", "active": true, "bucketing_identifier": "device_id", "filters": {
                "aggregation_group_type_index": 0,
                "groups": [{"properties": [], "rollout_percentage": 50}]}},
            {"key": "device-mixed", "active": true, "bucketing_identifier": "device_id", "filters": {
                "groups": [
                    {"properties": [], "rollout_percentage": 50},
                    {"aggregation_group_type_index": 0, "properties": [], "rollout_percentage": 100}
                ]}},
            {"key": "device-full", "active": true, "bucketing_identifier": "device_id", "filters": {
                "groups": [{"properties": [], "rollout_percentage": 100}]}},
            {"key": "device-pinned", "active": true, "bucketing_identifier": "device_id", "filters": {
                "groups": [{"properties": [], "rollout_percentage": 100, "variant": "test"}],
                "multivariate": {"variants": [{"key": "control", "rollout_percentage": 50}, {"key": "test", "rollout_percentage": 50}]}}},
            {"key": "filters-rollout", "active": true, "filters": {"bucketing_identifier": "device_id",
                "groups": [{"properties": [], "rollout_percentage": 50}]}},
            {"key": "device-dep-base", "active": true, "bucketing_identifier": "device_id", "filters": {
                "groups": [{"properties": [], "rollout_percentage": 50}]}},
            {"key": "device-dependent", "active": true, "filters": {"groups": [{"properties": [
                {"key": "device-dep-base", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["device-dep-base"]}
            ], "rollout_percentage": 100}]}},
            {"key": "device-holdout", "active": true, "bucketing_identifier": "device_id", "filters": {
                "holdout": {"id": 727, "exclusion_percentage": 20},
                "groups": [{"properties": [], "rollout_percentage": 100, "variant": "control"}],
                "multivariate": {"variants": [{"key": "control", "rollout_percentage": 50}, {"key": "test", "rollout_percentage": 50}]}}},
            {"key": "device-holdout-zero", "active": true, "bucketing_identifier": "device_id", "filters": {
                "holdout": {"id": 728, "exclusion_percentage": 0},
                "groups": [{"aggregation_group_type_index": 0, "properties": [], "rollout_percentage": 100}]}},
            {"key": "device-group-holdout", "active": true, "bucketing_identifier": "device_id", "filters": {
                "aggregation_group_type_index": 0,
                "holdout": {"id": 729, "exclusion_percentage": 20},
                "groups": [{"properties": [], "rollout_percentage": 100}]}},
            {"key": "device-group-person", "active": true, "bucketing_identifier": "device_id", "filters": {
                "aggregation_group_type_index": 0,
                "groups": [{"aggregation_group_type_index": null, "properties": [], "rollout_percentage": 100}]}},
            {"key": "device-plan", "active": true, "bucketing_identifier": "device_id", "filters": {
                "groups": [{"properties": [{"key": "plan", "type": "person", "value": "pro", "operator": "exact"}], "rollout_percentage": 100}]}},
            {"key": "device-unsupported", "active": true, "bucketing_identifier": "device_id", "filters": {
                "groups": [{"properties": [{"key": "plan", "type": "person", "value": "pro", "operator": "not_an_operator"}], "rollout_percentage": 100}]}}
        ],
         "group_type_mapping": {"0": "company"}}
        """;

    public static LocalEvaluator CreateEvaluator() => CreateEvaluator(Definitions);

    public static LocalEvaluator CreateEvaluator(string definitions) =>
        new(JsonSerializer.Deserialize<LocalEvaluationApiResult>(definitions, JsonSerializerHelper.Options)!);

    public static GroupCollection Company(string key) => new() { new Group("company", key) };
}

public class TheLocalEvaluator
{
    [Fact]
    public void PersonConditionRolloutHashesTheDeviceId()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        Assert.True(evaluator.EvaluateFeatureFlag("device-rollout", "user", deviceId: "device-2").Value);
        Assert.False(evaluator.EvaluateFeatureFlag("device-rollout", "device-2", deviceId: "device-1").Value);
    }

    [Fact]
    public void PersonConditionVariantHashesTheDeviceId()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        Assert.Equal("test", evaluator.EvaluateFeatureFlag("device-variant", "user", deviceId: "device-3").StringValue);
    }

    [Fact]
    public void GroupConditionKeepsTheGroupKey()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        Assert.False(evaluator.EvaluateFeatureFlag("device-group", "user", DeviceFlags.Company("acme"), deviceId: "device-3").Value);
        Assert.True(evaluator.EvaluateFeatureFlag("device-group", "user", DeviceFlags.Company("beta")).Value);
    }

    [Fact]
    public void DevicePersonPropertyIsTheFallbackDeviceId()
    {
        var evaluator = DeviceFlags.CreateEvaluator();
        var properties = new Dictionary<string, object?> { ["$device_id"] = "device-2" };

        Assert.True(evaluator.EvaluateFeatureFlag("device-rollout", "user", personProperties: properties).Value);
        Assert.False(evaluator.EvaluateFeatureFlag("device-rollout", "user", personProperties: properties, deviceId: "device-1").Value);
        Assert.True(evaluator.EvaluateFeatureFlag("device-rollout", "user", personProperties: properties, deviceId: "").Value);
    }

    [Fact]
    public void DevicePersonPropertyAsJsonStringIsTheFallbackDeviceId()
    {
        var evaluator = DeviceFlags.CreateEvaluator();
        var properties = new Dictionary<string, object?> { ["$device_id"] = JsonDocument.Parse("\"device-2\"").RootElement };

        Assert.True(evaluator.EvaluateFeatureFlag("device-rollout", "user", personProperties: properties).Value);
    }

    public static TheoryData<string?, object?> MissingDeviceIds => new()
    {
        { null, null },
        { "", null },
        { null, "" },
        { "", "" },
        { null, 42 },
    };

    [Theory]
    [MemberData(nameof(MissingDeviceIds))]
    public void HashDependentPersonConditionWithoutADeviceIdIsMissingContext(string? deviceId, object? deviceProperty)
    {
        var evaluator = DeviceFlags.CreateEvaluator();
        var properties = deviceProperty is null ? null : new Dictionary<string, object?> { ["$device_id"] = deviceProperty };

        foreach (var key in new[] { "device-rollout", "device-variant", "filters-rollout" })
        {
            var exception = Assert.Throws<InconclusiveMatchException>(
                () => evaluator.EvaluateFeatureFlag(key, "user-5", personProperties: properties, deviceId: deviceId));
            Assert.Equal(UnresolvedFlagReason.MissingContext, exception.Reason);
        }
    }

    [Fact]
    public void MissingDeviceIdBlocksOnlyThePersonCondition()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        // user-5 is inside the person rollout by its distinct id, so hashing it would match without a group.
        Assert.True(evaluator.EvaluateFeatureFlag("device-mixed", "user-5", DeviceFlags.Company("acme")).Value);
        var exception = Assert.Throws<InconclusiveMatchException>(
            () => evaluator.EvaluateFeatureFlag("device-mixed", "user-5"));
        Assert.Equal(UnresolvedFlagReason.MissingContext, exception.Reason);
    }

    [Theory]
    [InlineData("device-full", "true")]
    [InlineData("device-pinned", "test")]
    [InlineData("device-group-person", "true")]
    public void EveryMatchingPersonConditionWithoutADeviceIdIsMissingContext(string key, string withDeviceId)
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        var exception = Assert.Throws<InconclusiveMatchException>(
            () => evaluator.EvaluateFeatureFlag(key, "user", DeviceFlags.Company("acme")));
        Assert.Equal(UnresolvedFlagReason.MissingContext, exception.Reason);
        var resolved = evaluator.EvaluateFeatureFlag(key, "user", DeviceFlags.Company("acme"), deviceId: "device-3");
        Assert.Equal(withDeviceId, resolved.IsString ? resolved.StringValue : "true");
        Assert.True(resolved.IsString || resolved.Value);
    }

    [Fact]
    public void FiltersAreCheckedBeforeTheMissingDeviceId()
    {
        var evaluator = DeviceFlags.CreateEvaluator();
        var properties = new Dictionary<string, object?> { ["plan"] = "free" };

        Assert.False(evaluator.EvaluateFeatureFlag("device-plan", "user", personProperties: properties).Value);
        var exception = Assert.Throws<InconclusiveMatchException>(
            () => evaluator.EvaluateFeatureFlag("device-unsupported", "user", personProperties: properties));
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, exception.Reason);
    }

    [Theory]
    [InlineData("\"bucketing_identifier\": \"distinct_id\",")]
    [InlineData("\"bucketing_identifier\": \"DEVICE_ID\",")]
    [InlineData("\"bucketing_identifier\": \"unknown\",")]
    [InlineData("\"bucketing_identifier\": null,")]
    [InlineData("\"bucketing_identifier\": 1,")]
    [InlineData("")]
    public void OtherBucketingIdentifiersHashTheDistinctId(string bucketingIdentifier)
    {
        var evaluator = DeviceFlags.CreateEvaluator($$$"""
            {"flags": [{"key": "device-rollout", "active": true, {{{bucketingIdentifier}}} "filters": {
                "groups": [{"properties": [], "rollout_percentage": 50}]}}]}
            """);

        Assert.False(evaluator.EvaluateFeatureFlag("device-rollout", "user", deviceId: "device-2").Value);
        Assert.True(evaluator.EvaluateFeatureFlag("device-rollout", "device-2").Value);
    }

    [Fact]
    public void FiltersBucketingIdentifierIsTheFallback()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        Assert.True(evaluator.EvaluateFeatureFlag("filters-rollout", "user", deviceId: "device-2").Value);
    }

    [Fact]
    public void DependencyUsesTheSameDeviceId()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        Assert.False(evaluator.EvaluateFeatureFlag("device-dependent", "user", deviceId: "device-1").Value);
        Assert.True(evaluator.EvaluateFeatureFlag("device-dependent", "user-5", deviceId: "device-2").Value);
        var exception = Assert.Throws<InconclusiveMatchException>(
            () => evaluator.EvaluateFeatureFlag("device-dependent", "user"));
        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, exception.Reason);
    }

    [Fact]
    public void HoldoutHashesTheDeviceId()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        Assert.Equal("holdout-727", evaluator.EvaluateFeatureFlag("device-holdout", "user-5", deviceId: "user-1").StringValue);
        Assert.Equal("control", evaluator.EvaluateFeatureFlag("device-holdout", "user-1", deviceId: "user-5").StringValue);
    }

    [Fact]
    public void HoldoutWithoutADeviceIdIsMissingContext()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        var exception = Assert.Throws<InconclusiveMatchException>(
            () => evaluator.EvaluateFeatureFlag("device-holdout", "user-1"));
        Assert.Equal(UnresolvedFlagReason.MissingContext, exception.Reason);
        // A 0% holdout needs no device id, so a group condition still decides the flag.
        Assert.True(evaluator.EvaluateFeatureFlag("device-holdout-zero", "user-1", DeviceFlags.Company("acme")).Value);
    }

    [Fact]
    public void FullHoldoutWithoutADeviceIdIsMissingContext()
    {
        var evaluator = DeviceFlags.CreateEvaluator("""
            {"flags": [{"key": "device-holdout", "active": true, "bucketing_identifier": "device_id", "filters": {
                "holdout": {"id": 727, "exclusion_percentage": 100},
                "groups": [{"properties": [], "rollout_percentage": 50}]}}]}
            """);

        var exception = Assert.Throws<InconclusiveMatchException>(
            () => evaluator.EvaluateFeatureFlag("device-holdout", "user"));
        Assert.Equal(UnresolvedFlagReason.MissingContext, exception.Reason);
        Assert.Equal("holdout-727", evaluator.EvaluateFeatureFlag("device-holdout", "user", deviceId: "device-1").StringValue);
    }

    // The holdout needs a missing identity, but the definition carries a higher-precedence reason.
    [Theory]
    [InlineData("\"bucketing_identifier\": \"device_id\",", "")]
    [InlineData("", "\"aggregation_group_type_index\": 0,")]
    public void HoldoutNeedingMissingIdentityReportsTheDefinitionReason(string bucketing, string aggregation)
    {
        var evaluator = DeviceFlags.CreateEvaluator($$$"""
            {"flags": [{"key": "checkout", "active": true, {{{bucketing}}} "filters": {{{{aggregation}}}
                "holdout": {"id": 727, "exclusion_percentage": 50},
                "groups": [{"properties": [{"key": "id", "type": "cohort", "value": 999}], "rollout_percentage": 100}]}}],
             "group_type_mapping": {"0": "company"}}
            """);

        var exception = Assert.Throws<InconclusiveMatchException>(
            () => evaluator.EvaluateFeatureFlag("checkout", "user-5"));
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, exception.Reason);
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("null")]
    public void UnsetTopLevelBucketingIdentifierReadsTheFilters(string topLevel)
    {
        var evaluator = DeviceFlags.CreateEvaluator($$$"""
            {"flags": [{"key": "filters-rollout", "active": true, "bucketing_identifier": {{{topLevel}}},
                "filters": {"bucketing_identifier": "device_id", "groups": [{"properties": [], "rollout_percentage": 50}]}}]}
            """);

        Assert.True(evaluator.EvaluateFeatureFlag("filters-rollout", "user", deviceId: "device-2").Value);
    }

    [Fact]
    public void GroupFlagHoldoutKeepsTheGroupKey()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        Assert.Equal("holdout-729", evaluator.EvaluateFeatureFlag("device-group-holdout", "user", DeviceFlags.Company("user-1")).StringValue);
        Assert.True(evaluator.EvaluateFeatureFlag("device-group-holdout", "user", DeviceFlags.Company("user-5"), deviceId: "user-1").Value);
    }

    [Fact]
    public void BulkEvaluationReportsMissingContextForDeviceBucketedFlagsWithoutADeviceId()
    {
        var evaluator = DeviceFlags.CreateEvaluator();

        var (results, fallbackToRemote, unresolved) = evaluator.EvaluateAllFlags(
            "user",
            flagKeysToEvaluate: ["device-rollout", "device-full", "device-variant", "device-group"]);

        Assert.True(fallbackToRemote);
        Assert.False(results["device-group"].IsEnabled);
        Assert.Equal(UnresolvedFlagReason.MissingContext, unresolved["device-rollout"]);
        Assert.Equal(UnresolvedFlagReason.MissingContext, unresolved["device-full"]);
        Assert.Equal(UnresolvedFlagReason.MissingContext, unresolved["device-variant"]);

        var (withDevice, needsRemote, _) = evaluator.EvaluateAllFlags(
            "user",
            flagKeysToEvaluate: ["device-rollout", "device-variant"],
            deviceId: "device-3");
        Assert.False(needsRemote);
        Assert.True(withDevice["device-rollout"].IsEnabled);
        Assert.Equal("test", withDevice["device-variant"].VariantKey);
    }
}

public class ThePostHogClient
{
    const string FlagsResponse = """{"featureFlags": {"device-rollout": "remote", "remote-only": true}}""";

    static (PostHogClient Client, FakeHttpMessageHandler.RequestHandler FlagsHandler) CreateClient(TestContainer container)
    {
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(DeviceFlags.Definitions, "\"definitions\"");
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse(FlagsResponse);
        return (container.Activate<PostHogClient>(), flagsHandler);
    }

    [Fact]
    public async Task EvaluateFlagsResolvesLocallyWithADeviceId()
    {
        var container = new TestContainer("fake-personal-api-key");
        var (client, flagsHandler) = CreateClient(container);
        await using var disposableClient = client;

        var snapshot = await client.EvaluateFlagsAsync(
            "user",
            new AllFeatureFlagsOptions { DeviceId = "device-3", FlagKeysToEvaluate = ["device-rollout", "device-variant"] },
            CancellationToken.None);

        Assert.True(snapshot.IsEnabled("device-rollout"));
        Assert.Equal("test", snapshot.GetFlag("device-variant")?.VariantKey);
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task EvaluateFlagsLeavesTheFlagUnresolvedLocallyWithoutADeviceId()
    {
        var container = new TestContainer("fake-personal-api-key");
        var (client, flagsHandler) = CreateClient(container);
        await using var disposableClient = client;

        var snapshot = await client.EvaluateFlagsAsync(
            "user",
            new AllFeatureFlagsOptions { FlagKeysToEvaluate = ["device-rollout"], OnlyEvaluateLocally = true },
            CancellationToken.None);

        Assert.Null(snapshot.GetFlag("device-rollout"));
        Assert.Equal(UnresolvedFlagReason.MissingContext, snapshot.UnresolvedFlags["device-rollout"]);
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task DeviceHoldoutWithoutDeviceIdReportsHigherPrecedenceDefinitionReason()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(
            """
            {"flags": [{
                "key": "checkout",
                "active": true,
                "bucketing_identifier": "device_id",
                "filters": {
                    "holdout": {"id": 727, "exclusion_percentage": 50},
                    "groups": [{"properties": [{"key": "id", "type": "cohort", "value": 999}], "rollout_percentage": 100}]
                }
            }], "cohorts": {}}
            """,
            "\"definitions\"");
        await using var client = container.Activate<PostHogClient>();

        var snapshot = await client.EvaluateFlagsAsync(
            "user-5",
            new AllFeatureFlagsOptions { OnlyEvaluateLocally = true },
            CancellationToken.None);

        Assert.DoesNotContain("checkout", snapshot.Keys);
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, snapshot.UnresolvedFlags["checkout"]);
    }

    [Fact]
    public async Task GetFeatureFlagFallsBackToFlagsWithoutADeviceId()
    {
        var container = new TestContainer("fake-personal-api-key");
        var (client, flagsHandler) = CreateClient(container);
        await using var disposableClient = client;

#pragma warning disable CS0618
        var flag = await client.GetFeatureFlagAsync("device-rollout", "user", new FeatureFlagOptions(), CancellationToken.None);
#pragma warning restore CS0618

        Assert.Equal("remote", flag?.VariantKey);
        Assert.Single(flagsHandler.ReceivedRequests);
        using var body = JsonDocument.Parse(flagsHandler.GetReceivedRequestBody(indented: false));
        Assert.False(body.RootElement.TryGetProperty("device_id", out _));
    }

    [Fact]
    public async Task GetFeatureFlagUsesTheDeviceIdLocally()
    {
        var container = new TestContainer("fake-personal-api-key");
        var (client, flagsHandler) = CreateClient(container);
        await using var disposableClient = client;

#pragma warning disable CS0618
        var flag = await client.GetFeatureFlagAsync(
            "device-rollout",
            "user",
            new FeatureFlagOptions { DeviceId = "device-2" },
            CancellationToken.None);
        var enabled = await client.IsFeatureEnabledAsync(
            "device-rollout",
            "device-2",
            new FeatureFlagOptions { DeviceId = "device-1" },
            CancellationToken.None);
#pragma warning restore CS0618

        Assert.True(flag?.IsEnabled);
        Assert.False(enabled);
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task FlagsRequestCarriesAnExplicitDeviceId()
    {
        var container = new TestContainer("fake-personal-api-key");
        var (client, flagsHandler) = CreateClient(container);
        await using var disposableClient = client;

        var snapshot = await client.EvaluateFlagsAsync(
            "user",
            new AllFeatureFlagsOptions { DeviceId = "device-2", FlagKeysToEvaluate = ["remote-only"] },
            CancellationToken.None);

        Assert.True(snapshot.IsEnabled("remote-only"));
        using var body = JsonDocument.Parse(flagsHandler.GetReceivedRequestBody(indented: false));
        Assert.Equal("device-2", body.RootElement.GetProperty("device_id").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task FlagsRequestOmitsAMissingDeviceId(string? deviceId)
    {
        var container = new TestContainer("fake-personal-api-key");
        var (client, flagsHandler) = CreateClient(container);
        await using var disposableClient = client;

        await client.GetAllFeatureFlagsAsync(
            "user",
            new AllFeatureFlagsOptions
            {
                DeviceId = deviceId,
                PersonProperties = new Dictionary<string, object?> { ["$device_id"] = "device-2" },
            },
            CancellationToken.None);

        using var body = JsonDocument.Parse(flagsHandler.GetReceivedRequestBody(indented: false));
        Assert.False(body.RootElement.TryGetProperty("device_id", out _));
        Assert.Equal("device-2", body.RootElement.GetProperty("person_properties").GetProperty("$device_id").GetString());
    }

    [Fact]
    public async Task DeviceIdBypassesTheFeatureFlagCache()
    {
        var container = new TestContainer();
        var firstHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"device-rollout": false}}""");
        var secondHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"device-rollout": true}}""");
        using var cache = new MemoryFeatureFlagCache(container.FakeTimeProvider, 100, 0.2);
        await using var client = container.Activate<PostHogClient>(cache);

        var cached = await client.GetAllFeatureFlagsAsync("user", options: null, CancellationToken.None);
        var withDevice = await client.GetAllFeatureFlagsAsync(
            "user",
            new AllFeatureFlagsOptions { DeviceId = "device-2" },
            CancellationToken.None);

        Assert.False(cached["device-rollout"].IsEnabled);
        Assert.True(withDevice["device-rollout"].IsEnabled);
        Assert.Single(firstHandler.ReceivedRequests);
        Assert.Single(secondHandler.ReceivedRequests);
    }
}
