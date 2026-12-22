using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using PostHog;

namespace UnitTests.Fakes;

/// <summary>Records every request a <see cref="PostHogAppClient"/> makes and answers with a configurable status.</summary>
internal sealed class RecordingHandler : HttpMessageHandler
{
    public List<(string Path, string Body)> Requests { get; } = [];

    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

    public Exception? Throw { get; set; }

    public string RemoteConfig { get; set; } = "{}";

    public List<string> UserAgents { get; } = [];

    public List<Uri> Uris { get; } = [];

    /// <summary>When set, requests wait for it before answering.</summary>
    public Task? Gate { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
#pragma warning disable CA2016 // netcoreapp3.1 has no overload taking a token.
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
#pragma warning restore CA2016
        lock (Requests)
        {
            Requests.Add((request.RequestUri!.AbsolutePath, body));
            UserAgents.Add(request.Headers.UserAgent.ToString());
            Uris.Add(request.RequestUri);
        }
        if (Gate is not null)
        {
            await Gate;
        }
        if (Throw is not null)
        {
            throw Throw;
        }
        var content = request.Method == HttpMethod.Get ? RemoteConfig : "{\"status\":1}";
        return new HttpResponseMessage(Status) { Content = new StringContent(content) };
    }

    /// <summary>Every event sent to <c>/batch</c>.</summary>
    public List<JsonElement> BatchEvents()
    {
        lock (Requests)
        {
            return Requests.Where(r => r.Path == "/batch")
                .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("batch").EnumerateArray().Select(e => e.Clone()).ToList())
                .ToList();
        }
    }
}

/// <summary>An in-memory <see cref="IPostHogStorage"/> that can fail like a full or locked disk.</summary>
#pragma warning disable CA1812 // UnitTests.Maui links this file without using it.
internal sealed class MemoryStorage : IPostHogStorage
#pragma warning restore CA1812
{
    public Dictionary<string, string> Values { get; } = [];

    public bool Throw { get; set; }

    /// <summary>Runs before each write, with the key.</summary>
    public Action<string>? OnSet { get; set; }

    public string? GetValue(string key) =>
        Throw ? throw new IOException("disk") : Values.TryGetValue(key, out var value) ? value : null;

    public void SetValue(string key, string? value)
    {
        if (Throw)
        {
            throw new UnauthorizedAccessException("disk");
        }
        OnSet?.Invoke(key);
        if (value is null)
        {
            Values.Remove(key);
        }
        else
        {
            Values[key] = value;
        }
    }
}

/// <summary>A <see cref="PostHogAppClient"/> in a temp directory with a fake clock and a recording handler.</summary>
internal sealed class AppClientHarness : IDisposable
{
    public AppClientHarness(string? directory = null, Action<PostHogAppOptions>? configure = null, IPostHogStorage? storage = null, ILoggerFactory? loggerFactory = null)
    {
        Directory = directory ?? Path.Combine(Path.GetTempPath(), "posthog-tests", Guid.NewGuid().ToString("N"));
        Options = new PostHogAppOptions
        {
            ProjectToken = "phc_test",
            StorageDirectory = Directory,
            FlushAt = 10_000,
            FlushInterval = TimeSpan.FromHours(1),
            HeatmapFlushInterval = TimeSpan.FromHours(1),
            ShutdownFlushTimeout = TimeSpan.FromSeconds(2),
            Storage = storage,
        };
        configure?.Invoke(Options);
        Client = new PostHogAppClient(Options, Handler, Time, loggerFactory);
    }

    public string Directory { get; }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));

    public RecordingHandler Handler { get; } = new();

    public PostHogAppOptions Options { get; }

    public PostHogAppClient Client { get; }

    /// <summary>A second client on the same directory, like the app's next start.</summary>
    public AppClientHarness Restart(Action<PostHogAppOptions>? configure = null)
    {
        Client.Dispose();
        return new AppClientHarness(Directory, configure);
    }

    public async Task<List<JsonElement>> FlushAndGetEventsAsync()
    {
        await Client.FlushAsync();
        return Handler.BatchEvents();
    }

    public void Dispose() => Client.Dispose();
}

internal static class UuidV7Assert
{
    /// <summary>posthog-js rejects bootstrapped session ids that are not UUIDv7 or whose timestamp is in the future.</summary>
    public static void IsUuidV7At(string? id, DateTimeOffset now)
    {
        Assert.NotNull(id);
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", id);
        var ms = Convert.ToInt64(id!.Replace("-", "", StringComparison.Ordinal).Substring(0, 12), 16);
        Assert.Equal(now.ToUnixTimeMilliseconds(), ms);
    }
}
