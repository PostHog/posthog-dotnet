namespace PostHog;

/// <summary>
/// A queue of JSON documents, one file each, so queued events survive offline periods and restarts.
/// File names sort by enqueue order. When full, the oldest file is dropped, as posthog-android does.
/// </summary>
internal sealed class FileQueue
{
    readonly string _directory;
    readonly int _maxCount;
    readonly object _sync = new();
    readonly List<string> _files;
    long _sequence;

    public FileQueue(string directory, int maxCount)
    {
        _directory = directory;
        _maxCount = Math.Max(1, maxCount);
        _sequence = DateTimeOffset.UtcNow.UtcTicks;
        try
        {
            Directory.CreateDirectory(directory);
            foreach (var temp in Directory.GetFiles(directory, "*.tmp"))
            {
                TryDelete(temp);
            }
            _files = Directory.GetFiles(directory, "*.json").OrderBy(f => f, StringComparer.Ordinal).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Start empty; Enqueue throws to the client, which logs it.
            _files = [];
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _files.Count;
            }
        }
    }

    /// <summary>Writes one item. Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the disk refuses it.</summary>
    public void Enqueue(string json)
    {
        lock (_sync)
        {
            // Ticks keep order across restarts; the counter keeps it within one tick.
            _sequence = Math.Max(_sequence + 1, DateTimeOffset.UtcNow.UtcTicks);
            var path = Path.Combine(_directory, $"{_sequence:D20}.json");
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path);
            _files.Add(path);
            while (_files.Count > _maxCount)
            {
                TryDelete(_files[0]);
                _files.RemoveAt(0);
            }
        }
    }

    /// <summary>Returns up to <paramref name="max"/> of the oldest items, without removing them.</summary>
    public IReadOnlyList<(string Path, string Json)> Peek(int max)
    {
        string[] paths;
        lock (_sync)
        {
            paths = _files.Take(max).ToArray();
        }

        var result = new List<(string, string)>(paths.Length);
        foreach (var path in paths)
        {
            try
            {
                result.Add((path, File.ReadAllText(path)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Remove([path]); // unreadable: drop it so it can't block the queue
            }
        }
        return result;
    }

    public void Remove(IEnumerable<string> paths)
    {
        lock (_sync)
        {
            foreach (var path in paths)
            {
                if (_files.Remove(path))
                {
                    TryDelete(path);
                }
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            Remove(_files.ToArray());
        }
    }

    static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
