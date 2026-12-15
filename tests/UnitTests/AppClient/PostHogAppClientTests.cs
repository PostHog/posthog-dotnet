using System.Net;
using System.Text.Json;
using PostHog;
using PostHog.Api;
using PostHog.Replay;
using UnitTests.Fakes;

namespace PostHogAppClientTests;

static class Json
{
    public static string Prop(this JsonElement e, string name) => e.GetProperty("properties").GetProperty(name).ToString();

    public static bool HasProp(this JsonElement e, string name) => e.GetProperty("properties").TryGetProperty(name, out _);

    public static string Name(this JsonElement e) => e.GetProperty("event").GetString()!;

    public static JsonElement Single(this List<JsonElement> events, string name) => events.Single(e => e.Name() == name);
}

public class TheIdentity
{
    [Fact]
    public void SavesTheAnonymousIdAndDeviceIdAcrossRestarts()
    {
        using var first = new AppClientHarness();
        var distinctId = first.Client.DistinctId;

        using var second = first.Restart();

        Assert.Equal(distinctId, second.Client.DistinctId);
        Assert.Equal(distinctId, second.Client.DeviceId);
        Assert.False(second.Client.IsIdentified);
    }

    [Fact]
    public async Task IdentifySendsIdentifyWithAnonDistinctIdAndSet()
    {
        using var harness = new AppClientHarness();
        var anonymousId = harness.Client.DistinctId;

        harness.Client.Identify("user-1", new Dictionary<string, object> { ["email"] = "a@example.com" });

        var identify = (await harness.FlushAndGetEventsAsync()).Single("$identify");
        Assert.Equal("user-1", identify.GetProperty("distinct_id").GetString());
        Assert.Equal(anonymousId, identify.Prop("$anon_distinct_id"));
        Assert.Equal("a@example.com", identify.GetProperty("properties").GetProperty("$set").GetProperty("email").GetString());
        Assert.Equal("user-1", harness.Client.DistinctId);
        Assert.True(harness.Client.IsIdentified);
    }

    [Fact]
    public async Task IdentifyAgainWithTheSameIdSendsNothing()
    {
        using var harness = new AppClientHarness();
        harness.Client.Identify("user-1");
        await harness.Client.FlushAsync();
        harness.Handler.Requests.Clear();

        harness.Client.Identify("user-1");
        var events = await harness.FlushAndGetEventsAsync();

        Assert.Empty(events);
    }

    [Fact]
    public async Task IdentifyAgainWithPersonPropertiesSendsSet()
    {
        using var harness = new AppClientHarness();
        harness.Client.Identify("user-1");
        await harness.Client.FlushAsync();
        harness.Handler.Requests.Clear();

        harness.Client.Identify("user-1", new Dictionary<string, object> { ["plan"] = "pro" });
        var events = await harness.FlushAndGetEventsAsync();

        var set = Assert.Single(events);
        Assert.Equal("$set", set.Name());
        Assert.Equal("pro", set.GetProperty("properties").GetProperty("$set").GetProperty("plan").GetString());
    }

    [Fact]
    public void IdentityIsSavedAcrossRestarts()
    {
        using var first = new AppClientHarness();
        first.Client.Identify("user-1");

        using var second = first.Restart();

        Assert.Equal("user-1", second.Client.DistinctId);
        Assert.True(second.Client.IsIdentified);
    }

    [Fact]
    public async Task AnonymousEventsDoNotProcessPersonProfiles()
    {
        using var harness = new AppClientHarness();
        harness.Client.Capture("before");
        harness.Client.Identify("user-1");
        harness.Client.Capture("after");

        var events = await harness.FlushAndGetEventsAsync();

        Assert.Equal("False", events.Single("before").Prop("$process_person_profile"));
        Assert.False(events.Single("after").HasProp("$process_person_profile"));
        Assert.False(events.Single("after").HasProp("$geoip_disable"));
        Assert.False(events.Single("after").HasProp("$is_server"));
    }
}

public class TheResetMethod
{
    [Fact]
    public async Task StartsANewAnonymousUserAndSessionButKeepsTheDeviceId()
    {
        using var harness = new AppClientHarness();
        var deviceId = harness.Client.DeviceId;
        var sessionId = harness.Client.SessionId;
        harness.Client.Identify("user-1");
        harness.Client.Register("tenant", "acme");

        harness.Client.Reset();
        harness.Client.Capture("after reset");

        Assert.False(harness.Client.IsIdentified);
        Assert.NotEqual("user-1", harness.Client.DistinctId);
        Assert.NotEqual(deviceId, harness.Client.DistinctId);
        Assert.Equal(deviceId, harness.Client.DeviceId);
        Assert.NotEqual(sessionId, harness.Client.SessionId);
        var after = (await harness.FlushAndGetEventsAsync()).Single("after reset");
        Assert.False(after.HasProp("tenant"));
        Assert.Equal(deviceId, after.Prop("$device_id"));
        Assert.Equal(harness.Client.DistinctId, after.GetProperty("distinct_id").GetString());
    }

    [Fact]
    public void IsSavedAcrossRestarts()
    {
        using var first = new AppClientHarness();
        first.Client.Identify("user-1");
        first.Client.Reset();
        var anonymousId = first.Client.DistinctId;

        using var second = first.Restart();

        Assert.Equal(anonymousId, second.Client.DistinctId);
        Assert.False(second.Client.IsIdentified);
    }
}

public class TheResetMethodAndScreens
{
    [Fact]
    public async Task KeepsTheScreenAndSendsBufferedHeatmapsUnderTheOldId()
    {
        using var harness = new AppClientHarness();
        harness.Client.Identify("user-1");
        harness.Client.Screen("Schedule");
        harness.Client.CaptureHeatmap(new Uri("https://app.local/Schedule"), 10, 20, "click", 800, 600);

        harness.Client.Reset();
        harness.Client.Capture("after reset");

        var events = await harness.FlushAndGetEventsAsync();
        Assert.Equal("user-1", events.Single("$$heatmap").GetProperty("distinct_id").GetString());
        Assert.Equal("Schedule", events.Single("after reset").Prop("$screen_name"));
    }
}

public class TheRegisterMethod
{
    [Fact]
    public async Task AddsSavedSuperPropertiesUntilUnregistered()
    {
        using var first = new AppClientHarness();
        first.Client.Register("tenant", "acme");
        first.Client.Register("seats", 5);

        using var second = first.Restart();
        second.Client.Capture("one");
        second.Client.Unregister("seats");
        second.Client.Capture("two");

        var events = await second.FlushAndGetEventsAsync();
        Assert.Equal("acme", events.Single("one").Prop("tenant"));
        Assert.Equal("5", events.Single("one").Prop("seats"));
        Assert.Equal("acme", events.Single("two").Prop("tenant"));
        Assert.False(events.Single("two").HasProp("seats"));
    }

    [Fact]
    public async Task EventPropertiesOverrideSuperProperties()
    {
        using var harness = new AppClientHarness(configure: o => o.SuperProperties["$app_version"] = "1.0");
        harness.Client.Register("tenant", "acme");

        harness.Client.Capture("e", new Dictionary<string, object> { ["tenant"] = "other" });

        var e = (await harness.FlushAndGetEventsAsync()).Single("e");
        Assert.Equal("other", e.Prop("tenant"));
        Assert.Equal("1.0", e.Prop("$app_version"));
    }
}

public class TheSessions
{
    [Fact]
    public async Task EveryEventCarriesAUuidV7SessionId()
    {
        using var harness = new AppClientHarness();
        harness.Client.Capture("e");

        var sessionId = (await harness.FlushAndGetEventsAsync()).Single("e").Prop("$session_id");

        Assert.Equal(harness.Client.SessionId, sessionId);
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", sessionId);
    }

    [Fact]
    public void SessionAndAnonymousIdsAreUuidV7StampedWithTheCurrentTime()
    {
        using var harness = new AppClientHarness();
        UuidV7Assert.IsUuidV7At(harness.Client.DistinctId, harness.Time.GetUtcNow());
        UuidV7Assert.IsUuidV7At(harness.Client.DeviceId, harness.Time.GetUtcNow());

        harness.Client.Capture("e");
        UuidV7Assert.IsUuidV7At(harness.Client.SessionId, harness.Time.GetUtcNow());

        harness.Time.Advance(TimeSpan.FromMinutes(31));
        harness.Client.Capture("e");
        UuidV7Assert.IsUuidV7At(harness.Client.SessionId, harness.Time.GetUtcNow());

        harness.Time.Advance(TimeSpan.FromMinutes(1));
        harness.Client.Reset();
        UuidV7Assert.IsUuidV7At(harness.Client.DistinctId, harness.Time.GetUtcNow());
        UuidV7Assert.IsUuidV7At(harness.Client.SessionId, harness.Time.GetUtcNow());
    }

    [Fact]
    public void RotatesAfterThirtyMinutesOfInactivity()
    {
        using var harness = new AppClientHarness();
        var first = harness.Client.SessionId;
        var changed = 0;
        harness.Client.SessionChanged += (_, _) => changed++;

        harness.Time.Advance(TimeSpan.FromMinutes(29));
        Assert.Equal(first, harness.Client.SessionId);
        harness.Time.Advance(TimeSpan.FromMinutes(2));

        Assert.NotEqual(first, harness.Client.SessionId);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void ActivityKeepsTheSessionButNotPastTwentyFourHours()
    {
        using var harness = new AppClientHarness();
        var first = harness.Client.SessionId;

        for (var i = 0; i < 48; i++)
        {
            harness.Time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
            harness.Client.Capture("keepalive");
        }
        Assert.Equal(first, harness.Client.SessionId);

        harness.Time.Advance(TimeSpan.FromMinutes(1)); // 24h since start, 1 minute since activity
        Assert.NotEqual(first, harness.Client.SessionId);
    }
}

public class TheOptOutMethod
{
    [Fact]
    public async Task DropsEventsAndIsSavedAcrossRestarts()
    {
        using var first = new AppClientHarness();
        first.Client.OptOut();

        Assert.False(first.Client.Capture("dropped"));
        using var second = first.Restart();
        Assert.True(second.Client.IsOptedOut);
        Assert.False(second.Client.Capture("dropped"));
        Assert.False(second.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], second.Client.SessionId!));
        Assert.Equal(SessionReplayDecision.OptedOut, second.Client.GetSessionReplayDecision());

        second.Client.OptIn();
        Assert.True(second.Client.Capture("kept"));
        var events = await second.FlushAndGetEventsAsync();
        Assert.Equal(["kept"], events.Select(e => e.Name()));
    }

    [Fact]
    public void OptInStartsANewSessionSoReplayNeverResumesTheOldOne()
    {
        using var harness = new AppClientHarness();
        harness.Client.Capture("before");
        var before = harness.Client.SessionId;

        harness.Client.OptOut();
        harness.Client.OptIn();

        Assert.NotNull(harness.Client.SessionId);
        Assert.NotEqual(before, harness.Client.SessionId);
    }
}

public class TheDiskBackedEvents
{
    [Fact]
    public async Task KeepsEventsOnDiskWhileOfflineAndSendsThemAfterARestart()
    {
        using var first = new AppClientHarness();
        first.Handler.Throw = new HttpRequestException("offline");
        first.Client.Capture("offline-1");
        first.Client.Capture("offline-2");

        await first.Client.FlushAsync(); // must not throw
        Assert.Equal(2, first.Client.QueuedEventCount);

        using var second = first.Restart();
        var events = await second.FlushAndGetEventsAsync();

        Assert.Equal(["offline-1", "offline-2"], events.Select(e => e.Name()));
        Assert.Equal(0, second.Client.QueuedEventCount);
    }

    [Fact]
    public async Task KeepsEventsOnServerErrorsAndDropsThemOnClientErrors()
    {
        using var harness = new AppClientHarness();
        harness.Handler.Status = HttpStatusCode.ServiceUnavailable;
        harness.Client.Capture("e");
        await harness.Client.FlushAsync();
        Assert.Equal(1, harness.Client.QueuedEventCount);

        harness.Handler.Status = HttpStatusCode.BadRequest;
        await harness.Client.FlushAsync();
        Assert.Equal(0, harness.Client.QueuedEventCount);
    }

    [Fact]
    public async Task SendsInBatchesWithTheProjectToken()
    {
        using var harness = new AppClientHarness(configure: o => o.MaxBatchSize = 2);
        for (var i = 0; i < 5; i++)
        {
            harness.Client.Capture($"e{i}");
        }

        await harness.Client.FlushAsync();

        var batches = harness.Handler.Requests.Where(r => r.Path == "/batch").ToList();
        Assert.Equal(3, batches.Count);
        var body = JsonDocument.Parse(batches[0].Body).RootElement;
        Assert.Equal("phc_test", body.GetProperty("api_key").GetString());
        Assert.Equal(2, body.GetProperty("batch").GetArrayLength());
    }

    [Fact]
    public async Task DropsTheOldestEventsWhenFull()
    {
        using var harness = new AppClientHarness(configure: o => o.MaxQueueSize = 3);
        harness.Handler.Throw = new HttpRequestException("offline");
        for (var i = 0; i < 5; i++)
        {
            harness.Client.Capture($"e{i}");
        }

        await harness.Client.FlushAsync();

        Assert.Equal(3, harness.Client.QueuedEventCount);
    }

    [Fact]
    public void DisposeFlushesQueuedEvents()
    {
        var harness = new AppClientHarness();
        harness.Client.Capture("on-exit");

        harness.Dispose();

        Assert.Equal(["on-exit"], harness.Handler.BatchEvents().Select(e => e.Name()));
    }
}

public class TheBeforeSendOption
{
    [Fact]
    public async Task CanChangeOrDropEventsButNeverSeesSnapshots()
    {
        var seen = new List<string>();
        using var harness = new AppClientHarness(configure: o => o.BeforeSend = e =>
        {
            seen.Add(e.EventName);
            if (e.EventName == "drop")
            {
                return null;
            }
            e.Properties["changed"] = true;
            return e;
        });
        harness.Client.Capture("drop");
        harness.Client.Capture("keep");
        harness.Client.CaptureSnapshot([new RRMetaEvent(10, 10, 1, "")], harness.Client.SessionId!);

        var events = await harness.FlushAndGetEventsAsync();

        Assert.Equal(["keep"], events.Select(e => e.Name()));
        Assert.Equal("True", events[0].Prop("changed"));
        Assert.DoesNotContain("$snapshot", seen);
    }
}

public class TheRemoteConfig
{
    static async Task<AppClientHarness> WithConfig(string json)
    {
        var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = json;
        await harness.Client.ReloadRemoteConfigAsync();
        return harness;
    }

    [Fact]
    public async Task LoadsFromTheAssetsHostWithoutEvaluatingFlags()
    {
        using var harness = await WithConfig("""{"sessionRecording": {"endpoint": "/s/"}}""");

        var request = Assert.Single(harness.Handler.Requests);
        Assert.Equal("/array/phc_test/config", request.Path);
        Assert.DoesNotContain(harness.Handler.Requests, r => r.Path.StartsWith("/flags", StringComparison.Ordinal));
        Assert.Equal(SessionReplayDecision.Permitted, harness.Client.GetSessionReplayDecision());
    }

    [Fact]
    public void IsAwaitedUntilLoaded()
    {
        using var harness = new AppClientHarness();

        Assert.Equal(SessionReplayDecision.AwaitingRemoteConfig, harness.Client.GetSessionReplayDecision());
    }

    [Theory]
    [InlineData("""{"sessionRecording": false}""", SessionReplayDecision.DisabledRemotely)]
    [InlineData("""{}""", SessionReplayDecision.DisabledRemotely)]
    [InlineData("""{"sessionRecording": {"endpoint": "/s/"}, "quotaLimited": ["mobile_recordings"]}""", SessionReplayDecision.QuotaLimited)]
    [InlineData("""{"sessionRecording": {"linkedFlag": "replay-flag"}}""", SessionReplayDecision.LinkedFlagNotEvaluated)]
    [InlineData("""{"sessionRecording": {"linkedFlag": {"flag": "f", "variant": "v"}}}""", SessionReplayDecision.LinkedFlagNotEvaluated)]
    [InlineData("""{"sessionRecording": {"linkedFlag": null, "sampleRate": "1.00"}}""", SessionReplayDecision.Permitted)]
    [InlineData("""{"sessionRecording": {"sampleRate": "0.00"}}""", SessionReplayDecision.SampledOut)]
    [InlineData("""{"sessionRecording": {"sampleRate": 0}}""", SessionReplayDecision.SampledOut)]
    [InlineData("""{"sessionRecording": {"sampleRate": "7"}}""", SessionReplayDecision.Permitted)] // out of range: ignored
    public async Task GatesSessionReplay(string json, SessionReplayDecision expected)
    {
        using var harness = await WithConfig(json);

        Assert.Equal(expected, harness.Client.GetSessionReplayDecision());
    }

    [Fact]
    public async Task IsSavedForTheNextStart()
    {
        using var first = await WithConfig("""{"sessionRecording": {"endpoint": "/custom/"}}""");

        using var second = first.Restart();

        Assert.Equal(SessionReplayDecision.Permitted, second.Client.GetSessionReplayDecision());
        Assert.Equal("/custom/", second.Client.SnapshotEndpoint);
    }

    [Fact]
    public async Task NetworkErrorsAreNotThrown()
    {
        using var harness = new AppClientHarness();
        harness.Handler.Throw = new HttpRequestException("offline");

        await harness.Client.ReloadRemoteConfigAsync();

        Assert.Equal(SessionReplayDecision.AwaitingRemoteConfig, harness.Client.GetSessionReplayDecision());
    }

    [Theory]
    [InlineData("a", 0.98, true)] // posthog-js simpleHash("a") = 97
    [InlineData("a", 0.97, false)]
    [InlineData("ab", 0.05, false)] // 97 * 31 + 98 = 3105 -> 5
    [InlineData("ab", 0.06, true)]
    public void SamplesLikePostHogJs(string sessionId, double rate, bool expected)
    {
        Assert.Equal(expected, RemoteConfig.Sample(sessionId, rate));
    }
}

public class TheReplayControls
{
    [Fact]
    public async Task EventTriggersHoldReplayUntilAMatchingEventInTheSameSession()
    {
        using var harness = new AppClientHarness(configure: o => o.BeforeSend = e => e.EventName == "dropped_checkout" ? null : e);
        harness.Handler.RemoteConfig = """{"sessionRecording": {"eventTriggers": ["checkout", "dropped_checkout"]}}""";
        await harness.Client.ReloadRemoteConfigAsync();

        harness.Client.Capture("browse");
        Assert.Equal(SessionReplayDecision.AwaitingEventTrigger, harness.Client.GetSessionReplayDecision());
        harness.Client.Capture("dropped_checkout"); // dropped by BeforeSend, so it cannot trigger
        Assert.Equal(SessionReplayDecision.AwaitingEventTrigger, harness.Client.GetSessionReplayDecision());

        harness.Client.Capture("checkout");
        Assert.Equal(SessionReplayDecision.Permitted, harness.Client.GetSessionReplayDecision());

        harness.Time.Advance(TimeSpan.FromMinutes(31));
        harness.Client.Capture("browse");
        Assert.Equal(SessionReplayDecision.AwaitingEventTrigger, harness.Client.GetSessionReplayDecision());
    }

    [Theory]
    [InlineData("""{"sessionRecording": {"masking": {"mobile": {"maskAllText": true, "maskAllImages": true}}}}""", true, true)]
    [InlineData("""{"sessionRecording": {"masking": {"mobile": {"maskAllText": false, "maskAllImages": "true"}}}}""", false, false)]
    [InlineData("""{"sessionRecording": {"masking": {"maskAllInputs": true, "maskAllText": true}}}""", false, false)] // web keys
    [InlineData("""{"sessionRecording": false}""", false, false)]
    public async Task ReadsOnlyTheMobileMaskingFlags(string config, bool maskAllText, bool maskAllImages)
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = config;
        await harness.Client.ReloadRemoteConfigAsync();

        Assert.Equal(maskAllText, harness.Client.RemoteMaskAllText);
        Assert.Equal(maskAllImages, harness.Client.RemoteMaskAllImages);
    }

    [Fact]
    public async Task KeepsAReverseProxyBasePath()
    {
        using var harness = new AppClientHarness(configure: o => o.HostUrl = new Uri("https://proxy.example.com/ph"));
        await harness.Client.ReloadRemoteConfigAsync();
        harness.Client.Capture("e");
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!);
        await harness.Client.FlushAsync();

        Assert.Equal(["/ph/array/phc_test/config", "/ph/batch", "/ph/s/"], harness.Handler.Requests.Select(r => r.Path));
    }
}

public class TheReplayModel
{
    static string Serialize(object value) => JsonSerializer.Serialize(value, PostHog.Json.JsonSerializerHelper.Options);

    [Fact]
    public void SerializesMetaEvents()
    {
        Assert.Equal(
            """{"type":4,"timestamp":1000,"data":{"href":"https://app/x","width":800,"height":600}}""",
            Serialize(new RRMetaEvent(800, 600, 1000, "https://app/x")));
    }

    [Fact]
    public void SerializesFullSnapshotsWithScreenshotWireframes()
    {
        var wireframe = new RRWireframe(1, 10, 20, 300, 200, "screenshot", "data:image/jpeg;base64,AAA");

        Assert.Equal(
            """{"type":2,"timestamp":5,"data":{"wireframes":[{"id":1,"x":10,"y":20,"width":300,"height":200,"type":"screenshot","base64":"data:image/jpeg;base64,AAA"}],"initialOffset":{"top":0,"left":0}}}""",
            Serialize(new RRFullSnapshotEvent([wireframe], 0, 0, 5)));
    }

    [Fact]
    public void SerializesMutationsWithoutEmptyLists()
    {
        var wireframe = new RRWireframe(2, 0, 0, 1, 1, "screenshot", "b");

        Assert.Equal(
            """{"type":3,"timestamp":7,"data":{"removes":[{"id":1}],"updates":[{"wireframe":{"id":2,"x":0,"y":0,"width":1,"height":1,"type":"screenshot","base64":"b"}}],"source":0}}""",
            Serialize(new RRIncrementalSnapshotEvent(new RRIncrementalMutationData(null, [new RRRemovedNode(1)], [new RRMutatedNode(wireframe)]), 7)));
    }

    [Fact]
    public void SerializesTouchesAsAndroidDoes()
    {
        Assert.Equal(
            """{"type":3,"timestamp":9,"data":{"id":0,"type":7,"x":15,"y":25,"source":2,"pointerType":2}}""",
            Serialize(new RRIncrementalMouseInteractionEvent(new RRIncrementalMouseInteractionData(0, RRMouseInteraction.TouchStart, 15, 25), 9)));
    }
}

public class TheCaptureSnapshotMethod
{
    [Fact]
    public async Task SendsSnapshotEventsInSmallBatchesToTheSnapshotEndpoint()
    {
        using var harness = new AppClientHarness(configure: o => o.MaxSnapshotBatchSize = 10);
        harness.Handler.RemoteConfig = """{"sessionRecording": {"endpoint": "/s/"}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        var sessionId = harness.Client.SessionId!;

        for (var i = 0; i < 25; i++)
        {
            Assert.True(harness.Client.CaptureSnapshot([new RRMetaEvent(800, 600, 1_000 + i, "h")], sessionId));
        }
        await harness.Client.FlushAsync();

        var posts = harness.Handler.Requests.Where(r => r.Path == "/s/").ToList();
        var sizes = posts.Select(p => JsonDocument.Parse(p.Body).RootElement.GetArrayLength()).ToList();
        Assert.Equal(25, sizes.Sum());
        Assert.All(sizes, size => Assert.InRange(size, 1, 10)); // the background loop may send a partial batch first
        var snapshot = JsonDocument.Parse(posts[0].Body).RootElement[0];
        Assert.Equal("phc_test", snapshot.GetProperty("api_key").GetString());
        Assert.Equal("$snapshot", snapshot.Name());
        Assert.Equal(harness.Client.DistinctId, snapshot.GetProperty("distinct_id").GetString());
        Assert.Equal("mobile", snapshot.Prop("$snapshot_source"));
        Assert.Equal(sessionId, snapshot.Prop("$session_id"));
        Assert.Equal(sessionId, snapshot.Prop("$window_id"));
        Assert.Equal(4, snapshot.GetProperty("properties").GetProperty("$snapshot_data")[0].GetProperty("type").GetInt32());
        Assert.Empty(harness.Handler.BatchEvents());
    }

    [Fact]
    public async Task NeverMixesSessionsOrDistinctIdsInOneRequest()
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        var first = harness.Client.SessionId!;
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], first);
        harness.Client.Identify("user-1");
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 2, "")], first);
        harness.Time.Advance(TimeSpan.FromMinutes(31));
        harness.Client.Capture("new session");
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 3, "")], harness.Client.SessionId!);

        await harness.Client.FlushAsync();

        var posts = harness.Handler.Requests.Where(r => r.Path == "/s/").Select(r => JsonDocument.Parse(r.Body).RootElement).ToList();
        Assert.Equal(3, posts.Count);
        Assert.All(posts, post =>
        {
            Assert.Single(post.EnumerateArray().Select(s => s.GetProperty("distinct_id").GetString()).Distinct());
            Assert.Single(post.EnumerateArray().Select(s => s.Prop("$session_id")).Distinct());
        });
    }

    [Fact]
    public void DropsSnapshotsOfASessionThatIsNoLongerCurrent()
    {
        using var harness = new AppClientHarness();
        var before = harness.Client.SessionId!;

        harness.Client.Reset();

        Assert.False(harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], before));
        Assert.True(harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!));
    }

    [Fact]
    public async Task HoldsSnapshotsUntilTheMinimumDurationPasses()
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = """{"sessionRecording": {"minimumDurationMilliseconds": 5000}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "h")], harness.Client.SessionId!);

        await harness.Client.FlushAsync();
        Assert.DoesNotContain(harness.Handler.Requests, r => r.Path == "/s/");

        harness.Time.Advance(TimeSpan.FromSeconds(6));
        await harness.Client.FlushAsync();
        Assert.Single(harness.Handler.Requests, r => r.Path == "/s/");
    }

    [Fact]
    public async Task DropsHeldSnapshotsWhenTheSessionEndsTooSoon()
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = """{"sessionRecording": {"minimumDurationMilliseconds": 5000}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "h")], harness.Client.SessionId!);

        harness.Client.Reset();
        harness.Time.Advance(TimeSpan.FromSeconds(6));
        await harness.Client.FlushAsync();

        Assert.DoesNotContain(harness.Handler.Requests, r => r.Path == "/s/");
        Assert.Equal(0, harness.Client.QueuedSnapshotCount);
    }
}

public class TheCaptureHeatmapMethod
{
    [Fact]
    public async Task SendsBufferedPointsAsOneHeatmapEventPerViewport()
    {
        using var harness = new AppClientHarness();
        var url = new Uri("https://desktop.example.com/Schedule");
        harness.Client.CaptureHeatmap(url, 10.4, 20.6, "click", 1280, 720);
        harness.Client.CaptureHeatmap(url, 11, 21, "rageclick", 1280, 720);
        harness.Client.CaptureHeatmap(new Uri("https://desktop.example.com/Chart"), 5, 5, "mousemove", 1280, 720);

        var heatmap = (await harness.FlushAndGetEventsAsync()).Single("$$heatmap");

        Assert.Equal("1280", heatmap.Prop("$viewport_width"));
        Assert.Equal("720", heatmap.Prop("$viewport_height"));
        Assert.Equal(harness.Client.SessionId, heatmap.Prop("$session_id"));
        var data = heatmap.GetProperty("properties").GetProperty("$heatmap_data");
        Assert.Equal(
            """[{"x":10,"y":21,"target_fixed":false,"type":"click"},{"x":11,"y":21,"target_fixed":false,"type":"rageclick"}]""",
            data.GetProperty("https://desktop.example.com/Schedule").GetRawText());
        Assert.Equal(1, data.GetProperty("https://desktop.example.com/Chart").GetArrayLength());
    }

    [Fact]
    public async Task SplitsPointsByViewport()
    {
        using var harness = new AppClientHarness();
        var url = new Uri("https://desktop.example.com/x");
        harness.Client.CaptureHeatmap(url, 1, 1, "click", 800, 600);
        harness.Client.CaptureHeatmap(url, 1, 1, "click", 1024, 768);

        var events = await harness.FlushAndGetEventsAsync();

        Assert.Equal(2, events.Count(e => e.Name() == "$$heatmap"));
    }
}

public class TheScreenMethod
{
    [Fact]
    public async Task SendsScreenAndTagsLaterEvents()
    {
        using var harness = new AppClientHarness();
        harness.Client.Screen("Schedule");
        harness.Client.Capture("clicked");

        var events = await harness.FlushAndGetEventsAsync();

        Assert.Equal("Schedule", events.Single("$screen").Prop("$screen_name"));
        Assert.Equal("Schedule", events.Single("clicked").Prop("$screen_name"));
    }
}
