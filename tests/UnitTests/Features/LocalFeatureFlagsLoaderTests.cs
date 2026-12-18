using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PostHog;
using PostHog.Api;
using PostHog.Features;
using PostHog.Json;
using PostHog.Library;
using UnitTests.Fakes;
using static LocalEvaluatorTests.VersionedPropertyMatchingTests;
#if NETCOREAPP3_1
using TestLibrary.Fakes.Polyfills;
#endif

namespace LocalFeatureFlagsLoaderTests;

public class VersionedDefinitionSnapshots
{
    [Fact]
    public async Task PreservesCachedSnapshotOn304AndFailureAndResetsOnVersionOnlyRefresh()
    {
        var container = new TestContainer("fake-personal-api-key");
        using var httpClient = new HttpClient(container.FakeHttpMessageHandler);
        using var apiClient = container.Activate<PostHogApiClient>(httpClient);
        await using var loader = container.Activate<LocalFeatureFlagsLoader>(apiClient);
        var handler = container.FakeHttpMessageHandler;
        handler.AddLocalEvaluationResponseWithETag(DefinitionsJson("false", "exact", 1), "\"legacy\"");
        var legacy = await loader.GetFeatureFlagsForLocalEvaluationAsync(CancellationToken.None);
        Assert.NotNull(legacy);
        Assert.Equal(true, Evaluate(legacy));

        handler.AddLocalEvaluationResponseWithETag(DefinitionsJson("false", "exact", 2), "\"explicit\"");
        var explicitEvaluator = await loader.RefreshAsync(CancellationToken.None);
        Assert.NotNull(explicitEvaluator);
        Assert.NotSame(legacy, explicitEvaluator);
        Assert.Equal(2, explicitEvaluator.LocalEvaluationApiResult.PropertyMatchingVersion);
        Assert.Equal(false, Evaluate(explicitEvaluator));
        Assert.Same(explicitEvaluator, await loader.GetFeatureFlagsForLocalEvaluationAsync(CancellationToken.None));
        Assert.Equal(true, Evaluate(legacy)); // An in-flight reader keeps its original semantics.

        var notModified = handler.AddLocalEvaluationNotModifiedResponse();
        Assert.Same(explicitEvaluator, await loader.RefreshAsync(CancellationToken.None));
        Assert.Equal("\"explicit\"", notModified.ReceivedRequest!.Headers.IfNoneMatch.Single().Tag);
        Assert.Equal(false, Evaluate(explicitEvaluator));

        handler.AddResponse(FakeHttpMessageHandlerExtensions.LocalEvaluationUrl, HttpMethod.Get, new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("{\"type\":\"server_error\",\"detail\":\"unavailable\"}", System.Text.Encoding.UTF8, "application/json")
        });
        Assert.Same(explicitEvaluator, await loader.RefreshAsync(CancellationToken.None));
        Assert.Equal(false, Evaluate(explicitEvaluator));

        foreach (var version in new int?[] { 1, 2, null })
        {
            handler.AddLocalEvaluationResponseWithETag(DefinitionsJson("false", "exact", version), "\"refresh\"");
            var refreshed = await loader.RefreshAsync(CancellationToken.None);
            Assert.NotNull(refreshed);
            Assert.Equal(version, refreshed.LocalEvaluationApiResult.PropertyMatchingVersion);
            Assert.Equal(version != 2, Evaluate(refreshed));
        }
        Assert.Equal(false, Evaluate(explicitEvaluator));
    }

    [Fact]
    public async Task PublicSingleBulkAndFullResultsFollowVersionOnlyReloadWithoutRemoteFallback()
    {
        var container = new TestContainer("fake-personal-api-key");
        await using var client = container.Activate<PostHogClient>();
        var remote = container.FakeHttpMessageHandler.AddFlagsResponse("""{"flags": {}}""");
        var properties = new Dictionary<string, object?> { ["value"] = "banana" };
        var options = new FeatureFlagOptions { PersonProperties = properties, OnlyEvaluateLocally = true };
        var allOptions = new AllFeatureFlagsOptions { PersonProperties = properties, OnlyEvaluateLocally = true };
        foreach (var version in new int?[] { 1, 2, 1, 2, null })
        {
            container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(DefinitionsJson("false", "exact", version), "\"reload\"");
            await client.LoadFeatureFlagsAsync(CancellationToken.None);
#pragma warning disable CS0618 // Verify compatibility of the legacy single-flag API too.
            var single = await client.GetFeatureFlagAsync("test", "person", options, CancellationToken.None);
#pragma warning restore CS0618
            Assert.NotNull(single);
            Assert.Equal(version != 2, single.IsEnabled);
            var bulk = await client.GetAllFeatureFlagsAsync("person", allOptions, CancellationToken.None);
            Assert.Equal(version != 2, bulk["test"].IsEnabled);
            var full = await client.EvaluateFlagsAsync("person", options, CancellationToken.None);
            Assert.Contains("test", full.Keys);
            Assert.Equal(version != 2, full.IsEnabled("test"));
        }
        Assert.Empty(remote.ReceivedRequests);
    }

    public static TheoryData<string, string, object, bool> NumericOverrideRows => new()
    {
        { "gt", "0.1", 0.1f, false },
        { "lte", "0.1", 0.1f, true },
        { "gte", "0.1", 0.1f, true },
        { "lt", "0.1", 0.1f, false },
        { "gt", "0.1", MathF.BitIncrement(0.1f), true }, // control: genuinely above the threshold
        { "gt", "10000000", 10000001f, true }, // 8-digit float: "G7" would round to 1E+07
        { "gt", "12345679", 12345678f, false },
        { "lt", "1.0000000000000004", 1.0000000000000003m, true },
        { "gt", "1.0000000000000004", 1.0000000000000003m, false },
        { "lt", "0", float.NaN, false },
        { "lt", "-1", float.NegativeInfinity, false },
        { "gt", "-1", float.PositiveInfinity, false },
        { "lte", "-1", float.NegativeInfinity, false },
        { "gte", "0", float.NaN, false },
        { "lt", "0", double.NaN, false },
        { "lt", "-1", double.NegativeInfinity, false },
        { "gt", "-1", double.PositiveInfinity, false },
        { "lt", "0", -1f, true }, // control: finite value still matches
    };

    [Theory]
    [MemberData(nameof(NumericOverrideRows))]
    public async Task NumericOverridesResolveLocallyWithoutRemoteRequests(string comparison, string filterJson, object overrideValue, bool expected)
    {
        var container = new TestContainer("fake-personal-api-key");
        await using var client = container.Activate<PostHogClient>();
        var remote = container.FakeHttpMessageHandler.AddFlagsResponse("""{"flags": {}}""");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(DefinitionsJson(filterJson, comparison, null), "\"numeric\"");
        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        var flags = await client.EvaluateFlagsAsync(
            "person",
            new FeatureFlagOptions
            {
                PersonProperties = new Dictionary<string, object?> { ["value"] = overrideValue },
                OnlyEvaluateLocally = true
            },
            CancellationToken.None);

        Assert.Contains("test", flags.Keys);
        Assert.Equal(expected, flags.IsEnabled("test"));
        Assert.Empty(flags.UnresolvedFlags);
        Assert.Empty(remote.ReceivedRequests);
    }

    static StringOrValue<bool> Evaluate(LocalEvaluator evaluator) => evaluator.EvaluateFeatureFlag(
        "test", "person", personProperties: new() { ["value"] = "banana" });
}

public class TheDisposeAsyncMethod
{
    const string LocalEvaluationResponse = """
        {
            "flags": [
                {
                    "key": "test-flag",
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
        """;

    static readonly Uri LocalEvaluationUrl = FakeHttpMessageHandlerExtensions.LocalEvaluationUrl;

    [Fact]
    public async Task CompletesGracefullyDuringInFlightPoll()
    {
        var container = new TestContainer("fake-personal-api-key");
        var pollStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pollCanProceed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // First response succeeds immediately (the initial load).
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(LocalEvaluationResponse);

        // Second response (the timer-triggered poll) blocks until we signal it.
        container.FakeHttpMessageHandler.AddResponse(
            LocalEvaluationUrl,
            HttpMethod.Get,
            async () =>
            {
                pollStarted.SetResult(true);
                await pollCanProceed.Task;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        LocalEvaluationResponse,
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });

        using var httpClient = new HttpClient(container.FakeHttpMessageHandler);
        using var apiClient = container.Activate<PostHogApiClient>(httpClient);
        await using var loader = container.Activate<LocalFeatureFlagsLoader>(apiClient);
        await loader.RefreshAsync(CancellationToken.None);

        // Advance past the poll interval so the background poll fires.
        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(31));

        Task disposeTask;
        try
        {
            Assert.Same(pollStarted.Task, await Task.WhenAny(pollStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))));
            disposeTask = loader.DisposeAsync().AsTask();
            Assert.False(disposeTask.IsCompleted);
        }
        finally
        {
            pollCanProceed.SetResult(true);
        }

        // Verify disposal completes without deadlock or exception.
        var timeout = TimeSpan.FromSeconds(5);
        var completed = await Task.WhenAny(disposeTask, Task.Delay(timeout));
        if (completed != disposeTask)
        {
            throw new TimeoutException("DisposeAsync did not complete within 5 seconds; possible deadlock.");
        }

        // Surface any exception thrown during disposal.
        await disposeTask;
    }

    [Fact]
    public async Task DoesNotDisposeTwice()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(LocalEvaluationResponse);

        var client = container.Activate<PostHogClient>();
        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        await Task.WhenAll(
            client.DisposeAsync().AsTask(),
            client.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task CompletesGracefullyWhenPollingNeverStarted()
    {
        var container = new TestContainer();
        var client = container.Activate<PostHogClient>();

        // Dispose without ever calling LoadFeatureFlagsAsync.
        await client.DisposeAsync();
    }
}

public class TheUnresolvableFlagWarning
{
    const string CheckoutWithExperienceContinuity = """
        {"id": 2, "key": "checkout", "active": true, "ensure_experience_continuity": true,
         "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}
        """;

    static string Flag(string key, string filter = "", bool experienceContinuity = false, int rolloutPercentage = 100) => $$$"""
        {"id": 1, "key": "{{{key}}}", "active": true, "ensure_experience_continuity": {{{(experienceContinuity ? "true" : "false")}}},
         "filters": {"groups": [{"properties": [{{{filter}}}], "rollout_percentage": {{{rolloutPercentage}}}}]}}
        """;

    static string Definitions(params string[] flags) => $$$"""{"flags": [{{{string.Join(", ", flags)}}}], "cohorts": {}}""";

    static (TestContainer Container, PostHogClient Client, FakeHttpMessageHandler.RequestHandler FlagsHandler) CreateClient()
    {
        var container = new TestContainer("fake-personal-api-key");
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {}}""");
        return (container, container.Activate<PostHogClient>(), flagsHandler);
    }

    static async Task LoadAsync(TestContainer container, PostHogClient client, string definitions)
    {
        var handler = container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(definitions, "\"definitions\"");
        await client.LoadFeatureFlagsAsync(CancellationToken.None);
        Assert.Single(handler.ReceivedRequests);
    }

    static List<string> GetWarnings(TestContainer container, string reason) =>
        container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning)
            .Select(e => e.Message ?? string.Empty)
            .Where(message => message.Contains($"(reason: {reason})", StringComparison.Ordinal))
            .ToList();

    [Theory]
    [InlineData("unchanged definitions")]
    [InlineData("304 not modified")]
    public async Task LoadingDefinitionThatLocalEvaluationNeverResolvesLogsOneWarning(string refreshResult)
    {
        var (container, client, flagsHandler) = CreateClient();
        var definitions = Definitions(
            CheckoutWithExperienceContinuity,
            Flag("static-cohort", """{"key": "id", "type": "cohort", "value": 999}"""),
            Flag("missing-dependency", """{"key": "missing", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["missing"]}"""));
        await LoadAsync(container, client, definitions);

        if (refreshResult == "304 not modified")
        {
            var notModified = container.FakeHttpMessageHandler.AddLocalEvaluationNotModifiedResponse();
            await client.LoadFeatureFlagsAsync(CancellationToken.None);
            Assert.Single(notModified.ReceivedRequests);
        }
        else
        {
            await LoadAsync(container, client, definitions);
        }

        var warning = Assert.Single(GetWarnings(container, "experience_continuity"));
        Assert.Contains("checkout", warning, StringComparison.Ordinal);
        Assert.Single(GetWarnings(container, "unsupported_definition"));
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    static string WithRuntime(string flag, string? runtimeJson) => runtimeJson is null
        ? flag
        : flag.Insert(1, $"\"evaluation_runtime\": {runtimeJson}, ");

    static string RuntimeDefinitions(string? runtimeJson) => Definitions(
        WithRuntime(CheckoutWithExperienceContinuity, runtimeJson),
        WithRuntime(Flag("static-cohort", """{"key": "id", "type": "cohort", "value": 999}"""), runtimeJson));

    [Theory]
    [InlineData("\"client\"", 0)]
    [InlineData("\"server\"", 1)]
    [InlineData("\"all\"", 1)]
    [InlineData("null", 1)]
    [InlineData(null, 1)]
    [InlineData("\"Client\"", 1)]
    [InlineData("\"future\"", 1)]
    [InlineData("\"\"", 1)]
    public async Task RuntimeExcludesOnlyExactClientFromBothWarningReasons(string? runtimeJson, int expectedWarnings)
    {
        var (container, client, flagsHandler) = CreateClient();
        await using var disposableClient = client;
        var definitions = RuntimeDefinitions(runtimeJson);
        await LoadAsync(container, client, definitions);
        await LoadAsync(container, client, definitions);
        var notModified = container.FakeHttpMessageHandler.AddLocalEvaluationNotModifiedResponse();
        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        Assert.Single(notModified.ReceivedRequests);
        Assert.Empty(flagsHandler.ReceivedRequests);
        foreach (var (reason, key) in new[] { ("experience_continuity", "checkout"), ("unsupported_definition", "static-cohort") })
        {
            var warnings = GetWarnings(container, reason);
            Assert.Equal(expectedWarnings, warnings.Count);
            Assert.All(warnings, warning => Assert.Contains($": {key}.", warning, StringComparison.Ordinal));
        }
        Assert.Equal(expectedWarnings * 2, container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning).Count);
    }

    [Theory]
    [InlineData("\"client\"", "client")]
    [InlineData("\"server\"", "server")]
    [InlineData("\"all\"", "all")]
    [InlineData("null", null)]
    [InlineData(null, null)]
    [InlineData("\"Client\"", "Client")]
    [InlineData("\"future\"", "future")]
    [InlineData("\"\"", "")]
    public void RuntimeMetadataSurvivesJsonDecodingAndParticipatesInRecordEquality(string? runtimeJson, string? expected)
    {
        var definitions = RuntimeDefinitions(runtimeJson);
        var decoded = JsonSerializer.Deserialize<LocalEvaluationApiResult>(definitions, JsonSerializerHelper.Options)!;
        var repeated = JsonSerializer.Deserialize<LocalEvaluationApiResult>(definitions, JsonSerializerHelper.Options)!;

        Assert.Equal(decoded, repeated);
        Assert.All(decoded.Flags, flag =>
        {
            Assert.Equal(expected, flag.EvaluationRuntime);
            Assert.Equal(flag, flag with { EvaluationRuntime = expected });
            Assert.Equal(flag.GetHashCode(), (flag with { EvaluationRuntime = expected }).GetHashCode());
            Assert.NotEqual(flag, flag with { EvaluationRuntime = "different-runtime" });
        });
    }

    [Theory]
    [InlineData("\"device_id\"")]
    [InlineData("\"distinct_id\"")]
    public async Task UnchangedFlagWithBucketingIdentifierLogsWarningOnceAcrossRefreshes(string bucketingIdentifierJson)
    {
        var container = new TestContainer("fake-personal-api-key");
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {}}""");
        await using var client = container.Activate<PostHogClient>();
        var definitions = $$$"""
            {"flags": [{"id": 1, "key": "static-cohort", "active": true, "bucketing_identifier": {{{bucketingIdentifierJson}}},
             "filters": {"groups": [{"properties": [{"key": "id", "type": "cohort", "value": 999}], "rollout_percentage": 100}]}}],
             "cohorts": {}}
            """;

        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(definitions, "\"definitions\"");
        await client.LoadFeatureFlagsAsync(CancellationToken.None);
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(definitions, "\"definitions\"");
        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        var warnings = container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning)
            .Select(e => e.Message ?? string.Empty)
            .Where(m => m.Contains("(reason: unsupported_definition)", StringComparison.Ordinal))
            .ToList();
        var warning = Assert.Single(warnings);
        Assert.Contains("static-cohort", warning, StringComparison.Ordinal);
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Theory]
    [InlineData("\"device_id\"", "device_id")]
    [InlineData("\"distinct_id\"", "distinct_id")]
    [InlineData("1", null)]
    [InlineData("null", null)]
    public void BucketingIdentifierParticipatesInRecordEquality(string bucketingIdentifierJson, string? expected)
    {
        var definitions = $$$"""
            {"flags": [{"key": "flag", "active": true, "bucketing_identifier": {{{bucketingIdentifierJson}}},
             "filters": {"bucketing_identifier": {{{bucketingIdentifierJson}}}, "groups": [{"properties": [], "rollout_percentage": 100}]}}]}
            """;
        var decoded = JsonSerializer.Deserialize<LocalEvaluationApiResult>(definitions, JsonSerializerHelper.Options)!;
        var repeated = JsonSerializer.Deserialize<LocalEvaluationApiResult>(definitions, JsonSerializerHelper.Options)!;

        var flag = Assert.Single(decoded.Flags);
        Assert.Equal(expected, flag.BucketingIdentifier);
        Assert.Equal(expected, flag.Filters!.BucketingIdentifier);
        Assert.Equal(flag, Assert.Single(repeated.Flags));
        Assert.Equal(flag.GetHashCode(), (flag with { BucketingIdentifier = expected }).GetHashCode());
        Assert.NotEqual(flag, flag with { BucketingIdentifier = "different" });
        Assert.NotEqual(flag, flag with { Filters = flag.Filters with { BucketingIdentifier = "different" } });
    }

    [Fact]
    public async Task RuntimeMixedDefinitionsWarnWithOnlyEligibleCountsAndNames()
    {
        var (container, client, flagsHandler) = CreateClient();
        await using var disposableClient = client;
        var definitions = Definitions(
            WithRuntime(Flag("client-continuity", experienceContinuity: true), "\"client\""),
            WithRuntime(Flag("server-continuity", experienceContinuity: true), "\"server\""),
            WithRuntime(Flag("all-continuity", experienceContinuity: true), "\"all\""),
            WithRuntime(Flag("client-cohort", """{"key": "id", "type": "cohort", "value": 999}"""), "\"client\""),
            WithRuntime(Flag("null-cohort", """{"key": "id", "type": "cohort", "value": 999}"""), "null"),
            Flag("legacy-cohort", """{"key": "id", "type": "cohort", "value": 999}"""));
        await LoadAsync(container, client, definitions);
        await LoadAsync(container, client, definitions);

        var continuity = Assert.Single(GetWarnings(container, "experience_continuity"));
        Assert.Contains("2 flag(s)", continuity, StringComparison.Ordinal);
        Assert.Contains(": server-continuity, all-continuity.", continuity, StringComparison.Ordinal);
        var unsupported = Assert.Single(GetWarnings(container, "unsupported_definition"));
        Assert.Contains("2 flag(s)", unsupported, StringComparison.Ordinal);
        Assert.Contains(": null-cohort, legacy-cohort.", unsupported, StringComparison.Ordinal);
        Assert.DoesNotContain("client-", continuity, StringComparison.Ordinal);
        Assert.DoesNotContain("client-", unsupported, StringComparison.Ordinal);
        Assert.Equal(2, container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning).Count);
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Theory]
    [InlineData("\"server\"")]
    [InlineData("\"all\"")]
    [InlineData("null")]
    [InlineData(null)]
    public async Task RuntimeReturningFromClientToOriginalDefinitionWarnsAgain(string? runtimeJson)
    {
        var (container, client, flagsHandler) = CreateClient();
        await using var disposableClient = client;
        var original = RuntimeDefinitions(runtimeJson);
        await LoadAsync(container, client, original);
        await LoadAsync(container, client, original);
        await LoadAsync(container, client, RuntimeDefinitions("\"client\""));
        await LoadAsync(container, client, RuntimeDefinitions("\"client\""));
        Assert.Single(GetWarnings(container, "experience_continuity"));
        Assert.Single(GetWarnings(container, "unsupported_definition"));

        await LoadAsync(container, client, original);
        await LoadAsync(container, client, original);
        container.FakeHttpMessageHandler.AddLocalEvaluationNotModifiedResponse();
        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        Assert.Equal(2, GetWarnings(container, "experience_continuity").Count);
        Assert.Equal(2, GetWarnings(container, "unsupported_definition").Count);
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task RuntimeClientDefinitionsKeepLocalValuesAndUnresolvedReasons()
    {
        var (container, client, flagsHandler) = CreateClient();
        await using var disposableClient = client;
        await LoadAsync(container, client, Definitions(
            WithRuntime(Flag("client-flag"), "\"client\""),
            WithRuntime(CheckoutWithExperienceContinuity, "\"client\""),
            WithRuntime(Flag("static-cohort", """{"key": "id", "type": "cohort", "value": 999}"""), "\"client\"")));

        var snapshot = await client.EvaluateFlagsAsync(
            "user-123", new FeatureFlagOptions { OnlyEvaluateLocally = true }, CancellationToken.None);

        Assert.Equal("client-flag", Assert.Single(snapshot.Keys));
        Assert.True(snapshot.IsEnabled("client-flag"));
        Assert.Equal(2, snapshot.UnresolvedFlags.Count);
        Assert.Equal(UnresolvedFlagReason.ExperienceContinuity, snapshot.UnresolvedFlags["checkout"]);
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, snapshot.UnresolvedFlags["static-cohort"]);
        Assert.Empty(flagsHandler.ReceivedRequests);
        Assert.Empty(GetWarnings(container, "experience_continuity"));
        Assert.Empty(GetWarnings(container, "unsupported_definition"));
    }

    [Fact]
    public async Task DefinitionTheWarningCannotReadDoesNotBreakLoadingOrFlagCalls()
    {
        var (container, client, flagsHandler) = CreateClient();
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(
            Definitions(
                Flag("malformed", """{"key": null, "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["resolvable"]}"""),
                Flag("resolvable")),
            "\"definitions\"");

        var flags = await client.EvaluateFlagsAsync(
            "user-123",
            new FeatureFlagOptions { FlagKeysToEvaluate = ["resolvable"] },
            CancellationToken.None);

        Assert.True(flags.IsEnabled("resolvable"));
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task ChangedDefinitionThatLocalEvaluationNeverResolvesLogsTheWarningAgain()
    {
        var (container, client, _) = CreateClient();
        await LoadAsync(container, client, Definitions(Flag("checkout", experienceContinuity: true)));
        await LoadAsync(container, client, Definitions(Flag("checkout", experienceContinuity: true, rolloutPercentage: 50)));

        var warnings = GetWarnings(container, "experience_continuity");
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, warning => Assert.Contains("checkout", warning, StringComparison.Ordinal));
    }

    [Fact]
    public async Task WarnsOncePerReasonAboutDefinitionCausesOnly()
    {
        var (container, client, _) = CreateClient();

        await LoadAsync(container, client, Definitions(
            Flag("experience-continuity", experienceContinuity: true),
            Flag("static-cohort", """{"key": "id", "type": "cohort", "value": 999}"""),
            Flag("unknown-operator", """{"key": "plan", "type": "person", "value": "pro", "operator": "operator_from_the_future"}"""),
            Flag("missing-dependency", """{"key": "missing", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["missing"]}"""),
            Flag("circular-dependency", """{"key": "resolvable", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": []}"""),
            Flag("unresolved-dependency", """{"key": "experience-continuity", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["experience-continuity"]}"""),
            Flag("missing-context", """{"key": "plan", "type": "person", "value": "pro", "operator": "exact"}"""),
            Flag("resolvable")));

        var experienceContinuity = Assert.Single(GetWarnings(container, "experience_continuity"));
        Assert.Contains(": experience-continuity.", experienceContinuity, StringComparison.Ordinal);
        var unsupportedDefinition = Assert.Single(GetWarnings(container, "unsupported_definition"));
        Assert.Contains(
            ": static-cohort, unknown-operator, missing-dependency, circular-dependency.",
            unsupportedDefinition,
            StringComparison.Ordinal);
        Assert.Equal(2, container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning).Count);
    }

    [Fact]
    public async Task DoesNotWarnAboutFlagsWithAHoldout()
    {
        var (container, client, _) = CreateClient();

        await LoadAsync(container, client, """
            {"flags": [
                {"id": 1, "key": "holdout", "active": true, "filters": {"holdout": {"id": 7, "exclusion_percentage": 50},
                 "groups": [{"properties": [], "rollout_percentage": 100}]}},
                {"id": 2, "key": "holdout-zero", "active": true, "filters": {"holdout": {"id": 8, "exclusion_percentage": 0},
                 "groups": [{"properties": [], "rollout_percentage": 100}]}}
            ], "cohorts": {}}
            """);

        Assert.Empty(GetWarnings(container, "unsupported_definition"));
    }

    [Fact]
    public async Task FlagThatLeavesAndReturnsLogsTheWarningAgain()
    {
        var (container, client, _) = CreateClient();
        await LoadAsync(container, client, Definitions(CheckoutWithExperienceContinuity, Flag("resolvable")));
        await LoadAsync(container, client, Definitions(Flag("resolvable")));
        await LoadAsync(container, client, Definitions(CheckoutWithExperienceContinuity, Flag("resolvable")));

        Assert.Equal(2, GetWarnings(container, "experience_continuity").Count);
    }

    [Fact]
    public async Task FlagThatBecomesResolvableAndThenUnresolvableLogsTheWarningAgain()
    {
        var (container, client, _) = CreateClient();
        await LoadAsync(container, client, Definitions(Flag("checkout", experienceContinuity: true)));
        await LoadAsync(container, client, Definitions(Flag("checkout")));
        await LoadAsync(container, client, Definitions(Flag("checkout", experienceContinuity: true)));

        Assert.Equal(2, GetWarnings(container, "experience_continuity").Count);
    }

    [Fact]
    public async Task ChangedReasonLogsTheNewReason()
    {
        var (container, client, _) = CreateClient();
        await LoadAsync(container, client, Definitions(Flag("checkout", experienceContinuity: true)));
        await LoadAsync(container, client, Definitions(Flag("checkout", """{"key": "id", "type": "cohort", "value": 999}""")));

        Assert.Single(GetWarnings(container, "experience_continuity"));
        Assert.Contains("checkout", Assert.Single(GetWarnings(container, "unsupported_definition")), StringComparison.Ordinal);
    }
}

public class TheFeatureFlagPollInterval
{
    const string Definitions = """{"flags": [], "cohorts": {}}""";
    const string BetaUiDefinitions =
        """{"flags": [{"id": 1, "key": "beta-ui", "active": true, "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}]}""";

    static TestContainer CreateContainer(TimeSpan? pollInterval) => new(services =>
        services.Configure<PostHogOptions>(options =>
        {
            options.SecretKey = "fake-personal-api-key";
            if (pollInterval is { } interval)
            {
                options.FeatureFlagPollInterval = interval;
            }
        }));

    // Queues a local evaluation response and returns a task that completes when it is requested.
    static Task<bool> ExpectLocalEvaluationRequest(TestContainer container)
    {
        var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            () =>
            {
                requested.TrySetResult(true);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Definitions, System.Text.Encoding.UTF8, "application/json")
                });
            });
        return requested.Task;
    }

    static async Task<bool> WasRequested(Task<bool> request, TimeSpan wait) =>
        await Task.WhenAny(request, Task.Delay(wait)) == request;

    static List<LogEvent> GetBelowMinimumWarnings(TestContainer container) =>
        container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning)
            .Where(e => e.EventId.Id == 504)
            .ToList();

    static List<LogEvent> GetPollingDisabledWarnings(TestContainer container) =>
        container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning)
            .Where(e => e.EventId.Id == 505)
            .ToList();

    // Fails every local evaluation request with a 503 and counts them.
    static Func<int> FailLocalEvaluationRequests(TestContainer container)
    {
        var count = 0;
        for (var i = 0; i < 20; i++)
        {
            container.FakeHttpMessageHandler.AddResponse(
                FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
                HttpMethod.Get,
                () =>
                {
                    Interlocked.Increment(ref count);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                });
        }
        return () => Volatile.Read(ref count);
    }

    static Task<FeatureFlagEvaluations> ReadFlagAsync(PostHogClient client) =>
        client.EvaluateFlagsAsync("person", new FeatureFlagOptions { OnlyEvaluateLocally = true }, CancellationToken.None);

    [Fact]
    public void DefaultsToThirtySeconds() =>
        Assert.Equal(TimeSpan.FromSeconds(30), new PostHogOptions().FeatureFlagPollInterval);

    [Theory]
    [InlineData(null, 30)] // The default.
    [InlineData(5_000, 5)]
    [InlineData(10_000, 10)]
    [InlineData(1, 5)] // Below the minimum.
    [InlineData(4_999, 5)]
    [InlineData(-1_000, 5)] // Negative.
    public async Task PollsAtTheEffectiveInterval(int? pollIntervalMs, int expectedSeconds)
    {
        var container = CreateContainer(pollIntervalMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        await using var client = container.Activate<PostHogClient>();
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(Definitions);
        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        var poll = ExpectLocalEvaluationRequest(container);
        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(expectedSeconds) - TimeSpan.FromMilliseconds(1));
        Assert.False(await WasRequested(poll, TimeSpan.FromMilliseconds(100)));

        container.FakeTimeProvider.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(await WasRequested(poll, TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4_999)]
    [InlineData(-2)] // -1 ms is Timeout.InfiniteTimeSpan, which disables polling.
    [InlineData(-30_000)]
    public async Task IntervalBelowTheMinimumLogsOneWarning(int pollIntervalMs)
    {
        var container = CreateContainer(TimeSpan.FromMilliseconds(pollIntervalMs));
        await using var client = container.Activate<PostHogClient>();

        var warning = Assert.Single(GetBelowMinimumWarnings(container));
        Assert.Contains("raised to 00:00:05", warning.Message, StringComparison.Ordinal);

        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(Definitions);
        await client.LoadFeatureFlagsAsync(CancellationToken.None);
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(Definitions);
        await client.LoadFeatureFlagsAsync(CancellationToken.None);
        Assert.Single(GetBelowMinimumWarnings(container));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)] // Timeout.InfiniteTimeSpan.
    [InlineData(5_000)]
    public async Task IntervalAtOrAboveTheMinimumOrZeroDoesNotWarn(int? pollIntervalMs)
    {
        var container = CreateContainer(pollIntervalMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        await using var client = container.Activate<PostHogClient>();

        Assert.Empty(GetBelowMinimumWarnings(container));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)] // Timeout.InfiniteTimeSpan.
    public async Task DisabledPollingLogsOneWarning(int pollIntervalMs)
    {
        var container = CreateContainer(TimeSpan.FromMilliseconds(pollIntervalMs));
        await using var client = container.Activate<PostHogClient>();
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(Definitions);
        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        var warning = Assert.Single(GetPollingDisabledWarnings(container));
        Assert.Contains("automatic flag definition polling is disabled", warning.Message, StringComparison.Ordinal);
        Assert.Contains("LoadFeatureFlagsAsync", warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "active")]
    [InlineData(5_000, "active")]
    [InlineData(0, "disabled")]
    [InlineData(-1, "disabled")] // Timeout.InfiniteTimeSpan.
    public async Task ManualLoadDebugLogReportsThePollingState(int? pollIntervalMs, string expectedPollingStatus)
    {
        var container = CreateContainer(pollIntervalMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        await using var client = container.Activate<PostHogClient>();
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(Definitions);

        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        var loaded = Assert.Single(
            container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Debug),
            e => e.EventId.Id == 16);
        Assert.EndsWith($"polling {expectedPollingStatus}", loaded.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(5_000)]
    public async Task EnabledPollingDoesNotLogThatPollingIsDisabled(int? pollIntervalMs)
    {
        var container = CreateContainer(pollIntervalMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null);
        await using var client = container.Activate<PostHogClient>();

        Assert.Empty(GetPollingDisabledWarnings(container));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)] // Timeout.InfiniteTimeSpan.
    public async Task DisabledPollingKeepsInitialLoadAndManualReload(int pollIntervalMs)
    {
        var container = CreateContainer(TimeSpan.FromMilliseconds(pollIntervalMs));
        await using var client = container.Activate<PostHogClient>();
        var remote = container.FakeHttpMessageHandler.AddFlagsResponse("""{"flags": {}}""");

        // The initial load happens on first use.
        var initialLoad = container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """{"flags": [{"id": 1, "key": "test", "active": true, "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}]}""");
        var flags = await client.EvaluateFlagsAsync("person", new FeatureFlagOptions { OnlyEvaluateLocally = true }, CancellationToken.None);
        Assert.True(flags.IsEnabled("test"));
        Assert.Single(initialLoad.ReceivedRequests);
        Assert.Empty(remote.ReceivedRequests);

        // No recurring fetch.
        var poll = ExpectLocalEvaluationRequest(container);
        container.FakeTimeProvider.Advance(TimeSpan.FromHours(1));
        Assert.False(await WasRequested(poll, TimeSpan.FromMilliseconds(100)));

        // Manual reload still fetches.
        await client.LoadFeatureFlagsAsync(CancellationToken.None);
        Assert.True(poll.IsCompleted);

        var nextPoll = ExpectLocalEvaluationRequest(container);
        container.FakeTimeProvider.Advance(TimeSpan.FromHours(1));
        Assert.False(await WasRequested(nextPoll, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task DisabledPollingRetriesAFailedFirstLoadOnReadsWithABackoff()
    {
        var container = CreateContainer(TimeSpan.Zero);
        await using var client = container.Activate<PostHogClient>();
        var requests = FailLocalEvaluationRequests(container);

        // The first read is the initial load, and it fails.
        await ReadFlagAsync(client);
        Assert.Equal(1, requests());

        for (var i = 0; i < 20; i++)
        {
            await ReadFlagAsync(client);
        }
        Assert.Equal(1, requests());

        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(5));
        await ReadFlagAsync(client);
        Assert.Equal(2, requests());

        // The backoff doubled to 10 seconds.
        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(5));
        await ReadFlagAsync(client);
        Assert.Equal(2, requests());

        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(5));
        await ReadFlagAsync(client);
        Assert.Equal(3, requests());

        // 20s, then 40s, then capped at 60s.
        foreach (var backoff in new[] { 20, 40, 60, 60 })
        {
            var before = requests();
            container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(backoff) - TimeSpan.FromMilliseconds(1));
            await ReadFlagAsync(client);
            Assert.Equal(before, requests());
            container.FakeTimeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await ReadFlagAsync(client);
            Assert.Equal(before + 1, requests());
        }
    }

    [Fact]
    public async Task DisabledPollingRetriesAQuotaLimitedFirstLoadOnReadsWithABackoff()
    {
        var container = CreateContainer(TimeSpan.Zero);
        await using var client = container.Activate<PostHogClient>();
        var requests = new List<FakeHttpMessageHandler.RequestHandler>();
        for (var i = 0; i < 20; i++)
        {
            requests.Add(container.FakeHttpMessageHandler.AddLocalEvaluationQuotaLimitedResponse());
        }
        int RequestCount() => requests.Count(r => r.ReceivedRequests.Count > 0);

        // The first read is the initial load, and it fails.
        await ReadFlagAsync(client);
        Assert.Equal(1, RequestCount());

        for (var i = 0; i < 20; i++)
        {
            await ReadFlagAsync(client);
        }
        Assert.Equal(1, RequestCount());

        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(5));
        await ReadFlagAsync(client);
        Assert.Equal(2, RequestCount());

        // The backoff doubled to 10 seconds.
        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(5));
        await ReadFlagAsync(client);
        Assert.Equal(2, RequestCount());

        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(5));
        await ReadFlagAsync(client);
        Assert.Equal(3, RequestCount());

        // 20s, then 40s, then capped at 60s.
        foreach (var backoff in new[] { 20, 40, 60, 60 })
        {
            var before = RequestCount();
            container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(backoff) - TimeSpan.FromMilliseconds(1));
            await ReadFlagAsync(client);
            Assert.Equal(before, RequestCount());
            container.FakeTimeProvider.Advance(TimeSpan.FromMilliseconds(1));
            await ReadFlagAsync(client);
            Assert.Equal(before + 1, RequestCount());
        }
    }

    [Fact]
    public async Task DisabledPollingStopsReadRetriesAfterASuccessfulRetry()
    {
        var container = CreateContainer(TimeSpan.Zero);
        await using var client = container.Activate<PostHogClient>();
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await client.LoadFeatureFlagsAsync(CancellationToken.None); // The startup attempt fails.

        var load = container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """{"flags": [{"id": 1, "key": "beta-ui", "active": true, "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}]}""");
        Assert.False((await ReadFlagAsync(client)).IsEnabled("beta-ui")); // Still in the backoff.
        Assert.Empty(load.ReceivedRequests);

        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(5));
        Assert.True((await ReadFlagAsync(client)).IsEnabled("beta-ui"));
        Assert.Single(load.ReceivedRequests);

        var requests = FailLocalEvaluationRequests(container);
        container.FakeTimeProvider.Advance(TimeSpan.FromMinutes(30));
        Assert.True((await ReadFlagAsync(client)).IsEnabled("beta-ui"));
        Assert.Equal(0, requests());
    }

    [Fact]
    public async Task DisabledPollingManualReloadIsNotLimitedByTheReadRetryBackoff()
    {
        var container = CreateContainer(TimeSpan.Zero);
        await using var client = container.Activate<PostHogClient>();
        var requests = FailLocalEvaluationRequests(container);
        await ReadFlagAsync(client);
        Assert.Equal(1, requests());

        await client.LoadFeatureFlagsAsync(CancellationToken.None);
        await client.LoadFeatureFlagsAsync(CancellationToken.None);
        Assert.Equal(3, requests());
    }

    // Queues a local evaluation response that enables beta-ui once released.
    static (Task Requested, TaskCompletionSource<bool> Release) DelayLocalEvaluationResponse(TestContainer container)
    {
        var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            async () =>
            {
                requested.TrySetResult(true);
                await release.Task;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"flags": [{"id": 1, "key": "beta-ui", "active": true, "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}]}""",
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });
        return (requested.Task, release);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)] // Timeout.InfiniteTimeSpan.
    public async Task DisabledPollingConcurrentReadsAwaitTheInFlightLoad(int pollIntervalMs)
    {
        var container = CreateContainer(TimeSpan.FromMilliseconds(pollIntervalMs));
        await using var client = container.Activate<PostHogClient>();
        var (requested, release) = DelayLocalEvaluationResponse(container);

        var first = ReadFlagAsync(client);
        await requested;
        var second = ReadFlagAsync(client);
        Assert.False(second.IsCompleted);
        release.SetResult(true);

        Assert.True((await first).IsEnabled("beta-ui"));
        Assert.True((await second).IsEnabled("beta-ui"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)] // Timeout.InfiniteTimeSpan.
    public async Task DisabledPollingReadAwaitsAnInFlightManualInitialLoad(int pollIntervalMs)
    {
        var container = CreateContainer(TimeSpan.FromMilliseconds(pollIntervalMs));
        await using var client = container.Activate<PostHogClient>();
        var (requested, release) = DelayLocalEvaluationResponse(container);
        var extraRequests = FailLocalEvaluationRequests(container);

        var manualLoad = client.LoadFeatureFlagsAsync(CancellationToken.None);
        await requested;
        var read = ReadFlagAsync(client);
        Assert.False(read.IsCompleted);
        release.SetResult(true);

        await manualLoad;
        Assert.True((await read).IsEnabled("beta-ui"));
        Assert.Equal(0, extraRequests());
    }

    [Fact]
    public async Task DisabledPollingManualReloadJoinsTheInFlightLoadOfARead()
    {
        var container = CreateContainer(TimeSpan.Zero);
        using var httpClient = new HttpClient(container.FakeHttpMessageHandler);
        using var apiClient = container.Activate<PostHogApiClient>(httpClient);
        await using var loader = container.Activate<LocalFeatureFlagsLoader>(apiClient);
        var (requested, release) = DelayLocalEvaluationResponse(container);
        var extraRequests = FailLocalEvaluationRequests(container);

        var read = loader.GetFeatureFlagsForLocalEvaluationAsync(CancellationToken.None).AsTask();
        await requested;
        var reload = loader.RefreshAsync(CancellationToken.None).AsTask();
        await Task.Delay(50);
        Assert.False(reload.IsCompleted);
        Assert.Equal(0, extraRequests());

        release.SetResult(true);
        var loaded = await read.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
        Assert.NotNull(loaded);
        Assert.Same(loaded, await reload.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System));
        Assert.Equal(0, extraRequests());
    }

    [Fact]
    public async Task DisabledPollingReadThatJoinedACancelledManualReloadGetsItsDefinitions()
    {
        var container = CreateContainer(TimeSpan.Zero);
        using var httpClient = new HttpClient(container.FakeHttpMessageHandler);
        using var apiClient = container.Activate<PostHogApiClient>(httpClient);
        await using var loader = container.Activate<LocalFeatureFlagsLoader>(apiClient);
        var (requested, release) = DelayLocalEvaluationResponse(container);
        var extraRequests = FailLocalEvaluationRequests(container);

        using var cts = new CancellationTokenSource();
        var reload = loader.RefreshAsync(cts.Token).AsTask();
        await requested;
        var read = loader.GetFeatureFlagsForLocalEvaluationAsync(CancellationToken.None).AsTask();

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reload.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System));
        Assert.False(read.IsCompleted);

        release.SetResult(true);
        Assert.NotNull(await read.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System));
        Assert.Equal(0, extraRequests());
    }

    [Fact]
    public async Task DisabledPollingReadRetryAfterAnotherLoadSucceededDoesNotRequestAgain()
    {
        var container = CreateContainer(TimeSpan.Zero);
        using var httpClient = new HttpClient(container.FakeHttpMessageHandler);
        using var apiClient = container.Activate<PostHogApiClient>(httpClient);
        await using var loader = container.Activate<LocalFeatureFlagsLoader>(apiClient);
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(Definitions);
        var loaded = await loader.GetFeatureFlagsForLocalEvaluationAsync(CancellationToken.None);
        Assert.NotNull(loaded);
        var requests = FailLocalEvaluationRequests(container);

        // A read that saw no definitions reaches the retry only after another load has succeeded.
        Assert.Same(loaded, await loader.LoadOnceAtATimeAsync(isManualReload: false, CancellationToken.None));
        Assert.Equal(0, requests());
    }

    [Fact]
    public async Task DisabledPollingDoesNotHoldTheLoadStateLockWhileStartingTheRequest()
    {
        var container = CreateContainer(Timeout.InfiniteTimeSpan);
        await using var client = container.Activate<PostHogClient>();
        var enteredHandler = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            () =>
            {
                // Blocks synchronously, like a DelegatingHandler doing work before its first await.
                enteredHandler.TrySetResult(true);
#pragma warning disable CA1849 // The synchronous block is the behavior under test.
                releaseHandler.Task.Wait(TimeSpan.FromSeconds(5));
#pragma warning restore CA1849
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(Definitions, System.Text.Encoding.UTF8, "application/json")
                });
            });

        var first = Task.Run(() => ReadFlagAsync(client));
        await enteredHandler.Task;

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var second = Task.Run(() => client.EvaluateFlagsAsync("person", new FeatureFlagOptions { OnlyEvaluateLocally = true }, cts.Token));
        var completedPromptly = await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(2))) == second;

        releaseHandler.SetResult(true);
        await first.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
        Assert.True(completedPromptly, "A cancelled read was blocked while another read started the request.");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }

    [Fact]
    public async Task DisabledPollingQuotaLimitedLoadOfACancelledReadDoesNotRaiseUnobservedTaskException()
    {
        var unobserved = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            lock (unobserved)
            {
                unobserved.Add(e.Exception!);
            }
            e.SetObserved();
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var container = CreateContainer(Timeout.InfiniteTimeSpan);
            await using var client = container.Activate<PostHogClient>();
            var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var responded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            container.FakeHttpMessageHandler.AddResponse(
                FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
                HttpMethod.Get,
                async () =>
                {
                    requested.TrySetResult(true);
                    await release.Task;
                    responded.TrySetResult(true);
                    return new HttpResponseMessage(HttpStatusCode.PaymentRequired)
                    {
                        Content = new StringContent(
                            """{"type": "quota_limited", "detail": "quota"}""",
                            System.Text.Encoding.UTF8,
                            "application/json")
                    };
                });

            await RunCancelledReadAsync(client, requested.Task, release);
            await responded.Task;
            await Task.Delay(100);
            for (var i = 0; i < 8; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(25);
            }
            lock (unobserved)
            {
                Assert.Empty(unobserved);
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    // Kept out of the caller so the read's task is unreachable when the caller collects garbage.
    static async Task RunCancelledReadAsync(PostHogClient client, Task requested, TaskCompletionSource<bool> release)
    {
        using var cts = new CancellationTokenSource();
        var read = client.EvaluateFlagsAsync("person", new FeatureFlagOptions { OnlyEvaluateLocally = true }, cts.Token);
        await requested;
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        release.SetResult(true);
    }

    [Fact]
    public async Task DisabledPollingDisposeCancelsTheLoadOfACancelledRead()
    {
        var container = CreateContainer(Timeout.InfiniteTimeSpan);
        var client = container.Activate<PostHogClient>();
        var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            async cancellationToken =>
            {
                requested.TrySetResult(true);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    loadCancelled.TrySetResult(true);
                    throw;
                }
                throw new InvalidOperationException("Unreachable");
            });

        using var readCts = new CancellationTokenSource();
        var read = client.EvaluateFlagsAsync("person", new FeatureFlagOptions { OnlyEvaluateLocally = true }, readCts.Token);
        await requested.Task;
        await readCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);

        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);
        Assert.True(loadCancelled.Task.IsCompleted);
        await Task.Delay(50);
        Assert.Empty(container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Error));
    }

    // Queues a local evaluation response that never completes until its request is cancelled.
    static Task<bool> HoldLocalEvaluationResponseUntilCancelled(TestContainer container)
    {
        var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            async cancellationToken =>
            {
                requested.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Unreachable");
            });
        return requested.Task;
    }

    [Fact]
    public async Task DisabledPollingDisposeOnASingleThreadedContextDuringAReadDoesNotDeadlock()
    {
        // The real scheduler, because the fake one runs the shared load inline on the caller's context.
        var container = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options =>
            {
                options.SecretKey = "fake-personal-api-key";
                options.FeatureFlagPollInterval = TimeSpan.Zero;
            });
            services.AddSingleton<ITaskScheduler>(new TaskRunTaskScheduler());
        });
        var client = container.Activate<PostHogClient>();
        var requested = HoldLocalEvaluationResponseUntilCancelled(container);

        // Like a UI thread: the context runs nothing posted to it while the thread is blocked in Dispose.
        var dispose = Task.Run(() =>
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new BlockedSynchronizationContext());
            try
            {
                _ = ReadFlagAsync(client);
#pragma warning disable CA1849 // The blocked thread is the behavior under test.
                requested.Wait(TimeSpan.FromSeconds(5));
#pragma warning restore CA1849
                client.Dispose();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        });

        var completed = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5))) == dispose;
        Assert.True(completed, "Dispose deadlocked waiting for a shared load that runs on the blocked context.");
        await dispose;
    }

    sealed class BlockedSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    [Fact]
    public async Task DisabledPollingReadWaitingOnTheSharedLoadDoesNotThrowWhenTheLoaderIsDisposed()
    {
        var container = CreateContainer(TimeSpan.Zero);
        using var httpClient = new HttpClient(container.FakeHttpMessageHandler);
        using var apiClient = container.Activate<PostHogApiClient>(httpClient);
        var loader = container.Activate<LocalFeatureFlagsLoader>(apiClient);
        var requested = HoldLocalEvaluationResponseUntilCancelled(container);

        var read = loader.GetFeatureFlagsForLocalEvaluationAsync(CancellationToken.None).AsTask();
        await requested;
        await loader.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

        Assert.Null(await read.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System));
    }

    [Fact]
    public async Task DisabledPollingCancelledLoadFeatureFlagsDoesNotBackOffSubsequentReads()
    {
        var container = CreateContainer(Timeout.InfiniteTimeSpan);
        await using var client = container.Activate<PostHogClient>();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.LoadFeatureFlagsAsync(cancelled.Token));

        var load = container.FakeHttpMessageHandler.AddLocalEvaluationResponse(BetaUiDefinitions);
        Assert.True((await ReadFlagAsync(client)).IsEnabled("beta-ui"));
        Assert.Single(load.ReceivedRequests);
    }

    [Fact]
    public async Task DisabledPollingClearLocalFlagsCacheResetsTheReadRetryBackoff()
    {
        var container = CreateContainer(Timeout.InfiniteTimeSpan);
        await using var client = container.Activate<PostHogClient>();
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await ReadFlagAsync(client);

        client.ClearLocalFlagsCache();

        var load = container.FakeHttpMessageHandler.AddLocalEvaluationResponse(BetaUiDefinitions);
        Assert.True((await ReadFlagAsync(client)).IsEnabled("beta-ui"));
        Assert.Single(load.ReceivedRequests);
    }

    [Fact]
    public async Task EnabledPollingRetriesAFailedFirstLoadOnEveryRead()
    {
        var container = CreateContainer(null);
        await using var client = container.Activate<PostHogClient>();
        var requests = FailLocalEvaluationRequests(container);

        for (var i = 0; i < 3; i++)
        {
            await ReadFlagAsync(client);
        }
        Assert.Equal(3, requests());
    }

    [Fact]
    public async Task ZeroDoesNotStartPollingAfterFailedRefresh()
    {
        var container = CreateContainer(TimeSpan.Zero);
        await using var client = container.Activate<PostHogClient>();

        container.FakeHttpMessageHandler.AddLocalEvaluationQuotaLimitedResponse();
        await client.LoadFeatureFlagsAsync(CancellationToken.None);
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            new HttpResponseMessage(HttpStatusCode.InternalServerError));
        await client.LoadFeatureFlagsAsync(CancellationToken.None);

        var poll = ExpectLocalEvaluationRequest(container);
        container.FakeTimeProvider.Advance(TimeSpan.FromHours(1));
        Assert.False(await WasRequested(poll, TimeSpan.FromMilliseconds(100)));
    }
}
