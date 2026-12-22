using System.Text.Json;
using PostHog.Api;
using PostHog.Features;
using PostHog.Json;

namespace FeatureFlagTests;

public class TheEqualsMethod
{
    [Fact]
    public void ReturnsTrueForEquivalentFlags()
    {
        var featureFlag1 = new FeatureFlag
        {
            Key = "key",
            IsEnabled = true,
            VariantKey = "variantKey",
            Payload = JsonDocument.Parse("""{"foo":  "bar"}""")
        };
        var featureFlag2 = new FeatureFlag
        {
            Key = "key",
            IsEnabled = true,
            VariantKey = "variantKey",
            Payload = JsonDocument.Parse("""{"foo":  "bar"}""")
        };

        var result = featureFlag1.Equals(featureFlag2);

        Assert.True(result);
    }

    [Fact]
    public void ReturnsFalseForUnequalFlags()
    {
        var featureFlag1 = new FeatureFlag
        {
            Key = "key",
            IsEnabled = true,
            VariantKey = "variantKey",
            Payload = JsonDocument.Parse("{}")
        };

        var featureFlag2 = new FeatureFlag
        {
            Key = "ke2y",
            IsEnabled = true,
            VariantKey = "variantKey",
            Payload = JsonDocument.Parse("{}")
        };

        var result = featureFlag1.Equals(featureFlag2);

        Assert.False(result);
    }
}

public class TheCreateFromFlagsApiMethod
{
    [Fact]
    public void CanCreateFromApiResult()
    {
        var apiResult = new FlagsApiResult
        {
            FeatureFlags = new Dictionary<string, StringOrValue<bool>>
            {
                ["some-key"] = new(true)
            },
            FeatureFlagPayloads = new Dictionary<string, string>
            {
                { "some-key", """{"foo": "bar"}""" }
            }
        };

        var flag = FeatureFlag.CreateFromFlagsApi("some-key", true, apiResult);

        Assert.Equal("some-key", flag.Key);
        Assert.True(flag.IsEnabled);
        Assert.Null(flag.VariantKey);
        Assert.NotNull(flag.Payload);
        JsonAssert.Equal("""{"foo": "bar"}""", flag.Payload);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("")]
    [InlineData("   ")]
    public void TreatsUnparsablePayloadAsNoPayloadAndKeepsTheFlagValue(string serializedPayload)
    {
        var apiResult = new FlagsApiResult
        {
            FeatureFlags = new Dictionary<string, StringOrValue<bool>>
            {
                ["some-key"] = new("variant-x")
            },
            FeatureFlagPayloads = new Dictionary<string, string>
            {
                { "some-key", serializedPayload }
            }
        };

        var flag = FeatureFlag.CreateFromFlagsApi("some-key", new("variant-x"), apiResult);

        Assert.Equal("some-key", flag.Key);
        Assert.True(flag.IsEnabled);
        Assert.Equal("variant-x", flag.VariantKey);
        Assert.Null(flag.Payload);
    }

    [Fact]
    public void ReadsAnEmptyVariantAsDisabled()
    {
        var apiResult = new FlagsApiResult
        {
            FeatureFlags = new Dictionary<string, StringOrValue<bool>>
            {
                ["legacy-ui"] = new("")
            }
        };

        var flag = FeatureFlag.CreateFromFlagsApi("legacy-ui", new(""), apiResult);

        Assert.Equal("legacy-ui", flag.Key);
        Assert.False(flag.IsEnabled);
        Assert.Equal("", flag.VariantKey);
    }
}

public class TheCreateFromLocalEvaluationMethod
{
    [Fact]
    public void CanCreateFromLocalEvaluation()
    {
        var localFeatureFlag = new LocalFeatureFlag
        {
            Key = "some-key",
            Filters = new FeatureFlagFilters
            {
                Payloads = new Dictionary<string, string>
                {
                    ["true"] = """{"foo": "bar"}"""
                }
            }
        };

        var flag = FeatureFlag.CreateFromLocalEvaluation("some-key", new(true), localFeatureFlag);

        Assert.Equal("some-key", flag.Key);
        Assert.True(flag.IsEnabled);
        Assert.Null(flag.VariantKey);
        Assert.NotNull(flag.Payload);
        JsonAssert.Equal("""{"foo": "bar"}""", flag.Payload);
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("")]
    [InlineData("   ")]
    public void TreatsUnparsablePayloadAsNoPayloadAndKeepsTheFlagValue(string serializedPayload)
    {
        var localFeatureFlag = new LocalFeatureFlag
        {
            Key = "some-key",
            Filters = new FeatureFlagFilters
            {
                Payloads = new Dictionary<string, string>
                {
                    ["true"] = serializedPayload
                }
            }
        };

        var flag = FeatureFlag.CreateFromLocalEvaluation("some-key", new(true), localFeatureFlag);

        Assert.Equal("some-key", flag.Key);
        Assert.True(flag.IsEnabled);
        Assert.Null(flag.VariantKey);
        Assert.Null(flag.Payload);
    }

    [Fact]
    public void ReadsAnEmptyVariantAsDisabled()
    {
        var localFeatureFlag = new LocalFeatureFlag
        {
            Key = "legacy-ui"
        };

        var flag = FeatureFlag.CreateFromLocalEvaluation("legacy-ui", new(""), localFeatureFlag);

        Assert.Equal("legacy-ui", flag.Key);
        Assert.False(flag.IsEnabled);
        Assert.Equal("", flag.VariantKey);
    }
}