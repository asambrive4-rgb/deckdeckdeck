// 역할: 여러 모니터와 혼합 DPI 환경에서 창 및 플로팅 오버레이가 활성 화면 경계 안에 정확히 배치되도록 최적 좌표를 계산합니다.
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using FormsScreen = System.Windows.Forms.Screen;
using WpfWindow = System.Windows.Window;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public sealed class WindowPlacementResolver
{
    public const double DefaultMargin = 24;

    private const double MinimumVisibleSize = 48;
    private const int MdtEffectiveDpi = 0;

    internal static Rect GetActiveMonitorWorkArea(WpfWindow? referenceWindow = null)
    {
        try
        {
            var hMonitor = ResolveActiveMonitorHandle(referenceWindow);
            if (hMonitor != IntPtr.Zero)
            {
                var info = new User32.MonitorInfo { CbSize = Marshal.SizeOf<User32.MonitorInfo>() };
                if (User32.GetMonitorInfo(hMonitor, ref info))
                {
                    var (scaleX, scaleY) = GetMonitorDpiScale(hMonitor, referenceWindow);
                    return new Rect(
                        info.RcWork.Left / scaleX,
                        info.RcWork.Top / scaleY,
                        (info.RcWork.Right - info.RcWork.Left) / scaleX,
                        (info.RcWork.Bottom - info.RcWork.Top) / scaleY);
                }
            }
        }
        catch
        {
            // Fall back to primary work area if monitor query fails.
        }

        return SystemParameters.WorkArea;
    }

    private static IntPtr ResolveActiveMonitorHandle(WpfWindow? referenceWindow)
    {
        if (User32.GetCursorPos(out var cursor))
        {
            var fromCursor = User32.MonitorFromPoint(cursor, Win32Constants.MonitorDefaultToNearest);
            if (fromCursor != IntPtr.Zero)
            {
                return fromCursor;
            }
        }

        var foreground = User32.GetForegroundWindow();
        if (foreground != IntPtr.Zero)
        {
            var fromForeground = User32.MonitorFromWindow(foreground, Win32Constants.MonitorDefaultToNearest);
            if (fromForeground != IntPtr.Zero)
            {
                return fromForeground;
            }
        }

        if (referenceWindow is not null)
        {
            var hwnd = new WindowInteropHelper(referenceWindow).Handle;
            if (hwnd != IntPtr.Zero)
            {
                return User32.MonitorFromWindow(hwnd, Win32Constants.MonitorDefaultToNearest);
            }
        }

        return IntPtr.Zero;
    }

    private static (double ScaleX, double ScaleY) GetMonitorDpiScale(IntPtr hMonitor, WpfWindow? referenceWindow)
    {
        if (hMonitor != IntPtr.Zero
            && User32.GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out var dpiX, out var dpiY) == 0
            && dpiX > 0
            && dpiY > 0)
        {
            return (dpiX / 96.0, dpiY / 96.0);
        }

        if (referenceWindow is not null)
        {
            var matrix = PresentationSource.FromVisual(referenceWindow)?.CompositionTarget?.TransformToDevice;
            if (matrix is { M11: > 0, M22: > 0 })
            {
                return (matrix.Value.M11, matrix.Value.M22);
            }
        }

        return (1.0, 1.0);
    }

    public WindowPlacement ResolveForWindow(
        WpfWindow window,
        AppSettings settings,
        IntPtr fallbackWindowHandle)
    {
        var workAreas = GetWorkAreas(window);
        var fallbackWorkArea = fallbackWindowHandle == IntPtr.Zero
            ? null
            : ToWorkArea(FormsScreen.FromHandle(fallbackWindowHandle), GetTransformFromDevice(window));

        return Resolve(settings, GetWindowWidth(window), GetWindowHeight(window), workAreas, fallbackWorkArea);
    }

    public string GetScreenDeviceName(WpfWindow window)
    {
        var handle = new WindowInteropHelper(window).Handle;

        return handle == IntPtr.Zero
            ? string.Empty
            : FormsScreen.FromHandle(handle).DeviceName;
    }

    public static WindowPlacement Resolve(
        AppSettings settings,
        double windowWidth,
        double windowHeight,
        IReadOnlyList<WindowWorkArea> workAreas,
        WindowWorkArea? fallbackWorkArea = null)
    {
        if (workAreas.Count == 0)
        {
            return new WindowPlacement(0, 0, string.Empty);
        }

        if (settings.LastWindowLeft is { } savedLeft
            && settings.LastWindowTop is { } savedTop
            && !IsUnsetOrWpfManualOrigin(savedLeft, savedTop)
            && !IsLikelyShellFirstCorruption(savedLeft, savedTop, workAreas)
            && workAreas.FirstOrDefault(workArea =>
                IsPlacementVisible(savedLeft, savedTop, windowWidth, windowHeight, workArea)) is { } savedWorkArea)
        {
            return new WindowPlacement(savedLeft, savedTop, savedWorkArea.DeviceName);
        }

        return CreateDefaultBottomRight(workAreas, fallbackWorkArea, windowWidth, windowHeight);
    }

    private static WindowPlacement CreateDefaultBottomRight(
        IReadOnlyList<WindowWorkArea> workAreas,
        WindowWorkArea? fallbackWorkArea,
        double windowWidth,
        double windowHeight)
    {
        var defaultWorkArea = fallbackWorkArea
            ?? workAreas.FirstOrDefault(workArea => workArea.IsPrimary)
            ?? workAreas[0];
        var left = Math.Max(
            defaultWorkArea.Left + DefaultMargin,
            defaultWorkArea.Right - windowWidth - DefaultMargin);
        var top = Math.Max(
            defaultWorkArea.Top + DefaultMargin,
            defaultWorkArea.Bottom - windowHeight - DefaultMargin);

        return new WindowPlacement(left, top, defaultWorkArea.DeviceName);
    }

    private static IReadOnlyList<WindowWorkArea> GetWorkAreas(WpfWindow window)
    {
        var transformFromDevice = GetTransformFromDevice(window);

        return FormsScreen.AllScreens
            .Select(screen => ToWorkArea(screen, transformFromDevice))
            .ToArray();
    }

    private static WindowWorkArea ToWorkArea(FormsScreen screen, Matrix fallbackTransformFromDevice)
    {
        var area = screen.WorkingArea;
        var centerPoint = new User32.Point
        {
            X = area.Left + (area.Width / 2),
            Y = area.Top + (area.Height / 2)
        };
        var hMonitor = User32.MonitorFromPoint(centerPoint, Win32Constants.MonitorDefaultToNearest);
        if (hMonitor != IntPtr.Zero
            && User32.GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out var dpiX, out var dpiY) == 0
            && dpiX > 0
            && dpiY > 0)
        {
            var scaleX = dpiX / 96.0;
            var scaleY = dpiY / 96.0;
            return new WindowWorkArea(
                screen.DeviceName,
                area.Left / scaleX,
                area.Top / scaleY,
                area.Width / scaleX,
                area.Height / scaleY,
                screen.Primary);
        }

        var topLeft = fallbackTransformFromDevice.Transform(new Point(area.Left, area.Top));
        var bottomRight = fallbackTransformFromDevice.Transform(new Point(area.Right, area.Bottom));

        return new WindowWorkArea(
            screen.DeviceName,
            topLeft.X,
            topLeft.Y,
            bottomRight.X - topLeft.X,
            bottomRight.Y - topLeft.Y,
            screen.Primary);
    }

    private static Matrix GetTransformFromDevice(WpfWindow window)
    {
        return PresentationSource.FromVisual(window)?.CompositionTarget?.TransformFromDevice
            ?? Matrix.Identity;
    }

    private static double GetWindowWidth(WpfWindow window) =>
        window.ActualWidth > 0
            ? window.ActualWidth
            : double.IsNaN(window.Width) || window.Width <= 0 ? window.MinWidth : window.Width;

    private static double GetWindowHeight(WpfWindow window) =>
        window.ActualHeight > 0
            ? window.ActualHeight
            : double.IsNaN(window.Height) || window.Height <= 0 ? window.MinHeight : window.Height;

    private static bool IsPlacementVisible(
        double left,
        double top,
        double windowWidth,
        double windowHeight,
        WindowWorkArea workArea)
    {
        var visibleWidth = Math.Min(left + windowWidth, workArea.Right) - Math.Max(left, workArea.Left);
        var visibleHeight = Math.Min(top + windowHeight, workArea.Bottom) - Math.Max(top, workArea.Top);

        return visibleWidth >= Math.Min(windowWidth, MinimumVisibleSize)
            && visibleHeight >= Math.Min(windowHeight, MinimumVisibleSize);
    }

    /// <summary>
    /// Delegates to <see cref="WindowPlacementRules.IsUnsetOrWpfManualOrigin"/>.
    /// Kept for existing Infrastructure call sites and tests.
    /// </summary>
    internal static bool IsUnsetOrWpfManualOrigin(double left, double top) =>
        WindowPlacementRules.IsUnsetOrWpfManualOrigin(left, top);

    /// <summary>
    /// Shell-first startup could leave the window near the primary work-area top-left and save that
    /// (e.g. 130,130). WPF Manual default is on the primary origin, not other monitors.
    /// </summary>
    internal static bool IsLikelyShellFirstCorruption(
        double left,
        double top,
        IReadOnlyList<WindowWorkArea> workAreas)
    {
        if (workAreas.Count == 0)
        {
            return false;
        }

        // Only primary: secondary top-left (e.g. 1920+x) must still be a valid user save.
        var band = WindowPlacementRules.ShellFirstTopLeftBand;
        var primary = workAreas.FirstOrDefault(workArea => workArea.IsPrimary) ?? workAreas[0];
        return left >= primary.Left - WindowPlacementRules.UnsetOriginEpsilon
            && left <= primary.Left + band
            && top >= primary.Top - WindowPlacementRules.UnsetOriginEpsilon
            && top <= primary.Top + band;
    }
}

public sealed record WindowPlacement(double Left, double Top, string ScreenDeviceName);

public sealed record WindowWorkArea(
    string DeviceName,
    double Left,
    double Top,
    double Width,
    double Height,
    bool IsPrimary = false)
{
    public double Right => Left + Width;

    public double Bottom => Top + Height;
}
