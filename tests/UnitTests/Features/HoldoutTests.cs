using System.Text.Json;
using PostHog.Api;
using PostHog.Features;
using PostHog.Json;

namespace HoldoutTests;

// Holdout hashes (SHA-1 of "holdout-<value>"): "user-1" ≈ 0.178, "user-5" ≈ 0.656.
public class TheLocalEvaluator
{
    static LocalEvaluator CreateEvaluator(string flagsJson) =>
        new(JsonSerializer.Deserialize<LocalEvaluationApiResult>(
            $$$"""{"flags": [{{{flagsJson}}}], "group_type_mapping": {"0": "company"}}""",
            JsonSerializerHelper.Options)!);

    static string Flag(string key, string holdoutJson, string extraFilters = "", bool active = true) => $$$"""
        {"key": "{{{key}}}", "active": {{{(active ? "true" : "false")}}}, "filters": {
            {{{extraFilters}}}
            "holdout": {{{holdoutJson}}},
            "groups": [{"properties": [], "rollout_percentage": 100, "variant": "control"}],
            "multivariate": {"variants": [{"key": "control", "rollout_percentage": 50}, {"key": "test", "rollout_percentage": 50}]}
        }}
        """;

    [Fact]
    public void HoldoutWinsOverTargetingAndVariantOverrides()
    {
        var evaluator = CreateEvaluator("""
            {"key": "checkout", "active": true, "filters": {
                "holdout": {"id": 727, "exclusion_percentage": 100},
                "groups": [{"properties": [{"key": "plan", "type": "person", "value": "pro", "operator": "exact"}],
                            "rollout_percentage": 0, "variant": "test"}],
                "multivariate": {"variants": [{"key": "control", "rollout_percentage": 50}, {"key": "test", "rollout_percentage": 50}]}}}
            """);

        Assert.Equal("holdout-727", evaluator.EvaluateFeatureFlag("checkout", "user-5").StringValue);
    }

    [Fact]
    public void InactiveFlagWithAHoldoutIsFalse()
    {
        var evaluator = CreateEvaluator(Flag("checkout", """{"id": 727, "exclusion_percentage": 100}""", active: false));

        Assert.False(evaluator.EvaluateFeatureFlag("checkout", "user-1").Value);
    }

    [Fact]
    public void PartialMembershipUsesTheHoldoutHash()
    {
        var evaluator = CreateEvaluator(Flag("checkout", """{"id": 727, "exclusion_percentage": 20}"""));

        Assert.Equal("holdout-727", evaluator.EvaluateFeatureFlag("checkout", "user-1").StringValue);
        Assert.Equal("control", evaluator.EvaluateFeatureFlag("checkout", "user-5").StringValue);
    }

    [Theory]
    [InlineData(17.81, true)]
    [InlineData(17.80, false)]
    [InlineData(0, false)]
    [InlineData(-10, false)]
    [InlineData(100, true)]
    [InlineData(150, true)]
    public void PercentageIsInclusiveAndClamped(double percentage, bool heldOut)
    {
        var evaluator = CreateEvaluator(Flag("checkout", $$$"""{"id": 727, "exclusion_percentage": {{{percentage.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}}"""));

        var expected = heldOut ? "holdout-727" : "control";
        Assert.Equal(expected, evaluator.EvaluateFeatureFlag("checkout", "user-1").StringValue);
    }

    [Fact]
    public void FlagLevelGroupKeyDecidesMembership()
    {
        var evaluator = CreateEvaluator(Flag(
            "checkout",
            """{"id": 727, "exclusion_percentage": 20}""",
            """ "aggregation_group_type_index": 0, """));

        Assert.Equal(
            "holdout-727",
            evaluator.EvaluateFeatureFlag("checkout", "user-5", [new PostHog.Group("company", "user-1")]).StringValue);
        Assert.Equal(
            "control",
            evaluator.EvaluateFeatureFlag("checkout", "user-1", [new PostHog.Group("company", "user-5")]).StringValue);
    }

    [Fact]
    public void ConditionAggregationDoesNotChangeMembership()
    {
        var evaluator = CreateEvaluator("""
            {"key": "checkout", "active": true, "filters": {
                "holdout": {"id": 727, "exclusion_percentage": 20},
                "groups": [{"aggregation_group_type_index": 0, "properties": [], "rollout_percentage": 100}]}}
            """);

        Assert.True(evaluator.EvaluateFeatureFlag("checkout", "user-5", [new PostHog.Group("company", "user-1")]).Value);
        Assert.Equal(
            "holdout-727",
            evaluator.EvaluateFeatureFlag("checkout", "user-1", [new PostHog.Group("company", "user-5")]).StringValue);
    }

    [Fact]
    public void BulkAndDependencyEvaluationSeeTheHoldoutValue()
    {
        var evaluator = CreateEvaluator(Flag("checkout", """{"id": 727, "exclusion_percentage": 100}""") + """
            ,{"key": "dependent", "active": true, "filters": {"groups": [{"properties": [
                {"key": "checkout", "type": "flag", "value": "holdout-727", "operator": "flag_evaluates_to", "dependency_chain": ["checkout"]}
            ], "rollout_percentage": 100}]}}
            """);

        var (results, fallbackToRemote, unresolved) = evaluator.EvaluateAllFlags("user-5");

        Assert.False(fallbackToRemote);
        Assert.Empty(unresolved);
        Assert.Equal("holdout-727", results["checkout"].VariantKey);
        Assert.True(results["dependent"].IsEnabled);
    }

    [Theory]
    [InlineData("""{"id": 727, "exclusion_percentage": 100}""")]
    [InlineData("""{"id": 727, "exclusion_percentage": 50}""")]
    public void DefinitionWithAHoldoutIsSupported(string holdoutJson)
    {
        var evaluator = CreateEvaluator(Flag("checkout", holdoutJson));

        Assert.Null(evaluator.GetDefinitionUnresolvedReason(evaluator.LocalEvaluationApiResult.Flags[0]));
    }
}
