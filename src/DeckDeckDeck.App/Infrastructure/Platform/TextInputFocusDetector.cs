// 역할: 저수준 키보드 훅을 지연시키지 않으면서 Win32 포커스 판별과 비동기 UI Automation 캐시로 텍스트 입력창 포커스 여부를 빠르게 감지합니다.
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public sealed class TextInputFocusDetector : ITextInputFocusDetector
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan StaleCacheMaxAge = TimeSpan.FromMilliseconds(1500);

    private readonly object _cacheSync = new();
    private IntPtr _cachedFocusWindow;
    private bool _cachedIsTextInput;
    private long _cachedTimestampMs;
    private int _probeInFlight;

    public bool IsTextInputFocused()
    {
        // 1단계: WPF 애플리케이션 내부(본 앱)의 입력창 포커스 여부를 즉시 검사한다.
        if (IsWpfTextInputFocused())
        {
            return true;
        }

        // 2단계: Win32 GetGUIThreadInfo 기반 초고속 로컬 판별 (<0.05ms, 크로스 프로세스 COM 대기 없음).
        var foregroundHwnd = User32.GetForegroundWindow();
        if (foregroundHwnd == IntPtr.Zero)
        {
            return false;
        }

        var focusHwnd = TryGetFocusedChildHandle(foregroundHwnd);
        var effectiveHwnd = focusHwnd != IntPtr.Zero ? focusHwnd : foregroundHwnd;

        if (LooksLikeNativeTextInputWindow(effectiveHwnd))
        {
            return true;
        }

        // 3단계: 브라우저/Electron 등 커스텀 렌더링 입력창은 비동기 UIA 캐시로 판별해
        // WH_KEYBOARD_LL 훅이 Windows 300ms 제한에 걸려 강제 해제되는 현상을 원천 차단한다.
        var now = Environment.TickCount64;
        bool hasFreshCache;
        bool cachedResult;
        lock (_cacheSync)
        {
            var sameWindow = _cachedFocusWindow == effectiveHwnd;
            var ageMs = now - _cachedTimestampMs;
            hasFreshCache = sameWindow && ageMs <= (long)CacheTtl.TotalMilliseconds;
            // 브라우저처럼 동일 핸들 안에서 포커스가 바뀌는 경우 너무 오래된(1.5초 초과) 캐시는 신뢰하지 않는다.
            cachedResult = sameWindow && ageMs <= (long)StaleCacheMaxAge.TotalMilliseconds && _cachedIsTextInput;
        }

        if (!hasFreshCache)
        {
            ScheduleBackgroundUiaProbe(effectiveHwnd);
        }

        return cachedResult;
    }

    private void ScheduleBackgroundUiaProbe(IntPtr targetHwnd)
    {
        if (Interlocked.CompareExchange(ref _probeInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var isTextInput = ProbeAutomationFocusSafely();
                lock (_cacheSync)
                {
                    _cachedFocusWindow = targetHwnd;
                    _cachedIsTextInput = isTextInput;
                    _cachedTimestampMs = Environment.TickCount64;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _probeInFlight, 0);
            }
        });
    }

    private static bool ProbeAutomationFocusSafely()
    {
        try
        {
            var focusedElement = AutomationElement.FocusedElement;
            return focusedElement is not null && IsAutomationTextInputElement(focusedElement);
        }
        catch
        {
            return false;
        }
    }

    private static IntPtr TryGetFocusedChildHandle(IntPtr foregroundHwnd)
    {
        var threadId = User32.GetWindowThreadProcessId(foregroundHwnd, out _);
        if (threadId == 0)
        {
            return IntPtr.Zero;
        }

        var info = new User32.GuiThreadInfo
        {
            CbSize = Marshal.SizeOf<User32.GuiThreadInfo>()
        };

        return User32.GetGUIThreadInfo(threadId, ref info)
            ? info.HwndFocus
            : IntPtr.Zero;
    }

    private static bool LooksLikeNativeTextInputWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var buffer = new StringBuilder(128);
        var length = User32.GetClassName(hwnd, buffer, buffer.Capacity);
        if (length <= 0)
        {
            return false;
        }

        var className = buffer.ToString();
        return className.Equals("Edit", StringComparison.OrdinalIgnoreCase)
            || className.Contains("RichEdit", StringComparison.OrdinalIgnoreCase)
            || className.Equals("Scintilla", StringComparison.OrdinalIgnoreCase)
            || className.Equals("TextBox", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWpfTextInputFocused()
    {
        var application = Application.Current;
        if (application is null || !application.Windows.OfType<Window>().Any(IsActiveWindowWithKeyboardFocus))
        {
            return false;
        }

        return IsWpfTextInputElement(Keyboard.FocusedElement);
    }

    internal static bool IsWpfTextInputElement(object? focusedElement)
    {
        return focusedElement is TextBoxBase
            or PasswordBox
            or ComboBox { IsEditable: true };
    }

    internal static bool IsAutomationTextInputElement(AutomationElement focusedElement)
    {
        var controlType = focusedElement.Current.ControlType;
        var hasEditableValuePattern = focusedElement.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern)
            && valuePattern is ValuePattern value
            && !value.Current.IsReadOnly;

        return IsAutomationTextInputElement(controlType, hasEditableValuePattern);
    }

    internal static bool IsAutomationTextInputElement(
        ControlType controlType,
        bool hasEditableValuePattern)
    {
        return controlType == ControlType.Edit || hasEditableValuePattern;
    }

    private static bool IsActiveWindowWithKeyboardFocus(Window window)
    {
        return window.IsActive && window.IsKeyboardFocusWithin;
    }
}
