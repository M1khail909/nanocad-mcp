using System.Runtime.InteropServices;
using NanoCAD.Contracts;

namespace NanoCADBridge;

internal static class DesktopViewportPixels
{
    private static readonly IntPtr PerMonitorAwareV2 = new(-4);

    internal static (IntPtr Window, CaptureViewportPixels Mapping) Read(IntPtr window, int viewportWidth, int viewportHeight, bool wholeViewport)
    {
        var (logical, physical) = Observe(window);
        if (!wholeViewport)
            return (window, CaptureViewportPixels.Bind(viewportWidth, viewportHeight, logical.Width, logical.Height,
                physical.Width, physical.Height));
        try
        {
            return (window, CaptureViewportPixels.Whole(viewportWidth, viewportHeight, logical.Width, logical.Height,
                physical.Width, physical.Height));
        }
        catch (DomainException error) when (error.Error.code == "CAPTURE_VIEWPORT_UNAVAILABLE")
        {
            // Some hosts give MAPI the document container, including the layout
            // tabs. Only use an exact, uniquely identifiable rendering child.
            var candidate = FindRenderChild(window, viewportWidth, viewportHeight, logical, physical);
            if (candidate.HasValue) return candidate.Value;
            throw;
        }
    }

    private static (IntPtr Window, CaptureViewportPixels Mapping)? FindRenderChild(IntPtr window, int viewportWidth,
        int viewportHeight, ClientRect logical, ClientRect physical)
    {
        (IntPtr Window, CaptureViewportPixels Mapping)? match = null;
        IntPtr child = GetWindow(window, 5); // GW_CHILD
        for (int inspected = 0; child != IntPtr.Zero; inspected++, child = GetWindow(child, 2)) // GW_HWNDNEXT
        {
            if (inspected == 512) return null;
            if (GetParent(child) != window || !IsWindowVisible(child) || !IsHostWindow(child)) continue;
            var (childLogical, childPhysical) = Observe(child);
            if (childPhysical.Left != physical.Left || childPhysical.Top != physical.Top ||
                childLogical.Left != logical.Left || childLogical.Top != logical.Top ||
                childPhysical.Width > physical.Width || childPhysical.Height > physical.Height) continue;
            CaptureViewportPixels mapping;
            try
            {
                mapping = CaptureViewportPixels.Whole(viewportWidth, viewportHeight, childLogical.Width, childLogical.Height,
                    childPhysical.Width, childPhysical.Height);
            }
            catch (DomainException error) when (error.Error.code is "CAPTURE_VIEWPORT_UNAVAILABLE" or "CAPTURE_BOUNDS_UNAVAILABLE")
            { continue; }
            if (match.HasValue) return null;
            match = (child, mapping);
        }
        if (match.HasValue && (Observe(window) != (logical, physical) || GetParent(match.Value.Window) != window || !IsWindowVisible(match.Value.Window)))
            throw Unavailable();
        return match;
    }

    private static bool IsHostWindow(IntPtr window) =>
        GetWindowThreadProcessId(window, out uint pid) != 0 && pid == (uint)Environment.ProcessId;

    private static (ClientRect Logical, ClientRect Physical) Observe(IntPtr window)
    {
        if (!IsHostWindow(window)) throw Unavailable();
        var logical = ReadClientRect(window, GetWindowDpiAwarenessContext(window));
        var physical = ReadClientRect(window, PerMonitorAwareV2);
        if (logical != ReadClientRect(window, GetWindowDpiAwarenessContext(window)) || !IsHostWindow(window))
            throw Unavailable();
        return (logical, physical);
    }

    private readonly record struct ClientRect(int Left, int Top, int Width, int Height);

    private static ClientRect ReadClientRect(IntPtr window, IntPtr awareness)
    {
        IntPtr previous = awareness != IntPtr.Zero ? SetThreadDpiAwarenessContext(awareness) : IntPtr.Zero;
        if (previous == IntPtr.Zero) throw Unavailable();
        try
        {
            if (!GetClientRect(window, out var rect) || rect.Left != 0 || rect.Top != 0) throw Unavailable();
            if (MapWindowPoints(window, IntPtr.Zero, ref rect, 2) == 0 && Marshal.GetLastPInvokeError() != 0)
                throw Unavailable();
            long width = (long)rect.Right - rect.Left, height = (long)rect.Bottom - rect.Top;
            if (width is < 1 or > int.MaxValue || height is < 1 or > int.MaxValue) throw Unavailable();
            return new(rect.Left, rect.Top, (int)width, (int)height);
        }
        finally
        {
            if (SetThreadDpiAwarenessContext(previous) == IntPtr.Zero) throw Unavailable();
        }
    }

    private static DomainException Unavailable() => new("CAPTURE_BOUNDS_UNAVAILABLE",
        "The native drawing window's logical and physical pixel mapping is unavailable.");

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr awareness);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int MapWindowPoints(IntPtr window, IntPtr target, ref Rect rect, uint count);
}
