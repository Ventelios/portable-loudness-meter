using System;
using System.Runtime.InteropServices;

namespace LoudnessMeter.UI.Interop;

/// <summary>
/// Enforces a minimum client size on a Win32 window.
/// <para>
/// <see cref="Microsoft.UI.Windowing.OverlappedPresenter"/> has no min-size API, so the only
/// way to get a smooth clamp (instead of fighting the user frame by frame from a size-changed
/// callback) is to answer WM_GETMINMAXINFO. Sizes there are window sizes, frame included, so
/// the non-client delta is measured from the live window and added on.
/// </para>
/// </summary>
internal static class WindowSizeLimiter
{
    private const uint WmGetMinMaxInfo = 0x0024;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    private const int GwlExStyle = -20;
    private const long WsExTopmost = 0x00000008;

    /// <summary>Ground truth for the always-on-top flag, straight from the window style.</summary>
    public static bool IsTopmost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        return (GetWindowLongPtr(hwnd, GwlExStyle).ToInt64() & WsExTopmost) != 0;
    }

    // Kept in fields so the delegate cannot be collected while Windows still holds it.
    private static SubclassProc? _proc;
    private static int _minClientWidth = 640;
    private static int _minClientHeight = 480;

    /// <summary>Minimum client size, in physical pixels.</summary>
    public static void Attach(IntPtr hwnd, int clientWidth, int clientHeight)
    {
        if (hwnd == IntPtr.Zero) return;

        _minClientWidth = Math.Max(200, clientWidth);
        _minClientHeight = Math.Max(120, clientHeight);

        if (_proc is null)
        {
            _proc = Handler;
            SetWindowSubclass(hwnd, _proc, (UIntPtr)1, IntPtr.Zero);
        }
    }

    /// <summary>Minimum client size, in physical pixels. Takes effect on the next drag.</summary>
    public static void SetMinimum(int clientWidth, int clientHeight)
    {
        _minClientWidth = Math.Max(200, clientWidth);
        _minClientHeight = Math.Max(120, clientHeight);
    }

    /// <summary>Raw Win32 client size in physical pixels, caption excluded.</summary>
    public static (int Width, int Height) GetClientSize(IntPtr hwnd)
    {
        return GetClientRect(hwnd, out Rect client)
            ? (client.Right - client.Left, client.Bottom - client.Top)
            : (0, 0);
    }

    private static IntPtr Handler(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == WmGetMinMaxInfo && lParam != IntPtr.Zero)
        {
            FrameDelta(hWnd, out int frameWidth, out int frameHeight);

            MinMaxInfo info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            info.MinTrackSize.X = _minClientWidth + frameWidth;
            info.MinTrackSize.Y = _minClientHeight + frameHeight;
            Marshal.StructureToPtr(info, lParam, false);
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    /// <summary>
    /// Non-client extent (borders + caption) of the window as it is right now. Derived from the
    /// live rects rather than hard-coded constants so it stays correct across DPI and theme changes.
    /// </summary>
    private static void FrameDelta(IntPtr hWnd, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (!GetWindowRect(hWnd, out Rect window) || !GetClientRect(hWnd, out Rect client)) return;

        width = Math.Max(0, (window.Right - window.Left) - (client.Right - client.Left));
        height = Math.Max(0, (window.Bottom - window.Top) - (client.Bottom - client.Top));
    }
}
