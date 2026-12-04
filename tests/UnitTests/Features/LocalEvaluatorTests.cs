using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PostHog;
using PostHog.Api;
using PostHog.Exceptions;
using PostHog.Features;
using PostHog.Json;
using UnitTests.Library;

namespace LocalEvaluatorTests;

public class TheEvaluateFeatureFlagMethod
{
    static LocalEvaluationApiResult CreateFlags(string key, IReadOnlyList<PropertyFilter> properties)
    {
        return new LocalEvaluationApiResult
        {
            Flags = [
                new LocalFeatureFlag
                {
                    Id= 42,
                    TeamId= 23,
                    Name= $"{key}-feature-flag",
                    Key= key,
                    Filters=  new FeatureFlagFilters {
                        Groups = [
                            new FeatureFlagGroup
                            {
                                Properties = properties
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string>()
        };
    }

    static StringOrValue<bool> EvaluatePropertyFilter(
        string filterJson,
        object? propertyValue,
        ComparisonOperator comparison)
    {
        var filterValue = PropertyFilterValue.Create(JsonDocument.Parse(filterJson).RootElement);
        Assert.NotNull(filterValue);
        var flags = CreateFlags(
            key: "property",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "property",
                    Value = filterValue,
                    Operator = comparison
                }
            ]);

        return new LocalEvaluator(flags).EvaluateFeatureFlag(
            key: "property",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?> { ["property"] = propertyValue });
    }

    [Theory]
    [InlineData("tyrion@example.com", ComparisonOperator.Exact, true)]
    [InlineData("TYRION@example.com", ComparisonOperator.Exact, true)] // Case-insensitive
    [InlineData("nobody@example.com", ComparisonOperator.Exact, false)]
    [InlineData("", ComparisonOperator.Exact, false)]
    [InlineData(null, ComparisonOperator.Exact, false)]
    [InlineData("tyrion@example.com", ComparisonOperator.IsNot, false)]
    [InlineData("TYRION@example.com", ComparisonOperator.IsNot, false)] // Case-insensitive
    [InlineData("nobody@example.com", ComparisonOperator.IsNot, true)]
    [InlineData("", ComparisonOperator.IsNot, true)]
    [InlineData(null, ComparisonOperator.IsNot, true)]
    public void HandlesExactMatchWithStringValuesArray(string? email, ComparisonOperator comparison, bool expected)
    {
        var flags = CreateFlags(
            key: "email",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "email",
                    Value = new PropertyFilterValue([
                        "tyrion@example.com",
                        "danaerys@example.com",
                        "sansa@example.com",
                        "ned@example.com"
                    ]),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["email"] = email
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "email",
            distinctId: "1234",
            personProperties: properties);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(ComparisonOperator.Exact, true)]
    [InlineData(ComparisonOperator.IsNot, false)]
    public void BooleanFilterMatchesPresentNullPropertyLikeTheFlagsService(
        ComparisonOperator comparison,
        bool expected)
    {
        var flags = CreateFlags(
            key: "nullable",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "nullable",
                    Value = new PropertyFilterValue(false),
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "nullable",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?> { ["nullable"] = null });

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("\"null\"", ComparisonOperator.Exact, true)]
    [InlineData("\"null\"", ComparisonOperator.IsNot, false)]
    [InlineData("\"NULL\"", ComparisonOperator.ContainsIgnoreCase, true)]
    [InlineData("\"NULL\"", ComparisonOperator.DoesNotContainIgnoreCase, false)]
    [InlineData("\"NU\"", ComparisonOperator.StartsWith, true)]
    [InlineData("\"NU\"", ComparisonOperator.NotStartsWith, false)]
    [InlineData("\"LL\"", ComparisonOperator.EndsWith, true)]
    [InlineData("\"LL\"", ComparisonOperator.NotEndsWith, false)]
    [InlineData("\"^null$\"", ComparisonOperator.Regex, true)]
    [InlineData("\"^null$\"", ComparisonOperator.NotRegex, false)]
    public void StringOperatorsUseBackendNullStringification(
        string filterJson,
        ComparisonOperator comparison,
        bool expected)
    {
        Assert.Equal(expected, EvaluatePropertyFilter(filterJson, null, comparison));
    }

    [Theory]
    [InlineData("\"ΠΑΡΑΓΓΕΛΙΕΣ\"", "παραγγελιες", ComparisonOperator.Exact, true)]
    [InlineData("\"ΠΑΡΑΓΓΕΛΙΕΣ\"", "παραγγελιες", ComparisonOperator.IsNot, false)]
    [InlineData("[\"ΠΑΡΑΓΓΕΛΙΕΣ\"]", "παραγγελιες", ComparisonOperator.Exact, true)]
    [InlineData("[\"ΠΑΡΑΓΓΕΛΙΕΣ\"]", "παραγγελιες", ComparisonOperator.IsNot, false)]
    [InlineData("\"ΠΑΡΑΓΓΕΛΙΕΣ\"", "παραγγελιεσ", ComparisonOperator.Exact, false)]
    [InlineData("\"ΠΑΡΑΓΓΕΛΙΕΣ\"", "παραγγελιεσ", ComparisonOperator.IsNot, true)]
    [InlineData("\"İ\"", "i\u0307", ComparisonOperator.Exact, true)]
    [InlineData("[\"İ\"]", "i\u0307", ComparisonOperator.IsNot, false)]
    public void ExactAndIsNotUseBackendUnicodeLowercaseForScalarAndListFilters(
        string filterJson,
        string propertyValue,
        ComparisonOperator comparison,
        bool expected)
    {
        Assert.Equal(expected, EvaluatePropertyFilter(filterJson, propertyValue, comparison));
    }

    [Theory]
    [InlineData("[]", true, ComparisonOperator.Exact, true)]
    [InlineData("[]", true, ComparisonOperator.IsNot, false)]
    [InlineData("[\"true\",\"false\"]", "true", ComparisonOperator.Exact, false)]
    [InlineData("[\"true\",\"false\"]", "true", ComparisonOperator.IsNot, true)]
    [InlineData("[\"true\",\"false\"]", "pro", ComparisonOperator.Exact, true)]
    [InlineData("[\"true\",\"false\"]", "pro", ComparisonOperator.IsNot, false)]
    [InlineData("[\"FREE\",\"PRO\"]", "pro", ComparisonOperator.Exact, true)]
    [InlineData("[\"FREE\",\"PRO\"]", "pro", ComparisonOperator.IsNot, false)]
    public void ExactAndIsNotComplementBackendBooleanArrayPrecedence(
        string filterJson,
        object propertyValue,
        ComparisonOperator comparison,
        bool expected)
    {
        Assert.Equal(expected, EvaluatePropertyFilter(filterJson, propertyValue, comparison));
    }

    [Theory]
    [InlineData(ComparisonOperator.Exact, true)]
    [InlineData(ComparisonOperator.IsNot, false)]
    public void ExactAndIsNotComplementCanonicalJsonMatching(ComparisonOperator comparison, bool expected)
    {
        var propertyValue = new Dictionary<string, object?> { ["b"] = 1, ["a"] = new object[] { 2, 3 } };

        Assert.Equal(
            expected,
            EvaluatePropertyFilter("\"{\\\"a\\\":[2,3],\\\"b\\\":1}\"", propertyValue, comparison));
    }

    [Theory]
    [InlineData("internal/1234", ComparisonOperator.Exact, true)]
    [InlineData("INTERNAL/1234", ComparisonOperator.Exact, true)] // Case-insensitive
    [InlineData("public/98765", ComparisonOperator.Exact, false)]
    [InlineData("", ComparisonOperator.Exact, false)]
    [InlineData(null, ComparisonOperator.Exact, false)]
    [InlineData("internal/1234", ComparisonOperator.IsNot, false)]
    [InlineData("INTERNAL/1234", ComparisonOperator.IsNot, false)] // Case-insensitive
    [InlineData("public/98765", ComparisonOperator.IsNot, true)]
    [InlineData("", ComparisonOperator.IsNot, true)]
    [InlineData(null, ComparisonOperator.IsNot, true)]
    public void HandlesMatchesByDistinctId(string? distinctId, ComparisonOperator comparison, bool expected)
    {
        var flags = CreateFlags(
            key: "valid_users",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "distinct_id",
                    Value = new PropertyFilterValue([
                        "internal/123",
                        "internal/1234",
                        "public/12345",
                        "public/56789"
                    ]),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>();
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "valid_users",
            distinctId: distinctId ?? string.Empty,
            personProperties: properties);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("internal-123", true)]
    [InlineData("internal-456", true)]
    [InlineData("external-789", false)]
    [InlineData("", false)]
    public void EvaluatesCohortWithDistinctIdFilter(string distinctId, bool expected)
    {
        // Define a cohort that filters by distinct_id
        var cohortFilters = new Dictionary<string, FilterSet>
        {
            ["1"] = new FilterSet
            {
                Type = FilterType.And,
                Values =
                [
                    new PropertyFilter
                    {
                        Type = FilterType.Person,
                        Key = "distinct_id",
                        Value = new PropertyFilterValue(["internal-123", "internal-456"]),
                        Operator = ComparisonOperator.Exact
                    }
                ]
            }
        };

        // Create a flag that uses this cohort
        var apiResult = new LocalEvaluationApiResult
        {
            Flags = [
                new LocalFeatureFlag
                {
                    Id = 1,
                    TeamId = 1,
                    Key = "internal-users-flag",
                    Active = true,
                    Filters = new FeatureFlagFilters
                    {
                        Groups = [
                            new FeatureFlagGroup
                            {
                                Properties = [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Cohort,
                                        Key = "id",
                                        Value = new PropertyFilterValue(1),
                                        Operator = ComparisonOperator.In
                                    }
                                ]
                            }
                        ]
                    }
                }
            ],
            Cohorts = cohortFilters,
            GroupTypeMapping = new Dictionary<string, string>()
        };

        var localEvaluator = new LocalEvaluator(apiResult);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "internal-users-flag",
            distinctId: distinctId,
            personProperties: new Dictionary<string, object?>());

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("enterprise", true)]
    [InlineData("pro", true)]
    [InlineData("free", false)]
    public void EvaluatesOrOfAndCohortWithoutUnsupportedFilters(string plan, bool expected)
    {
        const string json = """
            {
                "flags": [{"key": "cohort-flag", "active": true,
                    "filters": {"groups": [{"properties": [
                        {"type": "cohort", "key": "id", "value": 42}
                    ]}]}}],
                "cohorts": {"42": {"type": "OR", "values": [
                    {"type": "AND", "values": [
                        {"type": "person", "key": "plan", "value": "enterprise", "operator": "exact"}
                    ]},
                    {"type": "AND", "values": [
                        {"type": "person", "key": "plan", "value": "pro", "operator": "exact"}
                    ]}
                ]}}
            }
            """;
        var definitions = JsonSerializer.Deserialize<LocalEvaluationApiResult>(json, JsonSerializerHelper.Options);
        Assert.NotNull(definitions);
        var evaluator = new LocalEvaluator(definitions);

        var result = evaluator.EvaluateFeatureFlag("cohort-flag", "user", personProperties: new() { ["plan"] = plan });

        Assert.Equal(expected, result.Value);
    }

    [Theory]
    [InlineData(42, ComparisonOperator.Exact, true)]
    [InlineData(42.5, ComparisonOperator.Exact, true)]
    [InlineData("42.5", ComparisonOperator.Exact, true)]
    [InlineData(21, ComparisonOperator.Exact, false)]
    [InlineData("42", ComparisonOperator.Exact, true)]
    [InlineData("21", ComparisonOperator.Exact, false)]
    [InlineData("", ComparisonOperator.Exact, false)]
    [InlineData(null, ComparisonOperator.Exact, false)]
    [InlineData(42, ComparisonOperator.IsNot, false)]
    [InlineData(42.5, ComparisonOperator.IsNot, false)]
    [InlineData("42.5", ComparisonOperator.IsNot, false)]
    [InlineData(21, ComparisonOperator.IsNot, true)]
    [InlineData("42", ComparisonOperator.IsNot, false)]
    [InlineData("21", ComparisonOperator.IsNot, true)]
    [InlineData("", ComparisonOperator.IsNot, true)]
    [InlineData(null, ComparisonOperator.IsNot, true)]
    public void HandlesExactMatchNumericValues(object? ageOverride, ComparisonOperator comparison, bool expected)
    {
        var flags = CreateFlags(
            key: "age",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "age",
                    Value = new PropertyFilterValue([
                        "4", "8", "15", "16", "23", "42", "42.5"
                    ]),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["age"] = ageOverride
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "age",
            distinctId: "1234",
            personProperties: properties);

        Assert.Equal(expected, result);
    }

    public static IEnumerable<object?[]> PresentPropertyValues =>
    [
        ["null", null],
        ["false", false],
        ["zero", 0],
        ["empty string", ""],
        ["empty list", new List<object?>()],
        ["empty object", new Dictionary<string, object?>()]
    ];

    [Theory]
    [MemberData(nameof(PresentPropertyValues))]
    public void IsSetReturnsTrueWhenPropertyIsPresent(string _, object? propertyValue)
    {
        var flags = CreateFlags(
            key: "email",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "email",
                    Operator = ComparisonOperator.IsSet
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["email"] = propertyValue
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "email",
            distinctId: "1234",
            personProperties: properties);

        Assert.True(result.Value);
    }

    [Theory]
    [MemberData(nameof(PresentPropertyValues))]
    public void IsNotSetReturnsFalseWhenPropertyIsPresent(string _, object? propertyValue)
    {
        var flags = CreateFlags(
            key: "email",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "email",
                    Operator = ComparisonOperator.IsNotSet
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["email"] = propertyValue
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "email",
            distinctId: "1234",
            personProperties: properties);

        Assert.False(result.Value);
    }

    [Theory]
    [InlineData(ComparisonOperator.IsSet)]
    [InlineData(ComparisonOperator.IsNotSet)]
    public void ThrowsInconclusiveMatchExceptionWhenPropertyKeyIsMissing(ComparisonOperator comparison)
    {
        var flags = CreateFlags(
            key: "email",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "email",
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags);

        Assert.Throws<InconclusiveMatchException>(() => localEvaluator.EvaluateFeatureFlag(
            key: "email",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?>()));
    }

    [Theory]
    [InlineData("snuffleupagus@gmail.com", ComparisonOperator.Regex, "^.*?@gmail.com$", true)]
    [InlineData("snuffleupagus@hotmail.com", ComparisonOperator.Regex, "^.*?@gmail.com$", false)]
    [InlineData("snuffleupagus@gmail.com", ComparisonOperator.NotRegex, "^.*?@gmail.com$", false)]
    [InlineData("snuffleupagus@hotmail.com", ComparisonOperator.NotRegex, "^.*?@gmail.com$", true)]
    // PostHog supports this for number types.
    [InlineData(8675309, ComparisonOperator.Regex, ".+75.+", true)]
    [InlineData(8675309, ComparisonOperator.NotRegex, ".+75.+", false)]
    [InlineData(8675309, ComparisonOperator.Regex, ".+76.+", false)]
    [InlineData(8675309, ComparisonOperator.NotRegex, ".+76.+", true)]
    public void MatchesRegexUserProperty(object overrideValue, ComparisonOperator comparison, string filterValue, bool expected)
    {
        var flags = CreateFlags(
            key: "email",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "email",
                    Value = new PropertyFilterValue(filterValue),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["email"] = overrideValue
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "email",
            distinctId: "distinct-id",
            personProperties: properties);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("Works at PostHog", ComparisonOperator.ContainsIgnoreCase, "\"posthog\"", true)]
    [InlineData("Works at PostHog", ComparisonOperator.DoesNotContainIgnoreCase, "\"posthog\"", false)]
    [InlineData("Works at PostHog", ComparisonOperator.DoesNotContainIgnoreCase, "\"PostHog\"", false)]
    [InlineData("Äbc", ComparisonOperator.ContainsIgnoreCase, "\"ä\"", false)]
    [InlineData("Äbc", ComparisonOperator.DoesNotContainIgnoreCase, "\"ä\"", true)]
    [InlineData("Loves puppies", ComparisonOperator.ContainsIgnoreCase, "\"cats\"", false)]
    [InlineData("Loves puppies", ComparisonOperator.DoesNotContainIgnoreCase, "\"cats\"", true)]
    public void HandlesContainsComparisons(object overrideValue, ComparisonOperator comparison, string filterValueJson, bool expected)
    {
        var flags = CreateFlags(
            key: "bio",
            properties:
            [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "bio",
                    Value = PropertyFilterValue.Create(JsonDocument.Parse(filterValueJson).RootElement)!,
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["bio"] = overrideValue
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "bio",
            distinctId: "distinct-id",
            personProperties: properties);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("value", ComparisonOperator.StartsWith, "\"Val\"", true)]
    [InlineData("VALUE", ComparisonOperator.StartsWith, "\"Val\"", true)]
    [InlineData("vaLue4", ComparisonOperator.StartsWith, "\"Val\"", true)]
    [InlineData("prevalue", ComparisonOperator.StartsWith, "\"Val\"", false)]
    [InlineData("Alakazam", ComparisonOperator.StartsWith, "\"Val\"", false)]
    [InlineData("Äbc", ComparisonOperator.StartsWith, "\"ä\"", false)]
    [InlineData("Äbc", ComparisonOperator.NotStartsWith, "\"ä\"", true)]
    [InlineData(323, ComparisonOperator.StartsWith, "\"3\"", true)]
    [InlineData(323.0, ComparisonOperator.StartsWith, "\"323.\"", true)]
    [InlineData(123, ComparisonOperator.StartsWith, "\"3\"", false)]
    [InlineData("value", ComparisonOperator.NotStartsWith, "\"Val\"", false)]
    [InlineData("VALUE", ComparisonOperator.NotStartsWith, "\"Val\"", false)]
    [InlineData("prevalue", ComparisonOperator.NotStartsWith, "\"Val\"", true)]
    [InlineData("Alakazam", ComparisonOperator.NotStartsWith, "\"Val\"", true)]
    [InlineData("value", ComparisonOperator.EndsWith, "\"lUe\"", true)]
    [InlineData("VALUE", ComparisonOperator.EndsWith, "\"lUe\"", true)]
    [InlineData("343tfvalue", ComparisonOperator.EndsWith, "\"lUe\"", true)]
    [InlineData("value2", ComparisonOperator.EndsWith, "\"lUe\"", false)]
    [InlineData("Alakazam", ComparisonOperator.EndsWith, "\"lUe\"", false)]
    [InlineData("bcÄ", ComparisonOperator.EndsWith, "\"ä\"", false)]
    [InlineData("bcÄ", ComparisonOperator.NotEndsWith, "\"ä\"", true)]
    [InlineData(323, ComparisonOperator.EndsWith, "\"3\"", true)]
    [InlineData(323.0, ComparisonOperator.EndsWith, "\"3\"", false)]
    [InlineData(13, ComparisonOperator.EndsWith, "\"3\"", true)]
    [InlineData(321, ComparisonOperator.EndsWith, "\"3\"", false)]
    [InlineData("value", ComparisonOperator.NotEndsWith, "\"lUe\"", false)]
    [InlineData("VALUE", ComparisonOperator.NotEndsWith, "\"lUe\"", false)]
    [InlineData("value2", ComparisonOperator.NotEndsWith, "\"lUe\"", true)]
    [InlineData("Alakazam", ComparisonOperator.NotEndsWith, "\"lUe\"", true)]
    public void HandlesStartsWithAndEndsWithComparisons(object overrideValue, ComparisonOperator comparison, string filterValueJson, bool expected)
    {
        var flags = CreateFlags(
            key: "bio",
            properties:
            [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "bio",
                    Value = PropertyFilterValue.Create(JsonDocument.Parse(filterValueJson).RootElement)!,
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["bio"] = overrideValue
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "bio",
            distinctId: "distinct-id",
            personProperties: properties);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(ComparisonOperator.StartsWith, false)]
    [InlineData(ComparisonOperator.NotStartsWith, true)]
    [InlineData(ComparisonOperator.EndsWith, false)]
    [InlineData(ComparisonOperator.NotEndsWith, true)]
    public void StringifiesNullForStartsWithAndEndsWithComparisons(
        ComparisonOperator comparison,
        bool expected)
    {
        var flags = CreateFlags(
            key: "bio",
            properties:
            [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "bio",
                    Value = new PropertyFilterValue("Val"),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["bio"] = null
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "bio",
            distinctId: "distinct-id",
            personProperties: properties);

        Assert.Equal(expected, result.Value);
    }

    [Theory]
    [InlineData(ComparisonOperator.StartsWith)]
    [InlineData(ComparisonOperator.NotStartsWith)]
    [InlineData(ComparisonOperator.EndsWith)]
    [InlineData(ComparisonOperator.NotEndsWith)]
    public void ThrowsInconclusiveMatchExceptionWhenPropertyKeyMissingForStartsWithAndEndsWithComparisons(ComparisonOperator comparison)
    {
        var flags = CreateFlags(
            key: "bio",
            properties:
            [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "bio",
                    Value = new PropertyFilterValue("Val"),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["other_property"] = "value"
        };
        var localEvaluator = new LocalEvaluator(flags);

        Assert.Throws<InconclusiveMatchException>(() =>
            localEvaluator.EvaluateFeatureFlag(
                key: "bio",
                distinctId: "distinct-id",
                personProperties: properties));
    }

    [Theory]
    [InlineData(ComparisonOperator.ContainsIgnoreCase)]
    [InlineData(ComparisonOperator.Exact)]
    [InlineData(ComparisonOperator.StartsWith)]
    [InlineData(ComparisonOperator.EndsWith)]
    public void MatchesNumericPropertyValueRegardlessOfCurrentCulture(ComparisonOperator comparison)
    {
        using var _ = TestCulture.Use("de-DE");
        var flags = CreateFlags(
            key: "pi",
            properties:
            [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "pi",
                    Value = new PropertyFilterValue("3.14"),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["pi"] = 3.14
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "pi",
            distinctId: "distinct-id",
            personProperties: properties);

        Assert.True(result.Value);
    }

    [Theory]
    [InlineData(22, ComparisonOperator.GreaterThan, "\"21\"", true)]
    [InlineData(22, ComparisonOperator.GreaterThanOrEquals, "\"21\"", true)]
    [InlineData("22", ComparisonOperator.GreaterThan, "\"21\"", true)]
    [InlineData("22", ComparisonOperator.GreaterThanOrEquals, "\"21\"", true)]
    [InlineData(20, ComparisonOperator.GreaterThan, "\"21\"", false)]
    [InlineData(20, ComparisonOperator.GreaterThanOrEquals, "\"21\"", false)]
    [InlineData("20", ComparisonOperator.GreaterThan, "\"21\"", false)]
    [InlineData("20", ComparisonOperator.GreaterThanOrEquals, "\"21\"", false)]
    [InlineData(22, ComparisonOperator.LessThan, "\"21\"", false)]
    [InlineData(22, ComparisonOperator.LessThanOrEquals, "\"21\"", false)]
    [InlineData("22", ComparisonOperator.LessThan, "\"21\"", false)]
    [InlineData("22", ComparisonOperator.LessThanOrEquals, "\"21\"", false)]
    [InlineData(20, ComparisonOperator.LessThan, "\"21\"", true)]
    [InlineData(20, ComparisonOperator.LessThanOrEquals, "\"21\"", true)]
    [InlineData("20", ComparisonOperator.LessThan, "\"21\"", true)]
    [InlineData("20", ComparisonOperator.LessThanOrEquals, "\"21\"", true)]
    [InlineData(21, ComparisonOperator.GreaterThanOrEquals, "\"21\"", true)]
    [InlineData("21", ComparisonOperator.GreaterThanOrEquals, "\"21\"", true)]
    [InlineData(21, ComparisonOperator.LessThanOrEquals, "\"21\"", true)]
    [InlineData("21", ComparisonOperator.LessThanOrEquals, "\"21\"", true)]
    // The flags API sends the operand as a string, but a number reaches this path too. Without
    // a numeric operand to compare against, every one of these comparisons passed.
    [InlineData(22, ComparisonOperator.GreaterThan, "21", true)]
    [InlineData(20, ComparisonOperator.GreaterThan, "21", false)]
    [InlineData("22", ComparisonOperator.GreaterThan, "21", true)]
    [InlineData(21, ComparisonOperator.GreaterThanOrEquals, "21", true)]
    [InlineData(20, ComparisonOperator.GreaterThanOrEquals, "21", false)]
    [InlineData(20, ComparisonOperator.LessThan, "21", true)]
    [InlineData(22, ComparisonOperator.LessThan, "21", false)]
    [InlineData(21, ComparisonOperator.LessThanOrEquals, "21", true)]
    [InlineData(22, ComparisonOperator.LessThanOrEquals, "21", false)]
    // A fractional operand reaches GetInt64, which throws and fails the whole payload.
    [InlineData(22, ComparisonOperator.GreaterThan, "21.5", true)]
    [InlineData(21, ComparisonOperator.GreaterThan, "21.5", false)]
    [InlineData(21, ComparisonOperator.LessThan, "21.5", true)]
    [InlineData("21.6", ComparisonOperator.GreaterThan, "21.5", true)]
    public void HandlesGreaterAndLessThanComparisons(object overrideValue, ComparisonOperator comparison, string filterValueJson, bool expected)
    {
        var flags = CreateFlags(
            key: "age",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "age",
                    Value = PropertyFilterValue.Create(JsonDocument.Parse(filterValueJson).RootElement)!,
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["age"] = overrideValue
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "age",
            distinctId: "distinct-id",
            personProperties: properties);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void OrdersTheSameWayUnderACommaDecimalCulture()
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var flags = CreateFlags(
                key: "age",
                properties: [
                    new PropertyFilter
                    {
                        Type = FilterType.Person,
                        Key = "age",
                        Value = PropertyFilterValue.Create(JsonDocument.Parse("\"3\"").RootElement)!,
                        Operator = ComparisonOperator.GreaterThan
                    }
                ]
            );
            var localEvaluator = new LocalEvaluator(flags);

            // The person's 2.5 is below the filter's 3. Read by a de-DE parse, where '.' groups
            // thousands, it becomes 25 and lands above it instead.
            var result = localEvaluator.EvaluateFeatureFlag(
                key: "age",
                distinctId: "distinct-id",
                personProperties: new Dictionary<string, object?> { ["age"] = "2.5" });

            Assert.Equal(false, result);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData("2024-01-21T16:15:49Z", ComparisonOperator.IsDateBefore, "-30h", true)]
    [InlineData("2024-01-21T16:15:51Z", ComparisonOperator.IsDateBefore, "-30h", false)]
    [InlineData("2023-12-29T22:15:49Z", ComparisonOperator.IsDateBefore, "-24d", true)]
    [InlineData("2023-12-29T22:15:51Z", ComparisonOperator.IsDateBefore, "-24d", false)]
    [InlineData("2024-01-08T22:15:49Z", ComparisonOperator.IsDateBefore, "-2w", true)]
    [InlineData("2024-01-08T22:15:51Z", ComparisonOperator.IsDateBefore, "-2w", false)]
    [InlineData("2023-12-22T22:15:49Z", ComparisonOperator.IsDateBefore, "-1m", true)]
    [InlineData("2023-12-22T22:15:51Z", ComparisonOperator.IsDateBefore, "-1m", false)]
    [InlineData("2023-01-22T22:15:49Z", ComparisonOperator.IsDateBefore, "-1y", true)]
    [InlineData("2023-01-22T22:15:51Z", ComparisonOperator.IsDateBefore, "-1y", false)]
    [InlineData("2024-01-21T16:15:49Z", ComparisonOperator.IsDateAfter, "-30h", false)]
    [InlineData("2024-01-21T16:15:51Z", ComparisonOperator.IsDateAfter, "-30h", true)]
    [InlineData("2023-12-29T22:15:49Z", ComparisonOperator.IsDateAfter, "-24d", false)]
    [InlineData("2023-12-29T22:15:51Z", ComparisonOperator.IsDateAfter, "-24d", true)]
    [InlineData("2024-01-08T22:15:49Z", ComparisonOperator.IsDateAfter, "-2w", false)]
    [InlineData("2024-01-08T22:15:51Z", ComparisonOperator.IsDateAfter, "-2w", true)]
    [InlineData("2023-12-22T22:15:49Z", ComparisonOperator.IsDateAfter, "-1m", false)]
    [InlineData("2023-12-22T22:15:51Z", ComparisonOperator.IsDateAfter, "-1m", true)]
    [InlineData("2023-01-22T22:15:49Z", ComparisonOperator.IsDateAfter, "-1y", false)]
    [InlineData("2023-01-22T22:15:51Z", ComparisonOperator.IsDateAfter, "-1y", true)]
    [InlineData("2024-01-21T16:15:50Z", ComparisonOperator.IsDateBefore, "-30h", false)]
    [InlineData("2024-01-21T16:15:50Z", ComparisonOperator.IsDateAfter, "-30h", false)]
    public void CanPerformDateComparisonsAgainstDateTimeOffset(
        string joinDate,
        ComparisonOperator comparison,
        string relativeDateString,
        bool expected)
    {
        var timeProvider = new FakeTimeProvider();
        var now = DateTimeOffset.Parse("2024-01-22T22:15:50Z", CultureInfo.InvariantCulture);
        timeProvider.SetUtcNow(now);
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue(relativeDateString),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["join_date"] = DateTimeOffset.Parse(joinDate, CultureInfo.InvariantCulture)
        };
        var localEvaluator = new LocalEvaluator(flags, timeProvider, NullLogger<LocalEvaluator>.Instance);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "1234b",
            personProperties: properties);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("2025-01-08T00:00:00Z", "1d", "2025-01-06T23:59:59Z", ComparisonOperator.IsDateBefore, true)]
    [InlineData("2025-01-08T00:00:00Z", "1d", "2025-01-07T00:00:01Z", ComparisonOperator.IsDateAfter, true)]
    [InlineData("2025-03-31T12:00:00Z", "2m", "2025-01-28T11:59:59Z", ComparisonOperator.IsDateBefore, true)]
    [InlineData("2025-03-31T12:00:00Z", "2m", "2025-01-29T00:00:00Z", ComparisonOperator.IsDateAfter, true)]
    [InlineData("2025-03-31T12:00:00Z", "-2m", "2025-01-29T00:00:00Z", ComparisonOperator.IsDateBefore, false)]
    [InlineData("2024-02-29T12:00:00Z", "-4y", "2020-02-28T18:00:00Z", ComparisonOperator.IsDateAfter, true)]
    public void MatchesRelativeDatesWithOptionalSignAndStepwiseMonths(
        string clock,
        string relativeDateString,
        string joinDate,
        ComparisonOperator comparison,
        bool expected)
    {
        var timeProvider = new FakeTimeProvider();
        timeProvider.SetUtcNow(DateTimeOffset.Parse(clock, CultureInfo.InvariantCulture));
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue(relativeDateString),
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, timeProvider, NullLogger<LocalEvaluator>.Instance);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "1234b",
            personProperties: new Dictionary<string, object?> { ["join_date"] = joinDate });

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("-1D")]
    [InlineData("-3000y")]
    public void LeavesUnsupportedRelativeDatesInconclusive(string relativeDateString)
    {
        var timeProvider = new FakeTimeProvider();
        timeProvider.SetUtcNow(DateTimeOffset.Parse("2025-01-08T00:00:00Z", CultureInfo.InvariantCulture));
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue(relativeDateString),
                    Operator = ComparisonOperator.IsDateBefore
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, timeProvider, NullLogger<LocalEvaluator>.Instance);
        var personProperties = new Dictionary<string, object?> { ["join_date"] = "2025-01-01T00:00:00Z" };

        Assert.Throws<InconclusiveMatchException>(() => localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "1234b",
            personProperties: personProperties));
        var (results, fallbackToRemote, unresolved) = localEvaluator.EvaluateAllFlags(
            distinctId: "1234b",
            personProperties: personProperties);
        Assert.Empty(results);
        Assert.True(fallbackToRemote);
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, unresolved["join_date"]);
    }

    // A relative date that never resolves is a definition the SDK can't evaluate, whether or not the person
    // has the property, and the load-time check reports it too.
    [Theory]
    [InlineData("1D")]
    [InlineData("-1D")]
    [InlineData("3000y")]
    [InlineData("-3000y")]
    public void ReportsUnresolvableRelativeDatesAsUnsupportedBeforeMissingProperties(string relativeDateString)
    {
        var timeProvider = new FakeTimeProvider();
        timeProvider.SetUtcNow(DateTimeOffset.Parse("2025-01-08T00:00:00Z", CultureInfo.InvariantCulture));
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue(relativeDateString),
                    Operator = ComparisonOperator.IsDateBefore
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, timeProvider, NullLogger<LocalEvaluator>.Instance);
        Assert.True(localEvaluator.TryGetLocalFeatureFlag("join_date", out var flag));

        var (_, fallbackToRemote, unresolved) = localEvaluator.EvaluateAllFlags(
            distinctId: "1234b",
            personProperties: new Dictionary<string, object?>());

        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, localEvaluator.GetDefinitionUnresolvedReason(flag));
        Assert.True(fallbackToRemote);
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, unresolved["join_date"]);
    }

#if !NETCOREAPP3_1
    [Theory]
    [InlineData("2024-01-21", ComparisonOperator.IsDateBefore, "-30h", false)]
    [InlineData("2023-12-29", ComparisonOperator.IsDateBefore, "-24d", false)]
    [InlineData("2024-01-08", ComparisonOperator.IsDateBefore, "-2w", false)]
    [InlineData("2023-12-22", ComparisonOperator.IsDateBefore, "-1m", false)]
    [InlineData("2023-01-22", ComparisonOperator.IsDateBefore, "-1y", false)]
    [InlineData("2024-01-21", ComparisonOperator.IsDateAfter, "-30h", true)]
    [InlineData("2023-12-29", ComparisonOperator.IsDateAfter, "-24d", true)]
    [InlineData("2024-01-08", ComparisonOperator.IsDateAfter, "-2w", true)]
    [InlineData("2023-12-22", ComparisonOperator.IsDateAfter, "-1m", true)]
    [InlineData("2023-01-22", ComparisonOperator.IsDateAfter, "-1y", true)]
    [InlineData("2024-01-20", ComparisonOperator.IsDateBefore, "-30h", true)]
    [InlineData("2024-01-20", ComparisonOperator.IsDateAfter, "-30h", false)]
    [InlineData("2023-12-28", ComparisonOperator.IsDateBefore, "-24d", true)]
    [InlineData("2023-12-28", ComparisonOperator.IsDateAfter, "-24d", false)]
    [InlineData("2022-01-22", ComparisonOperator.IsDateBefore, "-1y", true)]
    [InlineData("2022-01-22", ComparisonOperator.IsDateAfter, "-1y", false)]
    public void CanPerformDateComparisonsAgainstDateOnly(
        string joinDate,
        ComparisonOperator comparison,
        string relativeDateString,
        bool expected)
    {
        var timeProvider = new FakeTimeProvider();
        var now = DateTimeOffset.Parse("2024-01-22T22:15:50Z", CultureInfo.InvariantCulture);
        timeProvider.SetUtcNow(now);
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue(relativeDateString),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["join_date"] = DateOnly.Parse(joinDate, CultureInfo.InvariantCulture)
        };
        var localEvaluator = new LocalEvaluator(flags, timeProvider, NullLogger<LocalEvaluator>.Instance);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "1234b",
            personProperties: properties);

        Assert.Equal(expected, result);
    }
#endif

    [Theory]
    [InlineData("DateTime", "2024-01-14T23:59:59Z", ComparisonOperator.IsDateBefore, true)]
    [InlineData("DateTime", "2024-01-14T23:59:59Z", ComparisonOperator.IsDateAfter, false)]
    [InlineData("DateTime", "2024-01-15T00:00:01Z", ComparisonOperator.IsDateBefore, false)]
    [InlineData("DateTime", "2024-01-15T00:00:01Z", ComparisonOperator.IsDateAfter, true)]
    [InlineData("default(DateTime)", "0001-01-01T00:00:00Z", ComparisonOperator.IsDateBefore, true)]
    [InlineData("default(DateTime)", "0001-01-01T00:00:00Z", ComparisonOperator.IsDateAfter, false)]
    [InlineData("DateTimeOffset", "2024-01-14T23:59:59Z", ComparisonOperator.IsDateBefore, true)]
    [InlineData("DateTimeOffset", "2024-01-14T23:59:59Z", ComparisonOperator.IsDateAfter, false)]
    [InlineData("DateTimeOffset", "2024-01-15T00:00:01Z", ComparisonOperator.IsDateBefore, false)]
    [InlineData("DateTimeOffset", "2024-01-15T00:00:01Z", ComparisonOperator.IsDateAfter, true)]
    [InlineData("DateTime", "2024-01-15T00:00:00Z", ComparisonOperator.IsDateBefore, false)]
    [InlineData("DateTime", "2024-01-15T00:00:00Z", ComparisonOperator.IsDateAfter, false)]
    [InlineData("DateTimeOffset", "2024-01-15T00:00:00Z", ComparisonOperator.IsDateBefore, false)]
    [InlineData("DateTimeOffset", "2024-01-15T00:00:00Z", ComparisonOperator.IsDateAfter, false)]
#if !NETCOREAPP3_1
    [InlineData("DateOnly", "2024-01-14T00:00:00Z", ComparisonOperator.IsDateBefore, true)]
    [InlineData("DateOnly", "2024-01-14T00:00:00Z", ComparisonOperator.IsDateAfter, false)]
    [InlineData("DateOnly", "2024-01-16T00:00:00Z", ComparisonOperator.IsDateBefore, false)]
    [InlineData("DateOnly", "2024-01-16T00:00:00Z", ComparisonOperator.IsDateAfter, true)]
#endif
    public void CanPerformDateComparisonsOfTypedPropertiesAgainstExactDate(
        string type,
        string joinDate,
        ComparisonOperator comparison,
        bool expected)
    {
        var date = DateTimeOffset.Parse(joinDate, CultureInfo.InvariantCulture);
        // Cast each value, or the switch converts a DateTime to a DateTimeOffset where DateOnly is missing.
        var propertyValue = type switch
        {
            "DateTime" => (object)date.UtcDateTime,
            // Unspecified kind, read as UTC; read at a local offset east of UTC, it would be before DateTime.MinValue.
            "default(DateTime)" => (object)default(DateTime),
            "DateTimeOffset" => (object)date,
#if !NETCOREAPP3_1
            "DateOnly" => (object)DateOnly.FromDateTime(date.UtcDateTime),
#endif
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue("2024-01-15T00:00:00Z"),
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, TimeProvider.System, NullLogger<LocalEvaluator>.Instance);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "1234b",
            personProperties: new Dictionary<string, object?> { ["join_date"] = propertyValue });

        Assert.Equal(expected, result);
    }

    // Each pair has one row that fails when a date without an offset is read west of UTC and one
    // that fails east of it, so the test catches a local-time read whatever zone the machine is in.
    [Theory]
    [InlineData("2024-01-15", "2024-01-14T23:59:59Z", ComparisonOperator.IsDateBefore, true)]
    [InlineData("2024-01-15", "2024-01-15T00:00:01Z", ComparisonOperator.IsDateBefore, false)]
    [InlineData("2024-01-15", "2024-01-14T23:59:59Z", ComparisonOperator.IsDateAfter, false)]
    [InlineData("2024-01-15", "2024-01-15T00:00:01Z", ComparisonOperator.IsDateAfter, true)]
    [InlineData("2024-01-15", "2024-01-15T00:00:00Z", ComparisonOperator.IsDateAfter, false)]
    [InlineData("2024-01-15T00:00:00Z", "2024-01-15 00:00:00", ComparisonOperator.IsDateAfter, false)]
    [InlineData("2024-01-15 10:00:00", "2024-01-15T09:59:59Z", ComparisonOperator.IsDateBefore, true)]
    [InlineData("2024-01-15 10:00:00", "2024-01-15T10:00:01Z", ComparisonOperator.IsDateBefore, false)]
    [InlineData("2024-01-15T00:00:00Z", "2024-01-14 23:59:59", ComparisonOperator.IsDateBefore, true)]
    [InlineData("2024-01-15T00:00:00Z", "2024-01-15 00:00:01", ComparisonOperator.IsDateBefore, false)]
    public void ReadsDatesWithoutAnOffsetAsUtc(
        string filterDate,
        string joinDate,
        ComparisonOperator comparison,
        bool expected)
    {
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue(filterDate),
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, TimeProvider.System, NullLogger<LocalEvaluator>.Instance);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "1234b",
            personProperties: new Dictionary<string, object?> { ["join_date"] = joinDate });

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("2024-01-14T23:59:59", true)]
    [InlineData("2024-01-15T00:00:01", false)]
    public void ReadsADateTimeOfUnspecifiedKindAsUtc(string joinDate, bool expected)
    {
        var propertyValue = DateTime.Parse(joinDate, CultureInfo.InvariantCulture);
        Assert.Equal(DateTimeKind.Unspecified, propertyValue.Kind);
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue("2024-01-15T00:00:00Z"),
                    Operator = ComparisonOperator.IsDateBefore
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, TimeProvider.System, NullLogger<LocalEvaluator>.Instance);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "1234b",
            personProperties: new Dictionary<string, object?> { ["join_date"] = propertyValue });

        Assert.Equal(expected, result);
    }

    // th-TH uses the Thai Buddhist calendar, fa-IR the Persian one and ar-SA the Hijri one, so a
    // parse under the current culture reads 2024-01-15 as a year centuries away, or not at all. Only
    // one side of each row is in that form; a value with a T was read correctly, so the error shows.
    [Theory]
    [InlineData("th-TH", "2024-01-15", "2024-01-14T23:59:59Z", true)]
    [InlineData("th-TH", "2024-01-15T00:00:00Z", "2024-01-15 00:00:01", false)]
    [InlineData("fa-IR", "2024-01-15", "2024-01-15T00:00:01Z", false)]
    [InlineData("fa-IR", "2024-01-15T00:00:00Z", "2024-01-14 23:59:59", true)]
    [InlineData("ar-SA", "2024-01-15", "2024-01-14T23:59:59Z", true)]
    [InlineData("ar-SA", "2024-01-15T00:00:00Z", "2024-01-15 00:00:01", false)]
    public void ReadsDatesTheSameWayUnderANonGregorianCulture(
        string cultureName,
        string filterDate,
        string joinDate,
        bool expected)
    {
        using var _ = TestCulture.Use(cultureName);
        Assert.Equal(expected, EvaluateIsDateBefore(filterDate, joinDate));
    }

    // A date in another format, such as what DateTime.ToString() writes, is still read with the
    // current culture: day first under pt-BR and de-DE, month first under en-US, and a time the
    // invariant culture can't read after a yyyy-MM-dd date, as fi-FI writes it.
    [Theory]
    [InlineData("pt-BR", "01/02/2024", false)]
    [InlineData("pt-BR", "15/01/2024", true)]
    [InlineData("de-DE", "01.02.2024", false)]
    [InlineData("en-US", "01/02/2024", true)]
    [InlineData("fi-FI", "2024-01-15 22.30.45", true)]
    public void ReadsDatesInOtherFormatsWithTheCurrentCulture(string cultureName, string joinDate, bool expected)
    {
        using var _ = TestCulture.Use(cultureName);
        Assert.Equal(expected, EvaluateIsDateBefore("2024-01-16", joinDate));
    }

    static StringOrValue<bool> EvaluateIsDateBefore(string filterDate, string joinDate)
    {
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue(filterDate),
                    Operator = ComparisonOperator.IsDateBefore
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, TimeProvider.System, NullLogger<LocalEvaluator>.Instance);

        return localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "1234b",
            personProperties: new Dictionary<string, object?> { ["join_date"] = joinDate });
    }

    [Theory]
    [InlineData("2024-01-21T16:15:49Z", ComparisonOperator.IsDateBefore, "-30h", true)]
    [InlineData("2024-01-21T16:15:51Z", ComparisonOperator.IsDateBefore, "-30h", false)]
    [InlineData("2023-12-29T22:15:49Z", ComparisonOperator.IsDateBefore, "-24d", true)]
    [InlineData("2023-12-29T22:15:51Z", ComparisonOperator.IsDateBefore, "-24d", false)]
    [InlineData("2024-01-08T22:15:49Z", ComparisonOperator.IsDateBefore, "-2w", true)]
    [InlineData("2024-01-08T22:15:51Z", ComparisonOperator.IsDateBefore, "-2w", false)]
    [InlineData("2023-12-22T22:15:49Z", ComparisonOperator.IsDateBefore, "-1m", true)]
    [InlineData("2023-12-22T22:15:51Z", ComparisonOperator.IsDateBefore, "-1m", false)]
    [InlineData("2023-01-22T22:15:49Z", ComparisonOperator.IsDateBefore, "-1y", true)]
    [InlineData("2023-01-22T22:15:51Z", ComparisonOperator.IsDateBefore, "-1y", false)]
    [InlineData("2024-01-21T16:15:49Z", ComparisonOperator.IsDateAfter, "-30h", false)]
    [InlineData("2024-01-21T16:15:51Z", ComparisonOperator.IsDateAfter, "-30h", true)]
    [InlineData("2023-12-29T22:15:49Z", ComparisonOperator.IsDateAfter, "-24d", false)]
    [InlineData("2023-12-29T22:15:51Z", ComparisonOperator.IsDateAfter, "-24d", true)]
    [InlineData("2024-01-08T22:15:49Z", ComparisonOperator.IsDateAfter, "-2w", false)]
    [InlineData("2024-01-08T22:15:51Z", ComparisonOperator.IsDateAfter, "-2w", true)]
    [InlineData("2023-12-22T22:15:49Z", ComparisonOperator.IsDateAfter, "-1m", false)]
    [InlineData("2023-12-22T22:15:51Z", ComparisonOperator.IsDateAfter, "-1m", true)]
    [InlineData("2023-01-22T22:15:49Z", ComparisonOperator.IsDateAfter, "-1y", false)]
    [InlineData("2023-01-22T22:15:51Z", ComparisonOperator.IsDateAfter, "-1y", true)]
    public void CanPerformDateComparisonCorrectlyWhenPropertyIsString(
        string overrideValue,
        ComparisonOperator comparison,
        string relativeDateString,
        bool expected)
    {
        var timeProvider = new FakeTimeProvider();
        var now = DateTimeOffset.Parse("2024-01-22T22:15:50Z", CultureInfo.InvariantCulture);
        timeProvider.SetUtcNow(now);
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue(relativeDateString),
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, timeProvider, NullLogger<LocalEvaluator>.Instance);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "some-distinct-id",
            personProperties: new Dictionary<string, object?>
            {
                ["join_date"] = overrideValue
            });

        Assert.Equal(expected, result);
    }

    [Theory] // test_match_property_date_operators the timezone aware section
    [InlineData("2022-05-30", ComparisonOperator.IsDateBefore, false)]
    [InlineData("2022-03-30", ComparisonOperator.IsDateBefore, true)]
    [InlineData("2022-04-05 12:34:11 +01:00", ComparisonOperator.IsDateBefore, true)]
    [InlineData("2022-04-05 12:35:11 +02:00", ComparisonOperator.IsDateBefore, true)]
    [InlineData("2022-04-05 12:35:11 +02:00", ComparisonOperator.IsDateAfter, false)]
    [InlineData("2022-04-05 11:34:13 +00:00", ComparisonOperator.IsDateBefore, false)]
    [InlineData("2022-04-05 11:34:13 +00:00", ComparisonOperator.IsDateAfter, true)]
    public void CanPerformDateComparisonAgainstExactDate(
        string joinDate,
        ComparisonOperator comparison,
        bool expected)
    {
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue("2022-04-05 12:34:12 +01:00"),
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, TimeProvider.System, NullLogger<LocalEvaluator>.Instance);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "join_date",
            distinctId: "some-distinct-id",
            personProperties: new Dictionary<string, object?>
            {
                ["join_date"] = joinDate
            });

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("not a date", ComparisonOperator.IsDateBefore)]
    [InlineData("not a date", ComparisonOperator.IsDateAfter)]
    [InlineData("", ComparisonOperator.IsDateBefore)]
    [InlineData("", ComparisonOperator.IsDateAfter)]
    [InlineData(42, ComparisonOperator.IsDateBefore)]
    [InlineData(42, ComparisonOperator.IsDateAfter)]
    [InlineData("42", ComparisonOperator.IsDateBefore)]
    [InlineData("42", ComparisonOperator.IsDateAfter)]
    public void ThrowsInconclusiveMatchExceptionWhenPropertyIsNotADate(object? joinDate, ComparisonOperator comparison)
    {
        var properties = new Dictionary<string, object?>
        {
            ["join_date"] = joinDate
        };
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue("-30h"),
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, TimeProvider.System, NullLogger<LocalEvaluator>.Instance);

        Assert.Throws<InconclusiveMatchException>(() =>
        {
            localEvaluator.EvaluateFeatureFlag(
                key: "join_date",
                distinctId: "some-distinct-id",
                personProperties: properties);
        });
    }

    [Theory]
    [InlineData("some fine garbage", ComparisonOperator.IsDateAfter)]
    [InlineData("some fine garbage", ComparisonOperator.IsDateBefore)]
    [InlineData("-1D", ComparisonOperator.IsDateAfter)]
    [InlineData("-1D", ComparisonOperator.IsDateBefore)]
    public void ThrowsInconclusiveMatchExceptionWhenFilterValueNotDate(string filterValue, ComparisonOperator comparison)
    {
        var properties = new Dictionary<string, object?>
        {
            ["join_date"] = new DateTime(2024, 01, 01)
        };
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue(filterValue),
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, TimeProvider.System, NullLogger<LocalEvaluator>.Instance);

        Assert.Throws<InconclusiveMatchException>(() =>
        {
            localEvaluator.EvaluateFeatureFlag(
                key: "join_date",
                distinctId: "some-distinct-id",
                personProperties: properties);
        });
    }

    [Theory]
    [InlineData((ComparisonOperator)999)]
    [InlineData(ComparisonOperator.Unknown)]
    public void ThrowsInconclusiveMatchExceptionWhenUnknownOperator(ComparisonOperator comparison)
    {
        var properties = new Dictionary<string, object?>
        {
            ["join_date"] = new DateTime(2024, 01, 01)
        };
        var flags = CreateFlags(
            key: "join_date",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "join_date",
                    Value = new PropertyFilterValue("2025-01-01"),
                    Operator = comparison
                }
            ]
        );
        var localEvaluator = new LocalEvaluator(flags, TimeProvider.System, NullLogger<LocalEvaluator>.Instance);

        Assert.Throws<InconclusiveMatchException>(() =>
        {
            localEvaluator.EvaluateFeatureFlag(
                key: "join_date",
                distinctId: "some-distinct-id",
                personProperties: properties);
        });
    }

    // A fractional rollout such as 0.1% has to survive deserialization and bucketing.
    // `user-2912` hashes to ~0.0000142 (inside 0.1%) and `user-212` to ~0.0042866
    // (outside 0.1%, but inside 0.5%). Truncating the percentage to an integer would
    // put both users outside the bucket.
    [Theory]
    [InlineData("0.1", "user-2912", true)]
    [InlineData("0.1", "user-212", false)]
    [InlineData("0.5", "user-212", true)]
    public void MatchesFractionalRolloutPercentage(string rolloutPercentage, string distinctId, bool expected)
    {
        var json = $$"""
        {
            "flags": [
                {
                    "id": 42,
                    "team_id": 23,
                    "name": "fractional-rollout-feature-flag",
                    "key": "fractional-rollout",
                    "active": true,
                    "filters": {
                        "groups": [
                            {
                                "properties": [],
                                "rollout_percentage": {{rolloutPercentage}}
                            }
                        ]
                    }
                }
            ],
            "group_type_mapping": {}
        }
        """;
        var flags = JsonSerializer.Deserialize<LocalEvaluationApiResult>(json, JsonSerializerHelper.Options)!;
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(key: "fractional-rollout", distinctId: distinctId);

        Assert.Equal(expected, result);
    }

    // The boundaries have to keep behaving after widening the percentage to a double:
    // 100.0 lets everybody through, 0.0 lets nobody through, and an explicit null is
    // treated as an unbounded rollout.
    [Theory]
    [InlineData("100.0", "user-2912", true)]
    [InlineData("100.0", "user-212", true)]
    [InlineData("0.0", "user-2912", false)]
    [InlineData("0.0", "user-212", false)]
    [InlineData("null", "user-2912", true)]
    [InlineData("null", "user-212", true)]
    public void MatchesBoundaryRolloutPercentage(string rolloutPercentage, string distinctId, bool expected)
    {
        var json = $$"""
        {
            "flags": [
                {
                    "id": 42,
                    "team_id": 23,
                    "name": "boundary-rollout-feature-flag",
                    "key": "boundary-rollout",
                    "active": true,
                    "filters": {
                        "groups": [
                            {
                                "properties": [],
                                "rollout_percentage": {{rolloutPercentage}}
                            }
                        ]
                    }
                }
            ],
            "group_type_mapping": {}
        }
        """;
        var flags = JsonSerializer.Deserialize<LocalEvaluationApiResult>(json, JsonSerializerHelper.Options)!;
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(key: "boundary-rollout", distinctId: distinctId);

        Assert.Equal(expected, result);
    }
}

public class TheMixedTargetingEvaluation
{
    static LocalEvaluationApiResult CreateMixedFlag()
    {
        return new LocalEvaluationApiResult
        {
            Flags = [
                new LocalFeatureFlag
                {
                    Id = 1,
                    TeamId = 1,
                    Name = "Mixed Flag",
                    Key = "mixed-flag",
                    Active = true,
                    Filters = new FeatureFlagFilters
                    {
                        AggregationGroupTypeIndex = null,
                        Groups = [
                            new FeatureFlagGroup
                            {
                                AggregationGroupTypeIndex = 0,
                                Properties = [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Group,
                                        Key = "plan",
                                        Value = new PropertyFilterValue("enterprise"),
                                        Operator = ComparisonOperator.Exact,
                                        GroupTypeIndex = 0
                                    }
                                ],
                                RolloutPercentage = 100
                            },
                            new FeatureFlagGroup
                            {
                                AggregationGroupTypeIndex = null,
                                Properties = [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "email",
                                        Value = new PropertyFilterValue("test@example.com"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 100
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string> { { "0", "company" } }
        };
    }

    static LocalEvaluationApiResult CreateOnlyGroupFlag()
    {
        return new LocalEvaluationApiResult
        {
            Flags = [
                new LocalFeatureFlag
                {
                    Id = 2,
                    TeamId = 1,
                    Name = "Only Group Flag",
                    Key = "only-group-flag",
                    Active = true,
                    Filters = new FeatureFlagFilters
                    {
                        AggregationGroupTypeIndex = null,
                        Groups = [
                            new FeatureFlagGroup
                            {
                                AggregationGroupTypeIndex = 0,
                                Properties = [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Group,
                                        Key = "plan",
                                        Value = new PropertyFilterValue("enterprise"),
                                        Operator = ComparisonOperator.Exact,
                                        GroupTypeIndex = 0
                                    }
                                ],
                                RolloutPercentage = 100
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string> { { "0", "company" } }
        };
    }

    public static IEnumerable<object?[]> MixedFlagCases =>
    [
        // person condition matches when no groups passed
        ["user-1", null, new Dictionary<string, object?> { ["email"] = "test@example.com" }, true],
        // group condition matches when group props match
        [
            "user-2",
            new GroupCollection { new Group("company", "acme", new Dictionary<string, object?> { ["plan"] = "enterprise" }) },
            new Dictionary<string, object?> { ["email"] = "nope@example.com" },
            true
        ],
        // no match when both person and group fail
        [
            "user-3",
            new GroupCollection { new Group("company", "acme", new Dictionary<string, object?> { ["plan"] = "free" }) },
            new Dictionary<string, object?> { ["email"] = "nope@example.com" },
            false
        ],
    ];

    [Theory]
    [MemberData(nameof(MixedFlagCases))]
    public void EvaluatesMixedFlagAcrossPersonAndGroupConditions(
        string distinctId,
        GroupCollection? groups,
        Dictionary<string, object?>? personProperties,
        bool expected)
    {
        var localEvaluator = new LocalEvaluator(CreateMixedFlag());

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "mixed-flag",
            distinctId: distinctId,
            groups: groups,
            personProperties: personProperties);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void OnlyGroupConditionWithNoGroupsPassedReturnsFalseWithoutThrowing()
    {
        var localEvaluator = new LocalEvaluator(CreateOnlyGroupFlag());

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "only-group-flag",
            distinctId: "user-1");

        // Group condition skips (no groups passed); no inconclusive raised.
        Assert.Equal(false, result);
    }

    // Group keys whose hash against `Hash("rollout-flag", <key>)` straddles the 50% bucket,
    // and a distinct_id whose hash is also outside the bucket. If the matcher regressed to
    // bucketing on distinct_id, both assertions below would yield false and the in-bucket
    // assertion would fail.
    [Theory]
    [InlineData("company-7", true)]   // hash ~0.118 → in bucket at 50%
    [InlineData("company-2", false)]  // hash ~0.803 → out of bucket at 50%
    public void RolloutUsesGroupKeyForGroupConditionsUnderMixedFlags(string groupKey, bool expected)
    {
        const string flagKey = "rollout-flag";
        const string distinctId = "user-0"; // Hash("rollout-flag", "user-0") ~0.788 (out at 50%)
        var flags = new LocalEvaluationApiResult
        {
            Flags = [
                new LocalFeatureFlag
                {
                    Id = 3,
                    TeamId = 1,
                    Name = "Rollout Flag",
                    Key = flagKey,
                    Active = true,
                    Filters = new FeatureFlagFilters
                    {
                        AggregationGroupTypeIndex = null,
                        Groups = [
                            new FeatureFlagGroup
                            {
                                AggregationGroupTypeIndex = 0,
                                Properties = [],
                                RolloutPercentage = 50
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string> { { "0", "company" } }
        };
        var localEvaluator = new LocalEvaluator(flags);
        var groups = new GroupCollection
        {
            new Group("company", groupKey)
        };

        var result = localEvaluator.EvaluateFeatureFlag(
            key: flagKey,
            distinctId: distinctId,
            groups: groups);

        Assert.Equal(expected, result);
    }
}

public class TheFlagDependencyEvaluationMethod
{
    static LocalEvaluationApiResult CreateFlagsWithDependencies(
        Dictionary<string, LocalFeatureFlag> flags)
    {
        return new LocalEvaluationApiResult
        {
            Flags = flags.Values.ToArray(),
            GroupTypeMapping = new Dictionary<string, string>()
        };
    }

    static LocalFeatureFlag CreateSimpleFlag(string key, bool active = true)
    {
        return new LocalFeatureFlag
        {
            Id = 42,
            TeamId = 23,
            Name = $"{key}-feature-flag",
            Key = key,
            Active = active,
            Filters = new FeatureFlagFilters
            {
                Groups = [
                    new FeatureFlagGroup
                    {
                        Properties = [],
                        RolloutPercentage = 100
                    }
                ]
            }
        };
    }

    static LocalFeatureFlag CreateFlagWithDependency(string key, string dependencyKey, bool expectedValue, IReadOnlyList<string>? dependencyChain = null)
    {
        return new LocalFeatureFlag
        {
            Id = 42,
            TeamId = 23,
            Name = $"{key}-feature-flag",
            Key = key,
            Active = true,
            Filters = new FeatureFlagFilters
            {
                Groups = [
                    new FeatureFlagGroup
                    {
                        Properties = [
                            new PropertyFilter
                            {
                                Type = FilterType.Flag,
                                Key = dependencyKey,
                                Value = new PropertyFilterValue(expectedValue),
                                Operator = ComparisonOperator.FlagEvaluatesTo,
                                DependencyChain = dependencyChain
                            }
                        ],
                        RolloutPercentage = 100
                    }
                ]
            }
        };
    }

    static LocalFeatureFlag CreateFlagWithDependencyOnVariant(
        string key,
        string dependencyKey,
        string expectedVariant,
        IReadOnlyList<string>? dependencyChain = null)
    {
        return new LocalFeatureFlag
        {
            Id = 42,
            TeamId = 23,
            Name = $"{key}-feature-flag",
            Key = key,
            Active = true,
            Filters = new FeatureFlagFilters
            {
                Groups = [
                    new FeatureFlagGroup
                    {
                        Properties = [
                            new PropertyFilter
                            {
                                Type = FilterType.Flag,
                                Key = dependencyKey,
                                Value = new PropertyFilterValue(expectedVariant),
                                Operator = ComparisonOperator.FlagEvaluatesTo,
                                DependencyChain = dependencyChain
                            }
                        ],
                        RolloutPercentage = 100
                    }
                ]
            }
        };
    }

    static LocalFeatureFlag CreateMultivariateFlagWithDependencyOnVariant(
        string key,
        string dependencyKey,
        string expectedVariant,
        IReadOnlyList<string> dependencyChain,
        params string[] variantKeys)
    {
        var variants = variantKeys.Select((variantKey, _) => new Variant
        {
            Key = variantKey,
            Name = $"Variant {variantKey}",
            RolloutPercentage = 100.0 / variantKeys.Length
        }).ToArray();

        return new LocalFeatureFlag
        {
            Id = 43,
            TeamId = 23,
            Name = $"{key}-feature-flag",
            Key = key,
            Active = true,
            Filters = new FeatureFlagFilters
            {
                Groups = [
                    new FeatureFlagGroup
                    {
                        Properties = [
                            new PropertyFilter
                            {
                                Type = FilterType.Flag,
                                Key = dependencyKey,
                                Value = new PropertyFilterValue(expectedVariant),
                                Operator = ComparisonOperator.FlagEvaluatesTo,
                                DependencyChain = dependencyChain
                            }
                        ],
                        RolloutPercentage = 100
                    }
                ],
                Multivariate = new Multivariate
                {
                    Variants = variants
                }
            }
        };
    }

    static LocalFeatureFlag CreateMultivariateFlagWithVariants(
        string key,
        bool active = true,
        params string[] variantKeys)
    {
        var variants = variantKeys.Select((variantKey, _) => new Variant
        {
            Key = variantKey,
            Name = $"Variant {variantKey}",
            RolloutPercentage = 100.0 / variantKeys.Length
        }).ToArray();

        // Create conditions so we can explicitly target variants
        var filterGroups = variants.Select(variant =>
            new FeatureFlagGroup
            {
                Variant = variant.Key,
                Properties = [
                    new PropertyFilter
                    {
                        Type = FilterType.Person,
                        Key = "email",
                        Value = new PropertyFilterValue(variant.Key + "@example.com"),
                        Operator = ComparisonOperator.Exact
                    }
                ],
                RolloutPercentage = 100
            }).ToList();
        filterGroups.Add(
            new FeatureFlagGroup
            {
                Properties = [],
                RolloutPercentage = 100
            });


        return new LocalFeatureFlag
        {
            Id = 44,
            TeamId = 23,
            Name = $"{key}-feature-flag",
            Key = key,
            Active = active,
            Filters = new FeatureFlagFilters
            {
                Groups = filterGroups,
                Multivariate = new Multivariate
                {
                    Variants = variants
                }
            }
        };
    }

    [Fact]
    public void TestsSimpleFlagEvaluation()
    {
        var simpleFlag = CreateSimpleFlag("simple-flag", active: true);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["simple-flag"] = simpleFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "simple-flag",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?>());

        Assert.True(result.Value); // This should be true for a simple active flag
    }

    [Fact]
    public void EvaluatesSimpleFlagDependency()
    {
        var dependencyFlag = CreateSimpleFlag("dependency-flag", active: true);
        var mainFlag = CreateFlagWithDependency("main-flag", "dependency-flag", expectedValue: true, ["dependency-flag"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["dependency-flag"] = dependencyFlag,
            ["main-flag"] = mainFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        // First, let's make sure the dependency flag evaluates correctly on its own
        var dependencyResult = localEvaluator.EvaluateFeatureFlag(
            key: "dependency-flag",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?>());

        Assert.True(dependencyResult.Value); // This should be true

        // Now test the main flag that depends on dependency-flag
        var result = localEvaluator.EvaluateFeatureFlag(
            key: "main-flag",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?>());


        Assert.True(result.Value);
    }

    [Fact]
    public void ReturnsFalseWhenDependencyDoesNotMatch()
    {
        var dependencyFlag = CreateSimpleFlag("dependency-flag", active: false); // Inactive dependency
        var mainFlag = CreateFlagWithDependency("main-flag", "dependency-flag", expectedValue: true, ["dependency-flag"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["dependency-flag"] = dependencyFlag,
            ["main-flag"] = mainFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "main-flag",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?>());

        Assert.False(result.Value);
    }

    [Fact]
    public void HandlesCircularDependenciesWithEmptyChain()
    {
        // Create flags with circular dependency (empty chain)
        var flagA = new LocalFeatureFlag
        {
            Id = 42,
            TeamId = 23,
            Name = "flag-a",
            Key = "flag-a",
            Active = true,
            Filters = new FeatureFlagFilters
            {
                Groups = [
                    new FeatureFlagGroup
                    {
                        Properties = [
                            new PropertyFilter
                            {
                                Type = FilterType.Flag,
                                Key = "flag-b",
                                Value = new PropertyFilterValue(true),
                                Operator = ComparisonOperator.FlagEvaluatesTo,
                                DependencyChain = [] // Empty chain indicates circular dependency
                            }
                        ],
                        RolloutPercentage = 100
                    }
                ]
            }
        };

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["flag-a"] = flagA,
            ["flag-b"] = CreateSimpleFlag("flag-b", active: true),
            ["valid-flag"] = CreateFlagWithDependency("valid-flag", "flag-b", expectedValue: true, ["flag-b"])
        });

        var localEvaluator = new LocalEvaluator(flags);
        Assert.True(localEvaluator.EvaluateFeatureFlag("valid-flag", "test-user", personProperties: new Dictionary<string, object?>()).Value);

        Assert.Throws<InconclusiveMatchException>(() =>
            localEvaluator.EvaluateFeatureFlag(
                key: "flag-a",
                distinctId: "test-user",
                personProperties: new Dictionary<string, object?>())
        );
    }

    [Fact]
    public void ThrowsInconclusiveMatchExceptionWhenDependencyFlagNotFound()
    {
        var mainFlag = CreateFlagWithDependency("main-flag", "non-existent-flag", expectedValue: true, ["non-existent-flag"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["main-flag"] = mainFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        Assert.Throws<InconclusiveMatchException>(() =>
            localEvaluator.EvaluateFeatureFlag(
                key: "main-flag",
                distinctId: "test-user",
                personProperties: new Dictionary<string, object?>()));
    }

    [Fact]
    public void EvaluatesMultiLevelDependencyChain()
    {
        var flagA = CreateSimpleFlag("flag-a", active: true);
        var flagB = CreateFlagWithDependency("flag-b", "flag-a", expectedValue: true, ["flag-a"]);
        var flagC = CreateFlagWithDependency("flag-c", "flag-b", expectedValue: true, ["flag-a", "flag-b"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["flag-a"] = flagA,
            ["flag-b"] = flagB,
            ["flag-c"] = flagC
        });

        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "flag-c",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?>());

        Assert.True(result.Value);
    }

    [Fact]
    public void ReturnsFalseWhenEarlyDependencyInChainFails()
    {
        var flagA = CreateSimpleFlag("flag-a", active: false); // This will cause the chain to fail
        var flagB = CreateFlagWithDependency("flag-b", "flag-a", expectedValue: true, ["flag-a"]);
        var flagC = CreateFlagWithDependency("flag-c", "flag-b", expectedValue: true, ["flag-a", "flag-b"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["flag-a"] = flagA,
            ["flag-b"] = flagB,
            ["flag-c"] = flagC
        });

        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "flag-c",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?>());

        Assert.False(result.Value);
    }

    [Fact]
    public void ThrowsInconclusiveMatchExceptionWhenDependencyChainFlagNotFound()
    {
        var mainFlag = CreateFlagWithDependency("main-flag", "dependency-flag", expectedValue: true, ["missing-ancestor", "dependency-flag"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["main-flag"] = mainFlag,
            ["dependency-flag"] = CreateSimpleFlag("dependency-flag", active: true),
            ["valid-flag"] = CreateFlagWithDependency("valid-flag", "dependency-flag", expectedValue: true, ["dependency-flag"])
        });

        var localEvaluator = new LocalEvaluator(flags);

        Assert.True(localEvaluator.EvaluateFeatureFlag("valid-flag", "test-user", personProperties: new Dictionary<string, object?>()).Value);
        Assert.Throws<InconclusiveMatchException>(() =>
            localEvaluator.EvaluateFeatureFlag(
                key: "main-flag",
                distinctId: "test-user",
                personProperties: new Dictionary<string, object?>()));
    }

    [Fact]
    public void EvaluatesFlagDependencyWithPersonPropertiesCorrectly()
    {
        // Create a dependency flag that depends on email property
        var dependencyFlag = new LocalFeatureFlag
        {
            Id = 1,
            TeamId = 1,
            Name = "dependency-flag",
            Key = "dependency-flag",
            Active = true,
            Filters = new FeatureFlagFilters
            {
                Groups =
                [
                    new FeatureFlagGroup
                    {
                        Properties =
                        [
                            new PropertyFilter
                            {
                                Key = "email",
                                Value = new PropertyFilterValue("phil@example.com"),
                                Operator = ComparisonOperator.Exact,
                                Type = FilterType.Person
                            }
                        ],
                        RolloutPercentage = 100
                    }
                ]
            }
        };

        // Create main flag that depends on the dependency flag
        var mainFlag = CreateFlagWithDependency("test-flag-dependency", "dependency-flag", expectedValue: true, ["dependency-flag"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["dependency-flag"] = dependencyFlag,
            ["test-flag-dependency"] = mainFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        // Test with matching email
        var result = localEvaluator.EvaluateFeatureFlag(
            key: "test-flag-dependency",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?> { ["email"] = "phil@example.com" });

        Assert.True(result.Value); // Should be true because dependency matches

        // Test with non-matching email
        var result2 = localEvaluator.EvaluateFeatureFlag(
            key: "test-flag-dependency",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?> { ["email"] = "other@example.com" });

        Assert.False(result2.Value); // Should be false because dependency doesn't match
    }

    [Fact]
    public void EvaluatesMultivariateFlagDependencyAgainstSpecificVariant()
    {
        // Create a multivariate leaf flag with "control" and "test" variants
        var leafFlag = CreateMultivariateFlagWithVariants("leaf-flag", active: true, "control", "test");

        // Create dependent flag that checks if leaf-flag evaluates to "control"
        var dependentFlag = CreateFlagWithDependencyOnVariant("dependent-flag", "leaf-flag", "control", ["leaf-flag"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["leaf-flag"] = leafFlag,
            ["dependent-flag"] = dependentFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        // Make sure the leaf flag evaluates to the variant we expect
        Assert.Equal("control", localEvaluator.EvaluateFeatureFlag(
            key: "leaf-flag",
            distinctId: "user-control",
            personProperties: new()
            {
                ["email"] = "control@example.com"
            }));
        Assert.Equal("test", localEvaluator.EvaluateFeatureFlag(
            key: "leaf-flag",
            distinctId: "user-control",
            personProperties: new()
            {
                ["email"] = "test@example.com"
            }));

        // Test when leaf-flag evaluates to "control" variant - dependent should be true
        Assert.True(localEvaluator.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "user-control",
            personProperties: new()
            {
                ["email"] = "control@example.com"
            }).Value);

        // Test when leaf-flag evaluates to "test" variant - dependent should be false
        Assert.False(localEvaluator.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "user-test",
            personProperties: new()
            {
                ["email"] = "test@example.com"
            }).Value);
    }

    [Fact]
    public void EvaluatesMultivariateFlagDependencyAgainstBooleanTrue()
    {
        // Create a multivariate leaf flag
        var leafFlag = CreateMultivariateFlagWithVariants("leaf-flag", active: true, "control", "test");

        // Create dependent flag that checks if leaf-flag evaluates to true (any variant)
        var dependentFlag = CreateFlagWithDependency("dependent-flag", "leaf-flag", expectedValue: true, ["leaf-flag"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["leaf-flag"] = leafFlag,
            ["dependent-flag"] = dependentFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        // Test when leaf-flag evaluates to "control" variant - dependent should be true
        Assert.True(localEvaluator.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "user-control",
            personProperties: new()
            {
                ["email"] = "control@example.com"
            }).Value);

        // Test when leaf-flag evaluates to "test" variant - dependent should be true
        Assert.True(localEvaluator.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "user-test",
            personProperties: new()
            {
                ["email"] = "test@example.com"
            }).Value);

        // Test with inactive leaf flag - should make dependent false
        var inactiveLeafFlag = CreateMultivariateFlagWithVariants("leaf-flag", active: false, "control", "test");

        // Create dependent flag that checks if leaf-flag evaluates to true (any variant)
        var dependentOnInactiveFlag = CreateFlagWithDependency("dependent-flag", "leaf-flag", expectedValue: true, ["leaf-flag"]);

        var flagsWithInactive = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["leaf-flag"] = inactiveLeafFlag,
            ["dependent-flag"] = dependentOnInactiveFlag
        });
        var localEvaluatorWithInactive = new LocalEvaluator(flagsWithInactive);
        // Since inactive-leaf-flag evaluates to false, and dependent expects false, result should be true
        Assert.False(localEvaluatorWithInactive.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?>()).Value);
    }

    [Fact]
    public void EvaluatesMultivariateFlagDependencyAgainstBooleanFalse()
    {
        // Create a multivariate leaf flag
        var leafFlag = CreateMultivariateFlagWithVariants("leaf-flag", active: true, "control", "test");

        // Create dependent flag that checks if leaf-flag evaluates to false
        var dependentFlag = CreateFlagWithDependency("dependent-flag", "leaf-flag", expectedValue: false, ["leaf-flag"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["leaf-flag"] = leafFlag,
            ["dependent-flag"] = dependentFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        // Test when leaf-flag evaluates to "control" variant - dependent should be true
        Assert.False(localEvaluator.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "user-control",
            personProperties: new Dictionary<string, object?>()).Value);

        // Test when leaf-flag evaluates to "test" variant - dependent should be true
        Assert.False(localEvaluator.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "user-test",
            personProperties: new Dictionary<string, object?>()).Value);

        // Test with inactive leaf flag - should make dependent true since leaf evaluates to false
        var inactiveLeafFlag = CreateMultivariateFlagWithVariants("inactive-leaf-flag", active: false, "control", "test");
        var dependentFlagForInactive = CreateFlagWithDependency("dependent-flag-for-inactive", "inactive-leaf-flag", expectedValue: false, ["inactive-leaf-flag"]);

        var flagsWithInactive = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["inactive-leaf-flag"] = inactiveLeafFlag,
            ["dependent-flag-for-inactive"] = dependentFlagForInactive
        });

        var localEvaluatorWithInactive = new LocalEvaluator(flagsWithInactive);

        // Since inactive-leaf-flag evaluates to false, and dependent expects false, result should be true
        Assert.True(localEvaluatorWithInactive.EvaluateFeatureFlag(
            key: "dependent-flag-for-inactive",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?>()).Value);
    }

    [Fact]
    public void EvaluatesMultiLevelMultivariateDependencyChain()
    {
        // Create a multivariate leaf flag with "control" and "test" variants
        var leafFlag = CreateMultivariateFlagWithVariants("leaf-flag", active: true, "control", "test");
        var intermediateFlag = CreateMultivariateFlagWithDependencyOnVariant(
            "intermediate-flag",
            "leaf-flag",
            "control",
            ["leaf-flag"],
            "blue", "green");
        var dependentFlag = CreateFlagWithDependencyOnVariant(
            "dependent-flag",
            "intermediate-flag",
            "blue",
            ["leaf-flag", "intermediate-flag"]);

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["leaf-flag"] = leafFlag,
            ["intermediate-flag"] = intermediateFlag,
            ["dependent-flag"] = dependentFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        // Make sure the leaf flag evaluates to the variant we expect
        Assert.Equal("control", localEvaluator.EvaluateFeatureFlag(
            key: "leaf-flag",
            distinctId: "user-control",
            personProperties: new()
            {
                ["email"] = "control@example.com"
            }));
        Assert.Equal("test", localEvaluator.EvaluateFeatureFlag(
            key: "leaf-flag",
            distinctId: "user-test",
            personProperties: new()
            {
                ["email"] = "test@example.com"
            }));
        // Make sure the intermediate flag evaluates to the expected variant
        Assert.Equal("blue", localEvaluator.EvaluateFeatureFlag(
            key: "intermediate-flag",
            distinctId: "blue-distinct-id", // Just happens to align with "blue" variant.
            personProperties: new()
            {
                ["email"] = "control@example.com"
            }));

        // Make sure the intermediate flag evaluates to the expected variant
        Assert.Equal("green", localEvaluator.EvaluateFeatureFlag(
            key: "intermediate-flag",
            distinctId: "green-distinct-id", // Just happens to align with "green" variant.
            personProperties: new()
            {
                ["email"] = "control@example.com"
            }));

        // Make sure the intermediate flag evaluates to false when leaf is "test"
        Assert.False(localEvaluator.EvaluateFeatureFlag(
            key: "intermediate-flag",
            distinctId: "green-distinct-id", // Just happens to align with "green" variant.
            personProperties: new()
            {
                ["email"] = "test@example.com"
            }).Value);

        // Test when leaf-flag evaluates to "control" variant, intermediate is "blue", and dependent should be true
        Assert.True(localEvaluator.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "blue-distinct-id",
            personProperties: new()
            {
                ["email"] = "control@example.com"
            }).Value);

        // Test when leaf-flag evaluates to "control" variant, intermediate is "green", and dependent should be false
        Assert.False(localEvaluator.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "green-distinct-id",
            personProperties: new()
            {
                ["email"] = "control@example.com"
            }).Value);

        // Test when leaf-flag evaluates to "test" variant, intermediate is False, and dependent should be false
        Assert.False(localEvaluator.EvaluateFeatureFlag(
            key: "dependent-flag",
            distinctId: "green-distinct-id",
            personProperties: new()
            {
                ["email"] = "test@example.com"
            }).Value);
    }

    [Fact]
    public void EvaluatesFlagWithCombinedDependencyAndPersonPropertyConditions()
    {
        // Create a simple dependency flag that's always active
        var dependencyFlag = CreateSimpleFlag("dependency-flag", active: true);

        // Create a flag that requires BOTH:
        // 1. dependency-flag to evaluate to true (flag dependency)
        // 2. email property to match specific value (person property filter)
        var combinedFlag = new LocalFeatureFlag
        {
            Id = 42,
            TeamId = 23,
            Name = "combined-flag",
            Key = "combined-flag",
            Active = true,
            Filters = new FeatureFlagFilters
            {
                Groups = [
                    new FeatureFlagGroup
                    {
                        Properties = [
                            // Flag dependency condition
                            new PropertyFilter
                            {
                                Type = FilterType.Flag,
                                Key = "dependency-flag",
                                Value = new PropertyFilterValue(true),
                                Operator = ComparisonOperator.FlagEvaluatesTo,
                                DependencyChain = ["dependency-flag"]
                            },
                            // Person property condition
                            new PropertyFilter
                            {
                                Type = FilterType.Person,
                                Key = "email",
                                Value = new PropertyFilterValue("test@example.com"),
                                Operator = ComparisonOperator.Exact
                            }
                        ],
                        RolloutPercentage = 100
                    }
                ]
            }
        };

        var flags = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["dependency-flag"] = dependencyFlag,
            ["combined-flag"] = combinedFlag
        });

        var localEvaluator = new LocalEvaluator(flags);

        // Test case 1: Both conditions match - should return true
        var result1 = localEvaluator.EvaluateFeatureFlag(
            key: "combined-flag",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?> { ["email"] = "test@example.com" });

        Assert.True(result1.Value);

        // Test case 2: Flag dependency matches but person property doesn't - should return false
        var result2 = localEvaluator.EvaluateFeatureFlag(
            key: "combined-flag",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?> { ["email"] = "other@example.com" });

        Assert.False(result2.Value);

        // Test case 3: Person property matches but flag dependency doesn't
        // Create inactive dependency flag for this test
        var inactiveDependencyFlag = CreateSimpleFlag("inactive-dependency-flag", active: false);
        var combinedFlagWithInactiveDep = new LocalFeatureFlag
        {
            Id = 43,
            TeamId = 23,
            Name = "combined-flag-inactive-dep",
            Key = "combined-flag-inactive-dep",
            Active = true,
            Filters = new FeatureFlagFilters
            {
                Groups = [
                    new FeatureFlagGroup
                    {
                        Properties = [
                            new PropertyFilter
                            {
                                Type = FilterType.Flag,
                                Key = "inactive-dependency-flag",
                                Value = new PropertyFilterValue(true),
                                Operator = ComparisonOperator.FlagEvaluatesTo,
                                DependencyChain = ["inactive-dependency-flag"]
                            },
                            new PropertyFilter
                            {
                                Type = FilterType.Person,
                                Key = "email",
                                Value = new PropertyFilterValue("test@example.com"),
                                Operator = ComparisonOperator.Exact
                            }
                        ],
                        RolloutPercentage = 100
                    }
                ]
            }
        };

        var flagsWithInactiveDep = CreateFlagsWithDependencies(new Dictionary<string, LocalFeatureFlag>
        {
            ["inactive-dependency-flag"] = inactiveDependencyFlag,
            ["combined-flag-inactive-dep"] = combinedFlagWithInactiveDep
        });

        var localEvaluatorWithInactiveDep = new LocalEvaluator(flagsWithInactiveDep);

        var result3 = localEvaluatorWithInactiveDep.EvaluateFeatureFlag(
            key: "combined-flag-inactive-dep",
            distinctId: "test-user",
            personProperties: new Dictionary<string, object?> { ["email"] = "test@example.com" });

        Assert.False(result3.Value);
    }

    [Fact]
    public void PropertyFilterEqualityIsSymmetricForDependencyChain()
    {
        // Test the asymmetric equality bug identified by greptile
        var filterWithNullDependencyChain = new PropertyFilter
        {
            Type = FilterType.Flag,
            Key = "test-flag",
            Value = new PropertyFilterValue(true),
            Operator = ComparisonOperator.FlagEvaluatesTo,
            DependencyChain = null
        };

        var filterWithEmptyDependencyChain = new PropertyFilter
        {
            Type = FilterType.Flag,
            Key = "test-flag",
            Value = new PropertyFilterValue(true),
            Operator = ComparisonOperator.FlagEvaluatesTo,
            DependencyChain = []
        };

        var filterWithDependencyChain = new PropertyFilter
        {
            Type = FilterType.Flag,
            Key = "test-flag",
            Value = new PropertyFilterValue(true),
            Operator = ComparisonOperator.FlagEvaluatesTo,
            DependencyChain = ["dependency-flag"]
        };

        // Test symmetry: A.Equals(B) should equal B.Equals(A)
        Assert.Equal(filterWithNullDependencyChain.Equals(filterWithEmptyDependencyChain),
                     filterWithEmptyDependencyChain.Equals(filterWithNullDependencyChain));

        Assert.Equal(filterWithNullDependencyChain.Equals(filterWithDependencyChain),
                     filterWithDependencyChain.Equals(filterWithNullDependencyChain));

        Assert.Equal(filterWithEmptyDependencyChain.Equals(filterWithDependencyChain),
                     filterWithDependencyChain.Equals(filterWithEmptyDependencyChain));

        // Test specific expected behaviors
        Assert.True(filterWithNullDependencyChain.Equals(filterWithEmptyDependencyChain)); // null should equal empty
        Assert.False(filterWithNullDependencyChain.Equals(filterWithDependencyChain)); // null should not equal non-empty
        Assert.False(filterWithEmptyDependencyChain.Equals(filterWithDependencyChain)); // empty should not equal non-empty
    }
}

public class TheSemverOperators
{
    static LocalEvaluationApiResult CreateFlags(string key, IReadOnlyList<PropertyFilter> properties)
    {
        return new LocalEvaluationApiResult
        {
            Flags = [
                new LocalFeatureFlag
                {
                    Id = 42,
                    TeamId = 23,
                    Name = $"{key}-feature-flag",
                    Key = key,
                    Filters = new FeatureFlagFilters {
                        Groups = [
                            new FeatureFlagGroup
                            {
                                Properties = properties
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string>()
        };
    }

    [Theory]
    // Basic equality tests
    [InlineData("1.2.3", ComparisonOperator.SemverEquals, "1.2.3", true)]
    [InlineData("1.2.3", ComparisonOperator.SemverEquals, "1.2.4", false)]
    [InlineData("1.2.3", ComparisonOperator.SemverEquals, "1.2.2", false)]
    [InlineData("v1.2.3", ComparisonOperator.SemverEquals, "1.2.3", true)]
    [InlineData("1.2.3-alpha", ComparisonOperator.SemverEquals, "1.2.3", true)] // Pre-release stripped
    [InlineData("1.2.3", ComparisonOperator.SemverEquals, "1.2.3-beta", true)]  // Pre-release stripped
    // Not equal tests
    [InlineData("1.2.3", ComparisonOperator.SemverNotEquals, "1.2.3", false)]
    [InlineData("1.2.3", ComparisonOperator.SemverNotEquals, "1.2.4", true)]
    [InlineData("1.2.3", ComparisonOperator.SemverNotEquals, "1.2.2", true)]
    [InlineData("2.0.0", ComparisonOperator.SemverNotEquals, "1.0.0", true)]
    // Greater than tests
    [InlineData("1.2.4", ComparisonOperator.SemverGreaterThan, "1.2.3", true)]
    [InlineData("1.2.3", ComparisonOperator.SemverGreaterThan, "1.2.3", false)]
    [InlineData("1.2.2", ComparisonOperator.SemverGreaterThan, "1.2.3", false)]
    [InlineData("2.0.0", ComparisonOperator.SemverGreaterThan, "1.9.9", true)]
    [InlineData("1.3.0", ComparisonOperator.SemverGreaterThan, "1.2.99", true)]
    // Greater than or equal tests
    [InlineData("1.2.4", ComparisonOperator.SemverGreaterThanOrEquals, "1.2.3", true)]
    [InlineData("1.2.3", ComparisonOperator.SemverGreaterThanOrEquals, "1.2.3", true)]
    [InlineData("1.2.2", ComparisonOperator.SemverGreaterThanOrEquals, "1.2.3", false)]
    // Less than tests
    [InlineData("1.2.2", ComparisonOperator.SemverLessThan, "1.2.3", true)]
    [InlineData("1.2.3", ComparisonOperator.SemverLessThan, "1.2.3", false)]
    [InlineData("1.2.4", ComparisonOperator.SemverLessThan, "1.2.3", false)]
    [InlineData("1.9.9", ComparisonOperator.SemverLessThan, "2.0.0", true)]
    // Less than or equal tests
    [InlineData("1.2.2", ComparisonOperator.SemverLessThanOrEquals, "1.2.3", true)]
    [InlineData("1.2.3", ComparisonOperator.SemverLessThanOrEquals, "1.2.3", true)]
    [InlineData("1.2.4", ComparisonOperator.SemverLessThanOrEquals, "1.2.3", false)]
    // Tilde operator tests: ~X.Y.Z means >=X.Y.Z and <X.Y+1.0
    [InlineData("1.2.3", ComparisonOperator.SemverTilde, "1.2.3", true)]  // At lower bound
    [InlineData("1.2.4", ComparisonOperator.SemverTilde, "1.2.3", true)]  // Within range
    [InlineData("1.2.99", ComparisonOperator.SemverTilde, "1.2.3", true)] // Still in range
    [InlineData("1.3.0", ComparisonOperator.SemverTilde, "1.2.3", false)] // At upper bound (exclusive)
    [InlineData("1.2.2", ComparisonOperator.SemverTilde, "1.2.3", false)] // Below range
    [InlineData("2.0.0", ComparisonOperator.SemverTilde, "1.2.3", false)] // Above range
    // Caret operator tests for major > 0: ^X.Y.Z means >=X.Y.Z and <X+1.0.0
    [InlineData("1.2.3", ComparisonOperator.SemverCaret, "1.2.3", true)]  // At lower bound
    [InlineData("1.2.4", ComparisonOperator.SemverCaret, "1.2.3", true)]  // Within range
    [InlineData("1.9.9", ComparisonOperator.SemverCaret, "1.2.3", true)]  // Within range
    [InlineData("2.0.0", ComparisonOperator.SemverCaret, "1.2.3", false)] // At upper bound (exclusive)
    [InlineData("1.2.2", ComparisonOperator.SemverCaret, "1.2.3", false)] // Below range
    [InlineData("3.0.0", ComparisonOperator.SemverCaret, "1.2.3", false)] // Above range
    // Caret operator tests for major = 0, minor > 0: ^0.Y.Z means >=0.Y.Z and <0.Y+1.0
    [InlineData("0.2.3", ComparisonOperator.SemverCaret, "0.2.3", true)]  // At lower bound
    [InlineData("0.2.4", ComparisonOperator.SemverCaret, "0.2.3", true)]  // Within range
    [InlineData("0.2.99", ComparisonOperator.SemverCaret, "0.2.3", true)] // Within range
    [InlineData("0.3.0", ComparisonOperator.SemverCaret, "0.2.3", false)] // At upper bound (exclusive)
    [InlineData("0.2.2", ComparisonOperator.SemverCaret, "0.2.3", false)] // Below range
    [InlineData("1.0.0", ComparisonOperator.SemverCaret, "0.2.3", false)] // Above range
    // Caret operator tests for major = 0, minor = 0: ^0.0.Z means >=0.0.Z and <0.0.Z+1
    [InlineData("0.0.3", ComparisonOperator.SemverCaret, "0.0.3", true)]  // At lower bound
    [InlineData("0.0.4", ComparisonOperator.SemverCaret, "0.0.3", false)] // At upper bound (exclusive)
    [InlineData("0.0.2", ComparisonOperator.SemverCaret, "0.0.3", false)] // Below range
    [InlineData("0.1.0", ComparisonOperator.SemverCaret, "0.0.3", false)] // Above range
    // Wildcard operator tests
    [InlineData("1.0.0", ComparisonOperator.SemverWildcard, "1.*", true)]
    [InlineData("1.5.3", ComparisonOperator.SemverWildcard, "1.*", true)]
    [InlineData("1.99.99", ComparisonOperator.SemverWildcard, "1.*", true)]
    [InlineData("2.0.0", ComparisonOperator.SemverWildcard, "1.*", false)]
    [InlineData("0.9.9", ComparisonOperator.SemverWildcard, "1.*", false)]
    [InlineData("1.2.0", ComparisonOperator.SemverWildcard, "1.2.*", true)]
    [InlineData("1.2.99", ComparisonOperator.SemverWildcard, "1.2.*", true)]
    [InlineData("1.3.0", ComparisonOperator.SemverWildcard, "1.2.*", false)]
    [InlineData("1.1.99", ComparisonOperator.SemverWildcard, "1.2.*", false)]
    // Special version parsing tests
    [InlineData("1.2.3", ComparisonOperator.SemverEquals, "v1.2.3", true)]     // v-prefix in filter
    [InlineData("1.2.3+build", ComparisonOperator.SemverEquals, "1.2.3", true)] // Build metadata stripped
    [InlineData("  1.2.3  ", ComparisonOperator.SemverEquals, "1.2.3", true)]   // Whitespace stripped
    [InlineData("1.2", ComparisonOperator.SemverEquals, "1.2.0", true)]         // Partial version
    [InlineData("1", ComparisonOperator.SemverEquals, "1.0.0", true)]           // Partial version
    [InlineData("1.2.3.4", ComparisonOperator.SemverEquals, "1.2.3", true)]     // Extra parts ignored
    public void EvaluatesSemverOperators(string overrideValue, ComparisonOperator comparison, string filterValue, bool expected)
    {
        var flags = CreateFlags(
            key: "version",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "app_version",
                    Value = new PropertyFilterValue(filterValue),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["app_version"] = overrideValue
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "version",
            distinctId: "distinct-id",
            personProperties: properties);

        Assert.Equal(expected, result);
    }

    [Theory]
    // Invalid version in property value - should throw InconclusiveMatchException
    [InlineData("not-a-version", ComparisonOperator.SemverEquals)]
    [InlineData("", ComparisonOperator.SemverEquals)]
    [InlineData("abc.def.ghi", ComparisonOperator.SemverEquals)]
    [InlineData(".1.2.3", ComparisonOperator.SemverEquals)]
    [InlineData("not-a-version", ComparisonOperator.SemverGreaterThan)]
    [InlineData("", ComparisonOperator.SemverGreaterThan)]
    // Leading-zero override values are invalid per semver 2.0.0 §2
    [InlineData("01.02.03", ComparisonOperator.SemverEquals)]
    [InlineData("1.07.3", ComparisonOperator.SemverEquals)]
    [InlineData("01.02.03", ComparisonOperator.SemverNotEquals)]
    [InlineData("1.07.3", ComparisonOperator.SemverGreaterThan)]
    [InlineData("01.2.3", ComparisonOperator.SemverGreaterThanOrEquals)]
    [InlineData("1.2.03", ComparisonOperator.SemverLessThan)]
    [InlineData("1.07.3", ComparisonOperator.SemverLessThanOrEquals)]
    public void ThrowsInconclusiveMatchExceptionForInvalidOverrideVersion(string overrideValue, ComparisonOperator comparison)
    {
        var flags = CreateFlags(
            key: "version",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "app_version",
                    Value = new PropertyFilterValue("1.2.3"),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["app_version"] = overrideValue
        };
        var localEvaluator = new LocalEvaluator(flags);

        Assert.Throws<InconclusiveMatchException>(() =>
            localEvaluator.EvaluateFeatureFlag(
                key: "version",
                distinctId: "distinct-id",
                personProperties: properties));
    }

    [Theory]
    // Invalid version in filter value - should throw InconclusiveMatchException
    [InlineData("not-a-version", ComparisonOperator.SemverEquals)]
    [InlineData("", ComparisonOperator.SemverEquals)]
    [InlineData("abc.def.ghi", ComparisonOperator.SemverEquals)]
    [InlineData(".1.2.3", ComparisonOperator.SemverEquals)]
    // Mirror the override-version test: non-leading-zero malformed inputs must also fail
    // under non-equals operators, not just SemverEquals.
    [InlineData("not-a-version", ComparisonOperator.SemverGreaterThan)]
    [InlineData("", ComparisonOperator.SemverGreaterThan)]
    [InlineData("abc.def.ghi", ComparisonOperator.SemverTilde)]
    [InlineData(".1.2.3", ComparisonOperator.SemverCaret)]
    // Leading-zero filter values are invalid per semver 2.0.0 §2, across all operators
    [InlineData("01.02.03", ComparisonOperator.SemverEquals)]
    [InlineData("1.07.3", ComparisonOperator.SemverEquals)]
    [InlineData("01.2.3", ComparisonOperator.SemverEquals)]
    [InlineData("1.2.03", ComparisonOperator.SemverEquals)]
    [InlineData("1.07.3", ComparisonOperator.SemverGreaterThan)]
    [InlineData("01.2.3", ComparisonOperator.SemverGreaterThanOrEquals)]
    [InlineData("1.2.03", ComparisonOperator.SemverLessThan)]
    [InlineData("01.02.03", ComparisonOperator.SemverLessThanOrEquals)]
    [InlineData("1.07.3", ComparisonOperator.SemverTilde)]
    [InlineData("01.2.3", ComparisonOperator.SemverCaret)]
    public void ThrowsInconclusiveMatchExceptionForInvalidFilterVersion(string filterValue, ComparisonOperator comparison)
    {
        var flags = CreateFlags(
            key: "version",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "app_version",
                    Value = new PropertyFilterValue(filterValue),
                    Operator = comparison
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["app_version"] = "1.2.3"
        };
        var localEvaluator = new LocalEvaluator(flags);

        Assert.Throws<InconclusiveMatchException>(() =>
            localEvaluator.EvaluateFeatureFlag(
                key: "version",
                distinctId: "distinct-id",
                personProperties: properties));
    }

    [Theory]
    // Invalid wildcard patterns - should throw InconclusiveMatchException
    [InlineData("*")]
    [InlineData("1.2.3")]  // Not a wildcard pattern
    [InlineData("abc.*")]
    // Leading-zero wildcard patterns are invalid per semver 2.0.0 §2
    [InlineData("01.*")]
    [InlineData("1.02.*")]
    [InlineData("01.2.*")]
    public void ThrowsInconclusiveMatchExceptionForInvalidWildcardPattern(string filterValue)
    {
        var flags = CreateFlags(
            key: "version",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "app_version",
                    Value = new PropertyFilterValue(filterValue),
                    Operator = ComparisonOperator.SemverWildcard
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["app_version"] = "1.2.3"
        };
        var localEvaluator = new LocalEvaluator(flags);

        Assert.Throws<InconclusiveMatchException>(() =>
            localEvaluator.EvaluateFeatureFlag(
                key: "version",
                distinctId: "distinct-id",
                personProperties: properties));
    }

    [Fact]
    public void ReturnsFalseWhenPropertyValueIsNull()
    {
        var flags = CreateFlags(
            key: "version",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "app_version",
                    Value = new PropertyFilterValue("1.2.3"),
                    Operator = ComparisonOperator.SemverEquals
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["app_version"] = null
        };
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "version",
            distinctId: "distinct-id",
            personProperties: properties);

        // Null values return false before reaching operator logic
        Assert.False(result.Value);
    }

    [Fact]
    public void ThrowsInconclusiveMatchExceptionWhenPropertyKeyMissing()
    {
        var flags = CreateFlags(
            key: "version",
            properties: [
                new PropertyFilter
                {
                    Type = FilterType.Person,
                    Key = "app_version",
                    Value = new PropertyFilterValue("1.2.3"),
                    Operator = ComparisonOperator.SemverEquals
                }
            ]
        );
        var properties = new Dictionary<string, object?>
        {
            ["other_property"] = "1.2.3"
        };
        var localEvaluator = new LocalEvaluator(flags);

        Assert.Throws<InconclusiveMatchException>(() =>
            localEvaluator.EvaluateFeatureFlag(
                key: "version",
                distinctId: "distinct-id",
                personProperties: properties));
    }
}

public class TheMatchesDependencyValueMethod
{
    [Theory]
    // String variant matches string exactly (case-sensitive)
    [InlineData("control", "control", true)]
    [InlineData("Control", "Control", true)]
    [InlineData("control", "Control", false)]
    [InlineData("Control", "CONTROL", false)]
    [InlineData("control", "test", false)]
    public void MatchesStringVariantExactly(string expectedString, string actualString, bool shouldMatch)
    {
        var expectedValue = new PropertyFilterValue(expectedString);
        var actualValue = new StringOrValue<bool>(actualString);

        var result = LocalEvaluator.MatchesDependencyValue(expectedValue, actualValue);

        Assert.Equal(shouldMatch, result);
    }

    [Theory]
    // String variant matches boolean true (any variant is truthy)
    [InlineData(true, "control", true)]
    [InlineData(true, "test", true)]
    [InlineData(false, "control", false)]
    public void MatchesStringVariantAgainstBoolean(bool expectedBoolean, string actualString, bool shouldMatch)
    {
        var expectedValue = new PropertyFilterValue(expectedBoolean);
        var actualValue = new StringOrValue<bool>(actualString);

        var result = LocalEvaluator.MatchesDependencyValue(expectedValue, actualValue);

        Assert.Equal(shouldMatch, result);
    }

    [Theory]
    // Boolean matches boolean exactly
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void MatchesBooleanExactly(bool expectedBoolean, bool actualBoolean, bool shouldMatch)
    {
        var expectedValue = new PropertyFilterValue(expectedBoolean);
        var actualValue = new StringOrValue<bool>(actualBoolean);

        var result = LocalEvaluator.MatchesDependencyValue(expectedValue, actualValue);

        Assert.Equal(shouldMatch, result);
    }

    [Fact]
    public void DoesNotMatchEmptyString()
    {
        // Empty string doesn't match boolean true
        var expectedValue1 = new PropertyFilterValue(true);
        var actualValue1 = new StringOrValue<bool>("");
        var result1 = LocalEvaluator.MatchesDependencyValue(expectedValue1, actualValue1);
        Assert.False(result1);

        // Empty string doesn't match string "control"
        var expectedValue2 = new PropertyFilterValue("control");
        var actualValue2 = new StringOrValue<bool>("");
        var result2 = LocalEvaluator.MatchesDependencyValue(expectedValue2, actualValue2);
        Assert.False(result2);
    }

    [Theory]
    // Type mismatches - these test cases where the implementation should return false
    [InlineData(123, "control", false)] // Long expected value vs string actual
    [InlineData("control", true, false)] // String expected vs boolean actual
    public void DoesNotMatchTypeMismatches(object expected, object actual, bool shouldMatch)
    {
        PropertyFilterValue expectedValue = expected switch
        {
            int i => new PropertyFilterValue((long)i),
            long l => new PropertyFilterValue(l),
            string s => new PropertyFilterValue(s),
            bool b => new PropertyFilterValue(b),
            _ => throw new ArgumentException("Unsupported type for test")
        };

        StringOrValue<bool> actualValue = actual switch
        {
            string s => new StringOrValue<bool>(s),
            bool b => new StringOrValue<bool>(b),
            _ => throw new ArgumentException("Unsupported type for test")
        };

        var result = LocalEvaluator.MatchesDependencyValue(expectedValue, actualValue);

        Assert.Equal(shouldMatch, result);
    }
}

public class TheEarlyExitBehavior
{
    // Builds a flag with two condition groups. The first group's rollout and property value
    // are parameterized so we can model OUT_OF_ROLLOUT_BOUND (rollout 0, matching props) vs.
    // NO_MATCH (rollout 0, non-matching props). The second group always has matching
    // properties and rollout 100, so it matches if reached.
    static LocalEvaluationApiResult CreateFlags(
        bool earlyExit,
        int firstGroupRolloutPercentage,
        string firstGroupEmailFilter)
    {
        return new LocalEvaluationApiResult
        {
            Flags =
            [
                new LocalFeatureFlag
                {
                    Id = 42,
                    TeamId = 23,
                    Name = "early-exit-feature-flag",
                    Key = "early-exit",
                    Filters = new FeatureFlagFilters
                    {
                        EarlyExit = earlyExit,
                        Groups =
                        [
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "email",
                                        Value = new PropertyFilterValue(firstGroupEmailFilter),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = firstGroupRolloutPercentage
                            },
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "email",
                                        Value = new PropertyFilterValue("tyrion@example.com"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 100
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string>()
        };
    }

    static LocalEvaluationApiResult CreateFlagsWithoutEarlyExitField(
        int firstGroupRolloutPercentage,
        string firstGroupEmailFilter)
    {
        // Round-trips through JSON without an `early_exit` field present, exercising the
        // default (absent) deserialization path.
        var json = $$"""
        {
            "flags": [
                {
                    "id": 42,
                    "team_id": 23,
                    "name": "early-exit-feature-flag",
                    "key": "early-exit",
                    "active": true,
                    "filters": {
                        "groups": [
                            {
                                "properties": [
                                    { "type": "person", "key": "email", "value": "{{firstGroupEmailFilter}}", "operator": "exact" }
                                ],
                                "rollout_percentage": {{firstGroupRolloutPercentage}}
                            },
                            {
                                "properties": [
                                    { "type": "person", "key": "email", "value": "tyrion@example.com", "operator": "exact" }
                                ],
                                "rollout_percentage": 100
                            }
                        ]
                    }
                }
            ],
            "group_type_mapping": {}
        }
        """;

        return JsonSerializer.Deserialize<LocalEvaluationApiResult>(json, JsonSerializerHelper.Options)!;
    }

    [Theory]
    [InlineData(true, "tyrion@example.com", false)] // matching props + rollout 0 => OUT_OF_ROLLOUT_BOUND, early-exits
    [InlineData(false, "tyrion@example.com", true)]  // earlyExit=false => falls through to second group
    [InlineData(true, "nobody@example.com", true)]  // property mismatch => NO_MATCH, always falls through
    public void EarlyExitReturnsExpectedResult(bool earlyExit, string firstGroupEmailFilter, bool expected)
    {
        var flags = CreateFlags(
            earlyExit: earlyExit,
            firstGroupRolloutPercentage: 0,
            firstGroupEmailFilter: firstGroupEmailFilter);
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "early-exit",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?> { ["email"] = "tyrion@example.com" });

        Assert.Equal(expected, result.Value);
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("null", true)]
    public void EarlyExitDeserializesFromJson(string earlyExit, bool expected)
    {
        var json = $$"""
        {
            "flags": [
                {
                    "id": 42,
                    "team_id": 23,
                    "name": "early-exit-feature-flag",
                    "key": "early-exit",
                    "active": true,
                    "filters": {
                        "early_exit": {{earlyExit}},
                        "groups": [
                            {
                                "properties": [
                                    { "type": "person", "key": "email", "value": "tyrion@example.com", "operator": "exact" }
                                ],
                                "rollout_percentage": 0
                            },
                            {
                                "properties": [
                                    { "type": "person", "key": "email", "value": "tyrion@example.com", "operator": "exact" }
                                ],
                                "rollout_percentage": 100
                            }
                        ]
                    }
                }
            ],
            "group_type_mapping": {}
        }
        """;

        var flags = JsonSerializer.Deserialize<LocalEvaluationApiResult>(json, JsonSerializerHelper.Options)!;
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "early-exit",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?> { ["email"] = "tyrion@example.com" });

        Assert.Equal(expected, result.Value);
    }

    [Fact]
    public void FallsThroughToLaterMatchingGroupWhenEarlyExitUnset()
    {
        // Regression: with no `early_exit` field present, existing behavior is preserved and
        // the second matching group makes the flag enabled.
        var flags = CreateFlagsWithoutEarlyExitField(
            firstGroupRolloutPercentage: 0,
            firstGroupEmailFilter: "tyrion@example.com");
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "early-exit",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?> { ["email"] = "tyrion@example.com" });

        Assert.True(result.Value);
    }

    // distinctId "1234" with key "early-exit" hashes to ~0.518, so rollout values 0 and 50
    // both exclude this user, confirming the trigger is rollout exclusion, not rollout == 0.
    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public void EarlyExitsForAnyRolloutThatExcludesUser(int firstGroupRollout)
    {
        var flags = CreateFlags(
            earlyExit: true,
            firstGroupRolloutPercentage: firstGroupRollout,
            firstGroupEmailFilter: "tyrion@example.com");
        var localEvaluator = new LocalEvaluator(flags);

        var result = localEvaluator.EvaluateFeatureFlag(
            key: "early-exit",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?> { ["email"] = "tyrion@example.com" });

        Assert.False(result.Value);
    }

    [Fact]
    public void ThrowsInconclusiveWhenEarlyExitMasksInconclusiveCondition()
    {
        // Regression: if an earlier condition is inconclusive (missing property) and a later
        // condition hits OutOfRolloutBound with early_exit=true, the early-exit must not
        // swallow the prior inconclusive state — it must still fall back to server evaluation.
        var flags = new LocalEvaluationApiResult
        {
            Flags =
            [
                new LocalFeatureFlag
                {
                    Id = 42,
                    TeamId = 23,
                    Name = "early-exit-feature-flag",
                    Key = "early-exit",
                    Filters = new FeatureFlagFilters
                    {
                        EarlyExit = true,
                        Groups =
                        [
                            // Condition 1: requires a property the caller does not supply
                            // → InconclusiveMatchException (missing property)
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "missing_property",
                                        Value = new PropertyFilterValue("some_value"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 100
                            },
                            // Condition 2: property matches but rollout excludes the user
                            // → OutOfRolloutBound (rollout 0, distinctId "1234")
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "email",
                                        Value = new PropertyFilterValue("tyrion@example.com"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 0
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string>()
        };
        var localEvaluator = new LocalEvaluator(flags);

        Assert.Throws<InconclusiveMatchException>(() => localEvaluator.EvaluateFeatureFlag(
            key: "early-exit",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?> { ["email"] = "tyrion@example.com" }));
    }

    [Fact]
    public void ThrowsInconclusiveWhenEarlyExitOutOfRolloutHasLaterMatchingGroup()
    {
        var flags = new LocalEvaluationApiResult
        {
            Flags =
            [
                new LocalFeatureFlag
                {
                    Id = 42,
                    TeamId = 23,
                    Name = "early-exit-feature-flag",
                    Key = "early-exit",
                    Filters = new FeatureFlagFilters
                    {
                        EarlyExit = true,
                        Groups =
                        [
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "missing_property",
                                        Value = new PropertyFilterValue("some_value"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 100
                            },
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "email",
                                        Value = new PropertyFilterValue("tyrion@example.com"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 0
                            },
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "email",
                                        Value = new PropertyFilterValue("tyrion@example.com"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 100
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string>()
        };

        var localEvaluator = new LocalEvaluator(flags);

        Assert.Throws<InconclusiveMatchException>(() => localEvaluator.EvaluateFeatureFlag(
            key: "early-exit",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?> { ["email"] = "tyrion@example.com" }));
    }

    [Fact]
    public void ReturnsMatchWhenMultipleInconclusiveGroupsPrecedeMatchingGroup()
    {
        // earlyExit only short-circuits on OutOfRolloutBound — multiple inconclusive groups
        // followed by a definitive match should still return true.
        var flags = new LocalEvaluationApiResult
        {
            Flags =
            [
                new LocalFeatureFlag
                {
                    Id = 42,
                    TeamId = 23,
                    Name = "early-exit-feature-flag",
                    Key = "early-exit",
                    Filters = new FeatureFlagFilters
                    {
                        EarlyExit = true,
                        Groups =
                        [
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "missing_property_1",
                                        Value = new PropertyFilterValue("some_value"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 100
                            },
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "missing_property_2",
                                        Value = new PropertyFilterValue("some_value"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 100
                            },
                            new FeatureFlagGroup
                            {
                                Properties =
                                [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "email",
                                        Value = new PropertyFilterValue("tyrion@example.com"),
                                        Operator = ComparisonOperator.Exact
                                    }
                                ],
                                RolloutPercentage = 100
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string>()
        };

        var localEvaluator = new LocalEvaluator(flags);

        // Two inconclusive groups never hit a rollout boundary, so earlyExit doesn't
        // short-circuit — the third group matches and returns true.
        var result = localEvaluator.EvaluateFeatureFlag(
            key: "early-exit",
            distinctId: "1234",
            personProperties: new Dictionary<string, object?> { ["email"] = "tyrion@example.com" });

        Assert.True(result.Value);
    }
}

public class TheUnresolvedFlagReasons
{
    const string PlanIsPro = """{"key": "plan", "type": "person", "value": "pro", "operator": "exact"}""";
    const string CountryIsUs = """{"key": "country", "type": "person", "value": "US", "operator": "exact"}""";
    const string UnknownOperator = """{"key": "plan", "type": "person", "value": "pro", "operator": "operator_from_the_future"}""";
    const string StaticCohort = """{"key": "id", "type": "cohort", "value": 999}""";
    const string DependsOnMembers = """
        {"key": "members", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["members"]}
        """;
    const string InvalidRegex = """{"key": "plan", "type": "person", "value": "[", "operator": "regex"}""";
    const string NumericRegex = """{"key": "plan", "type": "person", "value": 5, "operator": "not_regex"}""";
    const string DependsOnCheckout = """
        {"key": "checkout", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["checkout"]}
        """;
    const string DistinctIdIsUser = """{"key": "distinct_id", "type": "person", "value": "user-123", "operator": "exact"}""";
    const string DistinctIdIsSomeoneElse = """{"key": "distinct_id", "type": "person", "value": "user-456", "operator": "exact"}""";
    const string InCohortThatMatchesBeforeUnknownOperator = """{"key": "id", "type": "cohort", "value": 1}""";
    const string IndexLessGroupFilter = """{"key": "tier", "type": "group", "operator": "exact", "value": "enterprise"}""";
    const string GroupConditionWithIndexLessGroupFilter =
        """{"aggregation_group_type_index": 0, "properties": [""" + IndexLessGroupFilter + """], "rollout_percentage": 100}""";

    const string CheckoutWithExperienceContinuity = """
        {"id": 2, "key": "checkout", "active": true, "ensure_experience_continuity": true,
         "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}
        """;

    static LocalEvaluator CreateEvaluator(params string[] flags) => CreateEvaluatorWithCohorts("{}", flags);

    static LocalEvaluator CreateEvaluatorWithCohorts(string cohorts, params string[] flags) =>
        new(JsonSerializer.Deserialize<LocalEvaluationApiResult>(
            $$$"""
            {"flags": [{{{string.Join(", ", flags)}}}], "cohorts": {{{cohorts}}}, "group_type_mapping": {"0": "company"}}
            """,
            JsonSerializerHelper.Options)!);

    static string Flag(string key, params string[] conditions) => $$$"""
        {"id": 1, "key": "{{{key}}}", "active": true, "filters": {"groups": [{{{string.Join(", ", conditions)}}}]}}
        """;

    static string Condition(params string[] filters) =>
        $$$"""{"properties": [{{{string.Join(", ", filters)}}}], "rollout_percentage": 100}""";

    static string Filter(string comparison, string value) =>
        $$$"""{"key": "plan", "type": "person", "value": {{{JsonSerializer.Serialize(value)}}}, "operator": "{{{comparison}}}"}""";

    static UnresolvedFlagReason? EvaluateReason(
        LocalEvaluator evaluator,
        string key,
        Dictionary<string, object?>? personProperties = null)
    {
        var (flags, fallbackToRemote, unresolved) = evaluator.EvaluateAllFlags(
            "user-123",
            personProperties: personProperties ?? [],
            flagKeysToEvaluate: [key]);
        if (!unresolved.TryGetValue(key, out var reason))
        {
            return null;
        }
        Assert.True(fallbackToRemote);
        Assert.Empty(flags);
        return reason;
    }

    public static IEnumerable<object[]> PrecedenceCases()
    {
        // Across conditions.
        yield return [new[] { Condition(PlanIsPro), Condition(UnknownOperator) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(UnknownOperator), Condition(PlanIsPro) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(PlanIsPro), Condition(DependsOnCheckout) }, UnresolvedFlagReason.UnresolvedDependency];
        yield return [new[] { Condition(DependsOnCheckout), Condition(PlanIsPro) }, UnresolvedFlagReason.UnresolvedDependency];
        yield return [new[] { Condition(DependsOnCheckout), Condition(StaticCohort) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(PlanIsPro), Condition(StaticCohort) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(DependsOnMembers), Condition(PlanIsPro) }, UnresolvedFlagReason.UnresolvedDependency];
        yield return [new[] { Condition(PlanIsPro), Condition(DependsOnMembers) }, UnresolvedFlagReason.UnresolvedDependency];
        yield return [new[] { Condition(DependsOnMembers), Condition(UnknownOperator) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(UnknownOperator), Condition(DependsOnMembers) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(DistinctIdIsSomeoneElse, UnknownOperator), Condition(DependsOnMembers) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(IndexLessGroupFilter), Condition(DependsOnMembers) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(DependsOnMembers), Condition(IndexLessGroupFilter) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(DistinctIdIsSomeoneElse, IndexLessGroupFilter), Condition(DependsOnMembers) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(DependsOnMembers), GroupConditionWithIndexLessGroupFilter }, UnresolvedFlagReason.UnresolvedDependency];
        // Within one condition.
        yield return [new[] { Condition(PlanIsPro, DependsOnCheckout) }, UnresolvedFlagReason.UnresolvedDependency];
        yield return [new[] { Condition(DependsOnCheckout, PlanIsPro) }, UnresolvedFlagReason.UnresolvedDependency];
        yield return [new[] { Condition(DependsOnCheckout, UnknownOperator) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(UnknownOperator, DependsOnCheckout) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(StaticCohort, PlanIsPro) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(PlanIsPro, StaticCohort) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(DependsOnMembers, UnknownOperator) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(UnknownOperator, DependsOnMembers) }, UnresolvedFlagReason.UnsupportedDefinition];
        // Within cohorts.
        yield return [new[] { Condition(DependsOnMembers, InCohortThatMatchesBeforeUnknownOperator) }, UnresolvedFlagReason.UnsupportedDefinition];
        yield return [new[] { Condition(InCohortThatMatchesBeforeUnknownOperator, DependsOnMembers) }, UnresolvedFlagReason.UnsupportedDefinition];
    }

    [Theory]
    [MemberData(nameof(PrecedenceCases))]
    public void ReportsTheHighestPrecedenceReasonWhateverTheOrder(string[] conditions, UnresolvedFlagReason expected)
    {
        var cohorts = $$$"""
            {"1": {"type": "OR", "values": [{"type": "OR", "values": [{{{DistinctIdIsUser}}}, {{{UnknownOperator}}}]}]}}
            """;
        var evaluator = CreateEvaluatorWithCohorts(
            cohorts,
            CheckoutWithExperienceContinuity,
            Flag("members", Condition(StaticCohort)),
            Flag("beta-ui", conditions));

        Assert.Equal(expected, EvaluateReason(evaluator, "beta-ui"));
    }

    [Theory]
    [InlineData(PlanIsPro, CountryIsUs)]
    [InlineData(CountryIsUs, PlanIsPro)]
    [InlineData(StaticCohort, CountryIsUs)]
    [InlineData(CountryIsUs, StaticCohort)]
    [InlineData(DependsOnCheckout, CountryIsUs)]
    public void ConditionWithNonMatchingFilterResolvesLocallyDespiteUncheckableFilter(string first, string second)
    {
        var evaluator = CreateEvaluator(CheckoutWithExperienceContinuity, Flag("beta-ui", Condition(first, second)));
        var properties = new Dictionary<string, object?> { ["country"] = "DE" };

        Assert.False(evaluator.EvaluateFeatureFlag("beta-ui", "user-123", personProperties: properties).Value);
        Assert.Null(EvaluateReason(evaluator, "beta-ui", properties));
    }

    [Fact]
    public void StaticCohortFallsBackToServerWhenItIsTheFirstFilterThatCannotBeChecked()
    {
        var evaluator = CreateEvaluator(Flag("beta-ui", Condition(StaticCohort, PlanIsPro), Condition()));

        var exception = Assert.Throws<RequiresServerEvaluationException>(
            () => evaluator.EvaluateFeatureFlag("beta-ui", "user-123", personProperties: []));
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, exception.Reason);
    }

    [Fact]
    public void StaticCohortAfterAnotherUncheckableFilterLetsLaterConditionsResolveLocally()
    {
        var evaluator = CreateEvaluator(Flag("beta-ui", Condition(PlanIsPro, StaticCohort), Condition()));

        Assert.True(evaluator.EvaluateFeatureFlag("beta-ui", "user-123", personProperties: []).Value);
    }

    [Fact]
    public void UnexpectedExceptionAfterAnotherUncheckableFilterLetsLaterConditionsResolveLocally()
    {
        var evaluator = CreateEvaluator(Flag("beta-ui", Condition(CountryIsUs, PlanIsPro), Condition()));

        Assert.True(evaluator.EvaluateFeatureFlag(
            "beta-ui",
            "user-123",
            personProperties: new() { ["plan"] = new ThrowingValue() }).Value);
    }

    [Theory]
    [InlineData("operator_from_the_future", "pro")]
    [InlineData("is_date_before", "not-a-date")]
    [InlineData("semver_gt", "not-a-version")]
    [InlineData("semver_tilde", "not-a-version")]
    [InlineData("semver_wildcard", "not-a-pattern")]
    [InlineData("regex", "café")]
    public void UnusableFilterOutranksMissingProperty(string comparison, string filterValue)
    {
        var evaluator = CreateEvaluator(Flag("beta-ui", Condition(Filter(comparison, filterValue))));

        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, EvaluateReason(evaluator, "beta-ui"));
    }

    [Theory]
    [InlineData("exact", "pro")]
    [InlineData("is_date_before", "-24d")]
    [InlineData("semver_gt", "1.2.3")]
    [InlineData("regex", "^pro$")]
    public void MissingPropertyForUsableFilterIsMissingContext(string comparison, string filterValue)
    {
        var evaluator = CreateEvaluator(Flag("beta-ui", Condition(Filter(comparison, filterValue))));

        Assert.Equal(UnresolvedFlagReason.MissingContext, EvaluateReason(evaluator, "beta-ui"));
    }

    [Theory]
    [InlineData("is_date_before", "2024-01-01", "not-a-date", UnresolvedFlagReason.MissingContext)]
    [InlineData("is_date_before", "-24d", "not-a-date", UnresolvedFlagReason.MissingContext)]
    [InlineData("is_date_after", "2024-01-01", 42, UnresolvedFlagReason.MissingContext)]
    [InlineData("is_date_before", "not-a-date", "2024-01-01", UnresolvedFlagReason.UnsupportedDefinition)]
    [InlineData("is_date_before", "not-a-date", "not-a-date", UnresolvedFlagReason.UnsupportedDefinition)]
    [InlineData("semver_gt", "1.2.3", "not-a-version", UnresolvedFlagReason.MissingContext)]
    [InlineData("semver_gt", "not-a-version", "1.2.3", UnresolvedFlagReason.UnsupportedDefinition)]
    [InlineData("semver_eq", "not-a-version", "not-a-version", UnresolvedFlagReason.UnsupportedDefinition)]
    [InlineData("semver_caret", "not-a-version", "not-a-version", UnresolvedFlagReason.UnsupportedDefinition)]
    [InlineData("semver_wildcard", "1.*", "not-a-version", UnresolvedFlagReason.MissingContext)]
    [InlineData("semver_wildcard", "not-a-pattern", "not-a-version", UnresolvedFlagReason.UnsupportedDefinition)]
    public void BadPersonValueIsMissingContextAndBadFilterValueIsUnsupportedDefinition(
        string comparison,
        string filterValue,
        object personValue,
        UnresolvedFlagReason expected)
    {
        var evaluator = CreateEvaluator(Flag("beta-ui", Condition(Filter(comparison, filterValue))));

        Assert.Equal(expected, EvaluateReason(evaluator, "beta-ui", new() { ["plan"] = personValue }));
    }

    [Theory]
    [InlineData("AND", new[] { PlanIsPro }, UnresolvedFlagReason.MissingContext)]
    [InlineData("OR", new[] { PlanIsPro, UnknownOperator }, UnresolvedFlagReason.UnsupportedDefinition)]
    [InlineData("OR", new[] { UnknownOperator, PlanIsPro }, UnresolvedFlagReason.UnsupportedDefinition)]
    [InlineData("AND", new[] { PlanIsPro, StaticCohort }, UnresolvedFlagReason.UnsupportedDefinition)]
    [InlineData("AND", new[] { InvalidRegex }, UnresolvedFlagReason.UnsupportedDefinition)]
    [InlineData("AND", new[] { NumericRegex }, UnresolvedFlagReason.UnsupportedDefinition)]
    public void CohortReportsTheHighestPrecedenceReasonOfItsFilters(string groupType, string[] filters, UnresolvedFlagReason expected)
    {
        var cohorts = $$$"""{"1": {"type": "{{{groupType}}}", "values": [{"type": "{{{groupType}}}", "values": [{{{string.Join(", ", filters)}}}]}]}}""";
        var evaluator = CreateEvaluatorWithCohorts(
            cohorts,
            Flag("beta-ui", Condition("""{"key": "id", "type": "cohort", "value": 1}""")));

        Assert.Equal(expected, EvaluateReason(evaluator, "beta-ui"));
    }

    [Fact]
    public void UnknownGroupTypeIndexIsUnsupportedDefinition()
    {
        var evaluator = CreateEvaluator("""
            {"id": 1, "key": "beta-ui", "active": true,
             "filters": {"aggregation_group_type_index": 5, "groups": [{"properties": [], "rollout_percentage": 100}]}}
            """);

        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, EvaluateReason(evaluator, "beta-ui"));
    }

    [Fact]
    public void InactiveFlagResolvesToFalseBeforeExperienceContinuityIsChecked()
    {
        var evaluator = CreateEvaluator("""
            {"id": 2, "key": "checkout", "active": false, "ensure_experience_continuity": true,
             "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}
            """);

        Assert.False(evaluator.EvaluateFeatureFlag("checkout", "user-123").Value);
        var (flags, fallbackToRemote, unresolved) = evaluator.EvaluateAllFlags("user-123");
        Assert.False(flags["checkout"].IsEnabled);
        Assert.False(fallbackToRemote);
        Assert.Empty(unresolved);
    }

    [Fact]
    public void ExperienceContinuityFlagIsExperienceContinuity()
    {
        var evaluator = CreateEvaluator(CheckoutWithExperienceContinuity);

        Assert.Equal(UnresolvedFlagReason.ExperienceContinuity, EvaluateReason(evaluator, "checkout"));
    }

    [Fact]
    public void DependencyWithExperienceContinuityIsUnresolvedDependency()
    {
        var evaluator = CreateEvaluator(CheckoutWithExperienceContinuity, Flag("beta-ui", Condition(DependsOnCheckout)));

        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, EvaluateReason(evaluator, "beta-ui"));
    }

    [Fact]
    public void InactiveDependencyWithExperienceContinuityResolvesToFalse()
    {
        var evaluator = CreateEvaluator(
            """
            {"id": 2, "key": "checkout", "active": false, "ensure_experience_continuity": true,
             "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}
            """,
            Flag("beta-ui", Condition(DependsOnCheckout)));

        Assert.False(evaluator.EvaluateFeatureFlag("beta-ui", "user-123").Value);
        Assert.Null(EvaluateReason(evaluator, "beta-ui"));
    }

    [Fact]
    public void DependencyThatRequiresServerForcesServerFallbackAsUnresolvedDependency()
    {
        var evaluator = CreateEvaluator(
            Flag("checkout", Condition(StaticCohort)),
            Flag("beta-ui-with-fallback", Condition(DependsOnCheckout), Condition()));

        var exception = Assert.Throws<RequiresServerEvaluationException>(
            () => evaluator.EvaluateFeatureFlag("beta-ui-with-fallback", "user-123"));
        Assert.Equal(UnresolvedFlagReason.UnresolvedDependency, exception.Reason);
    }

    [Theory]
    [InlineData("""{"key": "checkout", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": []}""")]
    [InlineData("""{"key": "checkout", "type": "flag", "value": true, "operator": "flag_evaluates_to"}""")]
    [InlineData("""{"key": "missing", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["missing"]}""")]
    [InlineData("""{"key": "missing", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["checkout", "missing"]}""")]
    public void CircularMalformedOrMissingDependencyIsUnsupportedDefinition(string dependency)
    {
        var evaluator = CreateEvaluator(CheckoutWithExperienceContinuity, Flag("beta-ui", Condition(dependency)));

        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, EvaluateReason(evaluator, "beta-ui"));
    }

    [Fact]
    public void UnexpectedExceptionIsNotUnresolved()
    {
        var evaluator = CreateEvaluator(Flag("beta-ui", Condition(PlanIsPro)));

        var (flags, fallbackToRemote, unresolved) = evaluator.EvaluateAllFlags(
            "user-123",
            personProperties: new() { ["plan"] = new ThrowingValue() });

        Assert.Empty(flags);
        Assert.True(fallbackToRemote);
        Assert.Empty(unresolved);
    }

    [Fact]
    public void StaticCohortDoesNotLogAnErrorOnEachEvaluation()
    {
        var loggerProvider = new FakeLoggerProvider();
        var evaluator = new LocalEvaluator(
            JsonSerializer.Deserialize<LocalEvaluationApiResult>(
                $$$"""{"flags": [{{{Flag("beta-ui", Condition(StaticCohort))}}}]}""",
                JsonSerializerHelper.Options)!,
            TimeProvider.System,
            ((ILoggerFactory)loggerProvider).CreateLogger<LocalEvaluator>());

        var (_, fallbackToRemote, unresolved) = evaluator.EvaluateAllFlags("user-123");

        Assert.True(fallbackToRemote);
        Assert.Equal(UnresolvedFlagReason.UnsupportedDefinition, unresolved["beta-ui"]);
        Assert.Empty(loggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning));
    }

    public static IEnumerable<object?[]> DefinitionCases()
    {
        yield return [CheckoutWithExperienceContinuity, UnresolvedFlagReason.ExperienceContinuity];
        yield return [
            """
            {"id": 2, "key": "checkout", "active": false, "ensure_experience_continuity": true,
             "filters": {"groups": [{"properties": [{"key": "id", "type": "cohort", "value": 999}]}]}}
            """,
            null];
        yield return [Flag("checkout", Condition(PlanIsPro)), null];
        yield return [Flag("checkout", Condition(CountryIsUs), Condition(StaticCohort)), UnresolvedFlagReason.UnsupportedDefinition];
        yield return [Flag("checkout", Condition(UnknownOperator)), UnresolvedFlagReason.UnsupportedDefinition];
        yield return [Flag("checkout", Condition(Filter("is_date_after", "not-a-date"))), UnresolvedFlagReason.UnsupportedDefinition];
        yield return [Flag("checkout", Condition(Filter("semver_gt", "not-a-version"))), UnresolvedFlagReason.UnsupportedDefinition];
        yield return [Flag("checkout", Condition(Filter("regex", "café"))), UnresolvedFlagReason.UnsupportedDefinition];
        yield return [Flag("checkout", Condition(Filter("regex", "^pro$"))), null];
        // A flag-level regex that does not compile resolves locally as no match.
        yield return [Flag("checkout", Condition(Filter("regex", "["))), null];
        yield return [
            Flag("checkout", Condition("""{"key": "missing", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["missing"]}""")),
            UnresolvedFlagReason.UnsupportedDefinition];
        yield return [
            Flag("checkout", Condition("""{"key": "beta-ui", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": []}""")),
            UnresolvedFlagReason.UnsupportedDefinition];
        // A dependency that is only unresolved depends on the other flag, not on this definition.
        yield return [
            Flag("checkout", Condition("""{"key": "beta-ui", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["beta-ui"]}""")),
            null];
        yield return [Flag("checkout", Condition("""{"key": "id", "type": "cohort", "value": 1}""")), UnresolvedFlagReason.UnsupportedDefinition];
        yield return [Flag("checkout", Condition("""{"key": "id", "type": "cohort", "value": 2}""")), null];
        yield return [Flag("checkout", Condition("""{"key": "id", "type": "cohort", "value": 3}""")), null];
        yield return [Flag("checkout", Condition("""{"key": "id", "type": "cohort", "value": 4}""")), UnresolvedFlagReason.UnsupportedDefinition];
        yield return [Flag("checkout", Condition("""{"key": "id", "type": "cohort", "value": 5}""")), UnresolvedFlagReason.UnsupportedDefinition];
        yield return [
            """
            {"id": 2, "key": "checkout", "active": true,
             "filters": {"aggregation_group_type_index": 5, "groups": [{"properties": [], "rollout_percentage": 100}]}}
            """,
            UnresolvedFlagReason.UnsupportedDefinition];
    }

    [Theory]
    [MemberData(nameof(DefinitionCases))]
    public void GetDefinitionUnresolvedReasonFindsCausesThatComeFromTheDefinition(string checkout, UnresolvedFlagReason? expected)
    {
        var betaUi = """
            {"id": 1, "key": "beta-ui", "active": true, "ensure_experience_continuity": true,
             "filters": {"groups": [{"properties": [], "rollout_percentage": 100}]}}
            """;
        var cohorts = """
            {
                "1": {"type": "AND", "values": [{"type": "AND", "values": [
                    {"key": "plan", "type": "person", "value": "pro", "operator": "operator_from_the_future"}]}]},
                "2": {"type": "AND", "values": [{"type": "AND", "values": [
                    {"key": "plan", "type": "person", "value": "pro", "operator": "exact"}]}]},
                "3": {"type": "AND", "values": null},
                "4": {"type": "AND", "values": [{"type": "AND", "values": [
                    {"key": "plan", "type": "person", "value": "[", "operator": "regex"}]}]},
                "5": {"type": "AND", "values": [{"type": "AND", "values": [
                    {"key": "plan", "type": "person", "value": 5, "operator": "not_regex"}]}]}
            }
            """;
        var evaluator = CreateEvaluatorWithCohorts(cohorts, checkout, betaUi);
        Assert.True(evaluator.TryGetLocalFeatureFlag("checkout", out var flag));

        Assert.Equal(expected, evaluator.GetDefinitionUnresolvedReason(flag));
    }

    sealed class ThrowingValue
    {
        public override string ToString() => throw new InvalidOperationException("Cannot stringify");
    }
}

public class TheNumericBoundaryOverrides
{
    static StringOrValue<bool> Evaluate(ComparisonOperator op, string filterValue, object overrideValue)
    {
        var flags = new LocalEvaluationApiResult
        {
            Flags = [
                new LocalFeatureFlag
                {
                    Id = 42,
                    TeamId = 23,
                    Name = "numeric-feature-flag",
                    Key = "numeric",
                    Filters = new FeatureFlagFilters {
                        Groups = [
                            new FeatureFlagGroup
                            {
                                Properties = [
                                    new PropertyFilter
                                    {
                                        Type = FilterType.Person,
                                        Key = "score",
                                        Value = new PropertyFilterValue(filterValue),
                                        Operator = op
                                    }
                                ]
                            }
                        ]
                    }
                }
            ],
            GroupTypeMapping = new Dictionary<string, string>()
        };
        var result = new LocalEvaluator(flags).EvaluateFeatureFlag(
            key: "numeric",
            distinctId: "distinct-id",
            personProperties: new Dictionary<string, object?> { ["score"] = overrideValue });
        return result;
    }

    [Theory]
    [InlineData(ComparisonOperator.GreaterThan, "0.1", false)]
    [InlineData(ComparisonOperator.LessThanOrEquals, "0.1", true)]
    [InlineData(ComparisonOperator.GreaterThanOrEquals, "0.1", true)]
    [InlineData(ComparisonOperator.LessThan, "0.1", false)]
    public void ComparesFloatLikeItsJsonValue(ComparisonOperator op, string filterValue, bool expected)
    {
        Assert.Equal(expected, Evaluate(op, filterValue, 0.1f));
    }

    [Fact]
    public void StillSeesFloatsGenuinelyAboveTheThreshold()
    {
        Assert.Equal(true, Evaluate(ComparisonOperator.GreaterThan, "0.1", MathF.BitIncrement(0.1f)));
    }

    [Theory]
    [InlineData(ComparisonOperator.LessThan, "1.0000000000000004", true)]
    [InlineData(ComparisonOperator.GreaterThan, "1.0000000000000004", false)]
    public void ComparesDecimalLikeItsJsonValue(ComparisonOperator op, string filterValue, bool expected)
    {
        Assert.Equal(expected, Evaluate(op, filterValue, 1.0000000000000003m));
    }

    [Theory]
    [InlineData(float.NaN, ComparisonOperator.LessThan, "0")]
    [InlineData(float.NegativeInfinity, ComparisonOperator.LessThan, "-1")]
    [InlineData(float.PositiveInfinity, ComparisonOperator.GreaterThan, "-1")]
    [InlineData(float.NegativeInfinity, ComparisonOperator.LessThanOrEquals, "-1")]
    [InlineData(float.NaN, ComparisonOperator.GreaterThanOrEquals, "0")]
    [InlineData(double.NaN, ComparisonOperator.LessThan, "0")]
    [InlineData(double.NegativeInfinity, ComparisonOperator.LessThan, "-1")]
    [InlineData(double.PositiveInfinity, ComparisonOperator.GreaterThan, "-1")]
    public void NonFiniteOverridesNeverSatisfyNumericRules(object overrideValue, ComparisonOperator op, string filterValue)
    {
        Assert.Equal(false, Evaluate(op, filterValue, overrideValue));
    }

    [Fact]
    public void FiniteControlStillMatches()
    {
        Assert.Equal(true, Evaluate(ComparisonOperator.LessThan, "0", -1f));
    }
}

// A flag_evaluates_to dependency is evaluated like a standalone flag with the same top-level inputs, using its own
// aggregation, properties and bucketing identifier (PostHog/sdk-specs#250).
public class TheFlagDependencyContext
{
    static LocalEvaluator CreateEvaluator(string flags) =>
        new(JsonSerializer.Deserialize<LocalEvaluationApiResult>(
            $$$"""{"flags": [{{{flags}}}], "group_type_mapping": {"0": "organization"}}""",
            JsonSerializerHelper.Options)!);

    static string DependentFlag(string key, string parentKey, string aggregation) => $$$"""
        {"key": "{{{key}}}", "active": true, "filters": {{{{aggregation}}}"groups": [{"properties": [
            {"key": "{{{parentKey}}}", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["{{{parentKey}}}"]}
        ], "rollout_percentage": 100}]}}
        """;

    const string OrgAggregation = "\"aggregation_group_type_index\": 0, ";

    static GroupCollection Org(string key, string region) =>
        new() { new Group("organization", key, new Dictionary<string, object?> { ["region"] = region }) };

    [Fact]
    public void PersonFlagDependingOnAnOrganizationFlagReadsTheOrganizationProperties()
    {
        var evaluator = CreateEvaluator($$$"""
            {"key": "org-parent", "active": true, "filters": {"aggregation_group_type_index": 0, "groups": [{"properties": [
                {"key": "region", "type": "group", "group_type_index": 0, "value": "us", "operator": "exact"}
            ], "rollout_percentage": 100}]}},
            {{{DependentFlag("person-child", "org-parent", "")}}}
            """);
        var personProperties = new Dictionary<string, object?> { ["region"] = "us" };

        Assert.False(evaluator.EvaluateFeatureFlag("org-parent", "user", Org("acme", "eu"), personProperties).Value);
        Assert.False(evaluator.EvaluateFeatureFlag("person-child", "user", Org("acme", "eu"), personProperties).Value);
    }

    [Fact]
    public void OrganizationFlagDependencyWithoutItsGroupIsFalse()
    {
        var evaluator = CreateEvaluator($$$"""
            {"key": "org-parent", "active": true, "filters": {"aggregation_group_type_index": 0, "groups": [{"properties": [
                {"key": "tier", "type": "group", "group_type_index": 0, "operator": "is_not_set"}
            ], "rollout_percentage": 100}]}},
            {{{DependentFlag("person-child", "org-parent", "")}}}
            """);
        var knownAbsent = KnownAbsentPropertyKeys.Create(new AllFeatureFlagsOptions
        {
            GroupPropertyKeysKnownAbsent = new Dictionary<string, IReadOnlyCollection<string>> { ["organization"] = ["tier"] }
        });

        Assert.False(evaluator.EvaluateFeatureFlag("org-parent", "user", knownAbsent: knownAbsent).Value);
        Assert.False(evaluator.EvaluateFeatureFlag("person-child", "user", knownAbsent: knownAbsent).Value);
    }

    [Fact]
    public void OrganizationFlagDependingOnAPersonFlagReadsThePersonProperties()
    {
        var evaluator = CreateEvaluator($$$"""
            {"key": "person-parent", "active": true, "filters": {"groups": [{"properties": [
                {"key": "region", "type": "person", "value": "us", "operator": "exact"}
            ], "rollout_percentage": 100}]}},
            {{{DependentFlag("org-child", "person-parent", OrgAggregation)}}}
            """);
        var personProperties = new Dictionary<string, object?> { ["region"] = "us" };

        Assert.True(evaluator.EvaluateFeatureFlag("person-parent", "user", Org("acme", "eu"), personProperties).Value);
        Assert.True(evaluator.EvaluateFeatureFlag("org-child", "user", Org("acme", "eu"), personProperties).Value);
    }

    [Fact]
    public void DependencySharedByConditionsOfDifferentGroupTypesHasOneResult()
    {
        // Both conditions depend on person-parent. The evaluation cache is keyed by flag key, so the first condition's
        // dependency result is reused by the second. That holds because the dependency reads the person context in
        // both conditions, not the condition's group.
        var evaluator = new LocalEvaluator(JsonSerializer.Deserialize<LocalEvaluationApiResult>(
            """
            {"flags": [
                {"key": "person-parent", "active": true, "filters": {"groups": [{"properties": [
                    {"key": "region", "type": "person", "value": "us", "operator": "exact"}
                ], "rollout_percentage": 100}]}},
                {"key": "mixed-child", "active": true, "filters": {"groups": [
                    {"aggregation_group_type_index": 0, "properties": [
                        {"key": "person-parent", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["person-parent"]}
                    ], "rollout_percentage": 100},
                    {"aggregation_group_type_index": 1, "properties": [
                        {"key": "person-parent", "type": "flag", "value": true, "operator": "flag_evaluates_to", "dependency_chain": ["person-parent"]}
                    ], "rollout_percentage": 100}
                ]}}
            ],
             "group_type_mapping": {"0": "organization", "1": "project"}}
            """,
            JsonSerializerHelper.Options)!);
        var groups = new GroupCollection
        {
            new Group("organization", "acme", new Dictionary<string, object?> { ["region"] = "eu" }),
            new Group("project", "web", new Dictionary<string, object?> { ["region"] = "us" })
        };
        var personProperties = new Dictionary<string, object?> { ["region"] = "us" };

        Assert.True(evaluator.EvaluateFeatureFlag("mixed-child", "user", groups, personProperties).Value);
    }

    [Fact]
    public void OrganizationFlagDependencyBucketsByTheGroupKey()
    {
        var evaluator = CreateEvaluator($$$"""
            {"key": "org-parent", "active": true, "filters": {"aggregation_group_type_index": 0, "groups": [
                {"properties": [], "rollout_percentage": 50}
            ]}},
            {{{DependentFlag("person-child", "org-parent", "")}}}
            """);

        var parentResults = new HashSet<bool>();
        for (var i = 0; i < 50; i++)
        {
            var groups = Org($"org-{i}", "eu");
            var parent = evaluator.EvaluateFeatureFlag("org-parent", $"user-{i}", groups).Value;
            var child = evaluator.EvaluateFeatureFlag("person-child", $"user-{i}", groups).Value;
            Assert.Equal(parent, child);
            parentResults.Add(parent == true);
        }
        Assert.Equal(2, parentResults.Count);
    }

    [Fact]
    public void PersonFlagDependencyOfAnOrganizationFlagBucketsByTheDistinctId()
    {
        var evaluator = CreateEvaluator($$$"""
            {"key": "person-parent", "active": true, "filters": {"groups": [
                {"properties": [], "rollout_percentage": 50}
            ]}},
            {{{DependentFlag("org-child", "person-parent", OrgAggregation)}}}
            """);

        var parentResults = new HashSet<bool>();
        for (var i = 0; i < 50; i++)
        {
            // A fixed group key makes the old behavior, bucketing the person dependency by the group key, visible.
            var groups = Org("acme", "eu");
            var parent = evaluator.EvaluateFeatureFlag("person-parent", $"user-{i}", groups).Value;
            var child = evaluator.EvaluateFeatureFlag("org-child", $"user-{i}", groups).Value;
            Assert.Equal(parent, child);
            parentResults.Add(parent == true);
        }
        Assert.Equal(2, parentResults.Count);
    }
}
