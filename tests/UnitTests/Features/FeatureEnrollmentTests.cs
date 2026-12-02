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

    static string ChainedToFalse(string key, params string[] chain) =>
        Chained(key, chain).Replace("\"value\": true", "\"value\": false", StringComparison.Ordinal);

    [Fact]
    public void DepthLimitedValueIsNotReusedAtADeeperDepthWithinLimit()
    {
        // With a depth limit of 3, root's first condition reaches m 1 dependency deep. m's child x runs out of depth
        // at deep-1 and falls back to "b", so m is false there. Root's second condition reaches m 3 dependencies deep,
        // where x itself is cut off, so m is inconclusive there and root can't be resolved locally.
        var evaluator = CreateEvaluatorWithMaxDepth(
            3,
            Dependent("leaf", ""),
            Dependent("deep-1", Chained("leaf", "leaf")),
            Dependent("deep-2", Chained("deep-1", "leaf", "deep-1")),
            $$$$"""
            {"key": "x", "active": true, "filters": {"groups": [
                {"properties": [{{{{Chained("deep-2", "leaf", "deep-1", "deep-2")}}}}], "rollout_percentage": 100, "variant": "a"},
                {"properties": [], "rollout_percentage": 100, "variant": "b"}],
              "multivariate": {"variants": [{"key": "a", "rollout_percentage": 50}, {"key": "b", "rollout_percentage": 50}]}}}
            """,
            Dependent("m", ChainedToVariant("x", "a", "leaf", "deep-1", "deep-2", "x")),
            Dependent("pad-1", ChainedToFalse("m", "leaf", "deep-1", "deep-2", "x", "m")),
            Dependent("pad-2", Chained("pad-1", "leaf", "deep-1", "deep-2", "x", "m", "pad-1")),
            $$$"""
            {"key": "root", "active": true, "filters": {"groups": [
                {"properties": [{{{Chained("m", "leaf", "deep-1", "deep-2", "x", "m")}}}], "rollout_percentage": 100},
                {"properties": [{{{Chained("pad-2", "leaf", "deep-1", "deep-2", "x", "m", "pad-1", "pad-2")}}}], "rollout_percentage": 100}
            ]}}
            """);

        var exception = Assert.Throws<InconclusiveMatchException>(() => evaluator.EvaluateFeatureFlag("root", "user"));
        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, exception.Reason);
    }

    [Fact]
    public void DepthLimitedValueIsNotReusedPastTheLimit()
    {
        // With a depth limit of 3, root's first condition reaches f 3 dependencies deep, where f's first condition
        // runs out of depth and f falls back to true. Root's second condition reaches f 4 dependencies deep, past the
        // limit, so root can't be resolved locally.
        var evaluator = CreateEvaluatorWithMaxDepth(
            3,
            Dependent("leaf", ""),
            Dependent("f", Chained("leaf", "leaf"), withFallback: true),
            Dependent("a-2", Chained("f", "leaf", "f")),
            Dependent("a-1", ChainedToFalse("a-2", "leaf", "f", "a-2")),
            Dependent("b-3", Chained("f", "leaf", "f")),
            Dependent("b-2", Chained("b-3", "leaf", "f", "b-3")),
            Dependent("b-1", Chained("b-2", "leaf", "f", "b-3", "b-2")),
            $$$"""
            {"key": "root", "active": true, "filters": {"groups": [
                {"properties": [{{{Chained("a-1", "leaf", "f", "a-2", "a-1")}}}], "rollout_percentage": 100},
                {"properties": [{{{Chained("b-1", "leaf", "f", "b-3", "b-2", "b-1")}}}], "rollout_percentage": 100}
            ]}}
            """);

        var exception = Assert.Throws<InconclusiveMatchException>(() => evaluator.EvaluateFeatureFlag("root", "user"));
        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, exception.Reason);
    }

    [Fact]
    public void DepthLimitedValueIsEvaluatedAgainOnceItsOwnLaterConditionCachedTheTail()
    {
        // With a depth limit of 3, root's first condition reaches x 2 dependencies deep. x's first condition runs out
        // of depth at tail through middle, and its second condition caches tail without matching, so x falls back
        // to "b". Root's second condition reaches x at the same depth, where middle now reads the cached tail, so x
        // is "a" and root is true.
        var evaluator = CreateEvaluatorWithMaxDepth(
            3,
            Dependent("tail", ""),
            Dependent("middle", Chained("tail", "tail")),
            $$$$"""
            {"key": "x", "active": true, "filters": {"groups": [
                {"properties": [{{{{Chained("middle", "tail", "middle")}}}}], "rollout_percentage": 100, "variant": "a"},
                {"properties": [{{{{ChainedToFalse("tail", "tail")}}}}], "rollout_percentage": 100, "variant": "c"},
                {"properties": [], "rollout_percentage": 100, "variant": "b"}],
              "multivariate": {"variants": [{"key": "a", "rollout_percentage": 34}, {"key": "b", "rollout_percentage": 33}, {"key": "c", "rollout_percentage": 33}]}}}
            """,
            Dependent("p-1", ChainedToVariant("x", "a", "tail", "middle", "x")),
            Dependent("q-1", ChainedToVariant("x", "a", "tail", "middle", "x")),
            $$$"""
            {"key": "root", "active": true, "filters": {"groups": [
                {"properties": [{{{Chained("p-1", "tail", "middle", "x", "p-1")}}}], "rollout_percentage": 100},
                {"properties": [{{{Chained("q-1", "tail", "middle", "x", "q-1")}}}], "rollout_percentage": 100}
            ]}}
            """);

        Assert.True(evaluator.EvaluateFeatureFlag("root", "user").Value);
    }

    [Fact]
    public void InterleavedUnrelatedFlagsDoNotExhaustDependencyBudgetForHealthyFlags()
    {
        // A bulk pass shares one evaluation cache and budget. The definitions are not ordered dependencies first: 105
        // flags reach the top of a 105-flag chain, past the depth limit of 100, between unrelated flags. Results
        // cached for the unrelated flags don't change the chain, so it is not walked again for every reference, and
        // the healthy flag at the end still resolves within the budget.
        var chainFlags = new List<string> { Dependent("c-0", "") };
        var chain = new List<string> { "c-0" };
        for (var i = 1; i <= 104; i++)
        {
            var key = $"c-{i}";
            chainFlags.Add(Dependent(key, Chained(chain[^1], [.. chain])));
            chain.Add(key);
        }

        var flags = new List<string>();
        for (var i = 1; i <= 105; i++)
        {
            flags.Add(Dependent($"r-{i}", Chained("c-104", [.. chain])));
            flags.Add(Dependent($"u-{i}", ""));
        }
        flags.Add(Dependent("healthy-dependent", Chained("healthy-base", "healthy-base")));
        flags.Add(Dependent("healthy-base", ""));
        flags.AddRange(chainFlags);
        var evaluator = EnrollmentFlags.CreateEvaluator(flags.ToArray());

        var (results, _, unresolved) = evaluator.EvaluateAllFlags("user");

        Assert.False(unresolved.ContainsKey("healthy-dependent"));
        Assert.True(results["healthy-dependent"].IsEnabled);
        Assert.InRange(evaluator.DependencyEvaluationCount, 0, 1_000);
    }

    [Fact]
    public void ServerOnlyFailureOfACutOffDependencyInvalidatesADepthLimitedValue()
    {
        // With a depth limit of 3, deep-ref reaches middle 3 dependencies deep, where static-flag is cut off and
        // middle falls back to true. needs-server then reaches static-flag directly, which needs the server. second
        // reaches middle at the same depth again, where middle now needs the server too, so second is unresolved.
        var evaluator = CreateEvaluatorWithMaxDepth(
            3,
            Dependent("deep-ref", Chained("p-1", "static-flag", "middle", "p-2", "p-1")),
            Dependent("needs-server", Chained("static-flag", "static-flag")),
            Dependent("second", Chained("q-1", "static-flag", "middle", "q-2", "q-1")),
            """{"key": "static-flag", "active": true, "filters": {"groups": [{"properties": [{"key": "id", "type": "cohort", "value": 999}], "rollout_percentage": 100}]}}""",
            Dependent("middle", Chained("static-flag", "static-flag"), withFallback: true),
            Dependent("p-2", Chained("middle", "static-flag", "middle")),
            Dependent("p-1", Chained("p-2", "static-flag", "middle", "p-2")),
            Dependent("q-2", Chained("middle", "static-flag", "middle")),
            Dependent("q-1", Chained("q-2", "static-flag", "middle", "q-2")));

        var (results, _, unresolved) = evaluator.EvaluateAllFlags(
            "user",
            flagKeysToEvaluate: ["deep-ref", "needs-server", "second"]);

        Assert.True(unresolved.ContainsKey("needs-server"));
        Assert.False(results.ContainsKey("second"));
        Assert.True(unresolved.ContainsKey("second"));
    }

    [Fact]
    public void DepthLimitedValueDoesNotBypassCycleDetectionInBulkEvaluation()
    {
        // With a depth limit of 3, p-1 reaches flag-a 3 dependencies deep, where its first condition runs out of
        // depth and flag-a falls back to "v2". Evaluated at the top level, flag-a's first condition leads back to
        // flag-a at the same depth through b-1 and b-2. That is a cycle, not the earlier "v2", so flag-a is "v2".
        var evaluator = CreateEvaluatorWithMaxDepth(
            3,
            Dependent("p-1", Chained("p-2", "p-2")),
            Dependent("p-2", Chained("p-3", "p-3")),
            Dependent("p-3", Chained("flag-a", "flag-a")),
            $$$$"""
            {"key": "flag-a", "active": true, "filters": {"groups": [
                {"properties": [{{{{Chained("b-1", "b-1")}}}}], "rollout_percentage": 100, "variant": "v1"},
                {"properties": [], "rollout_percentage": 100, "variant": "v2"}],
              "multivariate": {"variants": [{"key": "v1", "rollout_percentage": 50}, {"key": "v2", "rollout_percentage": 50}]}}}
            """,
            Dependent("b-1", Chained("b-2", "b-2")),
            Dependent("b-2", ChainedToVariant("flag-a", "v2", "flag-a")));

        var (results, _, _) = evaluator.EvaluateAllFlags("user", flagKeysToEvaluate: ["p-1", "flag-a"]);

        Assert.Equal("v2", results["flag-a"].VariantKey);
    }

    [Fact]
    public void DepthLimitedValueDoesNotBypassSelfCycleDetectionInBulkEvaluation()
    {
        // With a depth limit of 3, p reaches self-cycle 1 dependency deep. Its first condition leads back to itself,
        // its second runs out of depth, and it falls back to "b". Evaluated at the top level, its first condition
        // reaches self-cycle at the same depth, which is a cycle, not the earlier "b", so it is "b" again.
        var evaluator = CreateEvaluatorWithMaxDepth(
            3,
            Dependent("p", Chained("self-cycle", "self-cycle")),
            $$$$"""
            {"key": "self-cycle", "active": true, "filters": {"groups": [
                {"properties": [{{{{ChainedToVariant("self-cycle", "b", "self-cycle")}}}}], "rollout_percentage": 100, "variant": "wrong"},
                {"properties": [{{{{Chained("d-1", "leaf", "d-3", "d-2", "d-1")}}}}], "rollout_percentage": 100, "variant": "deep"},
                {"properties": [], "rollout_percentage": 100, "variant": "b"}],
              "multivariate": {"variants": [{"key": "wrong", "rollout_percentage": 34}, {"key": "deep", "rollout_percentage": 33}, {"key": "b", "rollout_percentage": 33}]}}}
            """,
            Dependent("d-1", Chained("d-2", "leaf", "d-3", "d-2")),
            Dependent("d-2", Chained("d-3", "leaf", "d-3")),
            Dependent("d-3", Chained("leaf", "leaf")),
            Dependent("leaf", ""));

        var (results, _, _) = evaluator.EvaluateAllFlags("user", flagKeysToEvaluate: ["p", "self-cycle"]);

        Assert.Equal("b", results["self-cycle"].VariantKey);
    }

    [Fact]
    public void DepthLimitedValueComputedUnderACycleIsNotReused()
    {
        // With a depth limit of 3, evaluating y reaches z while y is in progress, so z's first condition is a cycle,
        // its second runs out of depth, and z falls back to "zb". That value only holds while y is in progress: w
        // reaches z at the same depth without y in progress, where y resolves through its fallback and z is "zy".
        var evaluator = CreateEvaluatorWithMaxDepth(
            3,
            Dependent("y", ChainedToVariant("z", "zb", "y", "z"), withFallback: true),
            Dependent("w", ChainedToVariant("z", "zy", "y", "z")),
            $$$$"""
            {"key": "z", "active": true, "filters": {"groups": [
                {"properties": [{{{{Chained("y", "z", "y")}}}}], "rollout_percentage": 100, "variant": "zy"},
                {"properties": [{{{{Chained("d-1", "leaf", "d-3", "d-2", "d-1")}}}}], "rollout_percentage": 100, "variant": "zd"},
                {"properties": [], "rollout_percentage": 100, "variant": "zb"}],
              "multivariate": {"variants": [{"key": "zy", "rollout_percentage": 34}, {"key": "zd", "rollout_percentage": 33}, {"key": "zb", "rollout_percentage": 33}]}}}
            """,
            Dependent("d-1", Chained("d-2", "leaf", "d-3", "d-2")),
            Dependent("d-2", Chained("d-3", "leaf", "d-3")),
            Dependent("d-3", Chained("leaf", "leaf")),
            Dependent("leaf", ""));

        var (results, _, _) = evaluator.EvaluateAllFlags("user", flagKeysToEvaluate: ["y", "w"]);

        Assert.True(results["w"].IsEnabled);
    }

    [Fact]
    public void ValueComputedUnderACycleWithoutDepthLimitIsNotReused()
    {
        // Evaluating w reaches z, then y, which reaches z again while z is in progress. That is a cycle, so y resolves
        // through its fallback and z is "zy". Evaluated at the top level, y reaches z without z in progress, where z's
        // first condition is a cycle and z is "zb". That value only holds while y is in progress, so w, evaluated in
        // the same pass, evaluates z again and is true.
        var evaluator = EnrollmentFlags.CreateEvaluator(
            Dependent("y", ChainedToVariant("z", "zb", "y", "z"), withFallback: true),
            Dependent("w", ChainedToVariant("z", "zy", "y", "z")),
            $$$$"""
            {"key": "z", "active": true, "filters": {"groups": [
                {"properties": [{{{{Chained("y", "z", "y")}}}}], "rollout_percentage": 100, "variant": "zy"},
                {"properties": [], "rollout_percentage": 100, "variant": "zb"}],
              "multivariate": {"variants": [{"key": "zy", "rollout_percentage": 50}, {"key": "zb", "rollout_percentage": 50}]}}}
            """);

        Assert.True(evaluator.EvaluateFeatureFlag("w", "user").Value);

        var (results, _, _) = evaluator.EvaluateAllFlags("user", flagKeysToEvaluate: ["y", "w"]);
        Assert.True(results["w"].IsEnabled);
    }

    [Fact]
    public async Task AlternatingDepthsAboveADepthLimitedFallbackChainDoNotExhaustDependencyBudgetForHealthyFlags()
    {
        // A bulk pass shares one evaluation cache and budget. x-99 tops a chain of 101 flags, past the depth limit of
        // 100, where x-0 resolves through its fallback. shallow-i references x-99 directly, 1 dependency deep, and
        // deep-i through pad-i, 2 dependencies deep, alternating. A depth-limited value is kept for each depth and a
        // depth-limited failure for the shallowest depth, so one depth doesn't evict the other's result and the chain
        // isn't walked again for every reference. The healthy flag at the end still resolves within the budget.
        var chainFlags = new List<string>
        {
            Dependent("leaf", ""),
            $$$$"""
            {"key": "x-0", "active": true, "filters": {"groups": [
                {"properties": [{{{{Chained("leaf", "leaf")}}}}], "rollout_percentage": 100, "variant": "a"},
                {"properties": [], "rollout_percentage": 100, "variant": "b"}],
              "multivariate": {"variants": [{"key": "a", "rollout_percentage": 50}, {"key": "b", "rollout_percentage": 50}]}}}
            """,
            Dependent("x-1", ChainedToVariant("x-0", "a", "leaf", "x-0")),
        };
        var chain = new List<string> { "leaf", "x-0", "x-1" };
        for (var i = 2; i <= 99; i++)
        {
            var key = $"x-{i}";
            chainFlags.Add(Dependent(key, Chained(chain[^1], [.. chain])));
            chain.Add(key);
        }

        var flags = new List<string>();
        var pads = new List<string>();
        for (var i = 1; i <= 60; i++)
        {
            var padKey = $"pad-{i}";
            flags.Add(Dependent($"shallow-{i}", Chained("x-99", [.. chain])));
            flags.Add(Dependent($"deep-{i}", Chained(padKey, [.. chain, padKey])));
            pads.Add(Dependent(padKey, Chained("x-99", [.. chain])));
        }
        flags.Add(Dependent("healthy-dependent", Chained("healthy-base", "healthy-base")));
        flags.Add(Dependent("healthy-base", ""));
        flags.AddRange(pads);
        flags.AddRange(chainFlags);

        var evaluator = EnrollmentFlags.CreateEvaluator(flags.ToArray());
        var (results, _, unresolved) = evaluator.EvaluateAllFlags("user");

        Assert.False(unresolved.ContainsKey("healthy-dependent"));
        Assert.True(results["healthy-dependent"].IsEnabled);
        Assert.InRange(evaluator.DependencyEvaluationCount, 0, 1_000);

        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(
            EnrollmentFlags.Definitions(flags.ToArray()), "\"defs\"");
        await using var client = container.Activate<PostHogClient>();

        var snapshot = await client.EvaluateFlagsAsync(
            "user",
            new AllFeatureFlagsOptions { OnlyEvaluateLocally = true },
            CancellationToken.None);

        Assert.False(snapshot.UnresolvedFlags.ContainsKey("healthy-dependent"));
        Assert.True(snapshot.GetFlag("healthy-dependent")?.IsEnabled);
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
        // A flag that ran out of depth is evaluated again only from a shallower path, or after a flag that ran out of
        // depth is resolved, well under the 10,000 budget, instead of once per path.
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
