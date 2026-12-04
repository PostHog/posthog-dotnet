using PostHog;
using PostHog.Api;
using PostHog.Features;
using UnitTests.Fakes;

namespace LocalEvaluatorTests;

public class TheIndexLessGroupFilter
{
    const string TierEnterprise = """{"key": "tier", "type": "group", "operator": "exact", "value": "enterprise"}""";
    const string TierNotSet = """{"key": "tier", "type": "group", "operator": "is_not_set"}""";

    // conditionAggregation is the condition's aggregation_group_type_index JSON, or empty to omit it.
    static string Definitions(string filter, string flagAggregation, string conditionAggregation) => $$$"""
        {
            "flags": [{"key": "legacy-tier", "active": true, "filters": {
                {{{flagAggregation}}}
                "groups": [{ {{{conditionAggregation}}} "properties": [{{{filter}}}], "rollout_percentage": 100}]
            }}],
            "group_type_mapping": {"0": "organization"}
        }
        """;

    sealed record Evaluation(bool? Flag, IReadOnlyDictionary<string, UnresolvedFlagReason> UnresolvedFlags, int RemoteRequests);

    static async Task<Evaluation> EvaluateAsync(string definitions, FeatureFlagOptions options)
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponseWithETag(definitions, "\"definitions\"");
        var remoteHandler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """{"featureFlags": {"legacy-tier": false}}""");
        await using var client = container.Activate<PostHogClient>();

        var snapshot = await client.EvaluateFlagsAsync("user", options, CancellationToken.None);

        return new Evaluation(
            snapshot.GetFlag("legacy-tier")?.IsEnabled,
            snapshot.UnresolvedFlags.ToDictionary(pair => pair.Key, pair => pair.Value),
            remoteHandler.ReceivedRequests.Count);
    }

    static GroupCollection Acme(Dictionary<string, object?>? properties = null)
        => [new Group("organization", "acme", properties ?? [])];

    static FeatureFlagOptions BothSetToEnterprise(bool onlyEvaluateLocally) => new()
    {
        OnlyEvaluateLocally = onlyEvaluateLocally,
        PersonProperties = new() { ["tier"] = "enterprise" },
        Groups = Acme(new() { ["tier"] = "enterprise" })
    };

    static FeatureFlagOptions BothListedKnownAbsent(bool onlyEvaluateLocally) => new()
    {
        OnlyEvaluateLocally = onlyEvaluateLocally,
        Groups = Acme(),
        PersonPropertyKeysKnownAbsent = ["tier"],
        GroupPropertyKeysKnownAbsent = new Dictionary<string, IReadOnlyCollection<string>> { ["organization"] = ["tier"] }
    };

    // A person flag with the condition aggregation omitted, and a group flag whose condition sets it to null.
    public static TheoryData<string, string> PersonConditions() => new()
    {
        { "", "" },
        { "\"aggregation_group_type_index\": 0,", "\"aggregation_group_type_index\": null," }
    };

    [Theory]
    [MemberData(nameof(PersonConditions))]
    public async Task IsUnresolvedInAPersonConditionWhenPropertiesAreSupplied(string flagAggregation, string conditionAggregation)
    {
        foreach (var filter in new[] { TierEnterprise, TierNotSet })
        {
            var result = await EvaluateAsync(
                Definitions(filter, flagAggregation, conditionAggregation),
                BothSetToEnterprise(onlyEvaluateLocally: true));

            Assert.Null(result.Flag);
            Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, result.UnresolvedFlags["legacy-tier"]);
            Assert.Equal(0, result.RemoteRequests);
        }
    }

    [Theory]
    [MemberData(nameof(PersonConditions))]
    public async Task IsUnresolvedInAPersonConditionWhenTheKeyIsKnownAbsent(string flagAggregation, string conditionAggregation)
    {
        foreach (var filter in new[] { TierEnterprise, TierNotSet })
        {
            var result = await EvaluateAsync(
                Definitions(filter, flagAggregation, conditionAggregation),
                BothListedKnownAbsent(onlyEvaluateLocally: true));

            Assert.Null(result.Flag);
            Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, result.UnresolvedFlags["legacy-tier"]);
        }
    }

    [Theory]
    [MemberData(nameof(PersonConditions))]
    public async Task FallsBackToTheServerInAPersonCondition(string flagAggregation, string conditionAggregation)
    {
        var result = await EvaluateAsync(
            Definitions(TierEnterprise, flagAggregation, conditionAggregation),
            BothSetToEnterprise(onlyEvaluateLocally: false));

        Assert.False(result.Flag);
        Assert.Equal(1, result.RemoteRequests);
    }

    [Theory]
    [MemberData(nameof(PersonConditions))]
    public async Task ReportsAPersonConditionInTheDefinitionReason(string flagAggregation, string conditionAggregation)
    {
        var evaluator = await CreateEvaluatorAsync(Definitions(TierEnterprise, flagAggregation, conditionAggregation));

        Assert.Equal(
            UnresolvedFlagReason.UnsupportedDefinition,
            evaluator.GetDefinitionUnresolvedReason(evaluator.LocalEvaluationApiResult.Flags[0]));
    }

    [Theory]
    [InlineData("\"aggregation_group_type_index\": 0,", "")]
    [InlineData("", "\"aggregation_group_type_index\": 0,")]
    public async Task DoesNotReportAGroupConditionInTheDefinitionReason(string flagAggregation, string conditionAggregation)
    {
        var evaluator = await CreateEvaluatorAsync(Definitions(TierEnterprise, flagAggregation, conditionAggregation));

        Assert.Null(evaluator.GetDefinitionUnresolvedReason(evaluator.LocalEvaluationApiResult.Flags[0]));
    }

    static async Task<LocalEvaluator> CreateEvaluatorAsync(string definitions) =>
        new((await PostHog.Json.JsonSerializerHelper.DeserializeFromCamelCaseJsonStringAsync<LocalEvaluationApiResult>(definitions))!);

    [Theory]
    [InlineData("\"aggregation_group_type_index\": 0,", "")]
    [InlineData("", "\"aggregation_group_type_index\": 0,")]
    public async Task ReadsTheConditionGroupTypeInAGroupCondition(string flagAggregation, string conditionAggregation)
    {
        var result = await EvaluateAsync(
            Definitions(TierEnterprise, flagAggregation, conditionAggregation),
            new FeatureFlagOptions
            {
                OnlyEvaluateLocally = true,
                PersonProperties = new() { ["tier"] = "free" },
                Groups = Acme(new() { ["tier"] = "enterprise" })
            });

        Assert.True(result.Flag);
        Assert.Empty(result.UnresolvedFlags);
    }
}
