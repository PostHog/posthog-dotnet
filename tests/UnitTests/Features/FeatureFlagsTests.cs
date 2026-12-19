#pragma warning disable CS0618 // Tests/samples retain coverage of the deprecated single-flag API surface.
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostHog;
using PostHog.Api;
using PostHog.Features;
using PostHog.Library;
using PostHog.Json;
using PostHog.Versioning;
using UnitTests.Fakes;

namespace FeatureFlagsTests;

public class TheIsFeatureFlagEnabledAsyncMethod
{
    [Theory] // Ported from PostHog/posthog-python test_feature_enabled_simple
    // and test_feature_enabled_simple_is_false
    // and test_feature_enabled_simple_is_true_when_rollout_is_undefined
    [InlineData(true, "100", true)]
    [InlineData(true, "null", true)]
    [InlineData(false, "100", false)]
    [InlineData(true, "0", false)]
    public async Task ReturnsTrueWhenFeatureFlagIsEnabled(bool active, string rolloutPercentage, bool expected)
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
#pragma warning disable CA1308
            $$"""
              {
                 "flags":[
                    {
                       "id":1,
                       "name":"Beta Feature",
                       "key":"beta-feature",
                       "active":{{active.ToString().ToLowerInvariant()}},
                       "rollout_percentage":100,
                       "filters":{
                          "groups":[
                             {
                                "properties":[
                                   
                                ],
                                "rollout_percentage":{{rolloutPercentage}}
                             }
                          ]
                       }
                    }
                 ]
              }
              """
#pragma warning restore CA1308
        );
        var client = container.Activate<PostHogClient>();

        Assert.Equal(expected, await client.IsFeatureEnabledAsync("beta-feature", "distinct-id"));
    }

    [Fact] // Ported from PostHog/posthog-python test_feature_enabled_doesnt_exist
    public async Task ReturnsNullWhenFlagDoesNotExist()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {}}""");
        var client = container.Activate<PostHogClient>();
        Assert.False(await client.IsFeatureEnabledAsync("doesnt-exist", "distinct-id"));
        container.FakeHttpMessageHandler.AddFlagsResponseException(new HttpRequestException());
        Assert.False(await client.IsFeatureEnabledAsync("doesnt-exist", "distinct-id"));
    }

    [Fact] // Ported from PostHog/posthog-python test_personal_api_key_doesnt_exist
    public async Task ReturnsDecideResultWhenNoPersonalApiKey()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"feature-flag": true}}""");
        var client = container.Activate<PostHogClient>();
        Assert.True(await client.IsFeatureEnabledAsync("feature-flag", "distinct-id"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankDistinctIdReturnsEmptyResultsAcrossFeatureFlagApis(string distinctId)
    {
        var container = new TestContainer();
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"flag-key": true}}""");
        var client = container.Activate<PostHogClient>();

        Assert.False(await client.IsFeatureEnabledAsync("flag-key", distinctId));
        Assert.Null(await client.GetFeatureFlagAsync("flag-key", distinctId, options: null, CancellationToken.None));
        Assert.Empty(await client.GetAllFeatureFlagsAsync(distinctId, options: null, CancellationToken.None));
        Assert.Empty((await client.EvaluateFlagsAsync(distinctId, options: null, CancellationToken.None)).Keys);

        Assert.Empty(flagsHandler.ReceivedRequests);
        var warning = Assert.Single(
            container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning),
            e => (e.Message ?? string.Empty).Contains("distinctId is required", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
    }

    [Fact]
    public async Task MissingDistinctIdReturnsEmptySingleFlagResultsWithWarningAndNoHttpCall()
    {
        var container = new TestContainer();
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"flag-key": true}}""");
        var client = container.Activate<PostHogClient>();

        Assert.False(await client.IsFeatureEnabledAsync("flag-key", null!));
        Assert.Null(await client.GetFeatureFlagAsync("flag-key", null!, options: null, CancellationToken.None));

        Assert.Empty(flagsHandler.ReceivedRequests);
        var warning = Assert.Single(
            container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning),
            e => (e.Message ?? string.Empty).Contains("distinctId is required", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
    }

    [Fact]
    public async Task CapturesFeatureFlagCalledEventOnlyOncePerDistinctIdFlagKeyAndResponse()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddLocalEvaluationResponse(
            """
            { 
              "flags": [
                {
                    "key": "flag-key",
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
            """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));
        await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"); // Cache hit, not captured.
        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "another-distinct-id"));
        await client.IsFeatureEnabledAsync("flag-key", "another-distinct-id"); // Cache hit

        client.ClearLocalFlagsCache();
        messageHandler.AddLocalEvaluationResponse(
            """
            { 
              "flags": [
                {
                    "key": "flag-key",
                    "active": true,
                    "rollout_percentage": 0,
                    "filters": {
                        "groups": [
                            {
                                "properties": [],
                                "rollout_percentage": 0
                            }
                        ]
                    }
                }
              ]
            } 
            """
        );
        Assert.False(
            await client.IsFeatureEnabledAsync("flag-key", "another-distinct-id")); // Not a cache-hit, new response

        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids(
            $$"""
              {
                "api_key": "fake-project-token",
                "historical_migration": false,
                "batch": [
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "a-distinct-id",
                    "properties": {
                      "$feature_flag": "flag-key",
                      "$feature_flag_response": true,
                      "locally_evaluated": true,
                      "$feature/flag-key": true,
                      "$feature_flag_reason": "Evaluated locally",
                      "$feature_flag_definitions_loaded_at": 1705864103000,
                      "distinct_id": "a-distinct-id",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{client.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  },
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "another-distinct-id",
                    "properties": {
                      "$feature_flag": "flag-key",
                      "$feature_flag_response": true,
                      "locally_evaluated": true,
                      "$feature/flag-key": true,
                      "$feature_flag_reason": "Evaluated locally",
                      "$feature_flag_definitions_loaded_at": 1705864103000,
                      "distinct_id": "another-distinct-id",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{client.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  },
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "another-distinct-id",
                    "properties": {
                      "$feature_flag": "flag-key",
                      "$feature_flag_response": false,
                      "locally_evaluated": true,
                      "$feature/flag-key": false,
                      "$feature_flag_reason": "Evaluated locally",
                      "$feature_flag_definitions_loaded_at": 1705864103000,
                      "distinct_id": "another-distinct-id",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{client.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  }
                ]
              }
              """
            , received);
    }

    [Fact]
    public async Task CapturesFeatureFlagCalledEventOnlyOncePerDistinctIdFlagKeyAndResponseWithDecide()
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddRepeatedFlagsResponse(4,
            """
            {"featureFlags": {"flag-key": true}}
            """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));
        await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"); // Cache hit, not captured.
        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "another-distinct-id"));
        await client.IsFeatureEnabledAsync("flag-key", "another-distinct-id"); // Cache hit

        client.ClearLocalFlagsCache();
        messageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"flag-key": false}}
            """
        );
        Assert.False(
            await client.IsFeatureEnabledAsync("flag-key", "another-distinct-id")); // Not a cache-hit, new response

        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids(
            $$"""
              {
                "api_key": "fake-project-token",
                "historical_migration": false,
                "batch": [
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "a-distinct-id",
                    "properties": {
                      "$feature_flag": "flag-key",
                      "$feature_flag_response": true,
                      "locally_evaluated": false,
                      "$feature/flag-key": true,
                      "distinct_id": "a-distinct-id",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{client.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  },
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "another-distinct-id",
                    "properties": {
                      "$feature_flag": "flag-key",
                      "$feature_flag_response": true,
                      "locally_evaluated": false,
                      "$feature/flag-key": true,
                      "distinct_id": "another-distinct-id",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{client.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  },
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "another-distinct-id",
                    "properties": {
                      "$feature_flag": "flag-key",
                      "$feature_flag_response": false,
                      "locally_evaluated": false,
                      "$feature/flag-key": false,
                      "distinct_id": "another-distinct-id",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{client.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  }
                ]
              }
              """
            , received);
    }

    public static IEnumerable<object[]> GroupContextDedupeScenarios =>
    [
        // Different group contexts produce separate events.
        [
            new GroupCollection[]
            {
                new() { new Group("organization", "org-a") },
                new() { new Group("organization", "org-b") },
            },
            2,
        ],
        // Repeated calls under the same group context dedupe to one event.
        [
            new GroupCollection[]
            {
                new() { new Group("organization", "org-a") },
                new() { new Group("organization", "org-a") },
                new() { new Group("organization", "org-a") },
            },
            1,
        ],
        // Same groups in different insertion order dedupe to one event because the
        // dedup key is canonicalized.
        [
            new GroupCollection[]
            {
                new() { new Group("organization", "org-a"), new Group("team", "red") },
                new() { new Group("team", "red"), new Group("organization", "org-a") },
            },
            1,
        ],
    ];

    [Theory]
    [MemberData(nameof(GroupContextDedupeScenarios))]
    public async Task DedupesFeatureFlagCalledByGroupContext(
        GroupCollection[] groupsPerCall,
        int expectedMatchCount)
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddRepeatedFlagsResponse(groupsPerCall.Length, """{"featureFlags": {"flag-key": true}}""");
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        foreach (var groups in groupsPerCall)
        {
            var options = new FeatureFlagOptions { Groups = groups };
            Assert.True(await client.IsFeatureEnabledAsync("flag-key", "user-1", options, CancellationToken.None));
        }

        await client.FlushAsync();
        var body = captureRequestHandler.GetReceivedRequestBody(indented: false);
        var matches = System.Text.RegularExpressions.Regex.Matches(body, "\\$feature_flag_called");
        Assert.Equal(expectedMatchCount, matches.Count);
    }

    [Fact]
    public async Task DoesNotCaptureFeatureFlagCalledEventWhenSendFeatureFlagsFalse()
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddRepeatedFlagsResponse(
            count: 4,
            count => $$"""{"featureFlags": {"flag-key": "feature-value-{{count}}"} }""");
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        await client.IsFeatureEnabledAsync(featureKey: "flag-key",
            distinctId: "a-distinct-id", options: new FeatureFlagOptions { SendFeatureFlagEvents = false });

        await client.FlushAsync();
        Assert.Empty(captureRequestHandler.ReceivedRequests);
    }

    [Fact]
    public async Task CapturesFeatureFlagButNotAllFlags() // Ported from PostHog/posthog-python test_capture_is_called_but_does_not_add_all_flags
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
                "flags": [
                    {
                        "id": 1,
                        "name": "Beta feature",
                        "key": "complex-flag",
                        "filters": {
                            "groups": [
                                {
                                    "properties": [
                                        {
                                            "key": "region",
                                            "type": "person",
                                            "value": "USA",
                                            "operator": "exact"
                                        }
                                    ],
                                    "rollout_percentage": 100
                                }
                            ]
                        },
                        "active": true
                    },
                    {
                        "id": 2,
                        "name": "Gamma feature",
                        "key": "simple-flag",
                        "filters": {
                            "groups": [
                                {
                                    "properties": [],
                                    "rollout_percentage": 100
                                }
                            ]
                        },
                        "active": true
                    }
                ],
                "group_type_mapping": {
                    "0": "organization",
                    "1": "project"
                },
                "cohorts": {}
            }
            """
        );
        var requestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(
            await client.IsFeatureEnabledAsync(
                "complex-flag",
                distinctId: "659df793-429a-4517-84ff-747dfc103e6c",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new Dictionary<string, object?>
                    {
                        ["region"] = "USA"
                    },
                    OnlyEvaluateLocally = true
                })
        );

        await client.FlushAsync();
        var received = requestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids(
            $$"""
              {
                "api_key": "fake-project-token",
                "historical_migration": false,
                "batch": [
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "659df793-429a-4517-84ff-747dfc103e6c",
                    "properties": {
                      "$feature_flag": "complex-flag",
                      "$feature_flag_response": true,
                      "locally_evaluated": true,
                      "$feature/complex-flag": true,
                      "$feature_flag_reason": "Evaluated locally",
                      "$feature_flag_definitions_loaded_at": 1705864103000,
                      "distinct_id": "659df793-429a-4517-84ff-747dfc103e6c",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{VersionConstants.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  }
                ]
              }
              """, received);
    }

    [Fact]
    public async Task CapturesFeatureFlagCalledEventWithRequestIdWhenPresent()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddFlagsResponse(
            """
            {
                "featureFlags": {"flag-key": true},
                "requestId": "the-request-id",
                "evaluatedAt": 1705862903000,
                "featureFlagPayloads": {}
            }
            """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids(
            $$"""
              {
                "api_key": "fake-project-token",
                "historical_migration": false,
                "batch": [
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "a-distinct-id",
                    "properties": {
                      "$feature_flag": "flag-key",
                      "$feature_flag_response": true,
                      "locally_evaluated": false,
                      "$feature/flag-key": true,
                      "$feature_flag_request_id": "the-request-id",
                      "$feature_flag_evaluated_at": 1705862903000,
                      "distinct_id": "a-distinct-id",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{client.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  }
                ]
              }
              """
            , received);
    }

    [Fact]
    public async Task CapturesFeatureFlagCalledEventWithoutEvaluatedAtWhenNotPresent()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/flags/?v=2"),
            HttpMethod.Post,
            """
            {
                "featureFlags": {"flag-key": true},
                "requestId": "the-request-id",
                "featureFlagPayloads": {}
            }
            """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids(
            $$"""
              {
                "api_key": "fake-project-token",
                "historical_migration": false,
                "batch": [
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "a-distinct-id",
                    "properties": {
                      "$feature_flag": "flag-key",
                      "$feature_flag_response": true,
                      "locally_evaluated": false,
                      "$feature/flag-key": true,
                      "$feature_flag_request_id": "the-request-id",
                      "distinct_id": "a-distinct-id",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{client.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  }
                ]
              }
              """
            , received);
    }

    [Fact]
    public async Task LocallyEvaluatedFlagsDoNotIncludeEvaluatedAtOrRequestId()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddLocalEvaluationResponse(
            """
            {
              "flags": [
                {
                    "key": "local-flag",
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
            """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        // OnlyEvaluateLocally = true means no remote call
        var result = await client.IsFeatureEnabledAsync(
            "local-flag",
            "a-distinct-id",
            options: new FeatureFlagOptions { OnlyEvaluateLocally = true });

        Assert.True(result);
        await client.FlushAsync();

        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);

        // Should NOT contain evaluatedAt since it was evaluated locally
        Assert.DoesNotContain("$feature_flag_evaluated_at", received, StringComparison.Ordinal);
        // Should NOT contain requestId since no remote call was made
        Assert.DoesNotContain("$feature_flag_request_id", received, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "true")]
    [InlineData("variant", "\"variant\"")]
    public async Task CapturesFeatureFlagCalledEventWithAdditionalMetadataIdWhenPresent(object flagValueObject, string expected)
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var messageHandler = container.FakeHttpMessageHandler;
        var flagValue = flagValueObject switch
        {
            string flagValueString => new StringOrValue<bool>(flagValueString),
            bool flagValueBool => new StringOrValue<bool>(flagValueBool),
            _ => throw new InvalidOperationException()
        };
        var enabled = flagValue.Value ? "true" : "false";
        var variant = flagValue.IsString ? $"\"{flagValue.StringValue}\"" : "null";

        messageHandler.AddFlagsResponse(
            $$"""
              {
                  "flags": {
                      "flag-key": {
                          "key": "flag-key",
                          "enabled": {{enabled}},
                          "variant": {{variant}},
                          "reason": {
                            "code": "condition_match",
                            "description": "Matched conditions set 3",
                            "condition_index": 2
                          },
                          "metadata": {
                            "id": 1,
                            "version": 23,
                            "payload": "{\"foo\": 1}",
                            "description": "This is an enabled flag"
                          }
                      }
                  },
                  "requestId": "the-request-id",
                  "evaluatedAt": 1705862903000
              }
              """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids(
            $$"""
              {
                "api_key": "fake-project-token",
                "historical_migration": false,
                "batch": [
                  {
                    "uuid": "00000000-0000-0000-0000-000000000000",
                    "event": "$feature_flag_called",
                    "distinct_id": "a-distinct-id",
                    "properties": {
                      "$feature_flag": "flag-key",
                      "$feature_flag_response": {{expected}},
                      "locally_evaluated": false,
                      "$feature/flag-key": {{expected}},
                      "$feature_flag_id": 1,
                      "$feature_flag_version": 23,
                      "$feature_flag_reason": "Matched conditions set 3",
                      "$feature_flag_request_id": "the-request-id",
                      "$feature_flag_evaluated_at": 1705862903000,
                      "distinct_id": "a-distinct-id",
                      "$lib": "posthog-dotnet",
                      "$lib_version": "{{client.Version}}",
                      "$geoip_disable": true,
                      "$is_server": true
                    },
                    "timestamp": "2024-01-21T19:08:23\u002B00:00"
                  }
                ]
              }
              """
            , received);
    }

    [Theory]
    [InlineData("\"has_experiment\": true,", true)]
    [InlineData("\"has_experiment\": false,", false)]
    [InlineData("", null)] // Older deployments don't report the field, so the property is omitted.
    public async Task CapturesFeatureFlagCalledEventWithHasExperimentFromFlagsMetadata(
        string hasExperimentJson,
        bool? expected)
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddFlagsResponse(
            $$"""
              {
                  "flags": {
                      "flag-key": {
                          "key": "flag-key",
                          "enabled": true,
                          "variant": null,
                          "reason": {
                            "code": "condition_match",
                            "description": "Matched conditions set 1",
                            "condition_index": 0
                          },
                          "metadata": {
                            "id": 1,
                            "version": 2,
                            {{hasExperimentJson}}
                            "description": "A flag"
                          }
                      }
                  }
              }
              """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        using var document = JsonDocument.Parse(captureRequestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement.GetProperty("batch")
            .EnumerateArray()
            .Single()
            .GetProperty("properties");
        if (expected is { } expectedValue)
        {
            Assert.Equal(expectedValue, properties.GetProperty("$feature_flag_has_experiment").GetBoolean());
        }
        else
        {
            Assert.False(properties.TryGetProperty("$feature_flag_has_experiment", out _));
        }
    }

    [Theory]
    [InlineData("\"has_experiment\": true,", true)]
    [InlineData("\"has_experiment\": false,", false)]
    [InlineData("", null)] // Older deployments don't report the field, so the property is omitted.
    public async Task CapturesFeatureFlagCalledEventWithHasExperimentFromLocalEvaluation(
        string hasExperimentJson,
        bool? expected)
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddLocalEvaluationResponse(
            $$"""
              {
                "flags": [
                  {
                      "id": 1,
                      "key": "flag-key",
                      "active": true,
                      {{hasExperimentJson}}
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
              """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        using var document = JsonDocument.Parse(captureRequestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement.GetProperty("batch")
            .EnumerateArray()
            .Single()
            .GetProperty("properties");
        if (expected is { } expectedValue)
        {
            Assert.Equal(expectedValue, properties.GetProperty("$feature_flag_has_experiment").GetBoolean());
        }
        else
        {
            Assert.False(properties.TryGetProperty("$feature_flag_has_experiment", out _));
        }
        Assert.True(properties.GetProperty("locally_evaluated").GetBoolean());
    }

    [Theory]
    [InlineData("\"minimalFlagCalledEvents\": true,", "\"has_experiment\": false,", true)] // Gated + no experiment → minimal.
    [InlineData("\"minimalFlagCalledEvents\": true,", "\"has_experiment\": true,", false)] // Gated + experiment → full.
    [InlineData("\"minimalFlagCalledEvents\": true,", "", false)] // Gated + unknown has_experiment → full.
    [InlineData("\"minimalFlagCalledEvents\": false,", "\"has_experiment\": false,", false)] // Gate off → full.
    [InlineData("", "\"has_experiment\": false,", false)] // Gate absent → full.
    public async Task SendsMinimalFeatureFlagCalledEventOnlyWhenGatedByFlagsResponseAndFlagHasNoExperiment(
        string minimalFlagCalledEventsJson,
        string hasExperimentJson,
        bool expectMinimal)
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.SuperProperties["source"] = "super";
        }));
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddFlagsResponse(
            $$"""
              {
                  {{minimalFlagCalledEventsJson}}
                  "flags": {
                      "flag-key": {
                          "key": "flag-key",
                          "enabled": true,
                          "variant": null,
                          "reason": {
                            "code": "condition_match",
                            "description": "Matched conditions set 1",
                            "condition_index": 0
                          },
                          "metadata": {
                            "id": 1,
                            "version": 2,
                            {{hasExperimentJson}}
                            "description": "A flag"
                          }
                      }
                  },
                  "requestId": "the-request-id",
                  "evaluatedAt": 1705862903000
              }
              """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        using var document = JsonDocument.Parse(captureRequestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement.GetProperty("batch")
            .EnumerateArray()
            .Single()
            .GetProperty("properties");
        if (expectMinimal)
        {
            string[] expectedProperties =
            [
                "$feature_flag",
                "$feature_flag_response",
                "$feature_flag_has_experiment",
                "$feature_flag_id",
                "$feature_flag_version",
                "$feature_flag_reason",
                "$feature_flag_request_id",
                "$feature_flag_evaluated_at",
                "locally_evaluated",
                "$lib",
                "$lib_version",
                "distinct_id",
                "$geoip_disable",
                "$is_server"
            ];
            Assert.Equal(
                expectedProperties.OrderBy(name => name, StringComparer.Ordinal),
                properties.EnumerateObject().Select(p => p.Name).OrderBy(name => name, StringComparer.Ordinal));
            Assert.False(properties.GetProperty("$feature_flag_has_experiment").GetBoolean());
            Assert.True(properties.GetProperty("$is_server").GetBoolean());
        }
        else
        {
            Assert.True(properties.TryGetProperty("$feature/flag-key", out _));
            Assert.Equal("super", properties.GetProperty("source").GetString());
        }
    }

    [Fact]
    public async Task MinimalFeatureFlagCalledEventPreservesExplicitGeoIpDisable()
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.SuperProperties["$geoip_disable"] = false;
        }));
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddFlagsResponse(
            """
            {
                "minimalFlagCalledEvents": true,
                "flags": {
                    "flag-key": {
                        "key": "flag-key",
                        "enabled": true,
                        "variant": null,
                        "reason": {
                          "code": "condition_match",
                          "description": "Matched conditions set 1",
                          "condition_index": 0
                        },
                        "metadata": {
                          "id": 1,
                          "version": 2,
                          "has_experiment": false,
                          "description": "A flag"
                        }
                    }
                }
            }
            """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        using var document = JsonDocument.Parse(captureRequestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement.GetProperty("batch")
            .EnumerateArray()
            .Single()
            .GetProperty("properties");
        // The event is minimal, but the caller's explicit GeoIP choice survives the allowlist.
        Assert.False(properties.TryGetProperty("$feature/flag-key", out _));
        Assert.False(properties.GetProperty("$geoip_disable").GetBoolean());
    }

    [Fact]
    public async Task MinimalFeatureFlagCalledEventRetainsSessionAttributionButNotTheFullReferrer()
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.SuperProperties["$referring_domain"] = "google.com";
            options.SuperProperties["utm_source"] = "google";
            options.SuperProperties["utm_medium"] = "cpc";
            options.SuperProperties["utm_campaign"] = "spring";
            options.SuperProperties["utm_content"] = "banner";
            options.SuperProperties["utm_term"] = "analytics";
            options.SuperProperties["gad_source"] = "1";
            options.SuperProperties["mc_cid"] = "abc123";
            options.SuperProperties["gclid"] = "gclid-value";
            options.SuperProperties["fbclid"] = "fbclid-value";
            options.SuperProperties["$referrer"] = "https://google.com/search?q=posthog";
            options.SuperProperties["source"] = "super";
        }));
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddFlagsResponse(
            """
            {
                "minimalFlagCalledEvents": true,
                "flags": {
                    "flag-key": {
                        "key": "flag-key",
                        "enabled": true,
                        "variant": null,
                        "reason": {
                          "code": "condition_match",
                          "description": "Matched conditions set 1",
                          "condition_index": 0
                        },
                        "metadata": {
                          "id": 1,
                          "version": 2,
                          "has_experiment": false,
                          "description": "A flag"
                        }
                    }
                }
            }
            """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        using var document = JsonDocument.Parse(captureRequestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement.GetProperty("batch")
            .EnumerateArray()
            .Single()
            .GetProperty("properties");
        // Session attribution survives minimization, because a minimized event can be the first
        // event in a session and web analytics reads the session's attribution from it.
        Assert.Equal("google.com", properties.GetProperty("$referring_domain").GetString());
        Assert.Equal("google", properties.GetProperty("utm_source").GetString());
        Assert.Equal("cpc", properties.GetProperty("utm_medium").GetString());
        Assert.Equal("spring", properties.GetProperty("utm_campaign").GetString());
        Assert.Equal("banner", properties.GetProperty("utm_content").GetString());
        Assert.Equal("analytics", properties.GetProperty("utm_term").GetString());
        Assert.Equal("1", properties.GetProperty("gad_source").GetString());
        Assert.Equal("abc123", properties.GetProperty("mc_cid").GetString());
        Assert.Equal("gclid-value", properties.GetProperty("gclid").GetString());
        Assert.Equal("fbclid-value", properties.GetProperty("fbclid").GetString());
        // The full referrer and every other super property are still stripped.
        Assert.False(properties.TryGetProperty("$referrer", out _));
        Assert.False(properties.TryGetProperty("source", out _));
        Assert.False(properties.TryGetProperty("$feature/flag-key", out _));
    }

    [Fact]
    public async Task MinimalFeatureFlagCalledEventRetainsGroups()
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddFlagsResponse(
            """
            {
                "minimalFlagCalledEvents": true,
                "flags": {
                    "flag-key": {
                        "key": "flag-key",
                        "enabled": true,
                        "variant": null,
                        "reason": {
                          "code": "condition_match",
                          "description": "Matched conditions set 1",
                          "condition_index": 0
                        },
                        "metadata": {
                          "id": 1,
                          "version": 2,
                          "has_experiment": false,
                          "description": "A flag"
                        }
                    }
                },
                "requestId": "the-request-id",
                "evaluatedAt": 1705862903000
            }
            """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync(
            "flag-key",
            "a-distinct-id",
            options: new FeatureFlagOptions
            {
                Groups = [new Group { GroupType = "company", GroupKey = "id:5" }]
            }));

        await client.FlushAsync();
        using var document = JsonDocument.Parse(captureRequestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement.GetProperty("batch")
            .EnumerateArray()
            .Single()
            .GetProperty("properties");
        string[] expectedProperties =
        [
            "$feature_flag",
            "$feature_flag_response",
            "$feature_flag_has_experiment",
            "$feature_flag_id",
            "$feature_flag_version",
            "$feature_flag_reason",
            "$feature_flag_request_id",
            "$feature_flag_evaluated_at",
            "locally_evaluated",
            "$groups",
            "$lib",
            "$lib_version",
            "distinct_id",
            "$geoip_disable",
            "$is_server"
        ];
        Assert.Equal(
            expectedProperties.OrderBy(name => name, StringComparer.Ordinal),
            properties.EnumerateObject().Select(p => p.Name).OrderBy(name => name, StringComparer.Ordinal));
        Assert.Equal("id:5", properties.GetProperty("$groups").GetProperty("company").GetString());
    }

    [Fact]
    public async Task MinimalFeatureFlagCalledEventRetainsErrorProperty()
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddFlagsResponse(
            """
            {
                "minimalFlagCalledEvents": true,
                "errorsWhileComputingFlags": true,
                "flags": {
                    "flag-key": {
                        "key": "flag-key",
                        "enabled": true,
                        "variant": null,
                        "reason": {
                          "code": "condition_match",
                          "description": "Matched conditions set 1",
                          "condition_index": 0
                        },
                        "metadata": {
                          "id": 1,
                          "version": 2,
                          "has_experiment": false,
                          "description": "A flag"
                        }
                    }
                }
            }
            """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        using var document = JsonDocument.Parse(captureRequestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement.GetProperty("batch")
            .EnumerateArray()
            .Single()
            .GetProperty("properties");
        // The event is minimal, but $feature_flag_error (allowlisted) still survives the strip.
        Assert.False(properties.TryGetProperty("$feature/flag-key", out _));
        Assert.Equal("errors_while_computing_flags", properties.GetProperty("$feature_flag_error").GetString());
    }

    [Theory]
    [InlineData("\"minimal_flag_called_events\": true,", "\"has_experiment\": false,", true)] // Gated + no experiment → minimal.
    [InlineData("\"minimal_flag_called_events\": true,", "\"has_experiment\": true,", false)] // Gated + experiment → full.
    [InlineData("\"minimal_flag_called_events\": true,", "", false)] // Gated + unknown has_experiment → full.
    [InlineData("", "\"has_experiment\": false,", false)] // Gate absent → full.
    public async Task SendsMinimalFeatureFlagCalledEventOnlyWhenGatedByLocalEvaluationAndFlagHasNoExperiment(
        string minimalFlagCalledEventsJson,
        string hasExperimentJson,
        bool expectMinimal)
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.SecretKey = "fake-personal-api-key";
            options.SuperProperties["source"] = "super";
        }));
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddLocalEvaluationResponse(
            $$"""
              {
                {{minimalFlagCalledEventsJson}}
                "flags": [
                  {
                      "id": 1,
                      "key": "flag-key",
                      "active": true,
                      {{hasExperimentJson}}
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
              """
        );
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        Assert.True(await client.IsFeatureEnabledAsync("flag-key", "a-distinct-id"));

        await client.FlushAsync();
        using var document = JsonDocument.Parse(captureRequestHandler.GetReceivedRequestBody(indented: false));
        var properties = document.RootElement.GetProperty("batch")
            .EnumerateArray()
            .Single()
            .GetProperty("properties");
        if (expectMinimal)
        {
            string[] expectedProperties =
            [
                "$feature_flag",
                "$feature_flag_response",
                "$feature_flag_has_experiment",
                "$feature_flag_reason",
                "locally_evaluated",
                "$lib",
                "$lib_version",
                "distinct_id",
                "$geoip_disable",
                "$is_server"
            ];
            Assert.Equal(
                expectedProperties.OrderBy(name => name, StringComparer.Ordinal),
                properties.EnumerateObject().Select(p => p.Name).OrderBy(name => name, StringComparer.Ordinal));
            Assert.False(properties.GetProperty("$feature_flag_has_experiment").GetBoolean());
            Assert.True(properties.GetProperty("locally_evaluated").GetBoolean());
        }
        else
        {
            Assert.True(properties.TryGetProperty("$feature/flag-key", out _));
            Assert.True(properties.TryGetProperty("$feature_flag_definitions_loaded_at", out _));
            Assert.Equal("super", properties.GetProperty("source").GetString());
        }
    }
}

public class TheGetFeatureFlagAsyncMethod
{
    [Fact] // Ported from PostHog/posthog-python test_flag_person_properties
    public async Task MatchesOnPersonProperties()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"person-flag",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"region",
                                    "operator":"exact",
                                    "value":[
                                       "USA"
                                    ],
                                    "type":"person"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ]
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        Assert.True(
            await client.GetFeatureFlagAsync(
                "person-flag",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["region"] = "USA" }
                })
        );
        Assert.False(
            await client.GetFeatureFlagAsync(
                "person-flag",
                distinctId: "some-distinct-2",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["region"] = "Canada" }
                })
        );
    }

    [Fact] // Ported from PostHog/posthog-python test_flag_person_properties
    public async Task MatchesOnPersonPropertiesCaseSensitively()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"person-flag",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"region",
                                    "operator":"exact",
                                    "value":[
                                       "USA"
                                    ],
                                    "type":"person"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ]
                     }
                  },
                  {
                    "id":2,
                    "name":"Beta Feature",
                    "key":"PERSON-FLAG",
                    "active":true,
                    "filters":{
                       "groups":[
                          {
                             "properties":[
                                {
                                   "key":"region",
                                   "operator":"exact",
                                   "value":[
                                      "Canada"
                                   ],
                                   "type":"person"
                                }
                             ],
                             "rollout_percentage":100
                          }
                       ]
                    }
                 }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        Assert.True(
            await client.GetFeatureFlagAsync(
                "person-flag",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["region"] = "USA" }
                })
        );
        Assert.False(
            await client.GetFeatureFlagAsync(
                "PERSON-FLAG",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["region"] = "USA" }
                })
        );
        Assert.False(
            await client.GetFeatureFlagAsync(
                "person-flag",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["region"] = "Canada" }
                })
        );
        Assert.True(
            await client.GetFeatureFlagAsync(
                "PERSON-FLAG",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["region"] = "Canada" }
                })
        );
    }

    [Fact] // Ported from PostHog/posthog-python test_flag_group_properties
    public async Task MatchesOnGroupProperties()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
              "flags":[
                 {
                    "id":1,
                    "name":"Beta Feature",
                    "key":"group-flag",
                    "active":true,
                    "filters":{
                       "aggregation_group_type_index":0,
                       "groups":[
                          {
                             "properties":[
                                {
                                   "group_type_index":0,
                                   "key":"name",
                                   "operator":"exact",
                                   "value":[
                                      "Project Name 1"
                                   ],
                                   "type":"group"
                                }
                             ],
                             "rollout_percentage":35
                          }
                       ]
                    }
                 }
              ],
              "group_type_mapping": {"0": "company", "1": "project"}
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var noMatchBecauseNoGroupNames = await client.GetFeatureFlagAsync(
            featureKey: "group-flag",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                Groups =
                [
                    new Group
                    {
                        GroupType = "company",
                        GroupKey = "company",
                        ["name"] = "Project Name 1"
                    }
                ]
            }
        );
        var noMatchBecauseCompanyNameDoesNotMatchFilter = await client.GetFeatureFlagAsync(
            featureKey: "group-flag",
            distinctId: "some-distinct-2",
            options: new FeatureFlagOptions
            {
                Groups =
                [
                    new Group {
                        GroupType = "company",
                        GroupKey = "company",
                        ["name"] = "Project Name 2"
                    }
                ]
            });
        var match = await client.GetFeatureFlagAsync(
            featureKey: "group-flag",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                Groups =
                [
                    new Group {
                        GroupType = "company",
                        GroupKey = "amazon_without_rollout",
                        ["name"] = "Project Name 1"
                    }
                ]
            });
        var notMatchBecauseRollout = await client.GetFeatureFlagAsync(
            featureKey: "group-flag",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                Groups =
                [
                    new Group {
                        GroupType = "company",
                        GroupKey = "amazon",
                        ["name"] = "Project Name 1"
                     }
                ]
            });
        var propertyMismatch = await client.GetFeatureFlagAsync(
            featureKey: "group-flag",
            distinctId: "some-distinct-2",
            options: new FeatureFlagOptions
            {
                Groups =
                [
                    new Group {
                        GroupType = "company",
                        GroupKey = "amazon_without_rollout",
                        ["name"] = "Project Name 2"
                    }
                ]
            }
        );

        // Going to fall back to decide
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"group-flag": "decide-fallback-value"}}
            """
        );
        client.ClearLocalFlagsCache();
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
              "flags":[
                 {
                    "id":1,
                    "name":"Beta Feature",
                    "key":"group-flag",
                    "active":true,
                    "filters":{
                       "aggregation_group_type_index":0,
                       "groups":[
                          {
                             "properties":[
                                {
                                   "group_type_index":0,
                                   "key":"name",
                                   "operator":"exact",
                                   "value":[
                                      "Project Name 1"
                                   ],
                                   "type":"group"
                                }
                             ],
                             "rollout_percentage":35
                          }
                       ]
                    }
                 }
              ],
              "group_type_mapping": {}
            }
            """
        );
        var decideResult = await client.GetFeatureFlagAsync(
            featureKey: "group-flag",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                Groups =
                [
                    new Group
                    {
                        GroupType = "company",
                        GroupKey = "amazon",
                        ["name"] = "Project Name 1"
                    }
                ]
            }
        );
        Assert.False(noMatchBecauseNoGroupNames);
        Assert.False(noMatchBecauseCompanyNameDoesNotMatchFilter);
        Assert.True(match);
        Assert.False(propertyMismatch);
        Assert.False(notMatchBecauseRollout);
        Assert.Equal("decide-fallback-value", decideResult);
    }

    [Fact] // Ported from PostHog/posthog-python test_flag_with_complex_definition
    public async Task ReturnsCorrectValueForComplexFlags()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
             "flags": [
                   {
                       "id": 1,
                       "name": "Beta Feature",
                       "key": "complex-flag",
                       "active": true,
                       "filters": {
                           "groups": [
                               {
                                   "properties": [
                                       {
                                           "key": "region",
                                           "operator": "exact",
                                           "value": ["USA"],
                                           "type": "person"
                                       },
                                       {
                                           "key": "name",
                                           "operator": "exact",
                                           "value": ["Aloha"],
                                           "type": "person"
                                       }
                                   ],
                                   "rollout_percentage": 100
                               },
                               {
                                   "properties": [
                                       {
                                           "key": "email",
                                           "operator": "exact",
                                           "value": ["a@b.com", "b@c.com"],
                                           "type": "person"
                                       }
                                   ],
                                   "rollout_percentage": 30
                               },
                               {
                                   "properties": [
                                       {
                                           "key": "doesnt_matter",
                                           "operator": "exact",
                                           "value": ["1", "2"],
                                           "type": "person"
                                       }
                                   ],
                                   "rollout_percentage": 0
                               }
                           ]
                       }
                   }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        Assert.True(
            await client.GetFeatureFlagAsync(
                featureKey: "complex-flag",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["region"] = "USA", ["name"] = "Aloha" }
                })
        );

        // this distinctIDs hash is < rollout %
        Assert.True(
            await client.GetFeatureFlagAsync(
                featureKey: "complex-flag",
                distinctId: "some-distinct-id_within_rollout?",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["region"] = "USA", ["email"] = "a@b.com" }
                })
        );

        // will fall back on `/decide`, as all properties present for second group, but that group resolves to false
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"complex-flag": "decide-fallback-value"}}
            """
        );
        Assert.Equal(
            "decide-fallback-value",
            await client.GetFeatureFlagAsync(
                featureKey: "complex-flag",
                distinctId: "some-distinct-id_outside_rollout?",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new()
                    {
                        ["region"] = "USA",
                        ["email"] = "a@b.com"
                    }
                })
        );
        // Same as above
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"complex-flag": "decide-fallback-value"}}
            """
        );
        Assert.Equal(
            "decide-fallback-value",
            await client.GetFeatureFlagAsync(
                featureKey: "complex-flag",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["doesnt_matter"] = "1" }
                })
        );

        // this one will need to fall back
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"complex-flag": "decide-fallback-value"}}
            """
        );
        Assert.Equal(
            "decide-fallback-value",
            await client.GetFeatureFlagAsync(
                featureKey: "complex-flag",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["region"] = "USA" }
                })
        );

        // Won't need to fallback
        Assert.False(
            await client.GetFeatureFlagAsync(
                featureKey: "complex-flag",
                distinctId: "some-distinct-id_outside_rollout?",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new()
                    {
                        ["region"] = "USA",
                        ["email"] = "a@b.com",
                        ["name"] = "x",
                        ["doesnt_matter"] = "1"
                    }
                })
        );
    }

    [Fact] // Ported from PostHog/posthog-python test_feature_flags_fallback_to_decide
    public async Task CanFallbackToDecide()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"id",
                                    "value":98,
                                    "operator": null,
                                    "type":"cohort"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ]
                     }
                  },
                  {
                     "id":2,
                     "name":"Beta Feature",
                     "key":"beta-feature2",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"region",
                                    "operator":"exact",
                                    "value":[
                                       "USA"
                                    ],
                                    "type":"person"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ]
                     }
                  }
               ]
            }
            """
        );
        container.FakeHttpMessageHandler.AddRepeatedFlagsResponse(
            count: 2,
            """
            {"featureFlags": {"beta-feature": "alakazam", "beta-feature2": "alakazam2"}}
            """
        );
        var client = container.Activate<PostHogClient>();

        // beta-feature fallbacks to decide because property type is unknown
        Assert.Equal("alakazam", await client.GetFeatureFlagAsync("beta-feature", "some-distinct-id"));

        // beta-feature2 fallbacks to decide because region property not given with call
        Assert.Equal("alakazam2", await client.GetFeatureFlagAsync("beta-feature2", "some-distinct-id"));
    }

    [Fact] // Ported from PostHog/posthog-python test_feature_flags_dont_fallback_to_decide_when_only_local_evaluation_is_true
    public async Task DoesNotFallbackToDecideWhenOnlyEvaluateLocallyIsTrue()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddRepeatedFlagsResponse(
            count: 2,
            """
            {"featureFlags": {"beta-feature": "alakazam", "beta-feature2": "alakazam2"}}
            """
        );
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"id",
                                    "value":98,
                                    "operator": null,
                                    "type":"cohort"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ]
                     }
                  },
                  {
                     "id":2,
                     "name":"Beta Feature",
                     "key":"beta-feature2",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"region",
                                    "operator":"exact",
                                    "value":[
                                       "USA"
                                    ],
                                    "type":"person"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ]
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        // beta-feature should fallback to decide because property type is unknown,
        // but doesn't because only_evaluate_locally is true
        Assert.Null(
            await client.GetFeatureFlagAsync(
                featureKey: "beta-feature",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions { OnlyEvaluateLocally = true })
        );
        Assert.False(
            await client.IsFeatureEnabledAsync(
                featureKey: "beta-feature",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions { OnlyEvaluateLocally = true })
        );

        // beta-feature2 should fallback to decide because region property not given with call
        // but doesn't because only_evaluate_locally is true
        Assert.False(
            await client.GetFeatureFlagAsync(
                featureKey: "beta-feature2",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions { OnlyEvaluateLocally = true })
        );
        Assert.False(
            await client.IsFeatureEnabledAsync(
                featureKey: "beta-feature2",
                distinctId: "some-distinct-id",
                options: new FeatureFlagOptions { OnlyEvaluateLocally = true })
        );
    }

    [Fact] // Ported from PostHog/posthog-python test_get_feature_flag
    public async Task DoesNotCallDecideWhenCanBeEvaluatedLocally()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            { 
              "flags": [
                {
                    "id": 1,
                    "name": "Beta Feature",
                    "key": "beta-feature",
                    "active": true,
                    "rollout_percentage": 100,
                    "filters": {
                        "groups": [
                            {
                                "properties": [],
                                "rollout_percentage": 100
                            }
                        ],
                        "multivariate": {
                            "variants": [
                                {"key": "variant-1", "rollout_percentage": 50},
                                {"key": "variant-2", "rollout_percentage": 50}
                            ]
                        }
                    }
                }
              ]
            } 
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("beta-feature", distinctId: "some-distinct-Id");

        Assert.Equal(new FeatureFlag { Key = "beta-feature", IsEnabled = true, VariantKey = "variant-1" }, result);
    }

    [Fact] // Ported from PostHog/posthog-python test_feature_flag_never_returns_undefined_during_regular_evaluation
    public async Task NeverReturnsNullDuringRegularEvaluation()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var requestHandler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {}}
            """
        );
        var secondRequestHandler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {}}
            """
        );
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            { 
                "flags": [
                {
                    "id": 1,
                    "name": "Beta Feature",
                    "key": "beta-feature",
                    "active": true,
                    "filters": {
                        "groups": [
                            {
                                "properties": [],
                                "rollout_percentage": 0
                            }
                        ]
                    }
                }]
            } 
            """
        );
        var client = container.Activate<PostHogClient>();

        // beta-feature resolves to False, so no matter the default, stays False
        var disabledLocalFlag = await client.GetFeatureFlagAsync("beta-feature", "some-distinct-id");
        Assert.NotNull(disabledLocalFlag);
        Assert.False(disabledLocalFlag.IsEnabled);
        Assert.False(await client.IsFeatureEnabledAsync("beta-feature", "some-distinct-id"));
        Assert.Empty(requestHandler.ReceivedRequests);

        var missingRemoteFlag = await client.GetFeatureFlagAsync("beta-feature2", "some-distinct-id");
        Assert.NotNull(missingRemoteFlag);
        Assert.False(missingRemoteFlag.IsEnabled);
        Assert.False(await client.IsFeatureEnabledAsync("beta-feature2", "some-distinct-id"));
        Assert.Single(requestHandler.ReceivedRequests);
        Assert.Single(secondRequestHandler.ReceivedRequests);
    }

    [Fact] // Ported from PostHog/posthog-python test_feature_flag_return_none_when_decide_errors_out
    public async Task ReturnsDisabledFlagWhenRemoteEvaluationFails()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var firstRequestHandler =
            container.FakeHttpMessageHandler.AddFlagsResponseException(new UnauthorizedAccessException());
        var secondRequestHandler =
            container.FakeHttpMessageHandler.AddFlagsResponseException(new UnauthorizedAccessException());
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse("""{"flags":[]}""");
        var client = container.Activate<PostHogClient>();

        var disabledFlag = await client.GetFeatureFlagAsync("beta-feature2", "some-distinct-id");
        Assert.NotNull(disabledFlag);
        Assert.Equal("beta-feature2", disabledFlag.Key);
        Assert.False(disabledFlag.IsEnabled);
        Assert.False(await client.IsFeatureEnabledAsync("beta-feature2", "some-distinct-id"));
        Assert.Single(firstRequestHandler.ReceivedRequests);
        Assert.Single(secondRequestHandler.ReceivedRequests);
    }

    [Fact] // Ported from PostHog/posthog-python test_experience_continuity_flag_not_evaluated_locally
    public async Task ExperienceContinuityFlagNotEvaluatedLocally()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"beta-feature": "decide-fallback-value"}}
            """
        );
        var requestHandler = container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
                "flags": [
                    {
                        "id": 1,
                        "name": "Beta Feature",
                        "key": "beta-feature",
                        "active": true,
                        "rollout_percentage": 100,
                        "filters": {
                            "groups": [
                                {
                                    "properties": [],
                                    "rollout_percentage": 100
                                }
                            ]
                        },
                        "ensure_experience_continuity": true
                    }
                ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        // decide called always because experience_continuity is set
        Assert.Equal("decide-fallback-value", await client.GetFeatureFlagAsync("beta-feature", "distinct_id"));
        Assert.Single(requestHandler.ReceivedRequests);
    }

    [Fact] // Ported from PostHog/posthog-python test_feature_flags_local_evaluation_None_values
    public async Task LocalEvaluationWithNullValues()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "variant":"None",
                              "properties":[
                                 {
                                    "key":"latestBuildVersion",
                                    "type":"person",
                                    "value":".+",
                                    "operator":"regex"
                                 },
                                 {
                                    "key":"latestBuildVersionMajor",
                                    "type":"person",
                                    "value":"23",
                                    "operator":"gt"
                                 },
                                 {
                                    "key":"latestBuildVersionMinor",
                                    "type":"person",
                                    "value":"31",
                                    "operator":"gt"
                                 },
                                 {
                                    "key":"latestBuildVersionPatch",
                                    "type":"person",
                                    "value":"0",
                                    "operator":"gt"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ]
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var flag = await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new()
                {
                    ["latestBuildVersion"] = null,
                    ["latestBuildVersionMajor"] = null,
                    ["latestBuildVersionMinor"] = null,
                    ["latestBuildVersionPatch"] = null
                }
            });

        Assert.False(flag);

        var anotherFlag = await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new()
                {
                    ["latestBuildVersion"] = "24.32.1",
                    ["latestBuildVersionMajor"] = "24",
                    ["latestBuildVersionMinor"] = "32",
                    ["latestBuildVersionPatch"] = "1"
                }
            });
        Assert.True(anotherFlag);
    }

    [Fact] // Ported from PostHog/posthog-python test_feature_flags_local_evaluation_for_cohorts
    public async Task LocalEvaluationForCohorts()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":2,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"region",
                                    "operator":"exact",
                                    "value":[
                                       "USA"
                                    ],
                                    "type":"person"
                                 },
                                 {
                                    "key":"id",
                                    "value":98,
                                    "operator":null,
                                    "type":"cohort"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ]
                     }
                  }
               ],
               "cohorts":{
                  "98":{
                     "type":"OR",
                     "values":[
                        {
                           "key":"id",
                           "value":1,
                           "type":"cohort"
                        },
                        {
                           "key":"nation",
                           "operator":"exact",
                           "value":[
                              "UK"
                           ],
                           "type":"person"
                        }
                     ]
                  },
                  "1":{
                     "type":"AND",
                     "values":[
                        {
                           "key":"other",
                           "operator":"exact",
                           "value":[
                              "thing"
                           ],
                           "type":"person"
                        }
                     ]
                  }
               }
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        Assert.False(await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new() { ["region"] = "UK" }
            })
        );
        // even though 'other' property is not present, the cohort should still match since it's an OR condition
        Assert.True(await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new()
                {
                    ["region"] = "USA",
                    ["nation"] = "UK"
                }
            })
        );
        Assert.True(await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new()
                {
                    ["region"] = "USA",
                    ["other"] = "thing"
                }
            })
        );
    }

    [Fact] // Ported from PostHog/posthog-python test_feature_flags_local_evaluation_for_negated_cohorts
    public async Task LocalEvaluationForNegatedCohorts()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":2,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"region",
                                    "operator":"exact",
                                    "value":[
                                       "USA"
                                    ],
                                    "type":"person"
                                 },
                                 {
                                    "key":"id",
                                    "value":98,
                                    "operator":null,
                                    "type":"cohort"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ]
                     }
                  }
               ],
               "cohorts":{
                  "98":{
                     "type":"OR",
                     "values":[
                        {
                           "key":"id",
                           "value":1,
                           "type":"cohort"
                        },
                        {
                           "key":"nation",
                           "operator":"exact",
                           "value":[
                              "UK"
                           ],
                           "type":"person"
                        }
                     ]
                  },
                  "1":{
                     "type":"AND",
                     "values":[
                        {
                           "key":"other",
                           "operator":"exact",
                           "value":[
                              "thing"
                           ],
                           "type":"person",
                           "negation":true
                        }
                     ]
                  }
               }
            }
            """
        );
        var decideHandler = container.FakeHttpMessageHandler.AddFlagsResponse("{}");
        var client = container.Activate<PostHogClient>();

        Assert.False(await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new() { ["region"] = "UK" }
            })
        );
        Assert.Empty(decideHandler.ReceivedRequests);

        // even though 'other' property is not present, the cohort should still match since it's an OR condition
        Assert.True(await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new()
                {
                    ["region"] = "USA",
                    ["nation"] = "UK"
                }
            })
        );
        Assert.Empty(decideHandler.ReceivedRequests);

        // Since 'other' is negated, we return False. Since 'nation' is not present, we can't tell whether the
        // flag should be true or false, so go to decide
        Assert.False(await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new()
                {
                    ["region"] = "USA",
                    ["other"] = "thing"
                }
            })
        );
        Assert.Single(decideHandler.ReceivedRequests);

        Assert.True(await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "some-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new()
                {
                    ["region"] = "USA",
                    ["other"] = "thing2"
                }
            })
        );
    }

    [Fact] // Ported from PostHog/posthog-python test_get_feature_flag
    public async Task ReturnsFlag()
    {
        var container = new TestContainer("fake-personal-api-key");
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "rollout_percentage":100,
                     "filters":{
                        "groups":[
                           {
                              "properties":[],
                              "rollout_percentage":100
                           }
                        ],
                        "multivariate":{
                           "variants":[
                              {
                                 "key":"variant-1",
                                 "rollout_percentage":50
                              },
                              {
                                 "key":"variant-2",
                                 "rollout_percentage":50
                              }
                           ]
                        }
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        Assert.Equal("variant-1", await client.GetFeatureFlagAsync("beta-feature", "distinct_id"));
    }

    [Fact] // Ported from PostHog/posthog-python test_get_feature_flag_with_variant_overrides
    public async Task GetsFlagWithVariantOverrides()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "rollout_percentage":100,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"email",
                                    "type":"person",
                                    "value":"test@posthog.com",
                                    "operator":"exact"
                                 }
                              ],
                              "rollout_percentage":100,
                              "variant":"second-variant"
                           },
                           {
                              "rollout_percentage":50,
                              "variant":"first-variant"
                           }
                        ],
                        "multivariate":{
                           "variants":[
                              {
                                 "key":"first-variant",
                                 "name":"First Variant",
                                 "rollout_percentage":50
                              },
                              {
                                 "key":"second-variant",
                                 "name":"Second Variant",
                                 "rollout_percentage":25
                              },
                              {
                                 "key":"third-variant",
                                 "name":"Third Variant",
                                 "rollout_percentage":25
                              }
                           ]
                        }
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();
        Assert.Equal(
            "second-variant",
            await client.GetFeatureFlagAsync(
                featureKey: "beta-feature",
                distinctId: "test_id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["email"] = "test@posthog.com" }
                }));
        Assert.Equal(
            "first-variant",
            await client.GetFeatureFlagAsync("beta-feature", "example_id"));
    }

    [Fact] // Ported from PostHog/posthog-python test_flag_with_clashing_variant_overrides
    public async Task GetsFlagWithClashingVariantOverrides()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "rollout_percentage":100,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"email",
                                    "type":"person",
                                    "value":"test@posthog.com",
                                    "operator":"exact"
                                 }
                              ],
                              "rollout_percentage":100,
                              "variant":"second-variant"
                           },
                           {
                              "properties":[
                                 {
                                    "key":"email",
                                    "type":"person",
                                    "value":"test@posthog.com",
                                    "operator":"exact"
                                 }
                              ],
                              "rollout_percentage":100,
                              "variant":"first-variant"
                           },
                           {
                              "rollout_percentage":50,
                              "variant":"first-variant"
                           }
                        ],
                        "multivariate":{
                           "variants":[
                              {
                                 "key":"first-variant",
                                 "name":"First Variant",
                                 "rollout_percentage":50
                              },
                              {
                                 "key":"second-variant",
                                 "name":"Second Variant",
                                 "rollout_percentage":25
                              },
                              {
                                 "key":"third-variant",
                                 "name":"Third Variant",
                                 "rollout_percentage":25
                              }
                           ]
                        }
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();
        // Because second-variant is first in the group, it takes precedence
        Assert.Equal(
            "second-variant",
            await client.GetFeatureFlagAsync(
                featureKey: "beta-feature",
                distinctId: "test_id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["email"] = "test@posthog.com" }
                }));
        Assert.Equal(
            "second-variant",
            await client.GetFeatureFlagAsync(
                featureKey: "beta-feature",
                distinctId: "example_id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["email"] = "test@posthog.com" }
                }));
    }

    [Fact] // Ported from PostHog/posthog-python test_flag_with_invalid_variant_overrides
    public async Task GetsFlagWithInvalidVariantOverrides()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "rollout_percentage":100,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"email",
                                    "type":"person",
                                    "value":"test@posthog.com",
                                    "operator":"exact"
                                 }
                              ],
                              "rollout_percentage":100,
                              "variant":"second???"
                           },
                           {
                              "rollout_percentage":50,
                              "variant":"first??"
                           }
                        ],
                        "multivariate":{
                           "variants":[
                              {
                                 "key":"first-variant",
                                 "name":"First Variant",
                                 "rollout_percentage":50
                              },
                              {
                                 "key":"second-variant",
                                 "name":"Second Variant",
                                 "rollout_percentage":25
                              },
                              {
                                 "key":"third-variant",
                                 "name":"Third Variant",
                                 "rollout_percentage":25
                              }
                           ]
                        }
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();
        Assert.Equal(
            "third-variant",
            await client.GetFeatureFlagAsync(
                featureKey: "beta-feature",
                distinctId: "test_id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["email"] = "test@posthog.com" }
                }));
        Assert.Equal(
            "second-variant",
            await client.GetFeatureFlagAsync(featureKey: "beta-feature", distinctId: "example_id"));
    }

    [Fact]
    public async Task TestFlagEvaluatesInOrderOfConditions()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "rollout_percentage":100,
                     "filters":{
                        "groups":[
                           {
                              "rollout_percentage":100
                           },
                           {
                              "properties":[
                                 {
                                    "key":"email",
                                    "type":"person",
                                    "value":"test@posthog.com",
                                    "operator":"exact"
                                 }
                              ],
                              "rollout_percentage":100,
                              "variant":"second-variant"
                           }
                        ],
                        "multivariate":{
                           "variants":[
                              {
                                 "key":"first-variant",
                                 "name":"First Variant",
                                 "rollout_percentage":100
                              },
                              {
                                 "key":"second-variant",
                                 "name":"Second Variant",
                                 "rollout_percentage":0
                              }
                           ]
                        }
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();
        Assert.Equal(
            "first-variant",
            await client.GetFeatureFlagAsync(
                featureKey: "beta-feature",
                distinctId: "test_id",
                options: new FeatureFlagOptions
                {
                    PersonProperties = new() { ["email"] = "test@posthog.com" }
                }));
    }

    [Fact] // Ported from PostHog/posthog-python test_boolean_feature_flag_payloads_local
    public async Task BooleanFeatureFlagPayloadsLocal()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"person-flag",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"region",
                                    "operator":"exact",
                                    "value":[
                                       "USA"
                                    ],
                                    "type":"person"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ],
                        "payloads":{
                           "true":"300"
                        }
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("person-flag", "distinct_id", new FeatureFlagOptions
        {
            PersonProperties = new() { ["region"] = "USA" }
        });
        JsonAssert.Equal(300, result?.Payload);
    }

    [Fact] // Ported from PostHog/posthog-python test_boolean_feature_flag_payload_decide
    public async Task BooleanFeatureFlagPayloadsFromDecide()
    {
        var container = new TestContainer();
        var handler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"person-flag": true}, "featureFlagPayloads": {"person-flag": "300"}}
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("person-flag", "distinct_id", new FeatureFlagOptions
        {
            PersonProperties = new() { ["region"] = "USA" }
        });
        JsonAssert.Equal(300, result?.Payload);
        using var document = JsonDocument.Parse(handler.GetReceivedRequestBody(indented: false));
        var personProperties = document.RootElement.GetProperty("person_properties");
        Assert.Equal("USA", personProperties.GetProperty("region").GetString());
        Assert.False(personProperties.TryGetProperty("distinct_id", out _));
    }

    [Fact] // Ported from PostHog/posthog-python test_multivariate_feature_flag_payloads
    public async Task MultivariateFeatureFlagPayloads()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Beta Feature",
                     "key":"beta-feature",
                     "active":true,
                     "rollout_percentage":100,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"email",
                                    "type":"person",
                                    "value":"test@posthog.com",
                                    "operator":"exact"
                                 }
                              ],
                              "rollout_percentage":100,
                              "variant":"second???"
                           },
                           {
                              "rollout_percentage":50,
                              "variant":"first??"
                           }
                        ],
                        "multivariate":{
                           "variants":[
                              {
                                 "key":"first-variant",
                                 "name":"First Variant",
                                 "rollout_percentage":50
                              },
                              {
                                 "key":"second-variant",
                                 "name":"Second Variant",
                                 "rollout_percentage":25
                              },
                              {
                                 "key":"third-variant",
                                 "name":"Third Variant",
                                 "rollout_percentage":25
                              }
                           ]
                        },
                        "payloads":{
                           "first-variant":"some-payload",
                           "third-variant":"{\"a\":\"json\"}"
                        }
                     }
                  }
               ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync(
            featureKey: "beta-feature",
            distinctId: "test_id",
            new FeatureFlagOptions
            {
                PersonProperties = new() { ["email"] = "test@posthog.com" }
            });
        JsonAssert.Equal("""{"a":"json"}""", result?.Payload);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallsDecideWithFlagKeyToEvaluate(bool disableGeoIp)
    {
        var container = new TestContainer();
        var handler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"beta-feature": "alakazam"}}
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync(
            "beta-feature",
            "some-distinct-id",
            new FeatureFlagOptions
            {
                DisableGeoIp = disableGeoIp,
                FlagKeysToEvaluate = ["beta-feature"]
            });

        Assert.NotNull(result);
        Assert.Equal(new FeatureFlag { Key = "beta-feature", VariantKey = "alakazam" }, result);
        using var document = JsonDocument.Parse(handler.GetReceivedRequestBody(indented: false));
        var root = document.RootElement;
        Assert.Equal("fake-project-token", root.GetProperty("api_key").GetString());
        Assert.Equal("some-distinct-id", root.GetProperty("distinct_id").GetString());
        Assert.Empty(root.GetProperty("groups").EnumerateObject());
        Assert.False(root.TryGetProperty("person_properties", out _));
        Assert.Empty(root.GetProperty("group_properties").EnumerateObject());
        Assert.Equal(disableGeoIp, root.GetProperty("geoip_disable").GetBoolean());
        var flagKey = Assert.Single(root.GetProperty("flag_keys_to_evaluate").EnumerateArray());
        Assert.Equal("beta-feature", flagKey.GetString());
    }

    [Fact]
    public async Task PreservesExplicitPersonPropertiesDistinctId()
    {
        var container = new TestContainer();
        var handler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"beta-feature": true}}
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync(
            "beta-feature",
            "top-level-distinct-id",
            new FeatureFlagOptions
            {
                PersonProperties = new()
                {
                    ["distinct_id"] = "person-property-distinct-id",
                    ["email"] = "test@posthog.com"
                }
            });

        Assert.True(result);
        using var document = JsonDocument.Parse(handler.GetReceivedRequestBody(indented: false));
        var root = document.RootElement;
        Assert.Equal("top-level-distinct-id", root.GetProperty("distinct_id").GetString());
        var personProperties = root.GetProperty("person_properties");
        Assert.Equal("person-property-distinct-id", personProperties.GetProperty("distinct_id").GetString());
        Assert.Equal("test@posthog.com", personProperties.GetProperty("email").GetString());
    }

    [Fact]
    public async Task ReturnsFalseWhenFlagDoesNotExist()
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddFlagsResponse("""{"featureFlags": {}}""");
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("unknown-flag-key", "distinctId");

        Assert.NotNull(result);
        Assert.Equal("unknown-flag-key", result.Key);
        Assert.False(result.IsEnabled);
    }

    [Fact]
    public async Task ReturnsStringFlag()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"flag-key": "premium-experience"}}
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("flag-key", "distinct-id");

        Assert.NotNull(result);
        Assert.Equal("premium-experience", result.VariantKey);
    }

    [Fact]
    public async Task CapturesFeatureFlagCalledEvent()
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddRepeatedFlagsResponse(
            count: 2,
            responseBody: """{"featureFlags": {"flag-key": true}}""");
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("flag-key", "a-distinct-id");
        // This call should not call capture because same key, distinct-id, and result.
        await client.GetFeatureFlagAsync("flag-key", "a-distinct-id");

        Assert.NotNull(result);
        Assert.True(result.IsEnabled);
        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                       {
                         "api_key": "fake-project-token",
                         "historical_migration": false,
                         "batch": [
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "a-distinct-id",
                             "properties": {
                               "$feature_flag": "flag-key",
                               "$feature_flag_response": true,
                               "locally_evaluated": false,
                               "$feature/flag-key": true,
                               "distinct_id": "a-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:23\u002B00:00"
                           }
                         ]
                       }
                       """, received);
    }

    [Fact]
    public async Task CapturesFeatureFlagCalledEventWithGroupInformation()
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddRepeatedFlagsResponse(
            count: 2,
            responseBody: """{"featureFlags": {"flag-key": true}}""");
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("flag-key", "a-distinct-id", options: new FeatureFlagOptions
        {
            Groups = [
                new Group { GroupType = "company", GroupKey = "id:5" },
                new Group { GroupType = "department", GroupKey = "id:3" }
            ]
        });

        Assert.NotNull(result);
        Assert.True(result.IsEnabled);
        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                       {
                         "api_key": "fake-project-token",
                         "historical_migration": false,
                         "batch": [
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "a-distinct-id",
                             "properties": {
                               "$feature_flag": "flag-key",
                               "$feature_flag_response": true,
                               "locally_evaluated": false,
                               "$feature/flag-key": true,
                               "distinct_id": "a-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$groups": {
                                 "company": "id:5",
                                 "department": "id:3"
                               },
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:23\u002B00:00"
                           }
                         ]
                       }
                       """, received);
    }


    [Fact]
    public async Task CapturesFeatureFlagCalledEventAgainIfCacheLimitExceededAndIsCompacted()
    {
        var container = new TestContainer(sp =>
        {
            sp.Configure<PostHogOptions>(options =>
            {
                options.ProjectToken = "fake-project-token";
                options.FeatureFlagSentCacheSizeLimit = 2;
                options.FeatureFlagSentCacheCompactionPercentage = .5; // 50%, or 1 item.
            });
        });
        var timeProvider = container.FakeTimeProvider;
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddRepeatedFlagsResponse(
            count: 6,
            responseBody: """{"featureFlags": {"flag-key": "flag-variant-1", "another-flag-key": "flag-variant-2"}}""");
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        // This is captured and the cache entry will be compacted when the size limit exceeded.
        await client.GetFeatureFlagAsync("flag-key", "a-distinct-id"); // Captured
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await client.GetFeatureFlagAsync("flag-key", "another-distinct-id"); // Captured
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await client.GetFeatureFlagAsync("another-flag-key",
            "another-distinct-id"); // Captured, cache compaction will occur after this.
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await client.GetFeatureFlagAsync("another-flag-key", "another-distinct-id"); // Cache hit, not captured.
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await client.GetFeatureFlagAsync("flag-key", "a-distinct-id"); // Captured because cache limit exceeded.

        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                       {
                         "api_key": "fake-project-token",
                         "historical_migration": false,
                         "batch": [
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "a-distinct-id",
                             "properties": {
                               "$feature_flag": "flag-key",
                               "$feature_flag_response": "flag-variant-1",
                               "locally_evaluated": false,
                               "$feature/flag-key": "flag-variant-1",
                               "distinct_id": "a-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:23\u002B00:00"
                           },
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "another-distinct-id",
                             "properties": {
                               "$feature_flag": "flag-key",
                               "$feature_flag_response": "flag-variant-1",
                               "locally_evaluated": false,
                               "$feature/flag-key": "flag-variant-1",
                               "distinct_id": "another-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:24\u002B00:00"
                           },
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "another-distinct-id",
                             "properties": {
                               "$feature_flag": "another-flag-key",
                               "$feature_flag_response": "flag-variant-2",
                               "locally_evaluated": false,
                               "$feature/another-flag-key": "flag-variant-2",
                               "distinct_id": "another-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:25\u002B00:00"
                           },
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "a-distinct-id",
                             "properties": {
                               "$feature_flag": "flag-key",
                               "$feature_flag_response": "flag-variant-1",
                               "locally_evaluated": false,
                               "$feature/flag-key": "flag-variant-1",
                               "distinct_id": "a-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:27\u002B00:00"
                           }
                         ]
                       }
                       """, received);
    }

    [Fact]
    public async Task CapturesFeatureFlagCalledEventAgainIfCacheSlidingWindowExpirationOccurs()
    {
        var container = new TestContainer(sp => sp.AddSingleton<IOptions<PostHogOptions>>(new PostHogOptions
        {
            ProjectToken = "test-api-key",
            FeatureFlagSentCacheSizeLimit = 20,
            FeatureFlagSentCacheSlidingExpiration = TimeSpan.FromSeconds(3),
            EnableCompression = false // Disable for tests to avoid gzip handling in fake handler
        }));
        var timeProvider = container.FakeTimeProvider;
        var messageHandler = container.FakeHttpMessageHandler;
        messageHandler.AddRepeatedFlagsResponse(
            count: 6,
            """{"featureFlags": {"flag-key": "flag-variant-1", "another-flag-key": "flag-variant-2" } }""");
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        await client.GetFeatureFlagAsync("flag-key", "a-distinct-id"); // Captured.
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await client.GetFeatureFlagAsync("flag-key", "another-distinct-id"); // Captured
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await client.GetFeatureFlagAsync("another-flag-key", "another-distinct-id"); // Captured
        timeProvider.Advance(TimeSpan.FromSeconds(1)); // Sliding time window expires for first entry.
        await client.GetFeatureFlagAsync("another-flag-key", "another-distinct-id"); // Cache hit, not captured.
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await client.GetFeatureFlagAsync("flag-key", "a-distinct-id"); // Captured.

        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        JsonAssert.EqualIgnoringUuids($$"""
                       {
                         "api_key": "test-api-key",
                         "historical_migration": false,
                         "batch": [
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "a-distinct-id",
                             "properties": {
                               "$feature_flag": "flag-key",
                               "$feature_flag_response": "flag-variant-1",
                               "locally_evaluated": false,
                               "$feature/flag-key": "flag-variant-1",
                               "distinct_id": "a-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:23\u002B00:00"
                           },
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "another-distinct-id",
                             "properties": {
                               "$feature_flag": "flag-key",
                               "$feature_flag_response": "flag-variant-1",
                               "locally_evaluated": false,
                               "$feature/flag-key": "flag-variant-1",
                               "distinct_id": "another-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:24\u002B00:00"
                           },
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "another-distinct-id",
                             "properties": {
                               "$feature_flag": "another-flag-key",
                               "$feature_flag_response": "flag-variant-2",
                               "locally_evaluated": false,
                               "$feature/another-flag-key": "flag-variant-2",
                               "distinct_id": "another-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:25\u002B00:00"
                           },
                           {
                             "uuid": "00000000-0000-0000-0000-000000000000",
                             "event": "$feature_flag_called",
                             "distinct_id": "a-distinct-id",
                             "properties": {
                               "$feature_flag": "flag-key",
                               "$feature_flag_response": "flag-variant-1",
                               "locally_evaluated": false,
                               "$feature/flag-key": "flag-variant-1",
                               "distinct_id": "a-distinct-id",
                               "$lib": "posthog-dotnet",
                               "$lib_version": "{{client.Version}}",
                               "$geoip_disable": true,
                               "$is_server": true
                             },
                             "timestamp": "2024-01-21T19:08:27\u002B00:00"
                           }
                         ]
                       }
                       """, received);
    }

    [Fact]
    public async Task DoesNotCaptureFeatureFlagCalledEventWhenSendFeatureFlagsFalse()
    {
        var container = new TestContainer();
        var messageHandler = container.FakeHttpMessageHandler;
        var flagsHandler = messageHandler.AddFlagsResponse("""{"featureFlags":{"flag-key":"feature-value-0"}}""");
        var captureRequestHandler = messageHandler.AddBatchResponse();
        var posthog = container.Activate<PostHogClient>();

        var flag = await posthog.GetFeatureFlagAsync("flag-key", "a-distinct-id",
            new FeatureFlagOptions { SendFeatureFlagEvents = false });
        Assert.NotNull(flag);
        Assert.Equal("flag-key", flag.Key);
        Assert.Equal("feature-value-0", flag.VariantKey);
        Assert.True(flag.IsEnabled);
        Assert.Single(flagsHandler.ReceivedRequests);

        await posthog.FlushAsync();
        Assert.Empty(captureRequestHandler.ReceivedRequests);
    }
}

public class TheGetAllFeatureFlagsAsyncMethod
{
    [Fact]
    public async Task MissingDistinctIdReturnsEmptyAllFlagsWithWarningAndNoHttpCall()
    {
        var container = new TestContainer();
        var flagsHandler = container.FakeHttpMessageHandler.AddFlagsResponse("""{"featureFlags": {"flag-key": true}}""");
        var client = container.Activate<PostHogClient>();

        var flags = await client.GetAllFeatureFlagsAsync(null!, options: null, CancellationToken.None);

        Assert.Empty(flags);
        Assert.Empty(flagsHandler.ReceivedRequests);
        var warning = Assert.Single(
            container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning),
            e => (e.Message ?? string.Empty).Contains("distinctId is required", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.LogLevel);
    }

    [Fact] // Ported from PostHog/posthog-python test_get_all_flags_with_fallback
    public async Task RetrievesAllFlagsWithFallback()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
                {
                   "featureFlags":{
                      "beta-feature":"variant-1",
                      "beta-feature2":"variant-2",
                      "disabled-feature":false
                   }
                }
                """
        );
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
                {
                  "flags":[
                     {
                        "id":1,
                        "name":"Beta Feature",
                        "key":"beta-feature",
                        "active":true,
                        "rollout_percentage":100,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[],
                                 "rollout_percentage":100
                              }
                           ]
                        }
                     },
                     {
                        "id":2,
                        "name":"Beta Feature",
                        "key":"disabled-feature",
                        "active":true,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[],
                                 "rollout_percentage":0
                              }
                           ]
                        }
                     },
                     {
                        "id":3,
                        "name":"Beta Feature",
                        "key":"beta-feature2",
                        "active":true,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[
                                    {
                                       "key":"country",
                                       "value":"US"
                                    }
                                 ],
                                 "rollout_percentage":0
                              }
                           ]
                        }
                     }
                  ]
                }
                """
        );
        var client = container.Activate<PostHogClient>();

        // We expect a fallback because no properties were supplied.
        var results = await client.GetAllFeatureFlagsAsync(distinctId: "some-distinct-id");

        // beta-feature value overridden by /decide
        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true, VariantKey = "variant-1" },
            ["beta-feature2"] = new() { Key = "beta-feature2", IsEnabled = true, VariantKey = "variant-2" },
            ["disabled-feature"] = new() { Key = "disabled-feature", IsEnabled = false }
        }, results);
    }

    [Fact] // Ported from PostHog/posthog-python test_get_all_flags_and_payloads_with_fallback
    public async Task RetrievesAllFlagsAndPayloadsWithFallback()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var captureRequestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var decideRequestHandler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """
                {
                   "featureFlags":{
                      "beta-feature":"variant-1",
                      "beta-feature2":"variant-2",
                      "disabled-feature":false
                   },
                   "featureFlagPayloads": {"beta-feature": "100", "beta-feature2": "300"}
                }
                """
        );
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
                {
                   "flags":[
                      {
                         "id":1,
                         "name":"Beta Feature",
                         "key":"beta-feature",
                         "active":true,
                         "rollout_percentage":100,
                         "filters":{
                            "groups":[
                               {
                                  "properties":[
                                     
                                  ],
                                  "rollout_percentage":100
                               }
                            ],
                            "payloads":{
                               "true":"\"some-payload\""
                            }
                         }
                      },
                      {
                         "id":2,
                         "name":"Beta Feature",
                         "key":"disabled-feature",
                         "active":true,
                         "filters":{
                            "groups":[
                               {
                                  "properties":[
                                     
                                  ],
                                  "rollout_percentage":0
                               }
                            ],
                            "payloads":{
                               "true":"another-payload"
                            }
                         }
                      },
                      {
                         "id":3,
                         "name":"Beta Feature",
                         "key":"beta-feature2",
                         "active":true,
                         "filters":{
                            "groups":[
                               {
                                  "properties":[
                                     {
                                        "key":"country",
                                        "value":"US"
                                     }
                                  ],
                                  "rollout_percentage":0
                               }
                            ],
                            "payloads":{
                               "true":"payload-3"
                            }
                         }
                      }
                   ]
                }
                """
        );
        var client = container.Activate<PostHogClient>();

        // We expect a fallback because no properties were supplied.
        var results = await client.GetAllFeatureFlagsAsync(distinctId: "some-distinct-id");

        // beta-feature value overridden by /decide
        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true, VariantKey = "variant-1", Payload = JsonDocument.Parse("100") },
            ["beta-feature2"] = new() { Key = "beta-feature2", IsEnabled = true, VariantKey = "variant-2", Payload = JsonDocument.Parse("300") },
            ["disabled-feature"] = new() { Key = "disabled-feature", IsEnabled = false }
        }, results);
        Assert.Single(decideRequestHandler.ReceivedRequests);
        Assert.Empty(captureRequestHandler.ReceivedRequests);
    }

    [Fact] // Ported from PostHog/posthog-python test_get_all_flags_with_fallback_empty_local_flags
    public async Task RetrievesAllFlagsWithFallbackAndEmptyLocalFlags()
    {
        var container = new TestContainer(personalApiKey: "fake-person");
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {"featureFlags": {"beta-feature": "variant-1", "beta-feature2": "variant-2"}}
            """
        );
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {"flags": []}
            """
        );
        var client = container.Activate<PostHogClient>();

        // Beta feature overridden by /decide
        var result = await client.GetAllFeatureFlagsAsync("some-distinct-id");

        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true, VariantKey = "variant-1" },
            ["beta-feature2"] = new() { Key = "beta-feature2", IsEnabled = true, VariantKey = "variant-2" }
        }, result);
    }

    [Fact] // Ported from PostHog/posthog-python test_get_all_flags_and_payloads_with_fallback_empty_local_flags
    public async Task RetrievesAllFlagsAndPayloadsWithFallbackAndEmptyLocalFlags()
    {
        var container = new TestContainer(personalApiKey: "fake-person");
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "featureFlags": {"beta-feature": "variant-1", "beta-feature2": "variant-2"},
                "featureFlagPayloads": {"beta-feature": "100", "beta-feature2": "300"}
            }
            """
        );
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {"flags": []}
            """
        );
        var client = container.Activate<PostHogClient>();

        // Beta feature overridden by /decide
        var result = await client.GetAllFeatureFlagsAsync("some-distinct-id");

        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true, VariantKey = "variant-1", Payload = JsonDocument.Parse("100") },
            ["beta-feature2"] = new() { Key = "beta-feature2", IsEnabled = true, VariantKey = "variant-2", Payload = JsonDocument.Parse("300") }
        }, result);
    }

    [Fact] // Ported from PostHog/posthog-python test_get_all_flags_with_no_fallback
    public async Task RetrievesAllFlagsWithNoFallback()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
                {
                  "flags":[
                     {
                        "id":1,
                        "name":"Beta Feature",
                        "key":"beta-feature",
                        "active":true,
                        "rollout_percentage":100,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[],
                                 "rollout_percentage":100
                              }
                           ]
                        }
                     },
                     {
                        "id":2,
                        "name":"Beta Feature",
                        "key":"disabled-feature",
                        "active":true,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[],
                                 "rollout_percentage":0
                              }
                           ]
                        }
                     }
                  ]
                }
                """
        );
        var client = container.Activate<PostHogClient>();

        var results = await client.GetAllFeatureFlagsAsync("some-distinct-id");

        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true },
            ["disabled-feature"] = new() { Key = "disabled-feature", IsEnabled = false }
        }, results);
    }

    [Fact] // Ported from PostHog/posthog-python test_get_all_flags_and_payloads_with_no_fallback
    public async Task RetrievesAllFlagsAndPayloadsWithNoFallback()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
                {
                   "flags":[
                      {
                         "id":1,
                         "name":"Beta Feature",
                         "key":"beta-feature",
                         "active":true,
                         "rollout_percentage":100,
                         "filters":{
                            "groups":[
                               {
                                  "properties":[
                                     
                                  ],
                                  "rollout_percentage":100
                               }
                            ],
                            "payloads":{
                               "true":"\"new\""
                            }
                         }
                      },
                      {
                         "id":2,
                         "name":"Beta Feature",
                         "key":"disabled-feature",
                         "active":true,
                         "filters":{
                            "groups":[
                               {
                                  "properties":[
                                     
                                  ],
                                  "rollout_percentage":0
                               }
                            ],
                            "payloads":{
                               "true":"some-payload"
                            }
                         }
                      }
                   ]
                }
                """
        );
        var client = container.Activate<PostHogClient>();

        var results = await client.GetAllFeatureFlagsAsync("some-distinct-id");

        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true, Payload = JsonDocument.Parse("\"new\"") },
            ["disabled-feature"] = new() { Key = "disabled-feature", IsEnabled = false }
        }, results);
    }

    [Fact] // Ported from PostHog/posthog-python test_get_all_flags_with_fallback_but_only_local_evaluation_set
    public async Task RetrievesAllFlagsWithFallbackButOnlyLocalEvaluationSet()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var decideHandler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """
                {
                   "featureFlags":{
                      "beta-feature":"variant-1",
                      "beta-feature2":"variant-2"
                   }
                }
                """
        );
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
                {
                  "flags":[
                     {
                        "id":1,
                        "name":"Beta Feature",
                        "key":"beta-feature",
                        "active":true,
                        "rollout_percentage":100,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[],
                                 "rollout_percentage":100
                              }
                           ]
                        }
                     },
                     {
                        "id":2,
                        "name":"Beta Feature",
                        "key":"disabled-feature",
                        "active":true,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[],
                                 "rollout_percentage":0
                              }
                           ]
                        }
                     },
                     {
                        "id":3,
                        "name":"Beta Feature",
                        "key":"beta-feature2",
                        "active":true,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[
                                    {
                                       "key":"country",
                                       "value":"US"
                                    }
                                 ],
                                 "rollout_percentage":0
                              }
                           ]
                        }
                     }
                  ]
                }
                """
        );
        var client = container.Activate<PostHogClient>();

        // We expect a fallback because no properties were supplied.
        var results = await client.GetAllFeatureFlagsAsync(
            distinctId: "some-distinct-id",
            options: new AllFeatureFlagsOptions { OnlyEvaluateLocally = true });

        // beta-feature2 has no value
        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new FeatureFlag { Key = "beta-feature", IsEnabled = true },
            ["disabled-feature"] = new FeatureFlag { Key = "disabled-feature", IsEnabled = false }
        }, results);
        Assert.Empty(decideHandler.ReceivedRequests);
    }

    [Fact] // Ported from PostHog/posthog-python test_get_all_flags_and_payloads_with_fallback_but_only_local_evaluation_set
    public async Task RetrievesAllFlagsAndPayloadsWithFallbackButOnlyLocalEvaluationSet()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        var decideHandler = container.FakeHttpMessageHandler.AddFlagsResponse(
            """
                {
                    "featureFlags": {"beta-feature": "variant-1", "beta-feature2": "variant-2"},
                    "featureFlagPayloads": {"beta-feature": "100", "beta-feature2": "300"}
                }
                """
        );
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
                {
                  "flags":[
                     {
                        "id":1,
                        "name":"Beta Feature",
                        "key":"beta-feature",
                        "active":true,
                        "rollout_percentage":100,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[],
                                 "rollout_percentage":100
                              }
                           ],
                           "payloads": {
                                "true": "\"some-payload\""
                           }
                        }
                     },
                     {
                        "id":2,
                        "name":"Beta Feature",
                        "key":"disabled-feature",
                        "active":true,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[],
                                 "rollout_percentage":0
                              }
                           ],
                           "payloads": {
                                "true": "\"another-payload\""
                           }
                        }
                     },
                     {
                        "id":3,
                        "name":"Beta Feature",
                        "key":"beta-feature2",
                        "active":true,
                        "filters":{
                           "groups":[
                              {
                                 "properties":[
                                    {
                                       "key":"country",
                                       "value":"US"
                                    }
                                 ],
                                 "rollout_percentage":0
                              }
                           ],
                           "payloads": {
                                "true": "\"payload-3\""
                           }
                        }
                     }
                  ]
                }
                """
        );
        var client = container.Activate<PostHogClient>();

        // We expect a fallback because no properties were supplied.
        var results = await client.GetAllFeatureFlagsAsync(
            distinctId: "some-distinct-id",
            options: new AllFeatureFlagsOptions { OnlyEvaluateLocally = true });

        // beta-feature2 has no value
        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true, Payload = JsonDocument.Parse("\"some-payload\"") },
            ["disabled-feature"] = new() { Key = "disabled-feature", IsEnabled = false }
        }, results);
        Assert.Empty(decideHandler.ReceivedRequests);
    }

    [Fact] // Ported from PostHog/posthog-python test_compute_inactive_flags_locally
    public async Task ComputesInactiveFlagsLocally()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
                {
                   "flags":[
                      {
                         "id":1,
                         "name":"Beta Feature",
                         "key":"beta-feature",
                         "active":true,
                         "rollout_percentage":100,
                         "filters":{
                            "groups":[
                               {
                                  "properties":[
                                     
                                  ],
                                  "rollout_percentage":100
                               }
                            ]
                         }
                      },
                      {
                         "id":2,
                         "name":"Beta Feature",
                         "key":"disabled-feature",
                         "active":true,
                         "filters":{
                            "groups":[
                               {
                                  "properties":[
                                     
                                  ],
                                  "rollout_percentage":0
                               }
                            ]
                         }
                      }
                   ]
                }
                """
        );
        var client = container.Activate<PostHogClient>();

        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true },
            ["disabled-feature"] = new() { Key = "disabled-feature", IsEnabled = false }
        }, await client.GetAllFeatureFlagsAsync("some-distinct-id"));

        // Now, after a poll interval, flag 1 is inactive, and flag 2 rollout is set to 100%.
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
                {
                   "flags":[
                      {
                         "id":1,
                         "name":"Beta Feature",
                         "key":"beta-feature",
                         "active":false,
                         "rollout_percentage":100,
                         "filters":{
                            "groups":[
                               {
                                  "properties":[
                                     
                                  ],
                                  "rollout_percentage":100
                               }
                            ]
                         }
                      },
                      {
                         "id":2,
                         "name":"Beta Feature",
                         "key":"disabled-feature",
                         "active":true,
                         "filters":{
                            "groups":[
                               {
                                  "properties":[
                                     
                                  ],
                                  "rollout_percentage":100
                               }
                            ]
                         }
                      }
                   ]
                }
                """
        );
        container.FakeTimeProvider.Advance(TimeSpan.FromMinutes(1));
        var updatedFlags = await WaitForLocalFlagsAsync(client, "some-distinct-id",
            flags => flags.TryGetValue("beta-feature", out var beta) && !beta.IsEnabled
                && flags.TryGetValue("disabled-feature", out var enabled) && enabled.IsEnabled);

        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = false },
            ["disabled-feature"] = new() { Key = "disabled-feature", IsEnabled = true }
        }, updatedFlags);
    }

    [Fact]
    public async Task UpdatesFeatureFlagsOnTimer()
    {
        var container = new TestContainer(services =>
        {
            services.Configure<PostHogOptions>(options =>
            {
                options.ProjectToken = "fake-project-token";
                options.SecretKey = "fake-personal-api-key";
                options.FeatureFlagPollInterval = TimeSpan.FromSeconds(30);
            });
        });
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
                "flags": [
                    {
                        "id": 123,
                        "team_id": 456,
                        "name": "Flag Name",
                        "key": "flag-key",
                        "filters": null
                    }
                ]
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetAllFeatureFlagsAsync("distinct_id");

        Assert.NotNull(result);
        var flag = Assert.Single(result.Values);
        Assert.Equal("flag-key", flag.Key);

        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
                "flags": [
                    {
                        "id": 123,
                        "team_id": 456,
                        "name": "Flag Name",
                        "key": "flag-key-2",
                        "filters": null
                    }
                ]
            }
            """
        );
        container.FakeTimeProvider.Advance(TimeSpan.FromSeconds(31));
        var newResult = await WaitForLocalFlagsAsync(client, "distinct_id", flags => flags.ContainsKey("flag-key-2"));

        Assert.NotNull(newResult);
        var newFlag = Assert.Single(newResult.Values);
        Assert.Equal("flag-key-2", newFlag.Key);
    }

    static async Task<IReadOnlyDictionary<string, FeatureFlag>> WaitForLocalFlagsAsync(
        PostHogClient client, string distinctId, Func<IReadOnlyDictionary<string, FeatureFlag>, bool> isUpdated)
    {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(5))
        {
            var flags = await client.GetAllFeatureFlagsAsync(distinctId,
                new AllFeatureFlagsOptions { OnlyEvaluateLocally = true });
            if (isUpdated(flags))
            {
                return flags;
            }
            await Task.Delay(1);
        }
        throw new TimeoutException("The timer did not publish updated local flags.");
    }

    [Fact]
    public async Task ReturnsEmptyDictionaryWhenPersonalApiKeyIncorrect()
    {
        var container = new TestContainer("fake-personal-api-key");
        container.FakeHttpMessageHandler.AddFlagsResponse(new FlagsApiResult
        {
            FeatureFlags = new Dictionary<string, StringOrValue<bool>>(),
            FeatureFlagPayloads = new Dictionary<string, string>(),
        });
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(
                    """
                    {
                        "type": "authentication_error",
                        "code": "authentication_failed",
                        "detail": "Incorrect authentication credentials.",
                        "attr": null
                    }
                    """
                )
            }
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetAllFeatureFlagsAsync("distinct_id");
        var logEvent = Assert.Single(container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Error));
        Assert.Empty(result);
        Assert.Equal("[FEATURE FLAGS] Unable to get feature flags and payloads", logEvent.Message);
        Assert.Equal("Incorrect authentication credentials.", logEvent.Exception?.Message);
    }

    [Fact]
    public async Task ReturnsEmptyDictionaryWhenProjectTokenIncorrect()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddResponse(
            new Uri("https://us.i.posthog.com/flags/?v=2"),
            HttpMethod.Post,
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(
                    """
                    {
                        "type": "authentication_error",
                        "code": "authentication_failed",
                        "detail": "Project API Key Incorrect.",
                        "attr": null
                    }
                    """
                )
            }
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetAllFeatureFlagsAsync("distinct_id");
        var logEvent = Assert.Single(container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Error));
        Assert.Empty(result);
        Assert.Equal("[FEATURE FLAGS] Unable to get feature flags and payloads", logEvent.Message);
        Assert.Equal("Project API Key Incorrect.", logEvent.Exception?.Message);
    }

    [Fact] // Ported from PostHog/posthog-python test_get_all_flags_with_fallback
    public async Task RetrievesOnlyTheFlagsToEvaluate()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        // This is for the flags to evaluate.
        container.FakeHttpMessageHandler.AddFlagsResponse(
            requestBody =>
                requestBody.TryGetValue("flag_keys_to_evaluate", out var value)
                && value is JsonElement jsonElement
                && jsonElement.Deserialize<string[]>() is ["beta-feature", "beta-feature-2"],
            """
                {
                   "featureFlags":{
                      "beta-feature":"variant-1",
                      "beta-feature-2":"variant-2"
                   }
                }
                """
        );
        // This is for all results.
        container.FakeHttpMessageHandler.AddFlagsResponse(
            requestBody => !requestBody.ContainsKey("flag_keys_to_evaluate"),
            """
            {
               "featureFlags":{
                  "beta-feature":"variant-1",
                  "beta-feature-2":"variant-2",
                  "beta-feature-3": true
               }
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var results = await client.GetAllFeatureFlagsAsync(
            distinctId: "some-distinct-id",
            options: new AllFeatureFlagsOptions
            {
                FlagKeysToEvaluate = ["beta-feature", "beta-feature-2"]
            });

        // beta-feature value overridden by /decide
        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true, VariantKey = "variant-1" },
            ["beta-feature-2"] = new() { Key = "beta-feature-2", IsEnabled = true, VariantKey = "variant-2" }
        }, results);

        var allResults = await client.GetAllFeatureFlagsAsync(
            distinctId: "some-distinct-id");
        Assert.Equal(new Dictionary<string, FeatureFlag>
        {
            ["beta-feature"] = new() { Key = "beta-feature", IsEnabled = true, VariantKey = "variant-1" },
            ["beta-feature-2"] = new() { Key = "beta-feature-2", IsEnabled = true, VariantKey = "variant-2" },
            ["beta-feature-3"] = new() { Key = "beta-feature-3", IsEnabled = true }
        }, allResults);
    }
}

public class TheQuotaLimitBehavior
{
    [Fact]
    public async Task ReturnsEmptyDictionaryWhenDecideEndpointQuotaExceeded()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
              "config": {
                "enable_collect_everything": true
              },
              "toolbarParams": {},
              "isAuthenticated": false,
              "supportedCompression": [
                "gzip",
                "gzip-js"
              ],
              "featureFlags": {},
              "featureFlagPayloads": {},
              "errorsComputingFlags": false,
              "quotaLimited": ["feature_flags"],
              "sessionRecording": false
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetAllFeatureFlagsAsync("distinct_id");

        Assert.Empty(result);
        var logEvent = Assert.Single(container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning));
        Assert.Equal("[FEATURE FLAGS] Quota exceeded, resetting feature flag data. Learn more about billing limits at https://posthog.com/docs/billing/limits-alerts", logEvent.Message);
    }

    [Fact]
    public async Task ReturnsEmptyDictionaryWhenLocalEvaluationQuotaExceeded()
    {
        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        // When local evaluation is quota limited, we do not want to fallback to /decide.
        var decideHandler = container.FakeHttpMessageHandler.AddFlagsResponseException(new InvalidOperationException());
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            new HttpResponseMessage(HttpStatusCode.PaymentRequired)
            {
                Content = new StringContent(
                    """
                    {
                        "type": "quota_limited",
                        "detail": "You have exceeded your feature flag request quota",
                        "code": "payment_required"
                    }
                    """
                )
            }
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetAllFeatureFlagsAsync("distinct_id");

        Assert.Empty(result);
        Assert.Empty(decideHandler.ReceivedRequests);
        var logEvent = Assert.Single(container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning));
        Assert.Equal("[FEATURE FLAGS] Quota exceeded, resetting feature flag data. Learn more about billing limits at https://posthog.com/docs/billing/limits-alerts", logEvent.Message);

    }

    [Fact]
    public async Task ReturnsFalseWhenSingleFlagLocalEvaluationRequestQuotaExceeded()
    {
        var container = new TestContainer("fake-personal-api-key");
        var decideHandler = container.FakeHttpMessageHandler.AddFlagsResponseException(new InvalidOperationException());
        container.FakeHttpMessageHandler.AddResponse(
            FakeHttpMessageHandlerExtensions.LocalEvaluationUrl,
            HttpMethod.Get,
            new HttpResponseMessage(HttpStatusCode.PaymentRequired)
            {
                Content = new StringContent(
                    """
                    {
                        "type": "quota_limited",
                        "detail": "You have exceeded your feature flag request quota",
                        "code": "payment_required"
                    }
                    """
                )
            }
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.IsFeatureEnabledAsync("flag-key", "distinct_id");

        Assert.False(result);
        Assert.Empty(decideHandler.ReceivedRequests);
        var logEvent = Assert.Single(container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning));
        Assert.Equal("[FEATURE FLAGS] Quota exceeded, resetting feature flag data. Learn more about billing limits at https://posthog.com/docs/billing/limits-alerts", logEvent.Message);
    }

    [Fact]
    public async Task ReturnsFalseWhenSingleFlagDecideRequestQuotaExceeded()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
              "config": {
                "enable_collect_everything": true
              },
              "toolbarParams": {},
              "isAuthenticated": false,
              "supportedCompression": [
                "gzip",
                "gzip-js"
              ],
              "featureFlags": {},
              "featureFlagPayloads": {},
              "errorsComputingFlags": false,
              "quotaLimited": ["feature_flags"],
              "sessionRecording": false
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.IsFeatureEnabledAsync("flag-key", "distinct_id");

        Assert.False(result);
        var logEvent = Assert.Single(container.FakeLoggerProvider.GetAllEvents(minimumLevel: LogLevel.Warning));
        Assert.Equal("[FEATURE FLAGS] Quota exceeded, resetting feature flag data. Learn more about billing limits at https://posthog.com/docs/billing/limits-alerts", logEvent.Message);
    }

    [Fact]
    public async Task FallsBackToAPIWhenFlagHasStaticCohortInMultiCondition()
    {
        // When a flag has multiple conditions and one contains a static cohort,
        // the SDK should fallback to API for the entire flag, not just skip that
        // condition and evaluate the next one locally.
        //
        // This prevents returning wrong variants when later conditions could match
        // locally but the user is actually in the static cohort.

        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Multi Condition Flag",
                     "key":"multi-condition-flag",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"id",
                                    "value":999,
                                    "type":"cohort"
                                 }
                              ],
                              "rollout_percentage":100,
                              "variant":"set-1"
                           },
                           {
                              "properties":[
                                 {
                                    "key":"$geoip_country_code",
                                    "operator":"exact",
                                    "value":["DE"],
                                    "type":"person"
                                 }
                              ],
                              "rollout_percentage":100,
                              "variant":"set-8"
                           }
                        ],
                        "multivariate":{
                           "variants":[
                              {
                                 "key":"set-1",
                                 "rollout_percentage":50
                              },
                              {
                                 "key":"set-8",
                                 "rollout_percentage":50
                              }
                           ]
                        }
                     }
                  }
               ],
               "cohorts":{}
            }
            """
        );

        // Set up decide API to return set-1 (user is in the static cohort)
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
              "featureFlags": {
                "multi-condition-flag": "set-1"
              }
            }
            """
        );

        var client = container.Activate<PostHogClient>();

        // Act - user has $geoip_country_code=DE which matches condition 2
        var result = await client.GetFeatureFlagAsync(
            featureKey: "multi-condition-flag",
            distinctId: "test-distinct-id",
            options: new FeatureFlagOptions
            {
                PersonProperties = new() { ["$geoip_country_code"] = "DE" }
            }
        );

        // Assert - should return the API result (set-1), not local evaluation result (set-8)
        Assert.Equal("set-1", result);
    }

    [Fact]
    public async Task FallsBackToAPIForPayloadWhenFlagHasStaticCohort()
    {
        // When a flag has a static cohort, the SDK should fallback to API for the entire flag
        // evaluation, including retrieving the payload from the API response, not from local
        // evaluation.
        //
        // This test verifies that both the flag value AND the payload are retrieved from the
        // /decide API when a static cohort is encountered during local evaluation.

        var container = new TestContainer(personalApiKey: "fake-personal-api-key");
        container.FakeHttpMessageHandler.AddLocalEvaluationResponse(
            """
            {
               "flags":[
                  {
                     "id":1,
                     "name":"Static Cohort Flag",
                     "key":"static-cohort-flag",
                     "active":true,
                     "filters":{
                        "groups":[
                           {
                              "properties":[
                                 {
                                    "key":"id",
                                    "value":999,
                                    "type":"cohort"
                                 }
                              ],
                              "rollout_percentage":100
                           }
                        ],
                        "payloads":{
                           "true":"{\"from\":\"local\"}"
                        }
                     }
                  }
               ],
               "cohorts":{}
            }
            """
        );

        // Set up decide API to return the flag with a payload
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
              "featureFlags": {
                "static-cohort-flag": true
              },
              "featureFlagPayloads": {
                "static-cohort-flag": "{\"from\":\"api\",\"cohort\":\"static-999\"}"
              }
            }
            """
        );

        var client = container.Activate<PostHogClient>();

        // Act - call GetFeatureFlagAsync which should fallback to API
        var result = await client.GetFeatureFlagAsync(
            featureKey: "static-cohort-flag",
            distinctId: "test-distinct-id",
            options: new FeatureFlagOptions()
        );

        // Assert - should return the API result with the API payload, not local payload
        Assert.NotNull(result);
        Assert.True(result.IsEnabled);
        JsonAssert.Equal("""{"from":"api","cohort":"static-999"}""", result.Payload);
    }
}

public class FeatureFlagErrorTracking
{
    [Fact]
    public async Task IncludesFlagMissingErrorWhenFlagNotInResponse()
        => await AssertCapturedFeatureFlagErrorAsync(
            handler => handler.AddFlagsResponse("""{"featureFlags": {}}"""),
            featureKey: "missing-flag",
            expectedResult: false,
            expectedError: "flag_missing");

    [Fact]
    public async Task IncludesErrorsWhileComputingFlagsErrorWhenErrorsWhileComputingFlagsIsTrue()
        => await AssertCapturedFeatureFlagErrorAsync(
            handler => handler.AddFlagsResponse(
                """
                {
                    "featureFlags": {"some-flag": true},
                    "errorsWhileComputingFlags": true
                }
                """),
            featureKey: "some-flag",
            expectedResult: true,
            expectedError: "errors_while_computing_flags");

    [Fact]
    public async Task IncludesQuotaLimitedErrorWhenQuotaLimitedContainsFeatureFlags()
        => await AssertCapturedFeatureFlagErrorAsync(
            handler => handler.AddFlagsResponse(
                """
                {
                    "featureFlags": {},
                    "quotaLimited": ["feature_flags"]
                }
                """),
            featureKey: "some-flag",
            expectedResult: false,
            expectedError: "quota_limited,flag_missing");

    [Fact]
    public async Task IncludesUnknownErrorWhenUnexpectedExceptionOccurs()
        => await AssertCapturedFeatureFlagErrorAsync(
            handler => handler.AddFlagsResponseException(new InvalidOperationException("Unexpected error")),
            featureKey: "some-flag",
            expectedResult: false,
            expectedError: "unknown_error");

    [Fact]
    public async Task JoinsMultipleErrorsWithCommas()
        => await AssertCapturedFeatureFlagErrorAsync(
            handler => handler.AddFlagsResponse(
                """
                {
                    "featureFlags": {},
                    "errorsWhileComputingFlags": true
                }
                """),
            featureKey: "missing-flag",
            expectedResult: false,
            expectedError: "errors_while_computing_flags,flag_missing");

    [Fact]
    public async Task DoesNotIncludeErrorPropertyWhenNoErrors()
        => await AssertCapturedFeatureFlagErrorAsync(
            handler => handler.AddFlagsResponse("""{"featureFlags": {"some-flag": true}}"""),
            featureKey: "some-flag",
            expectedResult: true,
            expectedError: null);

    [Fact]
    public async Task IncludesTimeoutErrorWhenRequestTimesOut()
    {
        var container = new TestContainer(services => services.Configure<PostHogOptions>(options =>
        {
            options.FeatureFlagRequestMaxRetries = 0;
        }));
        container.FakeHttpMessageHandler.AddFlagsResponseException(new TaskCanceledException("Request timed out"));
        var captureRequestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("some-flag", "distinct-id");

        Assert.NotNull(result);
        Assert.False(result.IsEnabled);
        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        Assert.Contains("\"$feature_flag_error\": \"timeout\"", received, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IncludesConnectionErrorWhenNetworkFails()
        => await AssertCapturedFeatureFlagErrorAsync(
            handler => handler.AddFlagsResponseException(new HttpRequestException("Network error")),
            featureKey: "some-flag",
            expectedResult: false,
            expectedError: "connection_error");

    [Fact]
    public async Task IncludesApiErrorWithStatusCodeWhenApiFails()
        => await AssertCapturedFeatureFlagErrorAsync(
            handler => handler.AddFlagsResponseException(
                new ApiException(null, System.Net.HttpStatusCode.InternalServerError, null)),
            featureKey: "some-flag",
            expectedResult: false,
            expectedError: "api_error_500");

    static async Task AssertCapturedFeatureFlagErrorAsync(
        Action<FakeHttpMessageHandler> arrangeFlagsResponse,
        string featureKey,
        bool expectedResult,
        string? expectedError)
    {
        var container = new TestContainer();
        arrangeFlagsResponse(container.FakeHttpMessageHandler);
        var captureRequestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync(featureKey, "distinct-id");

        Assert.NotNull(result);
        Assert.Equal(expectedResult, result.IsEnabled);
        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);

        if (expectedError is null)
        {
            Assert.DoesNotContain("$feature_flag_error", received, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"\"$feature_flag_error\": \"{expectedError}\"", received, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FailedFlagIsFilteredOutEvenWhenEnabled()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "flags": {
                    "my-flag": {
                        "key": "my-flag",
                        "enabled": true,
                        "variant": null,
                        "reason": { "code": "database_error", "description": "Database unavailable" },
                        "metadata": {"id": 1, "version": 1},
                        "failed": true
                    }
                },
                "errorsWhileComputingFlags": true
            }
            """
        );
        var captureRequestHandler = container.FakeHttpMessageHandler.AddBatchResponse();
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("my-flag", "distinct-id");

        // Even though the flag has enabled=true, failed=true means it should be filtered out
        Assert.Null(result);
        await client.FlushAsync();
        var received = captureRequestHandler.GetReceivedRequestBody(indented: true);
        Assert.Contains("\"$feature_flag_error\": \"errors_while_computing_flags,evaluation_failed\"", received, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OmittedFailedFieldTreatsAsFlagSuccessful()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "flags": {
                    "my-flag": {
                        "key": "my-flag",
                        "enabled": true,
                        "variant": null,
                        "reason": { "code": "condition_match", "description": "Matched conditions set 1" },
                        "metadata": {"id": 1, "version": 1}
                    }
                }
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("my-flag", "distinct-id");

        Assert.True(result);
    }

    [Fact]
    public async Task FailedVariantFlagIsFilteredOut()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "flags": {
                    "variant-flag": {
                        "key": "variant-flag",
                        "enabled": true,
                        "variant": "control",
                        "reason": { "code": "database_error", "description": "Database unavailable" },
                        "metadata": {"id": 1, "version": 1},
                        "failed": true
                    }
                },
                "errorsWhileComputingFlags": true
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("variant-flag", "distinct-id");

        Assert.Null(result);
    }

    [Fact]
    public async Task NullReasonDoesNotThrow()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "flags": {
                    "my-flag": {
                        "key": "my-flag",
                        "enabled": true,
                        "variant": null,
                        "reason": null,
                        "metadata": {"id": 1, "version": 1},
                        "failed": false
                    }
                }
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var result = await client.GetFeatureFlagAsync("my-flag", "distinct-id");

        Assert.True(result);
    }

    [Fact]
    public async Task SuccessfulFlagsReturnedWhileFailedFlagsExcluded()
    {
        var container = new TestContainer();
        container.FakeHttpMessageHandler.AddFlagsResponse(
            """
            {
                "flags": {
                    "good-flag": {
                        "key": "good-flag",
                        "enabled": true,
                        "variant": null,
                        "reason": { "code": "condition_match", "description": "Matched conditions set 1" },
                        "metadata": {"id": 1, "version": 1},
                        "failed": false
                    },
                    "bad-flag": {
                        "key": "bad-flag",
                        "enabled": false,
                        "variant": null,
                        "reason": { "code": "database_error", "description": "Database unavailable" },
                        "metadata": {"id": 2, "version": 1},
                        "failed": true
                    }
                },
                "errorsWhileComputingFlags": true
            }
            """
        );
        var client = container.Activate<PostHogClient>();

        var results = await client.GetAllFeatureFlagsAsync("distinct-id");

        Assert.Single(results);
        Assert.True(results.ContainsKey("good-flag"));
        Assert.True(results["good-flag"].IsEnabled);
        Assert.False(results.ContainsKey("bad-flag"));
    }

    [Fact]
    public async Task PropagatesCancellationWhenUserCancelsRequest()
    {
        var container = new TestContainer();
        var cts = new CancellationTokenSource();

        // Simulate: request starts, then user cancels
        container.FakeHttpMessageHandler.AddFlagsResponseException(
            new TaskCanceledException("Cancelled", null, cts.Token));
#pragma warning disable CA1849 // Call async methods when available
        cts.Cancel();  // User's token is now cancelled
#pragma warning restore CA1849

        var client = container.Activate<PostHogClient>();

        // Should throw, NOT silently return false with "timeout" error
        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            client.GetFeatureFlagAsync("flag", "id", null, cts.Token));
    }
}