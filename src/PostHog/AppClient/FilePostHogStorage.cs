using System.Text.Json;

namespace PostHog;

/// <summary>
/// The default <see cref="IPostHogStorage"/>: one JSON file, rewritten atomically on every change.
/// </summary>
public sealed class FilePostHogStorage : IPostHogStorage
{
    readonly string _path;
    readonly object _sync = new();
    readonly Dictionary<string, string> _values;

    /// <summary>Creates a storage that saves to <c>posthog-state.json</c> in <paramref name="directory"/>.</summary>
    /// <param name="directory">The directory. It is created when missing.</param>
    public FilePostHogStorage(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "posthog-state.json");
        _values = Load(_path);
    }

    /// <inheritdoc />
    public string? GetValue(string key)
    {
        lock (_sync)
        {
            return _values.TryGetValue(key, out var value) ? value : null;
        }
    }

    /// <inheritdoc />
    public void SetValue(string key, string? value)
    {
        lock (_sync)
        {
            if (value is null)
            {
                if (!_values.Remove(key))
                {
                    return;
                }
            }
            else
            {
                _values[key] = value;
            }

            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_values));
            if (File.Exists(_path))
            {
                File.Replace(temp, _path, null);
            }
            else
            {
                File.Move(temp, _path);
            }
        }
    }

    static Dictionary<string, string> Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new()
                : new();
        }
        catch (JsonException)
        {
            // A torn or hand-edited file must not stop the app; start with fresh state.
            return new();
        }
    }
}
