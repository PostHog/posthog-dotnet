using System.Runtime.InteropServices;

namespace PostHog.Maui.Platforms.Windows;

internal static partial class NativeMethods
{
    public const uint PwRenderFullContent = 0x2;
    const uint GaRootOwner = 3;

    /// <summary>Physical pixels per DIP for a DPI from <c>GetDpiForWindow</c>/<c>GetDpiForSystem</c>, which return 0 on failure.</summary>
    public static double Scale(uint dpi) => dpi == 0 ? 1 : dpi / 96.0;

    /// <summary>
    /// The visible top-level windows of this process whose root owner is <paramref name="owner"/>: the popup windows
    /// WinUI opens for menus, flyouts and drop-downs. Top-most first. <c>EnumWindows</c>, unlike a
    /// <c>FindWindowEx</c> loop, can't loop forever or skip windows while the Z-order changes.
    /// </summary>
    public static unsafe List<IntPtr> OwnedPopups(IntPtr owner)
    {
        GetWindowThreadProcessId(owner, out var processId);
        var search = new PopupSearch(owner, processId, []);
        var handle = GCHandle.Alloc(search);
        try
        {
            EnumWindows(&CollectPopup, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        return search.Popups;
    }

    sealed record PopupSearch(IntPtr Owner, uint ProcessId, List<IntPtr> Popups);

    [UnmanagedCallersOnly]
    static int CollectPopup(IntPtr hwnd, IntPtr state)
    {
        var search = (PopupSearch)GCHandle.FromIntPtr(state).Target!;
        if (hwnd != search.Owner
            && GetAncestor(hwnd, GaRootOwner) == search.Owner
            && GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid == search.ProcessId
            && IsWindowVisible(hwnd)
            && GetClientRect(hwnd, out var client) && client.Right > 0 && client.Bottom > 0)
        {
            search.Popups.Add(hwnd);
        }
        return 1; // keep enumerating
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumWindows(delegate* unmanaged<IntPtr, IntPtr, int> callback, IntPtr state);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    private static partial IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetClientRect(IntPtr hwnd, out NativeRect rect);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ClientToScreen(IntPtr hwnd, ref NativePoint point);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(IntPtr hwnd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsIconic(IntPtr hwnd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(IntPtr hwnd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForSystem();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll")]
    public static partial int GetSystemMetrics(int index);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("gdi32.dll")]
    public static partial IntPtr CreateCompatibleDC(IntPtr hdc);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("gdi32.dll")]
    public static partial IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("gdi32.dll")]
    public static partial IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteObject(IntPtr obj);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteDC(IntPtr hdc);
}
