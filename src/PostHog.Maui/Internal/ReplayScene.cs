using PostHog.Replay;

namespace PostHog.Maui.Internal;

#pragma warning disable CA1812 // Only the Windows recorder creates these today.

/// <summary>One window's screenshot for a frame. <see cref="Base64"/> is null when the pixels did not change.</summary>
/// <param name="Id">A stable id for the window.</param>
/// <param name="Bounds">The window's client area on screen, in device-independent pixels.</param>
/// <param name="Base64">The <c>data:image/jpeg;base64,...</c> image, or null when unchanged since the last frame.</param>
internal sealed record WindowShot(int Id, Rect Bounds, string? Base64);

/// <summary>
/// Puts every app window into one scene at its screen position and turns frames into rrweb events, as
/// posthog-android does per window: meta and a full snapshot first (and whenever the scene's bounding box
/// changes), then mutations that add, update or remove the windows' screenshot wireframes.
/// </summary>
internal sealed class ReplayScene
{
    Dictionary<int, RRWireframe>? _last;
    Rect _box;

    /// <summary>The scene's bounding box on screen, once a full snapshot was sent.</summary>
    public Rect? Box => _last is null ? null : _box;

    /// <summary>Forces meta and a full snapshot on the next frame, for a new session.</summary>
    public void Reset() => _last = null;

    public IReadOnlyList<RREvent> Update(IReadOnlyList<WindowShot> shots, long timestamp, string href)
    {
        var events = new List<RREvent>();
        if (shots.Count == 0)
        {
            return events;
        }

        var box = shots.Select(s => s.Bounds).Aggregate((a, b) => a.Union(b));
        var full = _last is null || box != _box;
        var wireframes = new Dictionary<int, RRWireframe>();
        foreach (var shot in shots)
        {
            var base64 = shot.Base64 ?? (_last is not null && _last.TryGetValue(shot.Id, out var previous) ? previous.Base64 : null);
            if (base64 is null)
            {
                return []; // an unchanged window we never sent: wait for a frame with pixels
            }
            wireframes[shot.Id] = new RRWireframe(
                shot.Id,
                (int)Math.Round(shot.Bounds.X - box.X),
                (int)Math.Round(shot.Bounds.Y - box.Y),
                (int)Math.Round(shot.Bounds.Width),
                (int)Math.Round(shot.Bounds.Height),
                "screenshot",
                base64);
        }

        if (full)
        {
            events.Add(new RRMetaEvent((int)Math.Round(box.Width), (int)Math.Round(box.Height), timestamp, href));
            events.Add(new RRFullSnapshotEvent(wireframes.Values.ToList(), 0, 0, timestamp));
        }
        else
        {
            var adds = wireframes.Values.Where(w => !_last!.ContainsKey(w.Id)).Select(w => new RRMutatedNode(w)).ToList();
            var updates = wireframes.Values.Where(w => _last!.TryGetValue(w.Id, out var old) && old != w).Select(w => new RRMutatedNode(w)).ToList();
            var removes = _last!.Keys.Where(id => !wireframes.ContainsKey(id)).Select(id => new RRRemovedNode(id)).ToList();
            if (adds.Count + updates.Count + removes.Count > 0)
            {
                events.Add(new RRIncrementalSnapshotEvent(
                    new RRIncrementalMutationData(
                        adds.Count > 0 ? adds : null,
                        removes.Count > 0 ? removes : null,
                        updates.Count > 0 ? updates : null),
                    timestamp));
            }
        }

        _last = wireframes;
        _box = box;
        return events;
    }

    /// <summary>Maps a point in a window's client area (DIPs) to scene coordinates.</summary>
    public bool TryMapToScene(int windowId, double x, double y, out int sceneX, out int sceneY)
    {
        sceneX = sceneY = 0;
        if (_last is null || !_last.TryGetValue(windowId, out var wireframe))
        {
            return false;
        }
        sceneX = (int)Math.Round(wireframe.X + x);
        sceneY = (int)Math.Round(wireframe.Y + y);
        return true;
    }
}
#pragma warning restore CA1812
