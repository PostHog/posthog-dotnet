using System.Reflection;

namespace DeviceTests.Maui;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp() => MauiApp.CreateBuilder().UseMauiApp<App>().Build();
}

public sealed class App : Application
{
    protected override Window CreateWindow(IActivationState? activationState) =>
        new(new HostPage()) { Title = "PostHog MAUI device tests", Width = 900, Height = 700 };
}

/// <summary>The page the tests put their content on. Starts the run once it's on screen.</summary>
public sealed class HostPage : ContentPage
{
    bool _started;

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (!_started)
        {
            _started = true;
            _ = Task.Run(DeviceRunner.RunAndExitAsync);
        }
    }
}

/// <summary>
/// Runs every <c>[Fact]</c> in this assembly one at a time on a background thread (tests drive the UI through
/// <see cref="MainThread"/>), prints <c>DEVICE-TESTS: PASS|FAIL ...</c> lines and a <c>DONE</c> summary, writes them
/// to a results file, and exits with 1 when a test failed. Sequential on purpose: the tests share one window.
/// </summary>
public static class DeviceRunner
{
    static readonly List<string> Lines = [];

    public static async Task RunAndExitAsync()
    {
        await Task.Delay(1500); // let the window settle
        int passed = 0, failed = 0;
        var tests = typeof(DeviceRunner).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false })
            .SelectMany(t => t.GetMethods().Where(m => m.GetCustomAttribute<FactAttribute>() is { Skip: null }).Select(m => (Type: t, Method: m)))
            .OrderBy(t => t.Type.Name, StringComparer.Ordinal)
            .ThenBy(t => t.Method.Name, StringComparer.Ordinal);
        foreach (var (type, method) in tests)
        {
            var name = $"{type.Name}.{method.Name}";
            try
            {
                var instance = Activator.CreateInstance(type);
                if (method.Invoke(instance, null) is Task task)
                {
                    await task.WaitAsync(TimeSpan.FromSeconds(60));
                }
                passed++;
                Report($"PASS {name}");
            }
#pragma warning disable CA1031 // Any failure fails the test, not the run.
            catch (Exception e)
#pragma warning restore CA1031
            {
                failed++;
                var error = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
                Report($"FAIL {name}: {error.GetType().Name}: {error.Message.ReplaceLineEndings(" ")}");
            }
        }
        Report($"DONE passed={passed} failed={failed}");
        File.WriteAllLines(ResultsPath, Lines);
        Environment.Exit(failed == 0 ? 0 : 1);
    }

    /// <summary>Windows: <c>DEVICE_TESTS_RESULTS</c> or the temp folder. Android: the app's data folder.</summary>
    static string ResultsPath =>
        Environment.GetEnvironmentVariable("DEVICE_TESTS_RESULTS")
        ?? Path.Combine(OperatingSystem.IsAndroid() ? FileSystem.AppDataDirectory : Path.GetTempPath(), "posthog-maui-device-tests.txt");

    static void Report(string line)
    {
        Lines.Add(line);
#if ANDROID
        Android.Util.Log.Info("DEVICE-TESTS", line);
#else
        Console.WriteLine("DEVICE-TESTS: " + line);
#endif
    }
}
