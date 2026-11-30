using System.Text.Json;
using PostHog;
using PostHog.Api;
using PostHog.Features;
using PostHog.Json;
using UnitTests.Fakes;

namespace FeatureEnrollmentTests;

static class EnrollmentFlags
{
    public const string EnrollmentKey = "$feature_enrollment/beta-feature";

    public static string Flag(
        string filters,
        string key = "beta-feature",
        bool active = true,
        bool experienceContinuity = false) => $$$"""
        {"key": "{{{key}}}", "active": {{{(active ? "true" : "false")}}},
         "ensure_experience_continuity": {{{(experienceContinuity ? "true" : "false")}}}, "filters": {{{filters}}}}
        """;

    public const string MatchEveryone = """{"properties": [], "rollout_percentage": 100}""";

    public const string Dependent = """
        {"key": "dependent", "active": true, "filters": {"groups": [{"properties": [
            {"key": "beta-feature", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["beta-feature"]}
        ], "rollout_percentage": 100}]}}
        """;

    public static string Definitions(params string[] flags) =>
        $$$"""{"flags": [{{{string.Join(",", flags)}}}], "group_type_mapping": {"0": "company"}, "cohorts": {}}""";

    public static LocalEvaluator CreateEvaluator(params string[] flags) =>
        new(JsonSerializer.Deserialize<LocalEvaluationApiResult>(Definitions(flags), JsonSerializerHelper.Options)!);

    public static Dictionary<string, object?> Enrollment(object? value) => new() { [EnrollmentKey] = value };

    public static Dictionary<string, object?> JsonEnrollment(string json) =>
        Enrollment(JsonDocument.Parse(json).RootElement.Clone());
}

public class TheLocalEvaluator
{
    static readonly string EnrollmentWithoutMatch = EnrollmentFlags.Flag(
        """{"feature_enrollment": true, "groups": [{"properties": [], "rollout_percentage": 0}]}""");

    static readonly string EnrollmentMatchingEveryone = EnrollmentFlags.Flag(
        $$"""{"feature_enrollment": true, "groups": [{{EnrollmentFlags.MatchEveryone}}]}""");

    [Theory]
    [InlineData("true")]
    [InlineData("\"true\"")]
    public void EnrolledPersonDoesNotNeedAMatchingCondition(string json)
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentWithoutMatch);

        Assert.True(evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.JsonEnrollment(json)).Value);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("\"true\"", true)]
    [InlineData("false", false)]
    [InlineData("null", false)]
    public void EnrollmentFromAJsonDocument(string json, bool enrolled)
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentWithoutMatch);
        using var document = JsonDocument.Parse(json);

        Assert.Equal(
            enrolled,
            evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(document)).Value);
    }

    [Fact]
    public void EnrolledPersonFromDotNetValues()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentWithoutMatch);

        Assert.True(evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(true)).Value);
        Assert.True(evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment("true")).Value);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("\"false\"")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("null")]
    [InlineData("\"True\"")]
    [InlineData("\"\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void PresentNonEnrolledValueOverridesMatchingTargeting(string json)
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentMatchingEveryone);

        Assert.False(evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.JsonEnrollment(json)).Value);
    }

    [Fact]
    public void NonEnrolledDotNetValuesOverrideMatchingTargeting()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentMatchingEveryone);

        foreach (var value in new object?[] { null, false, 1, "True", "" })
        {
            Assert.False(evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(value)).Value);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnrollmentTakesPrecedenceOverAHoldout(bool enrolled)
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentFlags.Flag($$"""
            {"feature_enrollment": true, "holdout": {"id": 727, "exclusion_percentage": 100},
             "groups": [{{EnrollmentFlags.MatchEveryone}}]}
            """));

        var result = evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(enrolled));

        Assert.False(result.IsString);
        Assert.Equal(enrolled, result.Value);
    }

    [Fact]
    public void InactiveEnrollmentFlagIsFalse()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentFlags.Flag(
            $$"""{"feature_enrollment": true, "groups": [{{EnrollmentFlags.MatchEveryone}}]}""",
            active: false));

        Assert.False(evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(true)).Value);
        Assert.False(evaluator.EvaluateFeatureFlag("beta-feature", "user").Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"feature_enrollment\": null,")]
    [InlineData("\"feature_enrollment\": false,")]
    [InlineData("\"feature_enrollment\": \"true\",")]
    public void InactiveEnrollmentMarkerKeepsOrdinaryTargeting(string marker)
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentFlags.Flag(
            $$"""{ {{marker}} "groups": [{{EnrollmentFlags.MatchEveryone}}]}"""));

        Assert.True(evaluator.EvaluateFeatureFlag("beta-feature", "user").Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BulkAndDependencyEvaluationUseTheEnrollmentValue(bool enrolled)
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentWithoutMatch, EnrollmentFlags.Dependent);

        var (results, fallbackToRemote, unresolved) = evaluator.EvaluateAllFlags(
            "user",
            personProperties: EnrollmentFlags.Enrollment(enrolled));

        Assert.False(fallbackToRemote);
        Assert.Empty(unresolved);
        Assert.Equal(enrolled, results["beta-feature"].IsEnabled);
        Assert.Equal(enrolled, results["dependent"].IsEnabled);
    }

    [Fact]
    public void MissingEnrollmentIsMissingContextAndItsDependentIsUnresolvedDependency()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentMatchingEveryone, EnrollmentFlags.Dependent);

        var (results, fallbackToRemote, unresolved) = evaluator.EvaluateAllFlags("user");

        Assert.True(fallbackToRemote);
        Assert.Empty(results);
        Assert.Equal(UnresolvedFlagReason.MissingContext, unresolved["beta-feature"]);
        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, unresolved["dependent"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public void ExperienceContinuityTakesPrecedenceOverEnrollment(bool? enrolled)
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentFlags.Flag(
            $$"""{"feature_enrollment": true, "groups": [{{EnrollmentFlags.MatchEveryone}}]}""",
            experienceContinuity: true));

        var exception = Assert.Throws<InconclusiveMatchException>(() => evaluator.EvaluateFeatureFlag(
            "beta-feature",
            "user",
            personProperties: enrolled is { } value ? EnrollmentFlags.Enrollment(value) : null));
        Assert.Equal(UnresolvedFlagReason.ExperienceContinuity, exception.Reason);
    }

    static readonly string EnrollmentWithStaticCohort = EnrollmentFlags.Flag("""
        {"feature_enrollment": true, "groups": [{"properties": [{"key": "id", "type": "cohort", "value": 999}], "rollout_percentage": 100}]}
        """);

    [Fact]
    public void MissingEnrollmentDoesNotInspectUnsupportedConditions()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentWithStaticCohort);

        var (_, _, unresolved) = evaluator.EvaluateAllFlags("user");

        Assert.Equal(UnresolvedFlagReason.MissingContext, unresolved["beta-feature"]);
        Assert.Null(evaluator.GetDefinitionUnresolvedReason(evaluator.LocalEvaluationApiResult.Flags[0]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void KnownEnrollmentBypassesUnsupportedConditions(bool enrolled)
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentWithStaticCohort);

        Assert.Equal(
            enrolled,
            evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(enrolled)).Value);
    }

    static readonly string GroupEnrollment = EnrollmentFlags.Flag($$"""
        {"aggregation_group_type_index": 0, "feature_enrollment": true, "groups": [{{EnrollmentFlags.MatchEveryone}}]}
        """);

    [Fact]
    public void GroupEnrollmentDoesNotNeedGroupContext()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(GroupEnrollment);

        Assert.True(evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(true)).Value);
    }

    [Fact]
    public void GroupEnrollmentReadsThePersonNotTheGroup()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(GroupEnrollment);
        GroupCollection groups = [new Group("company", "acme", new Dictionary<string, object?> { [EnrollmentFlags.EnrollmentKey] = true })];

        var exception = Assert.Throws<InconclusiveMatchException>(
            () => evaluator.EvaluateFeatureFlag("beta-feature", "user", groups));
        Assert.Equal(UnresolvedFlagReason.MissingContext, exception.Reason);
        Assert.False(evaluator.EvaluateFeatureFlag("beta-feature", "user", groups, EnrollmentFlags.Enrollment(false)).Value);
    }

    [Fact]
    public void GroupEnrollmentWithAnUnknownGroupTypeIsDecidedByEnrollment()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentFlags.Flag($$"""
            {"aggregation_group_type_index": 5, "feature_enrollment": true, "groups": [{{EnrollmentFlags.MatchEveryone}}]}
            """));

        Assert.True(evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(true)).Value);
        Assert.Null(evaluator.GetDefinitionUnresolvedReason(evaluator.LocalEvaluationApiResult.Flags[0]));
    }

    [Fact]
    public void KnownAbsentEnrollmentKeyContinuesThroughTargeting()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentMatchingEveryone, EnrollmentWithoutMatch.Replace("beta-feature", "beta-closed", StringComparison.Ordinal));
        var knownAbsent = KnownAbsentPropertyKeys.Create(new AllFeatureFlagsOptions
        {
            PersonPropertyKeysKnownAbsent = [EnrollmentFlags.EnrollmentKey, "$feature_enrollment/beta-closed"],
        });

        Assert.True(evaluator.EvaluateFeatureFlag("beta-feature", "user", knownAbsent: knownAbsent).Value);
        Assert.True(evaluator.EvaluateFeatureFlag(
            "beta-feature",
            "user",
            personProperties: EnrollmentFlags.Enrollment(false),
            knownAbsent: knownAbsent).Value);
        Assert.False(evaluator.EvaluateFeatureFlag(
            "beta-closed",
            "user",
            personProperties: new Dictionary<string, object?> { ["$feature_enrollment/beta-closed"] = true },
            knownAbsent: knownAbsent).Value);
    }

    [Fact]
    public void KnownAbsentEnrollmentKeyContinuesToTheHoldout()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentFlags.Flag($$"""
            {"feature_enrollment": true, "holdout": {"id": 727, "exclusion_percentage": 100},
             "groups": [{{EnrollmentFlags.MatchEveryone}}]}
            """));
        var knownAbsent = KnownAbsentPropertyKeys.Create(new AllFeatureFlagsOptions
        {
            PersonPropertyKeysKnownAbsent = [EnrollmentFlags.EnrollmentKey],
        });

        Assert.Equal("holdout-727", evaluator.EvaluateFeatureFlag("beta-feature", "user", knownAbsent: knownAbsent).StringValue);
    }
}

public class ThePostHogClient
{
    static readonly string Definitions = EnrollmentFlags.Definitions(
        EnrollmentFlags.Flag($$"""{"feature_enrollment": true, "groups": [{{EnrollmentFlags.MatchEveryone}}]}"""),
        EnrollmentFlags.Dependent);

    static (PostHogClient Client, FakeHttpMessageHandler.RequestHandler FlagsHandler) CreateClient(TestContainer container)
    {
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(Definitions, "\"definitions\"");
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """{"featureFlags": {"beta-feature": false, "dependent": false}}""");
        return (container.Activate<PostHogClient>(), flagsHandler);
    }

    [Fact]
    public async Task MissingEnrollmentFallsBackToFlagsDespiteMatchingTargeting()
    {
        var container = new TestContainer("fake-personal-api-key");
        var (client, flagsHandler) = CreateClient(container);
        await using var _ = client;

#pragma warning disable CS0618
        var flag = await client.GetFeatureFlagAsync("beta-feature", "user", new FeatureFlagOptions(), CancellationToken.None);
#pragma warning restore CS0618

        Assert.False(flag?.IsEnabled);
        Assert.Single(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task KnownAbsentEnrollmentResolvesLocally()
    {
        var container = new TestContainer("fake-personal-api-key");
        var (client, flagsHandler) = CreateClient(container);
        await using var _ = client;

#pragma warning disable CS0618
        var flag = await client.GetFeatureFlagAsync(
            "beta-feature",
            "user",
            new FeatureFlagOptions { PersonPropertyKeysKnownAbsent = [EnrollmentFlags.EnrollmentKey] },
            CancellationToken.None);
#pragma warning restore CS0618

        Assert.True(flag?.IsEnabled);
        Assert.Empty(flagsHandler.ReceivedRequests);
    }

    [Fact]
    public async Task LocalOnlyLeavesMissingEnrollmentAndItsDependentUnresolved()
    {
        var container = new TestContainer("fake-personal-api-key");
        var (client, flagsHandler) = CreateClient(container);
        await using var _ = client;

        var snapshot = await client.EvaluateFlagsAsync(
            "user",
            new AllFeatureFlagsOptions { OnlyEvaluateLocally = true },
            CancellationToken.None);

        Assert.Null(snapshot.GetFlag("beta-feature"));
        Assert.Null(snapshot.GetFlag("dependent"));
        Assert.Equal(UnresolvedFlagReason.MissingContext, snapshot.UnresolvedFlags["beta-feature"]);
        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, snapshot.UnresolvedFlags["dependent"]);
        Assert.Empty(flagsHandler.ReceivedRequests);
    }
}
