#pragma warning disable CS0618 // Cover the deprecated direct getter.
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using PostHog;
using PostHog.Api;
using PostHog.Features;
using PostHog.Json;
using UnitTests.Fakes;

namespace FlagsV4ResponseTests;

static class Fixtures
{
    const string Directory = "./Fixtures/FeatureFlagRulesV2";

    public static string PathOf(string name) => Path.Combine(Directory, name);

    public static JsonNode Read(string name) => JsonNode.Parse(File.ReadAllText(PathOf(name)))!;

    public static IEnumerable<string> CaseIds(string name) =>
        Read(name)["cases"]!.AsArray()
            .Where(c => name != "v2_value_evaluation.json" || (string?)c!["expected"]!["status"] == "success")
            .Select(c => (string)c!["id"]!);

    public static JsonNode Case(string name, string id) =>
        Read(name)["cases"]!.AsArray().Single(c => (string)c!["id"]! == id)!;

    /// <summary>Applies the case's edits to its template.</summary>
    public static JsonObject ReaderResponse(JsonNode readerCase)
    {
        var response = Read("readers.json")["templates"]![(string)readerCase["template"]!]!.DeepClone().AsObject();
        foreach (var (pointer, value) in readerCase["set"]?.AsObject() ?? [])
        {
            var (parent, name) = Resolve(response, pointer);
            parent[name] = value?.DeepClone();
        }
        foreach (var pointer in readerCase["remove"]?.AsArray() ?? [])
        {
            var (parent, name) = Resolve(response, (string)pointer!);
            Assert.True(parent.Remove(name));
        }
        return response;
    }

    static (JsonObject Parent, string Name) Resolve(JsonObject root, string pointer)
    {
        var segments = pointer.Split('/').Skip(1).ToArray();
        var parent = segments.Take(segments.Length - 1).Aggregate((JsonNode)root, (node, segment) => node[segment]!);
        return (parent.AsObject(), segments[segments.Length - 1]);
    }

    public static string SingleFlag(string record, string key = "flag") => $$$"""
        {
          "errorsWhileComputingFlags": false,
          "requestId": "request-1",
          "evaluatedAt": 1800000000000,
          "flags": {
            "{{{key}}}": {{{record}}},
            "sibling": {"key": "sibling", "value": "blue", "reason": {"code": "condition_match", "condition_index": 0}, "metadata": {"id": 2, "version": 3, "config_version": 1}}
          }
        }
        """;

    public static async Task<FlagsResult> ReadFlagsAsync(string response) =>
        (await JsonSerializerHelper.DeserializeFromCamelCaseJsonStringAsync<FlagsApiResult>(response)).ToFlagsResult();

    public static void AssertJsonEqual(JsonNode? expected, JsonDocument? actual) =>
        Assert.True(
            JsonNode.DeepEquals(expected, actual is null ? null : JsonNode.Parse(actual.RootElement.GetRawText())),
            $"Expected payload {expected?.ToJsonString() ?? "null"}, got {actual?.RootElement.GetRawText() ?? "null"}");
}

public class TheContractFixtures
{
    [Theory]
    [InlineData("readers.json")]
    [InlineData("v2_value_evaluation.json")]
    public void AreUnchangedFromTheirRelease(string name)
    {
#pragma warning disable CA1850, CA1872 // The suggested methods are not in .NET Core 3.1.
        using var sha256 = SHA256.Create();
        var digest = BitConverter.ToString(sha256.ComputeHash(File.ReadAllBytes(Fixtures.PathOf(name))))
            .Replace("-", "", StringComparison.Ordinal);
#pragma warning restore CA1850, CA1872

        Assert.Equal((string?)Fixtures.Read("SOURCE.json")["files"]![name]!["sha256"], digest, ignoreCase: true);
    }

    public static TheoryData<string> ReaderCases()
    {
        var data = new TheoryData<string>();
        foreach (var id in Fixtures.CaseIds("readers.json"))
        {
            data.Add(id);
        }
        return data;
    }

    public static TheoryData<string> ValueCases()
    {
        var data = new TheoryData<string>();
        foreach (var id in Fixtures.CaseIds("v2_value_evaluation.json"))
        {
            data.Add(id);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(ReaderCases))]
    public async Task ReaderCaseIsRead(string id)
    {
        var readerCase = Fixtures.Case("readers.json", id);
        var reader = readerCase["reader"]!;
        var key = (string)reader["requested_key"]!;
        var errorCode = (string?)reader["error_code"];

        var result = await Fixtures.ReadFlagsAsync(Fixtures.ReaderResponse(readerCase).ToJsonString());

        Assert.Equal(errorCode == "PARSE_ERROR", result.UnreadableKeys.Contains(key));
        Assert.Equal(errorCode == "GENERAL", result.FailedKeys.Contains(key));
        foreach (var (sibling, expectation) in readerCase["sibling_expectations"]?.AsObject() ?? [])
        {
            Assert.Equal("PARSE_ERROR", (string?)expectation!["error_code"]);
            Assert.Contains(sibling, result.UnreadableKeys);
        }

        if (errorCode is "GENERAL" or "FLAG_NOT_FOUND")
        {
            Assert.False(result.Flags.ContainsKey(key));
            return;
        }
        if (errorCode == "PARSE_ERROR")
        {
            Assert.Equal(new FeatureFlag { Key = key, IsEnabled = false }, result.Flags[key]);
            return;
        }

        var flag = result.Flags[key];
        var record = flag.RemoteRecord!;
        // A missing group key has no value; every other case here has a boolean or string.
        var value = errorCode is null ? reader["value"]!.AsValue() : null;
        if (value is not null && value.TryGetValue<string>(out var variant))
        {
            Assert.True(flag.IsEnabled);
            Assert.Equal(variant, flag.VariantKey);
            Assert.Equal(variant, record.Value);
        }
        else
        {
            var enabled = (bool?)value;
            Assert.Equal(enabled ?? false, flag.IsEnabled);
            Assert.Null(flag.VariantKey);
            Assert.Equal(enabled, record.Value);
        }
        Fixtures.AssertJsonEqual(reader["legacy_payload"], flag.Payload);

        var metadata = record.Metadata;
        Assert.Equal((int?)reader["config_version"], metadata.ConfigVersion);
        var hasCompleteSplit = record.Reason.Code == "experiment_split"
                               && metadata is { ConfigVersion: 2, RuleType: "experiment", RuleId: not null, VariantKey: not null };
        Assert.Equal((bool)reader["experiment_exposure"]!, hasCompleteSplit);
    }

    [Theory]
    [MemberData(nameof(ValueCases))]
    public async Task TypedValueKeepsItsLegacyRendering(string id)
    {
        var valueCase = Fixtures.Case("v2_value_evaluation.json", id);
        var expected = valueCase["expected"]!;
        var legacy = valueCase["legacy"]!;
        var record = new JsonObject
        {
            ["key"] = "flag",
            ["value"] = expected["value"]?.DeepClone(),
            ["reason"] = new JsonObject { ["code"] = expected["reason"]!.DeepClone(), ["condition_index"] = null },
            ["metadata"] = new JsonObject { ["id"] = 1, ["version"] = 1, ["config_version"] = 2, ["payload"] = null }
        };

        var result = await Fixtures.ReadFlagsAsync(Fixtures.SingleFlag(record.ToJsonString()));

        var flag = result.Flags["flag"];
        Assert.Equal((bool)legacy["enabled"]!, flag.IsEnabled);
        Assert.Equal((string?)legacy["variant"], flag.VariantKey);
        Fixtures.AssertJsonEqual(legacy["payload"], flag.Payload);
    }
}

public class TheFlagRecordReader
{
    [Fact]
    public async Task KeepsTheTypedRecordOnTheFlag()
    {
        var result = await Fixtures.ReadFlagsAsync(Fixtures.SingleFlag(
            """
            {
              "key": "flag",
              "value": {"columns": 2},
              "reason": {"code": "experiment_split", "condition_index": 1, "description": "Assigned"},
              "metadata": {
                "id": 1, "version": 8, "config_version": 2, "has_experiment": true, "rule_type": "experiment",
                "rule_id": "10000000-0000-4000-8000-000000000001", "variant_key": "wide", "forced_variant": true
              }
            }
            """));

        var record = result.Flags["flag"].RemoteRecord!;
        Assert.Equal(2, Assert.IsType<JsonElement>(record.Value).GetProperty("columns").GetInt32());
        Assert.Equal(
            new EvaluationReason { Code = "experiment_split", ConditionIndex = 1, Description = "Assigned" },
            record.Reason);
        Assert.Equal(
            new FeatureFlagMetadata
            {
                Id = 1,
                Version = 8,
                Payload = """{"columns": 2}""",
                HasExperiment = true,
                ConfigVersion = 2,
                RuleType = "experiment",
                RuleId = "10000000-0000-4000-8000-000000000001",
                VariantKey = "wide",
                ForcedVariant = true
            },
            record.Metadata);
        // The assigned variant's key is not the flag's value, so the public API does not show it.
        Assert.Null(result.Flags["flag"].VariantKey);
    }

    [Theory]
    [InlineData("null", "record")]
    [InlineData("[]", "record")]
    [InlineData("""{"key": "\ud800", "value": true}""", "record")]
    [InlineData("""{"key": 1, "value": true}""", "key")]
    [InlineData("""{"value": []}""", "value")]
    [InlineData("""{"value": true, "failed": "true"}""", "failed")]
    [InlineData("""{"value": true, "reason": "matched"}""", "reason")]
    [InlineData("""{"value": true, "reason": {"code": 1}}""", "reason.code")]
    [InlineData("""{"value": true, "reason": {"condition_index": "0"}}""", "reason.condition_index")]
    [InlineData("""{"value": true, "reason": {"description": false}}""", "reason.description")]
    [InlineData("""{"value": true, "metadata": []}""", "metadata")]
    [InlineData("""{"value": true, "metadata": {"id": 1.5}}""", "metadata.id")]
    [InlineData("""{"value": true, "metadata": {"id": 1e999}}""", "metadata.id")]
    [InlineData("""{"value": true, "metadata": {"version": "1"}}""", "metadata.version")]
    [InlineData("""{"value": true, "metadata": {"description": 1}}""", "metadata.description")]
    [InlineData("""{"value": true, "metadata": {"has_experiment": 1}}""", "metadata.has_experiment")]
    [InlineData("""{"value": true, "metadata": {"forced_variant": "yes"}}""", "metadata.forced_variant")]
    [InlineData("""{"enabled": "true"}""", "enabled")]
    [InlineData("""{"enabled": true, "variant": 1}""", "variant")]
    [InlineData("""{"enabled": true, "metadata": {"id": "1"}}""", "metadata.id")]
    public async Task ReadsOnlyTheRecordWithAWronglyTypedFieldAsDisabled(string record, string field)
    {
        var response = Fixtures.SingleFlag(record);
        var parsed = await JsonSerializerHelper.DeserializeFromCamelCaseJsonStringAsync<FlagsApiResult>(response);
        var result = parsed.ToFlagsResult();

        Assert.Equal(field, parsed!.Flags!["flag"].UnreadableField);
        Assert.Equal(["flag"], result.UnreadableKeys);
        Assert.Empty(result.FailedKeys);
        Assert.Equal(new FeatureFlag { Key = "flag", IsEnabled = false }, result.Flags["flag"]);
        Assert.Equal("blue", result.Flags["sibling"].VariantKey);
    }

    [Fact]
    public async Task IgnoresRuleContextOnAnOlderRecord()
    {
        var result = await Fixtures.ReadFlagsAsync(Fixtures.SingleFlag(
            """{"key": "flag", "enabled": true, "variant": "a", "metadata": {"id": 1, "config_version": "2", "rule_id": 3, "variant_key": "b"}}"""));

        var record = result.Flags["flag"].RemoteRecord!;
        Assert.Equal("a", record.Value);
        Assert.Equal(new FeatureFlagMetadata { Id = 1, ConfigVersion = 1 }, record.Metadata);
    }

    [Fact]
    public async Task UsesTheMapKeyAsTheFlagKey()
    {
        var result = await Fixtures.ReadFlagsAsync(Fixtures.SingleFlag(
            """{"key": "other", "value": true, "reason": {"description": "Matched"}, "metadata": {"id": 1, "version": 1}}"""));

        Assert.Equal("flag", result.Flags["flag"].Key);
    }

    [Fact]
    public async Task GivesAFailedRecordNoValueOrPayload()
    {
        var parsed = await JsonSerializerHelper.DeserializeFromCamelCaseJsonStringAsync<FlagsApiResult>(
            Fixtures.SingleFlag("""{"value": {"a": 1}, "failed": true, "metadata": {"id": 1, "payload": "1"}}"""));

        var record = parsed!.Flags!["flag"];
        Assert.False(record.Enabled);
        Assert.Null(record.Value);
        Assert.Null(record.Metadata.Payload);
        Assert.Null(record.UnreadableField);
    }

    [Theory]
    [InlineData("12.5", "\"ignored\"", "12.5")]
    [InlineData("{\"a\":1}", "\"2\"", "{\"a\":1}")]
    [InlineData("true", "\"{\\\"a\\\":1}\"", "{\"a\":1}")]
    [InlineData("true", "{\"a\":1}", "{\"a\":1}")]
    public async Task ReadsThePayload(string value, string sentPayload, string expected)
    {
        var result = await Fixtures.ReadFlagsAsync(Fixtures.SingleFlag(
            $$$"""{"value": {{{value}}}, "metadata": {"payload": {{{sentPayload}}}}}"""));

        Assert.Equal(expected, result.Flags["flag"].Payload!.RootElement.GetRawText());
    }
}

public class TheClient
{
    static readonly Uri FlagsUrl = new("https://us.i.posthog.com/flags/?v=4");

    static TestContainer CreateContainer(params string[] responses)
    {
        var container = new TestContainer();
        foreach (var response in responses)
        {
            container.FakeHttpMessageHandler.AddResponse(FlagsUrl, HttpMethod.Post, response);
        }
        return container;
    }

    const string OlderResponse = """
        {
          "errorsWhileComputingFlags": false,
          "requestId": "request-1",
          "evaluatedAt": 1800000000000,
          "minimalFlagCalledEvents": false,
          "flags": {
            "on": {"key": "on", "enabled": true, "variant": null, "reason": {"code": "condition_match", "condition_index": 0, "description": "Matched condition set 1"}, "metadata": {"id": 1, "version": 2, "description": null, "payload": "{\"a\":1}", "has_experiment": false}},
            "off": {"key": "off", "enabled": false, "variant": null, "reason": {"code": "no_condition_match", "condition_index": null, "description": "No matching condition set"}, "metadata": {"id": 2, "version": 2, "description": null, "payload": null, "has_experiment": false}},
            "layout": {"key": "layout", "enabled": true, "variant": "compact", "reason": {"code": "condition_match", "condition_index": 0, "description": "Matched condition set 1"}, "metadata": {"id": 3, "version": 2, "description": null, "payload": "[1]", "has_experiment": true}},
            "limit": {"key": "limit", "enabled": true, "variant": null, "reason": {"code": "condition_match", "condition_index": 0, "description": "Matched condition set 1"}, "metadata": {"id": 4, "version": 2, "description": null, "payload": "12.5", "has_experiment": false}},
            "broken": {"key": "broken", "enabled": false, "variant": null, "failed": true, "reason": {"code": "error", "condition_index": null, "description": "Failed"}, "metadata": {"id": 5, "version": 2, "description": null, "payload": null, "has_experiment": false}}
          }
        }
        """;

    const string TypedResponse = """
        {
          "errorsWhileComputingFlags": false,
          "requestId": "request-1",
          "evaluatedAt": 1800000000000,
          "minimalFlagCalledEvents": false,
          "flags": {
            "on": {"key": "on", "value": true, "reason": {"code": "condition_match", "condition_index": 0, "description": "Matched condition set 1"}, "metadata": {"id": 1, "version": 2, "config_version": 1, "description": null, "payload": "{\"a\":1}", "has_experiment": false}},
            "off": {"key": "off", "value": false, "reason": {"code": "no_condition_match", "condition_index": null, "description": "No matching condition set"}, "metadata": {"id": 2, "version": 2, "config_version": 1, "description": null, "payload": null, "has_experiment": false}},
            "layout": {"key": "layout", "value": "compact", "reason": {"code": "condition_match", "condition_index": 0, "description": "Matched condition set 1"}, "metadata": {"id": 3, "version": 2, "config_version": 1, "description": null, "payload": "[1]", "has_experiment": true, "variant_key": "compact", "experiment_id": 9}},
            "limit": {"key": "limit", "value": 12.5, "reason": {"code": "targeting_match", "condition_index": 0, "description": "Matched condition set 1"}, "metadata": {"id": 4, "version": 2, "config_version": 2, "description": null, "payload": null, "has_experiment": false, "rule_type": "targeted_release", "rule_id": "10000000-0000-4000-8000-000000000001"}},
            "broken": {"key": "broken", "value": null, "failed": true, "reason": {"code": "error", "condition_index": null, "description": "Failed"}, "metadata": {"id": 5, "version": 2, "config_version": 2, "description": null, "payload": null, "has_experiment": false}}
          }
        }
        """;

    static async Task<(string Flags, string Events)> ReadEverythingAsync(string response)
    {
        string[] keys = ["on", "off", "layout", "limit", "broken", "missing"];
        var container = CreateContainer(Enumerable.Repeat(response, keys.Length + 2).ToArray());
        var batch = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var reads = new List<string>();
        foreach (var key in keys)
        {
            reads.Add(Describe(key, await client.GetFeatureFlagAsync(key, "direct")));
        }
        foreach (var (key, flag) in await client.GetAllFeatureFlagsAsync("all"))
        {
            reads.Add(Describe(key, flag));
        }
        var snapshot = await client.EvaluateFlagsAsync("snapshot");
        foreach (var key in keys)
        {
            reads.Add($"{Describe(key, snapshot.GetFlag(key))} {snapshot.IsEnabled(key)}");
        }
        client.Capture("snapshot", "purchase", properties: null, groups: null, flags: snapshot);
        await client.FlushAsync();

        var body = JsonNode.Parse(batch.GetReceivedRequestBody(indented: false))!;
        var events = body["batch"]!.AsArray();
        Assert.Equal((keys.Length * 2) + 1, events.Count);
        foreach (var captured in events)
        {
            captured!.AsObject().Remove("uuid");
        }
        return (string.Join("\n", reads), events.ToJsonString());

        // The record's own text covers every public property.
        static string Describe(string key, FeatureFlag? flag) =>
            $"{key}: {flag?.ToString() ?? "null"} {flag?.Payload?.RootElement.GetRawText()}";
    }

    [Fact]
    public async Task ReadsTheSameFlagsAndSendsTheSameEventsForBothRecords()
    {
        var older = await ReadEverythingAsync(OlderResponse);
        var typed = await ReadEverythingAsync(TypedResponse);

        Assert.Equal(older.Flags, typed.Flags);
        Assert.Equal(older.Events, typed.Events);
    }

    [Fact]
    public async Task SendsTheFlagIdAndVersionWithoutAReasonDescription()
    {
        var container = CreateContainer(Fixtures.SingleFlag(
            """{"value": true, "reason": {"code": "targeting_match", "condition_index": 0}, "metadata": {"id": 7, "version": 3}}"""));
        var batch = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        await client.GetFeatureFlagAsync("flag", "person");
        await client.FlushAsync();

        var properties = JsonNode.Parse(batch.GetReceivedRequestBody(indented: false))!["batch"]![0]!["properties"]!.AsObject();
        Assert.Equal(7, (int)properties["$feature_flag_id"]!);
        Assert.Equal(3, (int)properties["$feature_flag_version"]!);
        Assert.False(properties.ContainsKey("$feature_flag_reason"));
    }

    [Fact]
    public async Task ReadsAnUnreadableRecordAsDisabledWithAnUnknownError()
    {
        var container = CreateContainer(Fixtures.SingleFlag("""{"value": true, "metadata": {"id": "1"}}"""));
        var batch = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var flag = await client.GetFeatureFlagAsync("flag", "person");
        await client.FlushAsync();

        Assert.NotNull(flag);
        Assert.False(flag.IsEnabled);
        Assert.Null(flag.Payload);
        var properties = JsonNode.Parse(batch.GetReceivedRequestBody(indented: false))!["batch"]![0]!["properties"]!.AsObject();
        Assert.Equal("unknown_error", (string?)properties["$feature_flag_error"]);
        Assert.False((bool)properties["$feature_flag_response"]!);
        Assert.False(properties.ContainsKey("$feature_flag_request_id"));
        Assert.False(properties.ContainsKey("$feature_flag_evaluated_at"));
        Assert.Contains(
            container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning),
            log => log.Message!.Contains("flag has an unexpected type in metadata.id", StringComparison.Ordinal));
    }

    [Fact]
    public async Task KeepsTheOtherFlagsWhenOneRecordIsUnreadable()
    {
        var response = Fixtures.SingleFlag("[]");
        var container = CreateContainer(response, response);
        var client = container.Activate<PostHogClient>();

        var flags = await client.GetAllFeatureFlagsAsync("person");
        var snapshot = await client.EvaluateFlagsAsync("person");

        Assert.False(flags["flag"].IsEnabled);
        Assert.Equal("blue", flags["sibling"].VariantKey);
        Assert.False(snapshot.GetFlag("flag")!.IsEnabled);
        Assert.Equal("blue", snapshot.GetFlag("sibling")!.VariantKey);
    }

    [Fact]
    public async Task KeepsALocallyEvaluatedFlagWhenItsRecordIsUnreadable()
    {
        var container = new TestContainer(personalApiKey: "secret");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {"flags":[
              {"id":1,"key":"flag","active":true,"filters":{"groups":[{"properties":[],"rollout_percentage":100}]}},
              {"id":2,"key":"sibling","active":true,"filters":{"groups":[{"properties":[{"key":"country","value":"US","type":"person"}],"rollout_percentage":100}]}}
            ]}
            """);
        container.FakeHttpMessageHandler.AddResponse(FlagsUrl, HttpMethod.Post, Fixtures.SingleFlag("[]"));
        var client = container.Activate<PostHogClient>();

        var flags = await client.GetAllFeatureFlagsAsync("person");

        Assert.True(flags["flag"].IsEnabled);
        Assert.Equal("blue", flags["sibling"].VariantKey);
    }

    [Fact]
    public async Task LogsOncePerClientWhenTheServerSendsNoTypedValues()
    {
        var container = CreateContainer(TypedResponse, OlderResponse, OlderResponse);
        var client = container.Activate<PostHogClient>();

        await client.GetAllFeatureFlagsAsync("person");
        Assert.Empty(UntypedFlagsLogs());
        await client.GetAllFeatureFlagsAsync("person");
        await client.GetAllFeatureFlagsAsync("person");

        Assert.Equal(LogLevel.Debug, Assert.Single(UntypedFlagsLogs()).LogLevel);

        IEnumerable<LogEvent> UntypedFlagsLogs() => container.FakeLoggerProvider.GetAllEvents()
            .Where(log => log.Message!.Contains("no typed flag values", StringComparison.Ordinal));
    }
}
