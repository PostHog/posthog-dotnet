using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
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
    public async Task IdentifyWithAnotherIdWhileIdentifiedIsIgnoredUntilReset()
    {
        using var harness = new AppClientHarness();
        var firstAnonymousId = harness.Client.DistinctId;
        harness.Client.Identify("user-a");

        harness.Client.Identify("user-b");
        Assert.Equal("user-a", harness.Client.DistinctId);

        harness.Client.Reset();
        var secondAnonymousId = harness.Client.DistinctId;
        harness.Client.Identify("user-b");

        var identifies = (await harness.FlushAndGetEventsAsync()).Where(e => e.Name() == "$identify").ToList();
        Assert.Equal(2, identifies.Count);
        Assert.Equal(firstAnonymousId, identifies[0].Prop("$anon_distinct_id"));
        Assert.Equal("user-b", identifies[1].GetProperty("distinct_id").GetString());
        Assert.Equal(secondAnonymousId, identifies[1].Prop("$anon_distinct_id"));
    }

    [Fact]
    public async Task IdentifyWithTheCurrentAnonymousIdSendsSetInsteadOfIdentify()
    {
        using var harness = new AppClientHarness();
        var anonymousId = harness.Client.DistinctId;

        harness.Client.Identify(anonymousId, new Dictionary<string, object> { ["plan"] = "pro" });

        Assert.True(harness.Client.IsIdentified);
        Assert.Equal(anonymousId, harness.Client.DistinctId);
        var set = Assert.Single(await harness.FlushAndGetEventsAsync());
        Assert.Equal("$set", set.Name());
        Assert.Equal("pro", set.GetProperty("properties").GetProperty("$set").GetProperty("plan").GetString());
        Assert.False(set.HasProp("$process_person_profile"));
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

    [Fact]
    public void ASnapshotCapturedDuringResetIsNotPairedWithTheNewUser()
    {
        var storage = new MemoryStorage();
        using var harness = new AppClientHarness(storage: storage);
        harness.Client.Identify("user-1");
        var before = harness.Client.SessionId!;
        bool? captured = null;
        // The replay thread runs while Reset is still saving the new identity.
        storage.OnSet = key => captured ??= key == PostHogAppClient.AnonymousIdKey
            ? harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], before)
            : null;

        harness.Client.Reset();

        Assert.False(captured);
    }

    [Fact]
    public void RaisesSessionChangedOnceWithTheNewSession()
    {
        using var harness = new AppClientHarness();
        var before = harness.Client.SessionId;
        var seen = new List<string?>();
        harness.Client.SessionChanged += (_, _) => seen.Add(harness.Client.SessionId);

        harness.Client.Reset();

        var id = Assert.Single(seen);
        Assert.NotNull(id);
        Assert.NotEqual(before, id);
        Assert.Equal(harness.Client.SessionId, id);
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

    [Fact]
    public async Task AValueThatDoesNotSerializeIsIgnoredAndLaterEventsStillSend()
    {
        using var harness = new AppClientHarness();
        var cyclic = new Dictionary<string, object>();
        cyclic["self"] = cyclic;
        harness.Client.Register("tenant", "acme");

        harness.Client.Register("bad", cyclic); // must not throw
        harness.Client.Register("tenant", cyclic); // keeps the previous value

        Assert.True(harness.Client.Capture("after"));
        var after = (await harness.FlushAndGetEventsAsync()).Single("after");
        Assert.False(after.HasProp("bad"));
        Assert.Equal("acme", after.Prop("tenant"));
    }

    [Fact]
    public void ASavedNullIsEmpty()
    {
        var storage = new MemoryStorage();
        storage.Values[PostHogAppClient.RegisteredKey] = "null";

        using var harness = new AppClientHarness(storage: storage);

        Assert.True(harness.Client.Capture("e"));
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

    [Fact]
    public void OptInRaisesSessionChangedOnceWithTheNewSession()
    {
        using var harness = new AppClientHarness();
        var before = harness.Client.SessionId;
        var seen = new List<string?>();
        harness.Client.SessionChanged += (_, _) => seen.Add(harness.Client.SessionId);

        harness.Client.OptOut();
        harness.Client.OptIn();

        var id = Assert.Single(seen);
        Assert.NotNull(id);
        Assert.NotEqual(before, id);
    }

    [Fact]
    public void OptInStartsTheNewSessionBeforeCaptureIsBackOn()
    {
        var storage = new MemoryStorage();
        using var harness = new AppClientHarness(storage: storage);
        var beforeOptOut = harness.Client.SessionId!;
        harness.Client.OptOut();
        string? sessionDuringSave = null;
        bool? capturedInOldSession = null;
        storage.OnSet = key =>
        {
            if (key == PostHogAppClient.OptedOutKey)
            {
                sessionDuringSave = harness.Client.SessionId;
                capturedInOldSession = harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], beforeOptOut);
            }
        };

        harness.Client.OptIn();

        Assert.NotNull(sessionDuringSave);
        Assert.NotEqual(beforeOptOut, sessionDuringSave);
        Assert.False(capturedInOldSession);
    }

    [Fact]
    public void OptInWhenAlreadyOptedInKeepsTheSession()
    {
        using var harness = new AppClientHarness();
        harness.Client.Capture("e");
        var before = harness.Client.SessionId;

        harness.Client.OptIn();

        Assert.Equal(before, harness.Client.SessionId);
    }

    [Fact]
    public async Task HeatmapPointsRecordedBeforeOptOutAreStillSent()
    {
        using var harness = new AppClientHarness();
        harness.Client.CaptureHeatmap(new Uri("https://app.local/Home"), 1, 2, "click", 800, 600);

        harness.Client.OptOut();

        Assert.Single(await harness.FlushAndGetEventsAsync(), e => e.Name() == "$$heatmap");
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

    [Fact]
    public void DisposeFlushesBufferedHeatmapPoints()
    {
        var harness = new AppClientHarness();
        harness.Client.CaptureHeatmap(new Uri("https://desktop.example.com/Home"), 10, 20, "click", 800, 600);

        harness.Dispose();

        Assert.Single(harness.Handler.BatchEvents(), e => e.Name() == "$$heatmap");
    }

    [Fact]
    public async Task DisposeAsyncFlushesBufferedHeatmapPoints()
    {
        var harness = new AppClientHarness();
        harness.Client.CaptureHeatmap(new Uri("https://desktop.example.com/Home"), 10, 20, "click", 800, 600);

        await harness.Client.DisposeAsync();

        Assert.Single(harness.Handler.BatchEvents(), e => e.Name() == "$$heatmap");
    }

    [Fact]
    public async Task DisposeKeepsEventsOnDiskWhenABackgroundSendIsStuck()
    {
        var first = new AppClientHarness(configure: o =>
        {
            o.FlushAt = 1;
            o.ShutdownFlushTimeout = TimeSpan.FromMilliseconds(100);
        });
        var gate = new TaskCompletionSource<bool>();
        first.Handler.Gate = gate.Task;
        first.Client.Capture("stuck");
        while (first.Handler.Requests.Count == 0)
        {
            await Task.Delay(10); // the background loop now holds the flush lock in a send that never answers
        }
        first.Client.Capture("on-exit");
        first.Client.CaptureHeatmap(new Uri("https://desktop.example.com/Home"), 10, 20, "click", 800, 600);

        first.Dispose();
        gate.SetResult(true);
        using var second = new AppClientHarness(first.Directory);

        var names = (await second.FlushAndGetEventsAsync()).Select(e => e.Name()).ToList();
        Assert.Contains("on-exit", names);
        Assert.Contains("$$heatmap", names);
    }

    [Fact]
    public async Task A413SplitsTheBatchAndDropsASingleEventWithoutResending()
    {
        using var harness = new AppClientHarness(configure: o => o.MaxBatchSize = 50);
        harness.Handler.Status = HttpStatusCode.RequestEntityTooLarge;
        harness.Client.Capture("one");
        harness.Client.Capture("two");

        await harness.Client.FlushAsync();

        var sizes = harness.Handler.Requests.Where(r => r.Path == "/batch")
            .Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("batch").GetArrayLength());
        Assert.Equal([2, 1, 1], sizes);
        Assert.Equal(0, harness.Client.QueuedEventCount);
    }

    [Fact]
    public async Task SendsTheLibraryAsUserAgentOnEveryRequest()
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        harness.Client.Capture("e");
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!);
        await harness.Client.FlushAsync();

        Assert.Equal(["/array/phc_test/config", "/batch", "/s/"], harness.Handler.Requests.Select(r => r.Path));
        Assert.All(harness.Handler.UserAgents, ua => Assert.Equal($"posthog-dotnet/{harness.Options.LibraryVersion}", ua));
    }

    [Fact]
    public async Task KeepsAnExplicitGeoIpDisable()
    {
        using var harness = new AppClientHarness();
        harness.Client.Capture("e", new Dictionary<string, object> { ["$geoip_disable"] = true });

        Assert.Equal("True", (await harness.FlushAndGetEventsAsync()).Single("e").Prop("$geoip_disable"));
    }

    [Theory]
    [InlineData("{corrupt")]
    [InlineData("null")]
    public async Task RemovesAnUnreadableReplayQueueFileAndSendsTheRest(string content)
    {
        var directory = Path.Combine(Path.GetTempPath(), "posthog-tests", Guid.NewGuid().ToString("N"));
        var corrupt = Path.Combine(directory, "replay-queue", "00000000000000000001.json");
        Directory.CreateDirectory(Path.GetDirectoryName(corrupt)!);
        await File.WriteAllTextAsync(corrupt, content);
        using var harness = new AppClientHarness(directory);
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!);

        await harness.Client.FlushAsync();

        var post = Assert.Single(harness.Handler.Requests, r => r.Path == "/s/");
        Assert.Equal(1, JsonDocument.Parse(post.Body).RootElement.GetArrayLength());
        Assert.False(File.Exists(corrupt));
        Assert.Equal(0, harness.Client.QueuedSnapshotCount);
    }

    [Fact]
    public async Task AFailingStorageIsLoggedNotThrown()
    {
        using var harness = new AppClientHarness(storage: new MemoryStorage { Throw = true });

        harness.Client.Identify("user-1");
        harness.Client.Register("tenant", "acme");
        harness.Client.OptOut();
        harness.Client.OptIn();
        harness.Client.Reset();
        Assert.True(harness.Client.Capture("e"));

        Assert.Single(await harness.FlushAndGetEventsAsync(), e => e.Name() == "e");
    }

    [Fact]
    public async Task AnUnwritableQueueKeepsEventsInMemory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "posthog-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "queue"), "a file where the queue directory should be");
        using var harness = new AppClientHarness(directory);
        harness.Client.Capture("e");

        await harness.Client.FlushAsync(); // must not throw

        Assert.Equal(1, harness.Client.QueuedEventCount);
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
    [InlineData("""{"sessionRecording": {"sampleRate": ""}}""", SessionReplayDecision.Permitted)] // malformed: ignored
    [InlineData("""{"sessionRecording": {"sampleRate": "invalid"}}""", SessionReplayDecision.Permitted)]
    [InlineData("""{"sessionRecording": {"sampleRate": "NaN"}}""", SessionReplayDecision.Permitted)]
    [InlineData("""{"sessionRecording": {"sampleRate": "Infinity"}}""", SessionReplayDecision.Permitted)]
    [InlineData("""{"sessionRecording": {"sampleRate": 1e400}}""", SessionReplayDecision.Permitted)]
    [InlineData("""{"sessionRecording": {"minimumDurationMilliseconds": 1e30}}""", SessionReplayDecision.Permitted)]
    [InlineData("""null""", SessionReplayDecision.AwaitingRemoteConfig)] // not an object: not loaded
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

    [Theory]
    [InlineData("https://evil.example/s/")]
    [InlineData("/https://evil.example/s/")]
    [InlineData("\\\\evil.example\\s\\")]
    [InlineData("s/")]
    public async Task SendsSnapshotsOnlyToThePostHogHost(string endpoint)
    {
        using var harness = await WithConfig(JsonSerializer.Serialize(new { sessionRecording = new { endpoint } }));
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!);

        await harness.Client.FlushAsync();

        Assert.Equal("/s/", harness.Client.SnapshotEndpoint);
        Assert.Equal(new Uri("https://us.i.posthog.com/s/"), harness.Handler.Uris.Last());
    }

    [Theory]
    [InlineData("null", SessionReplayDecision.AwaitingRemoteConfig)]
    [InlineData("[]", SessionReplayDecision.AwaitingRemoteConfig)]
    [InlineData("""{"sessionRecording": {"minimumDurationMilliseconds": 1e30}}""", SessionReplayDecision.Permitted)]
    public void AnUnexpectedSavedConfigDoesNotStopTheClient(string saved, SessionReplayDecision expected)
    {
        var storage = new MemoryStorage();
        storage.Values[PostHogAppClient.RemoteConfigKey] = saved;

        using var harness = new AppClientHarness(storage: storage);

        Assert.Equal(expected, harness.Client.GetSessionReplayDecision());
    }

    [Fact]
    public async Task ConcurrentReloadsShareOneRequest()
    {
        using var harness = new AppClientHarness();
        var gate = new TaskCompletionSource<bool>();
        harness.Handler.Gate = gate.Task;
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";

        var first = harness.Client.ReloadRemoteConfigAsync();
        var second = harness.Client.ReloadRemoteConfigAsync();
        gate.SetResult(true);
        await Task.WhenAll(first, second);

        Assert.Single(harness.Handler.Requests, r => r.Path == "/array/phc_test/config");
        Assert.Equal(SessionReplayDecision.Permitted, harness.Client.GetSessionReplayDecision());
    }

    [Fact]
    public async Task TheFirstCallerCancellingDoesNotCancelTheLoadOthersWaitFor()
    {
        using var harness = new AppClientHarness();
        var gate = new TaskCompletionSource<bool>();
        harness.Handler.Gate = gate.Task;
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";
        using var cancellation = new CancellationTokenSource();

        var first = harness.Client.ReloadRemoteConfigAsync(cancellation.Token);
        var second = harness.Client.ReloadRemoteConfigAsync();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System));
        gate.SetResult(true);
        await second.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

        Assert.Equal(SessionReplayDecision.Permitted, harness.Client.GetSessionReplayDecision());
    }

    [Fact]
    public async Task ACallerJoiningTheLoadCanCancelItsOwnWait()
    {
        using var harness = new AppClientHarness();
        var gate = new TaskCompletionSource<bool>();
        harness.Handler.Gate = gate.Task;
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";
        using var cancellation = new CancellationTokenSource();

        var first = harness.Client.ReloadRemoteConfigAsync();
        var second = harness.Client.ReloadRemoteConfigAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System));
        gate.SetResult(true);
        await first.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

        Assert.Single(harness.Handler.Requests, r => r.Path == "/array/phc_test/config");
        Assert.Equal(SessionReplayDecision.Permitted, harness.Client.GetSessionReplayDecision());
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
    public async Task StricterRemoteMaskingDropsHeldSnapshots()
    {
        using var harness = new AppClientHarness();
        var tightened = 0;
        harness.Client.FullSnapshotNeeded += () => tightened++;
        harness.Handler.RemoteConfig = """{"sessionRecording": {"minimumDurationMilliseconds": 5000}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        var sessionId = harness.Client.SessionId!;
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1_000, "looser")], sessionId);

        harness.Handler.RemoteConfig = """{"sessionRecording": {"minimumDurationMilliseconds": 5000, "masking": {"mobile": {"maskAllText": true}}}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        await harness.Client.ReloadRemoteConfigAsync(); // unchanged: nothing more to drop
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 7_000, "stricter")], sessionId);
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 12_000, "stricter")], sessionId);
        await harness.Client.FlushAsync();

        Assert.Equal(1, tightened);
        var hrefs = harness.Handler.Requests.Where(r => r.Path == "/s/")
            .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.EnumerateArray())
            .Select(s => s.GetProperty("properties").GetProperty("$snapshot_data")[0].GetProperty("data").GetProperty("href").GetString());
        Assert.Equal(["stricter", "stricter"], hrefs);
    }

    [Fact]
    public async Task DropsAFrameGrabbedBeforeAMaskTurnedOn()
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        var generation = harness.Client.MaskingGeneration;

        harness.Handler.RemoteConfig = """{"sessionRecording": {"masking": {"mobile": {"maskAllImages": true}}}}""";
        await harness.Client.ReloadRemoteConfigAsync();

        Assert.False(harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!, generation));
        Assert.True(harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!, harness.Client.MaskingGeneration));
    }

    [Fact]
    public async Task KeepsHeldSnapshotsWhenTheLocalMaskWasAlreadyOn()
    {
        var logs = new FakeLoggerProvider();
        using var harness = new AppClientHarness(loggerFactory: logs);
        var resets = 0;
        harness.Client.FullSnapshotNeeded += () => resets++;
        harness.Client.LocalMasking = () => (true, true);
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        var generation = harness.Client.MaskingGeneration;
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!, generation);

        harness.Handler.RemoteConfig = """{"sessionRecording": {"masking": {"mobile": {"maskAllText": true, "maskAllImages": true}}}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        await harness.Client.FlushAsync();

        Assert.Equal(0, resets);
        Assert.Equal(generation, harness.Client.MaskingGeneration);
        Assert.Single(harness.Handler.Requests, r => r.Path == "/s/");
        Assert.Empty(logs.GetAllEvents(eventName: "LogDebugRemoteMaskOn"));
    }

    [Fact]
    public async Task LogsOnceAtDebugWhenOnlyTheServerTurnsAMaskOn()
    {
        var logs = new FakeLoggerProvider();
        using var harness = new AppClientHarness(loggerFactory: logs);
        foreach (var maskAllText in new[] { true, false, true })
        {
            harness.Handler.RemoteConfig = """{"sessionRecording": {"masking": {"mobile": {"maskAllText": """ + (maskAllText ? "true" : "false") + "}}}}";
            await harness.Client.ReloadRemoteConfigAsync();
        }

        var log = Assert.Single(logs.GetAllEvents(eventName: "LogDebugRemoteMaskOn"));
        Assert.Equal(LogLevel.Debug, log.LogLevel);
        Assert.Equal(2, harness.Client.MaskingGeneration); // each false -> true drops the held frames again
    }

    [Fact]
    public async Task KeepsMeasuringTheMinimumDurationAfterTheCapEvictsTheFirstSnapshot()
    {
        using var harness = new AppClientHarness(configure: o => o.MaxSnapshotQueueSize = 3);
        var resets = 0;
        harness.Client.FullSnapshotNeeded += () => resets++;
        harness.Handler.RemoteConfig = """{"sessionRecording": {"minimumDurationMilliseconds": 5000}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        var sessionId = harness.Client.SessionId!;
        harness.Client.CaptureSnapshot([new RRFullSnapshotEvent([], 0, 0, 1_000)], sessionId);
        for (var t = 2_000; t <= 6_000; t += 1_000)
        {
            harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, t, "h")], sessionId);
        }

        await harness.Client.FlushAsync();

        Assert.Equal(1, resets); // the evicted full snapshot is recorded again
        var timestamps = harness.Handler.Requests.Where(r => r.Path == "/s/")
            .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.EnumerateArray())
            .Select(s => s.GetProperty("properties").GetProperty("$snapshot_data")[0].GetProperty("timestamp").GetInt64());
        Assert.Equal([4_000L, 5_000L, 6_000L], timestamps);
    }

    [Fact]
    public async Task SendsASessionThatReachedTheMinimumDurationBeforeItRotatedAway()
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = """{"sessionRecording": {"minimumDurationMilliseconds": 5000}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        var first = harness.Client.SessionId!;
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1_000, "h")], first);
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 7_000, "h")], first);

        harness.Client.Reset(); // before a flush moved them to the disk queue
        await harness.Client.FlushAsync();

        var sessions = harness.Handler.Requests.Where(r => r.Path == "/s/")
            .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.EnumerateArray())
            .Select(s => s.Prop("$session_id"));
        Assert.Equal([first, first], sessions);
    }

    [Theory]
    [InlineData("""{"sessionRecording": {"masking": {"mobile": {"maskAllText": true}}}}""", 0)]
    [InlineData("""{"sessionRecording": false}""", 0)]
    [InlineData("""{"sessionRecording": {"sampleRate": "0.00"}}""", 0)]
    [InlineData("""{"sessionRecording": {"linkedFlag": "replay-flag"}}""", 0)]
    [InlineData("""{"sessionRecording": {"eventTriggers": ["purchase"]}}""", 0)]
    [InlineData("""{"sessionRecording": {}}""", 1)]
    [InlineData(null, 1)] // offline: the cached config stands
    public async Task HoldsSnapshotsWhileARemoteConfigLoadIsInFlight(string? liveConfig, int uploaded)
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";
        await harness.Client.ReloadRemoteConfigAsync(); // the cached config
        var gate = new TaskCompletionSource<bool>();
        harness.Handler.Gate = gate.Task;
        harness.Handler.RemoteConfig = liveConfig ?? "{}";
        harness.Handler.Throw = liveConfig is null ? new HttpRequestException("offline") : null;
        var reload = harness.Client.ReloadRemoteConfigAsync();
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!, harness.Client.MaskingGeneration);
        var fullSnapshotNeeded = false;
        harness.Client.FullSnapshotNeeded += () => fullSnapshotNeeded = true;

        // Would move it to the disk queue, out of reach of the live config. Bounded: a send would wait on the gate.
        await Task.WhenAny(harness.Client.FlushAsync(), Task.Delay(TimeSpan.FromSeconds(2)));
        harness.Handler.Gate = null;
        gate.SetResult(true);
        await reload;
        harness.Handler.Throw = null;
        await harness.Client.FlushAsync();

        Assert.Equal(uploaded, harness.Handler.Requests.Count(r => r.Path == "/s/"));
        Assert.Equal(uploaded == 0, fullSnapshotNeeded); // dropped frames: the recorder must start a new full snapshot
    }

    [Fact]
    public async Task ARemoteConfigLoadedHandlerCanFlushTheHeldSnapshots()
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        var gate = new TaskCompletionSource<bool>();
        harness.Handler.Gate = gate.Task;
        var reload = harness.Client.ReloadRemoteConfigAsync();
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!, harness.Client.MaskingGeneration);
        Task? flushInHandler = null;
        harness.Client.RemoteConfigLoaded += (_, _) => flushInHandler = harness.Client.FlushAsync();

        harness.Handler.Gate = null;
        gate.SetResult(true);
        await reload;
        await flushInHandler!;

        Assert.Equal(1, harness.Handler.Requests.Count(r => r.Path == "/s/"));
    }

    [Fact]
    public async Task AThrowingSessionChangedHandlerDoesNotStopAFlush()
    {
        using var harness = new AppClientHarness();
        await harness.Client.ReloadRemoteConfigAsync();
        harness.Client.Capture("e");
        harness.Time.Advance(TimeSpan.FromMinutes(31));
        harness.Client.SessionChanged += (_, _) => throw new InvalidOperationException("handler");

        await harness.Client.FlushAsync();

        Assert.Contains(harness.Handler.Requests, r => r.Path == "/batch");
    }

    [Fact]
    public async Task RaisesAnExpiredSessionChangeWithoutHoldingInternalLocks()
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = """{"sessionRecording": {"minimumDurationMilliseconds": 60000}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1_000, "")], harness.Client.SessionId!);
        harness.Time.Advance(TimeSpan.FromMinutes(31));
        bool? readOnAnotherThread = null;
        harness.Client.SessionChanged += (_, _) =>
            readOnAnotherThread = Task.Run(() => harness.Client.MaskingGeneration).Wait(TimeSpan.FromSeconds(2));

        await harness.Client.FlushAsync();

        Assert.True(readOnAnotherThread);
    }

    [Theory]
    [InlineData("""{"sessionRecording": false}""")]
    [InlineData("""{"sessionRecording": {}, "quotaLimited": ["recordings"]}""")]
    [InlineData("""{"sessionRecording": {"sampleRate": "0.00"}}""")]
    [InlineData("""{"sessionRecording": {"linkedFlag": "replay-flag"}}""")]
    [InlineData("""{"sessionRecording": {"eventTriggers": ["purchase"]}}""")]
    public async Task RejectsSnapshotsOfASessionTheConfigDoesNotPermit(string config)
    {
        using var harness = new AppClientHarness();
        harness.Handler.RemoteConfig = config;
        await harness.Client.ReloadRemoteConfigAsync();

        var accepted = harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1, "")], harness.Client.SessionId!, harness.Client.MaskingGeneration);
        await harness.Client.FlushAsync();

        Assert.False(accepted);
        Assert.DoesNotContain(harness.Handler.Requests, r => r.Path == "/s/");
    }

    [Fact]
    public async Task KeepsAReverseProxyBasePath()
    {
        using var harness = new AppClientHarness(configure: o => o.HostUrl = new Uri("https://proxy.example.com/ph"));
        harness.Handler.RemoteConfig = """{"sessionRecording": {}}""";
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
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 1_000, "h")], harness.Client.SessionId!);

        harness.Time.Advance(TimeSpan.FromSeconds(6)); // wall clock alone is not captured activity
        await harness.Client.FlushAsync();
        Assert.DoesNotContain(harness.Handler.Requests, r => r.Path == "/s/");

        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 6_000, "h")], harness.Client.SessionId!);
        await harness.Client.FlushAsync();
        var post = Assert.Single(harness.Handler.Requests, r => r.Path == "/s/");
        Assert.Equal(2, JsonDocument.Parse(post.Body).RootElement.GetArrayLength());
    }

    [Fact]
    public async Task CapsHeldSnapshotsAtTheSnapshotQueueSizeDroppingTheOldest()
    {
        using var harness = new AppClientHarness(configure: o => o.MaxSnapshotQueueSize = 3);
        harness.Handler.RemoteConfig = """{"sessionRecording": {"minimumDurationMilliseconds": 60000}}""";
        await harness.Client.ReloadRemoteConfigAsync();
        for (var i = 1; i <= 10; i++)
        {
            harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, i, "h")], harness.Client.SessionId!);
        }
        harness.Client.CaptureSnapshot([new RRMetaEvent(1, 1, 100_000, "h")], harness.Client.SessionId!);

        await harness.Client.FlushAsync();

        var timestamps = harness.Handler.Requests.Where(r => r.Path == "/s/")
            .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.EnumerateArray())
            .Select(s => s.GetProperty("properties").GetProperty("$snapshot_data")[0].GetProperty("timestamp").GetInt64());
        Assert.Equal([9L, 10L, 100_000L], timestamps);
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

public class TheRetryWait
{
    [Theory]
    [InlineData(10, null, 0.0, 7.5)] // jitter factor 0.75
    [InlineData(10, null, 1.0, 12.5)] // jitter factor 1.25
    [InlineData(10.0, 60.0, 0.5, 60.0)] // Retry-After is a floor after jitter
    [InlineData(240, null, 1.0, 300)] // capped at 5 minutes
    [InlineData(1.0, 3600.0, 0.0, 300.0)] // Retry-After capped too
    public void JittersTheBackoffAndHonorsRetryAfter(double delaySeconds, double? retryAfterSeconds, double random, double expectedSeconds)
    {
        var wait = PostHogAppClient.RetryWait(
            TimeSpan.FromSeconds(delaySeconds),
            retryAfterSeconds is { } r ? TimeSpan.FromSeconds(r) : null,
            random);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), wait);
    }

    [Fact]
    public void ReadsRetryAfterAsSecondsOrAnHttpDate()
    {
        var now = new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromSeconds(120), PostHogAppClient.ReadRetryAfter(new RetryConditionHeaderValue(TimeSpan.FromSeconds(120)), now));
        Assert.Equal(TimeSpan.FromSeconds(30), PostHogAppClient.ReadRetryAfter(new RetryConditionHeaderValue(now.AddSeconds(30)), now));
        Assert.Equal(TimeSpan.Zero, PostHogAppClient.ReadRetryAfter(new RetryConditionHeaderValue(now.AddSeconds(-30)), now));
        Assert.Null(PostHogAppClient.ReadRetryAfter(null, now));
    }
}
