using Microsoft.Maui.Graphics;
using PostHog.Maui.Internal;
using PostHog.Replay;

namespace PostHogMauiTests;

public class TheReplayRecorder
{
    string? _session = "s1";
    Action _deciding = () => { };
    bool _accept = true;
    Func<IReadOnlyList<WindowShot>?> _grab = () => [];
    int _newSegments;
    long _now = 1000;
    TimeSpan _throttle = TimeSpan.FromSeconds(1);
    long _generation;
    readonly List<(IReadOnlyList<RREvent> Events, string Session, long Generation)> _sent = [];
    readonly ReplayRecorder _recorder;

    public TheReplayRecorder() =>
        _recorder = new ReplayRecorder(
            () =>
            {
                _deciding();
                return _session;
            },
            () => "https://app/screen",
            () => _grab(),
            () => _newSegments++,
            (events, session, generation) =>
            {
                _sent.Add((events, session, generation));
                return _accept;
            },
            () => _throttle,
            () => _generation,
            () => _now);

    static WindowShot Shot(string? pixels, int id = 1) => new(id, new Rect(0, 0, 100, 50), pixels);

    [Fact]
    public void StartsWithMetaAndAFullSnapshotThenSendsOnlyChanges()
    {
        _grab = () => [Shot("a")];
        _recorder.RecordFrame();
        _grab = () => [Shot(null)];
        _recorder.RecordFrame();
        _grab = () => [Shot("b")];
        _recorder.RecordFrame();

        Assert.Equal(2, _sent.Count);
        Assert.Equal([RREventType.Meta, RREventType.FullSnapshot], _sent[0].Events.Select(e => e.Type));
        Assert.Equal([RREventType.IncrementalSnapshot], _sent[1].Events.Select(e => e.Type));
        Assert.All(_sent, s => Assert.Equal("s1", s.Session));
        Assert.True(_recorder.IsRecording);
    }

    [Fact]
    public void DropsAFrameWhenARemoteConfigIsAppliedRightAfterTheSessionDecision()
    {
        _deciding = () => _generation++; // the decision saw the old config; the new one no longer permits replay
        _grab = () => [Shot("a")];

        _recorder.RecordFrame();

        Assert.Empty(_sent);
    }

    [Fact]
    public void StartsANewFullSnapshotAfterARejectedFrame()
    {
        _grab = () => [Shot("a")];
        _accept = false; // CaptureSnapshot refused it: a config no longer permitting the session was applied meanwhile
        _recorder.RecordFrame();
        _accept = true;
        _grab = () => [Shot("b")];
        _recorder.RecordFrame();

        Assert.Equal(2, _sent.Count);
        Assert.Equal([RREventType.Meta, RREventType.FullSnapshot], _sent[1].Events.Select(e => e.Type));
    }

    [Fact]
    public void DropsAFrameWhenAMaskTurnsOnWhileItIsGrabbed()
    {
        _grab = () =>
        {
            _generation++; // remote config turned a mask on after this frame's masks were computed
            return [Shot("unmasked")];
        };
        _recorder.RecordFrame();
        var segments = _newSegments;
        _grab = () => [Shot("masked")];
        _recorder.RecordFrame();

        var sent = Assert.Single(_sent);
        Assert.Equal([RREventType.Meta, RREventType.FullSnapshot], sent.Events.Select(e => e.Type));
        Assert.Equal(_generation, sent.Generation);
        Assert.True(segments > 0);
    }

    [Fact]
    public void DropsAFrameWhenASegmentResetIsRequestedWhileItIsGrabbed()
    {
        _grab = () => [Shot("a")];
        _recorder.RecordFrame();
        _grab = () =>
        {
            _recorder.ResetSegment();
            return [Shot("b")];
        };
        _recorder.RecordFrame();
        _grab = () => [Shot("c")];
        _recorder.RecordFrame();

        Assert.Equal(2, _sent.Count);
        Assert.Equal([RREventType.Meta, RREventType.FullSnapshot], _sent[1].Events.Select(e => e.Type));
    }

    [Fact]
    public void StopsAndForgetsWindowHashesWhileReplayMustNotRecord()
    {
        _grab = () => [Shot("a")];
        _recorder.RecordFrame();
        var segments = _newSegments;

        _session = null;
        _recorder.RecordFrame();

        Assert.Single(_sent);
        Assert.False(_recorder.IsRecording);
        Assert.Equal(segments + 1, _newSegments);
    }

    [Fact]
    public void StartsANewSessionWithAFullSnapshot()
    {
        _grab = () => [Shot("a")];
        _recorder.RecordFrame();
        _session = "s2";
        _recorder.RecordFrame();

        Assert.Equal("s2", _sent[1].Session);
        Assert.Equal([RREventType.Meta, RREventType.FullSnapshot], _sent[1].Events.Select(e => e.Type));
    }

    [Fact]
    public void SkipsAFrameWhenTheGrabReturnsNull()
    {
        _grab = () => null;
        _recorder.RecordFrame();

        Assert.Empty(_sent);
        Assert.False(_recorder.IsRecording);
    }

    [Fact]
    public void StartsOverAfterAFailedGrab()
    {
        _grab = () => [Shot("a")];
        _recorder.RecordFrame();
        var segments = _newSegments;

        _grab = () => throw new InvalidOperationException("capture failed");
        _recorder.RecordFrame();
        _grab = () => [Shot("a")];
        _recorder.RecordFrame();

        Assert.Equal(segments + 1, _newSegments); // window hashes forgotten, so the pixels are sent again
        Assert.Equal([RREventType.Meta, RREventType.FullSnapshot], _sent[1].Events.Select(e => e.Type));
    }

    [Fact]
    public void StartsANewSegmentWithAFullSnapshotAfterAReset()
    {
        _grab = () => [Shot("a")];
        _recorder.RecordFrame();
        var segments = _newSegments;

        _recorder.ResetSegment();
        _recorder.RecordFrame(); // the same pixels

        Assert.Equal(segments + 1, _newSegments);
        Assert.Equal([RREventType.Meta, RREventType.FullSnapshot], _sent[1].Events.Select(e => e.Type));
    }

    [Fact]
    public void StopThenStartNeverRunsTwoLoopsConcurrently()
    {
        int active = 0, maxActive = 0, restarted = 0;
        var threadsAfterRestart = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
        using var firstGrab = new ManualResetEventSlim();
        _throttle = TimeSpan.FromMilliseconds(100);
        _grab = () =>
        {
            var now = Interlocked.Increment(ref active);
            InterlockedMax(ref maxActive, now);
            if (Volatile.Read(ref restarted) == 1)
            {
                threadsAfterRestart[Environment.CurrentManagedThreadId] = true;
            }
            firstGrab.Set();
            Thread.Sleep(10);
            Interlocked.Decrement(ref active);
            return [];
        };

        _recorder.Start();
        Assert.True(firstGrab.Wait(TimeSpan.FromSeconds(5)));
        _recorder.Stop();
        Volatile.Write(ref restarted, 1);
        _recorder.Start();
        Thread.Sleep(500); // several frames, and past the first loop's wake-up
        _recorder.Stop();

        Assert.Equal(1, maxActive);
        Assert.Single(threadsAfterRestart);
    }

    [Fact]
    public async Task StopWaitsForInFlightGrab()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _grab = () =>
        {
            entered.Set();
            release.Wait();
            return [];
        };
        _recorder.Start();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

        var stop = Task.Run(_recorder.Stop);

        await Task.Delay(200);
        Assert.False(stop.IsCompleted);
        release.Set();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(_recorder.IsRunning);
    }

    [Fact]
    public void SendsTouchesBeforeTheChangesTheyPrecede()
    {
        _grab = () => [Shot("a")];
        _recorder.RecordFrame();
        _recorder.AddTouch(1, 5, 5, RRMouseInteraction.TouchStart, []);
        _now += 500;
        _grab = () => [Shot("b")];
        _recorder.RecordFrame();

        var events = _sent[^1].Events;
        Assert.Equal([RREventType.IncrementalSnapshot, RREventType.IncrementalSnapshot], events.Select(e => e.Type));
        Assert.IsType<RRIncrementalMouseInteractionEvent>(events[0]);
        Assert.True(events[0].Timestamp < events[1].Timestamp);
    }

    [Fact]
    public void KeepsOnlyTheNewestTouchesWhileFramesAreSkipped()
    {
        _grab = () => [Shot("a")];
        _recorder.RecordFrame();
        for (var i = 0; i <= ReplayRecorder.MaxPendingTouches; i++)
        {
            _recorder.AddTouch(1, i % 100, 0, RRMouseInteraction.TouchStart, []);
        }
        _grab = () => [Shot(null)];
        _recorder.RecordFrame();

        var touches = _sent[1].Events.Cast<RRIncrementalMouseInteractionEvent>().ToList();
        Assert.Equal(ReplayRecorder.MaxPendingTouches, touches.Count);
        Assert.Equal(1, ((RRIncrementalMouseInteractionData)touches[0].Data!).X); // the first touch (x = 0) was dropped
    }

    static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    [Fact]
    public void SendsTouchesInSceneCoordinatesExceptOnMasksOrBeforeTheFirstSnapshot()
    {
        _recorder.AddTouch(2, 5, 5, RRMouseInteraction.TouchStart, []); // no snapshot yet
        _grab = () => [Shot("a", 1), new WindowShot(2, new Rect(200, 100, 50, 50), "p")];
        _recorder.RecordFrame();

        _recorder.AddTouch(2, 5, 5, RRMouseInteraction.TouchStart, []);
        _recorder.AddTouch(2, 20, 20, RRMouseInteraction.TouchEnd, [new Rect(10, 10, 20, 20)]); // on a mask
        _recorder.AddTouch(9, 1, 1, RRMouseInteraction.TouchEnd, []); // unknown window
        _grab = () => [Shot(null, 1), new WindowShot(2, new Rect(200, 100, 50, 50), null)];
        _recorder.RecordFrame();

        var touch = (RRIncrementalMouseInteractionEvent)Assert.Single(_sent[1].Events);
        Assert.Equal(new RRIncrementalMouseInteractionData(0, RRMouseInteraction.TouchStart, 205, 105), touch.Data);
    }
}

public class TheTapTracker
{
    [Fact]
    public void TellsTapsFromDrags()
    {
        var taps = new TapTracker();

        taps.Press(1, 100, 100);
        Assert.True(taps.Release(1, 104, 105)); // 9 DIPs: within the slop
        taps.Press(1, 100, 100);
        Assert.False(taps.Release(1, 106, 105)); // 11 DIPs: a drag
        Assert.False(taps.Release(1, 100, 100)); // no press
    }

    [Fact]
    public void TracksPointersSeparatelyAndForgetsThemOnCancel()
    {
        var taps = new TapTracker();
        taps.Press(1, 0, 0);
        taps.Press(2, 50, 50);

        Assert.True(taps.Release(2, 50, 50));
        taps.Cancel();
        Assert.False(taps.Release(1, 0, 0));
    }
}

public class ThePixelBuffer
{
    [Fact]
    public void PaintsScreenRectanglesOpaqueBlackRelativeToTheBufferAndClipsThem()
    {
        const int width = 4, height = 3;
        var pixels = Enumerable.Repeat((byte)200, width * height * 4).ToArray();

        // The buffer sits at (100, 50) on screen; the mask covers columns 3-4 (4 is outside) of rows 1-2.
        PixelBuffer.PaintMasks(pixels, width, height, 100, 50, [new Rect(103, 51, 5, 10)]);

        byte[] Pixel(int x, int y) => pixels.AsSpan(((y * width) + x) * 4, 4).ToArray();
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(3, 1));
        Assert.Equal(new byte[] { 0, 0, 0, 255 }, Pixel(3, 2));
        Assert.Equal(new byte[] { 200, 200, 200, 200 }, Pixel(2, 1));
        Assert.Equal(new byte[] { 200, 200, 200, 200 }, Pixel(3, 0));
    }

    [Fact]
    public void FindsTheContentInsideAPureBlackMarginAndCropsToIt()
    {
        const int width = 5, height = 4;
        var pixels = new byte[width * height * 4]; // all black
        foreach (var (x, y) in new[] { (1, 1), (3, 2) })
        {
            pixels[(((y * width) + x) * 4) + 2] = 9; // a little red
        }

        var content = PixelBuffer.ContentBounds(pixels, width, height);
        var cropped = PixelBuffer.Crop(pixels, width, 1, 1, 3, 2);

        Assert.Equal((1, 1, 3, 2), content);
        Assert.Equal(3 * 2 * 4, cropped.Length);
        Assert.Equal(9, cropped[2]);
        Assert.Equal(9, cropped[(((1 * 3) + 2) * 4) + 2]);
        Assert.Null(PixelBuffer.ContentBounds(new byte[width * height * 4], width, height));
    }

    [Fact]
    public void HashesChangeWithThePixels()
    {
        byte[] a = [1, 2, 3, 4], b = [1, 2, 3, 5];

        Assert.Equal(PixelBuffer.Hash(a), PixelBuffer.Hash([1, 2, 3, 4]));
        Assert.NotEqual(PixelBuffer.Hash(a), PixelBuffer.Hash(b));
    }
}
