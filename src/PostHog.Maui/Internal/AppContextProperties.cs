using PostHog.Maui.Versioning;

namespace PostHog.Maui.Internal;

internal static class AppContextProperties
{
    /// <summary>The app and device context sent with every event, named as the mobile SDKs name it.</summary>
    public static Dictionary<string, object> Collect()
    {
        var properties = new Dictionary<string, object>
        {
            ["$lib"] = "posthog-maui",
            ["$lib_version"] = VersionConstants.Version,
        };
        TryAdd(properties, "$app_name", () => AppInfo.Current.Name);
        TryAdd(properties, "$app_version", () => AppInfo.Current.VersionString);
        TryAdd(properties, "$app_build", () => AppInfo.Current.BuildString);
        TryAdd(properties, "$app_namespace", () => AppInfo.Current.PackageName);
        TryAdd(properties, "$os", () => OsName(DeviceInfo.Current.Platform));
        TryAdd(properties, "$os_version", () => DeviceInfo.Current.VersionString);
        TryAdd(properties, "$device_manufacturer", () => DeviceInfo.Current.Manufacturer);
        TryAdd(properties, "$device_model", () => DeviceInfo.Current.Model);
        TryAdd(properties, "$device_type", () => DeviceInfo.Current.Idiom == DeviceIdiom.Phone ? "Mobile"
            : DeviceInfo.Current.Idiom == DeviceIdiom.Tablet ? "Tablet"
            : "Desktop");
        var (width, height) = ScreenSize();
        if (width > 0 && height > 0)
        {
            // Device-independent pixels, as posthog-js (CSS pixels) and posthog-android report them.
            properties["$screen_width"] = width;
            properties["$screen_height"] = height;
        }
        return properties;
    }

    static (int Width, int Height) ScreenSize()
    {
#if WINDOWS
        // MAUI's DeviceDisplay reports 0 on Windows until a window exists, and the client starts before that.
        var scale = Platforms.Windows.NativeMethods.Scale(Platforms.Windows.NativeMethods.GetDpiForSystem());
        return ((int)Math.Round(Platforms.Windows.NativeMethods.GetSystemMetrics(0) / scale),
                (int)Math.Round(Platforms.Windows.NativeMethods.GetSystemMetrics(1) / scale));
#else
        try
        {
            var display = DeviceDisplay.Current.MainDisplayInfo;
            return ((int)Math.Round(display.Width / display.Density), (int)Math.Round(display.Height / display.Density));
        }
#pragma warning disable CA1031 // Not implemented off-platform.
        catch (Exception)
#pragma warning restore CA1031
        {
            return (0, 0);
        }
#endif
    }

    static string OsName(DevicePlatform platform) =>
        platform == DevicePlatform.WinUI ? "Windows"
        : platform == DevicePlatform.MacCatalyst ? "macOS"
        : platform.ToString();

    static void TryAdd(Dictionary<string, object> properties, string key, Func<object?> value)
    {
        try
        {
            if (value() is { } v && v is not "")
            {
                properties[key] = v;
            }
        }
#pragma warning disable CA1031 // Essentials throws NotImplementedInReferenceAssemblyException off-platform; skip the property.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }
}
