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

    [Theory]
    [InlineData("true", true)]
    [InlineData("\"true\"", true)]
    [InlineData("false", false)]
    [InlineData("null", false)]
    [InlineData("{\"enrolled\": true}", false)]
    public void EnrollmentFromAJsonNode(string json, bool enrolled)
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentWithoutMatch);
        var node = System.Text.Json.Nodes.JsonNode.Parse(json);

        Assert.Equal(
            enrolled,
            evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(node)).Value);
    }

    [Fact]
    public void EnrollmentFromACreatedJsonValue()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(EnrollmentWithoutMatch);

        Assert.True(evaluator.EvaluateFeatureFlag(
            "beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(System.Text.Json.Nodes.JsonValue.Create(true))).Value);
        Assert.True(evaluator.EvaluateFeatureFlag(
            "beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(System.Text.Json.Nodes.JsonValue.Create("true"))).Value);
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

public class SkippedTargetingDependencies
{
    static string Chained(string key, params string[] chain) =>
        $$$"""{"key": "{{{key}}}", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": [{{{string.Join(",", chain.Select(c => $"\"{c}\""))}}}]}""";

    static string Base(string extra = "", string properties = """[{"key": "region", "type": "person", "value": "USA", "operator": "exact"}]""") => $$$"""
        {"key": "base", "active": true, {{{extra}}} "filters": {"groups": [{"properties": {{{properties}}}, "rollout_percentage": 100}]}}
        """;

    static readonly string BetaOnBase = EnrollmentFlags.Flag(
        $$$"""{"feature_enrollment": true, "groups": [{"properties": [{{{Chained("base", "base")}}}], "rollout_percentage": 100}]}""");

    static string Dependent(string key, string condition, bool withFallback = false) => $$$"""
        {"key": "{{{key}}}", "active": true, "filters": {"groups": [{"properties": [{{{condition}}}], "rollout_percentage": 100}{{{(withFallback ? ", " + EnrollmentFlags.MatchEveryone : "")}}}]}}
        """;

    [Fact]
    public void SkippedAncestorWithAMissingPropertyDoesNotDecideTheDependent()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(Base(), BetaOnBase, Dependent("dependent", Chained("beta-feature", "base", "beta-feature")));

        Assert.True(evaluator.EvaluateFeatureFlag("dependent", "user", personProperties: EnrollmentFlags.Enrollment(true)).Value);
    }

    [Fact]
    public void SkippedAncestorWithExperienceContinuityDoesNotDecideTheDependent()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(
            Base("\"ensure_experience_continuity\": true,"), BetaOnBase, Dependent("dependent", Chained("beta-feature", "base", "beta-feature")));

        Assert.True(evaluator.EvaluateFeatureFlag("dependent", "user", personProperties: EnrollmentFlags.Enrollment(true)).Value);
    }

    [Fact]
    public void SkippedAncestorWithAStaticCohortKeepsTheFallbackCondition()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(
            Base(properties: """[{"key": "id", "type": "cohort", "value": 999}]"""),
            BetaOnBase,
            Dependent("dependent", Chained("beta-feature", "base", "beta-feature"), withFallback: true));

        Assert.False(evaluator.EvaluateFeatureFlag("beta-feature", "user", personProperties: EnrollmentFlags.Enrollment(false)).Value);
        Assert.True(evaluator.EvaluateFeatureFlag("dependent", "user", personProperties: EnrollmentFlags.Enrollment(false)).Value);
    }

    [Fact]
    public void TransitiveDependentsOfAnEnrollmentFlagResolve()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(
            Base(),
            BetaOnBase,
            Dependent("child", Chained("beta-feature", "base", "beta-feature")),
            Dependent("grandchild", Chained("child", "base", "beta-feature", "child")));

        Assert.True(evaluator.EvaluateFeatureFlag("child", "user", personProperties: EnrollmentFlags.Enrollment(true)).Value);
        Assert.True(evaluator.EvaluateFeatureFlag("grandchild", "user", personProperties: EnrollmentFlags.Enrollment(true)).Value);
    }

    [Fact]
    public void DeepDependencyChainIsInconclusiveInsteadOfExhaustingTheStack()
    {
        const int depth = 20_000;
        var flags = Enumerable.Range(0, depth + 1).Select(i => i == 0
            ? Dependent("flag-0", "")
            : Dependent($"flag-{i}", Chained($"flag-{i - 1}", $"flag-{i - 1}")));
        var evaluator = EnrollmentFlags.CreateEvaluator(flags.ToArray());

        var exception = Assert.Throws<InconclusiveMatchException>(() => evaluator.EvaluateFeatureFlag($"flag-{depth}", "user"));
        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, exception.Reason);
    }

    [Fact]
    public void InconclusiveDependenciesAreEvaluatedOncePerEvaluation()
    {
        // Each flag depends on the previous two above a leaf that misses context. Without caching inconclusive results
        // this takes a Fibonacci number of evaluations, about 3.5 million at 33 flags.
        const int count = 33;
        var flags = new List<string>
        {
            """{"key": "flag-0", "active": true, "filters": {"groups": [{"properties": [{"key": "plan", "type": "person", "value": "pro", "operator": "exact"}], "rollout_percentage": 100}]}}""",
            Dependent("flag-1", Chained("flag-0", "flag-0")),
        };
        for (var i = 2; i < count; i++)
        {
            flags.Add($$$"""
                {"key": "flag-{{{i}}}", "active": true, "filters": {"groups": [
                  {"properties": [{{{Chained($"flag-{i - 1}", $"flag-{i - 1}")}}}], "rollout_percentage": 100},
                  {"properties": [{{{Chained($"flag-{i - 2}", $"flag-{i - 2}")}}}], "rollout_percentage": 100}]}}
                """);
        }
        var evaluator = EnrollmentFlags.CreateEvaluator(flags.ToArray());

        var exception = Assert.Throws<InconclusiveMatchException>(() => evaluator.EvaluateFeatureFlag($"flag-{count - 1}", "user"));

        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, exception.Reason);
        // Each flag is evaluated once as a dependency.
        Assert.InRange(evaluator.DependencyEvaluationCount, 1, count);
    }

    [Fact]
    public async Task DepthLimitFailureInDeepBranchDoesNotPoisonShallowerCondition()
    {
        // The first condition of root reaches leaf through target 101 dependencies deep, past the depth limit. The
        // second condition reaches target directly, so target must be evaluated again instead of failing again.
        var flags = new List<string>
        {
            Dependent("leaf", ""),
            Dependent("target", Chained("leaf", "leaf")),
        };
        var chain = new List<string> { "leaf", "target" };
        for (var i = 1; i <= 99; i++)
        {
            var key = $"chain-{i}";
            flags.Add(Dependent(key, Chained(chain[^1], [.. chain])));
            chain.Add(key);
        }
        flags.Add($$$"""
            {"key": "root", "active": true, "filters": {"groups": [
                {"properties": [{{{Chained("chain-99", [.. chain])}}}], "rollout_percentage": 100},
                {"properties": [{{{Chained("target", "leaf", "target")}}}], "rollout_percentage": 100}
            ]}}
            """);
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(
            EnrollmentFlags.Definitions(flags.ToArray()), "\"defs\"");
        await using var client = container.Activate<PostHogClient>();

        var snapshot = await client.EvaluateFlagsAsync(
            "user",
            new AllFeatureFlagsOptions { OnlyEvaluateLocally = true },
            CancellationToken.None);

        Assert.False(snapshot.UnresolvedFlags.ContainsKey("root"));
        Assert.True(snapshot.GetFlag("root")?.IsEnabled);
    }

    static string ChainedToVariant(string key, string variant, params string[] chain) =>
        Chained(key, chain).Replace("\"value\": true", $"\"value\": \"{variant}\"", StringComparison.Ordinal);

    static LocalEvaluator CreateEvaluatorWithMaxDepth(int maxDependencyDepth, params string[] flags) =>
        new(JsonSerializer.Deserialize<LocalEvaluationApiResult>(EnrollmentFlags.Definitions(flags), JsonSerializerHelper.Options)!)
        {
            MaxDependencyDepth = maxDependencyDepth,
        };

    [Fact]
    public void ValueResolvedThroughAFallbackAfterTheDepthLimitIsNotReusedFromAShallowerPath()
    {
        // With a depth limit of 2, root's first condition reaches leaf through between and x 3 dependencies deep, so
        // x's first condition runs out of depth and x resolves to "b" through its fallback. That value only holds on
        // the deep path: root's second condition references x directly, where x reaches leaf and resolves to "a".
        var evaluator = CreateEvaluatorWithMaxDepth(
            2,
            Dependent("leaf", ""),
            $$$$"""
            {"key": "x", "active": true, "filters": {"groups": [
                {"properties": [{{{{Chained("leaf", "leaf")}}}}], "rollout_percentage": 100, "variant": "a"},
                {"properties": [], "rollout_percentage": 100, "variant": "b"}],
              "multivariate": {"variants": [{"key": "a", "rollout_percentage": 50}, {"key": "b", "rollout_percentage": 50}]}}}
            """,
            Dependent("between", ChainedToVariant("x", "a", "leaf", "x")),
            $$$"""
            {"key": "root", "active": true, "filters": {"groups": [
                {"properties": [{{{Chained("between", "leaf", "x", "between")}}}], "rollout_percentage": 100},
                {"properties": [{{{ChainedToVariant("x", "a", "leaf", "x")}}}], "rollout_percentage": 100}
            ]}}
            """);

        Assert.Equal("a", evaluator.EvaluateFeatureFlag("x", "user").StringValue);
        Assert.True(evaluator.EvaluateFeatureFlag("root", "user").Value);
    }

    [Fact]
    public void DepthLimitFailureIsEvaluatedAgainAtTheSameDepthOnceItsTailIsCached()
    {
        // With a depth limit of 2, root's first condition reaches middle 2 dependencies deep, and middle runs out of
        // depth at tail. The second condition caches tail. The third reaches middle at the same depth again, where it
        // now reads the cached tail and resolves.
        var evaluator = CreateEvaluatorWithMaxDepth(
            2,
            Dependent("tail", ""),
            Dependent("middle", Chained("tail", "tail")),
            Dependent("first", Chained("middle", "tail", "middle")),
            Dependent("third", Chained("middle", "tail", "middle")),
            $$$"""
            {"key": "root", "active": true, "filters": {"groups": [
                {"properties": [{{{Chained("first", "tail", "middle", "first")}}}], "rollout_percentage": 100},
                {"properties": [{{{Chained("tail", "tail").Replace("\"value\": true", "\"value\": false", StringComparison.Ordinal)}}}], "rollout_percentage": 100},
                {"properties": [{{{Chained("third", "tail", "middle", "third")}}}], "rollout_percentage": 100}
            ]}}
            """);

        Assert.True(evaluator.EvaluateFeatureFlag("root", "user").Value);
    }

    [Fact]
    public void CycleFailureUnderAnAncestorDoesNotPoisonALaterCondition()
    {
        // Evaluating flag-a from root reaches flag-b, which reaches flag-a again while it is in progress. flag-a then
        // resolves through its fallback, so flag-b, referenced again by root's second condition, resolves too.
        var evaluator = EnrollmentFlags.CreateEvaluator(
            Dependent("flag-a", Chained("flag-b", "flag-a", "flag-b"), withFallback: true),
            Dependent("flag-b", Chained("flag-a", "flag-b", "flag-a")),
            $$$"""
            {"key": "root", "active": true, "filters": {"groups": [
                {"properties": [{{{Chained("flag-a", "flag-b", "flag-a").Replace("\"value\": true", "\"value\": false", StringComparison.Ordinal)}}}], "rollout_percentage": 100},
                {"properties": [{{{Chained("flag-b", "flag-a", "flag-b")}}}], "rollout_percentage": 100}
            ]}}
            """);

        Assert.True(evaluator.EvaluateFeatureFlag("flag-b", "user").Value);
        Assert.True(evaluator.EvaluateFeatureFlag("root", "user").Value);
    }

    // Each flag depends on the previous flag, or else the one before it, above a leaf that matches. The depth limit
    // fails the long paths, and the same flags are reached again from shallower paths.
    static LocalEvaluator DeepTwoWayChain(int count)
    {
        var flags = new List<string> { Dependent("flag-0", ""), Dependent("flag-1", Chained("flag-0", "flag-0")) };
        for (var i = 2; i < count; i++)
        {
            flags.Add($$$"""
                {"key": "flag-{{{i}}}", "active": true, "filters": {"groups": [
                  {"properties": [{{{Chained($"flag-{i - 1}", $"flag-{i - 1}")}}}], "rollout_percentage": 100},
                  {"properties": [{{{Chained($"flag-{i - 2}", $"flag-{i - 2}")}}}], "rollout_percentage": 100}]}}
                """);
        }
        return EnrollmentFlags.CreateEvaluator(flags.ToArray());
    }

    [Fact]
    public void DepthLimitFailuresKeepTheDependencyWorkLinear()
    {
        const int count = 160;
        var evaluator = DeepTwoWayChain(count);

        // A flag reached at most 100 dependencies deep resolves through its fallback condition.
        Assert.True(evaluator.EvaluateFeatureFlag($"flag-{count - 1}", "user").Value);
        // A flag that ran out of depth is evaluated again only from a shallower path, so each flag is evaluated at
        // most once per depth, well under the 10,000 budget, instead of once per path.
        Assert.InRange(evaluator.DependencyEvaluationCount, 1, 5_000);
    }

    [Fact]
    public void BulkEvaluationOfADeepChainKeepsTheDependencyWorkLinear()
    {
        const int count = 160;
        var evaluator = DeepTwoWayChain(count);

        var (results, _, unresolved) = evaluator.EvaluateAllFlags("user");

        Assert.Equal(count, results.Count);
        Assert.Empty(unresolved);
        // The pass shares one evaluation cache, so a dependency resolved for one flag isn't evaluated again.
        Assert.InRange(evaluator.DependencyEvaluationCount, 0, count);
    }

    [Fact]
    public async Task MalformedCyclesReportUnsupportedDefinition()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(
            EnrollmentFlags.Definitions(
                Dependent("self-cycle", Chained("self-cycle", "self-cycle")),
                Dependent("flag-a", Chained("flag-b", "flag-a", "flag-b")),
                Dependent("flag-b", Chained("flag-a", "flag-b", "flag-a")),
                Dependent("on-cycle", Chained("flag-a", "flag-b", "flag-a"))),
            "\"defs\"");
        await using var client = container.Activate<PostHogClient>();

        var snapshot = await client.EvaluateFlagsAsync(
            "user",
            new AllFeatureFlagsOptions { OnlyEvaluateLocally = true },
            CancellationToken.None);

        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, snapshot.UnresolvedFlags["self-cycle"]);
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, snapshot.UnresolvedFlags["flag-a"]);
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, snapshot.UnresolvedFlags["flag-b"]);
        // A flag that depends on a cycle without being part of it has an unresolved dependency.
        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, snapshot.UnresolvedFlags["on-cycle"]);
    }

    [Fact]
    public void MalformedSelfCycleUsesItsFallbackCondition()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator($$$"""
            {"key": "self-cycle", "active": true, "filters": {"groups": [
                {"properties": [{{{Chained("self-cycle", "self-cycle")}}}], "rollout_percentage": 100, "variant": "v1"},
                {"properties": [], "rollout_percentage": 100, "variant": "v2"}],
              "multivariate": {"variants": [{"key": "v1", "rollout_percentage": 50}, {"key": "v2", "rollout_percentage": 50}]}
            """ + "}}");

        Assert.Equal("v2", evaluator.EvaluateFeatureFlag("self-cycle", "user").StringValue);
    }

    [Fact]
    public void MissingDefinitionAnywhereInTheChainIsUnsupportedDefinition()
    {
        var evaluator = EnrollmentFlags.CreateEvaluator(BetaOnBase, Dependent("dependent", Chained("beta-feature", "base", "beta-feature")));

        var exception = Assert.Throws<InconclusiveMatchException>(
            () => evaluator.EvaluateFeatureFlag("dependent", "user", personProperties: EnrollmentFlags.Enrollment(true)));
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, exception.Reason);
    }
}

public class TheDefinitionReason
{
    [Fact]
    public async Task KnownAbsentEnrollmentPreservesUnsupportedDefinitionOverStaticCohortDependency()
    {
        const string definitions = """
            {"flags": [
                {"key": "members", "active": true, "filters": {"groups": [
                    {"properties": [{"key": "id", "type": "cohort", "value": 999}], "rollout_percentage": 100}]}},
                {"key": "beta-feature", "active": true, "filters": {"feature_enrollment": true, "groups": [
                    {"properties": [{"key": "members", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["members"]}], "rollout_percentage": 100},
                    {"properties": [{"key": "plan", "type": "person", "value": "pro", "operator": "operator_from_the_future"}], "rollout_percentage": 100}]}}
            ], "cohorts": {}}
            """;
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(definitions, "\"definitions\"");
        await using var client = container.Activate<PostHogClient>();

        var snapshot = await client.EvaluateFlagsAsync(
            "user",
            new AllFeatureFlagsOptions
            {
                OnlyEvaluateLocally = true,
                PersonPropertyKeysKnownAbsent = [EnrollmentFlags.EnrollmentKey],
            },
            CancellationToken.None);

        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, snapshot.UnresolvedFlags["beta-feature"]);
    }

    [Fact]
    public void FiltersDifferingOnlyInFeatureEnrollmentAreNotEqual()
    {
        static FeatureFlagFilters Filters(string enrollment) => JsonSerializer.Deserialize<FeatureFlagFilters>(
            $$"""{"feature_enrollment": {{enrollment}}, "groups": [{"properties": [], "rollout_percentage": 100}]}""",
            JsonSerializerHelper.Options)!;

        Assert.NotEqual(Filters("true"), Filters("false"));
        Assert.Equal(Filters("true"), Filters("true"));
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
