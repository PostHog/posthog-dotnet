using Microsoft.Maui.Graphics;
using PostHog.Maui.Internal;
using PostHog.Replay;

namespace PostHogMauiTests;

public class TheReplayScene
{
    [Fact]
    public void StartsWithMetaAndAFullSnapshotOfEveryWindowInItsBoundingBox()
    {
        var scene = new ReplayScene();

        var events = scene.Update(
            [new WindowShot(1, new Rect(100, 50, 800, 600), "a"), new WindowShot(2, new Rect(1000, 100, 400, 300), "b")],
            1,
            "https://app/x");

        Assert.Equal([RREventType.Meta, RREventType.FullSnapshot], events.Select(e => e.Type));
        var meta = (Dictionary<string, object>)events[0].Data!;
        Assert.Equal(1300, meta["width"]);
        Assert.Equal(600, meta["height"]);
        var wireframes = (IReadOnlyList<RRWireframe>)((Dictionary<string, object>)events[1].Data!)["wireframes"];
        Assert.Equal(new RRWireframe(1, 0, 0, 800, 600, "screenshot", "a"), wireframes[0]);
        Assert.Equal(new RRWireframe(2, 900, 50, 400, 300, "screenshot", "b"), wireframes[1]);
    }

    [Fact]
    public void SendsNothingWhenNothingChanged()
    {
        var scene = new ReplayScene();
        scene.Update([new WindowShot(1, new Rect(0, 0, 10, 10), "a")], 1, "h");

        Assert.Empty(scene.Update([new WindowShot(1, new Rect(0, 0, 10, 10), null)], 2, "h"));
    }

    [Fact]
    public void SendsChangedPixelsAsAnUpdate()
    {
        var scene = new ReplayScene();
        scene.Update([new WindowShot(1, new Rect(0, 0, 10, 10), "a")], 1, "h");

        var events = scene.Update([new WindowShot(1, new Rect(0, 0, 10, 10), "b")], 2, "h");

        var mutation = (RRIncrementalMutationData)Assert.Single(events).Data!;
        Assert.Equal("b", Assert.Single(mutation.Updates!).Wireframe.Base64);
        Assert.Null(mutation.Adds);
        Assert.Null(mutation.Removes);
    }

    [Fact]
    public void AddsAndRemovesWindowsInsideTheSameBox()
    {
        var scene = new ReplayScene();
        scene.Update([new WindowShot(1, new Rect(0, 0, 100, 100), "a"), new WindowShot(2, new Rect(10, 10, 20, 20), "b")], 1, "h");

        var events = scene.Update([new WindowShot(1, new Rect(0, 0, 100, 100), null), new WindowShot(3, new Rect(50, 50, 20, 20), "c")], 2, "h");

        var mutation = (RRIncrementalMutationData)Assert.Single(events).Data!;
        Assert.Equal(3, Assert.Single(mutation.Adds!).Wireframe.Id);
        Assert.Equal(2, Assert.Single(mutation.Removes!).Id);
        Assert.Null(mutation.Updates);
    }

    [Fact]
    public void StartsOverWhenTheBoxChangesOrAfterReset()
    {
        var scene = new ReplayScene();
        scene.Update([new WindowShot(1, new Rect(0, 0, 100, 100), "a")], 1, "h");

        Assert.Equal(
            [RREventType.Meta, RREventType.FullSnapshot],
            scene.Update([new WindowShot(1, new Rect(0, 0, 200, 100), null)], 2, "h").Select(e => e.Type));

        scene.Reset();
        Assert.Empty(scene.Update([new WindowShot(1, new Rect(0, 0, 200, 100), null)], 3, "h")); // no pixels to start from
        Assert.Equal(2, scene.Update([new WindowShot(1, new Rect(0, 0, 200, 100), "z")], 4, "h").Count);
    }

    [Fact]
    public void MapsWindowPointsToTheScene()
    {
        var scene = new ReplayScene();
        Assert.False(scene.TryMapToScene(2, 5, 5, out _, out _));
        scene.Update([new WindowShot(1, new Rect(100, 100, 50, 50), "a"), new WindowShot(2, new Rect(300, 120, 50, 50), "b")], 1, "h");

        Assert.True(scene.TryMapToScene(2, 5, 6, out var x, out var y));
        Assert.Equal((205, 26), (x, y));
    }
}
