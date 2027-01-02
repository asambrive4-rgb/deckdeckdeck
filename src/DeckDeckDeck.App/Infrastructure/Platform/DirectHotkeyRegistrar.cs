// 역할: 윈도우 전역 저수준 키보드 훅으로 직접 실행 단축키를 감지하고, 세션 전환 복구 및 비동기 이벤트 전달로 키 고착과 훅 해제를 방지합니다.
using System.Runtime.InteropServices;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.UseCases;
using Microsoft.Win32;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public sealed class DirectHotkeyRegistrar : IDirectHotkeyRegistrar
{
    private readonly Func<int, bool> _isKeyDown;
    private readonly Func<HotkeyGesture, bool> _shouldPassThrough;
    private readonly Action<Action> _dispatchEvent;
    private readonly object _syncRoot = new();
    private Dictionary<HotkeyGesture, Guid> _hotkeysByGesture = new();
    private HashSet<uint> _registeredVirtualKeys = [];
    private HashSet<HotkeyGesture> _pressedGestures = [];
    private User32.LowLevelKeyboardProc? _keyboardHookCallback;
    private IntPtr _keyboardHookHandle;
    private bool _systemEventsSubscribed;

    public DirectHotkeyRegistrar(ShouldPassThroughDirectHotkeyUseCase shouldPassThroughUseCase)
        : this(IsKeyDown, shouldPassThroughUseCase.Execute, CreateDefaultDispatcher())
    {
    }

    internal DirectHotkeyRegistrar(Func<int, bool> isKeyDown)
        : this(isKeyDown, _ => false, static action => action())
    {
    }

    internal DirectHotkeyRegistrar(
        Func<int, bool> isKeyDown,
        Func<HotkeyGesture, bool> shouldPassThrough,
        Action<Action>? dispatchEvent = null)
    {
        _isKeyDown = isKeyDown;
        _shouldPassThrough = shouldPassThrough;
        _dispatchEvent = dispatchEvent ?? (static action => action());
    }

    public event EventHandler<DirectHotkeyPressedEventArgs>? DirectHotkeyPressed;

    private volatile bool _isSuspended;

    public bool IsSuspended
    {
        get => _isSuspended;
        set
        {
            _isSuspended = value;
            if (value)
            {
                ResetTransientKeyState();
            }
        }
    }

    public IReadOnlyList<string> Start()
    {
        if (_keyboardHookHandle != IntPtr.Zero)
        {
            return [];
        }

        _keyboardHookCallback = KeyboardHookProc;
        _keyboardHookHandle = User32.SetWindowsHookEx(
            Win32Constants.WhKeyboardLl,
            _keyboardHookCallback,
            Kernel32.GetModuleHandle(null),
            dwThreadId: 0);

        if (_keyboardHookHandle != IntPtr.Zero)
        {
            SubscribeSystemEvents();
            return [];
        }

        var errorCode = Marshal.GetLastWin32Error();
        _keyboardHookCallback = null;
        return [$"직접 실행 핫키 감지를 시작하지 못했습니다. (Win32 오류 {errorCode})"];
    }

    public void Stop()
    {
        UnsubscribeSystemEvents();
        ResetTransientKeyState();

        if (_keyboardHookHandle != IntPtr.Zero)
        {
            User32.UnhookWindowsHookEx(_keyboardHookHandle);
            _keyboardHookHandle = IntPtr.Zero;
        }

        _keyboardHookCallback = null;
    }

    public void Refresh(IReadOnlyList<DirectHotkeyRegistration> registrations)
    {
        lock (_syncRoot)
        {
            _hotkeysByGesture = registrations
                .Where(registration => registration.Gesture.IsComplete)
                .GroupBy(registration => registration.Gesture)
                .ToDictionary(group => group.Key, group => group.First().HotkeyActionId);
            _registeredVirtualKeys = _hotkeysByGesture.Keys
                .Select(gesture => gesture.VirtualKey)
                .ToHashSet();
            _pressedGestures = [];
        }
    }

    public void Dispose()
    {
        UnsubscribeSystemEvents();
        lock (_syncRoot)
        {
            _hotkeysByGesture.Clear();
            _registeredVirtualKeys.Clear();
            _pressedGestures.Clear();
        }

        if (_keyboardHookHandle != IntPtr.Zero)
        {
            User32.UnhookWindowsHookEx(_keyboardHookHandle);
            _keyboardHookHandle = IntPtr.Zero;
        }

        _keyboardHookCallback = null;
    }

    internal void ResetTransientKeyState()
    {
        lock (_syncRoot)
        {
            _pressedGestures.Clear();
        }
    }

    internal bool HandleKeyboardEventForTest(int message, uint virtualKey)
    {
        if (IsSuspended)
        {
            return false;
        }

        if (message is Win32Constants.WmKeyup or Win32Constants.WmSyskeyup)
        {
            return ProcessKeyUp(virtualKey);
        }

        if (message is Win32Constants.WmKeydown or Win32Constants.WmSyskeydown)
        {
            return ProcessKeyDown(virtualKey);
        }

        return false;
    }

    private void SubscribeSystemEvents()
    {
        if (_systemEventsSubscribed)
        {
            return;
        }

        try
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _systemEventsSubscribed = true;
        }
        catch
        {
            // 시스템 이벤트 구독 실패는 기본 키보드 훅 동작을 막지 않는다.
        }
    }

    private void UnsubscribeSystemEvents()
    {
        if (!_systemEventsSubscribed)
        {
            return;
        }

        try
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
        catch
        {
        }
        finally
        {
            _systemEventsSubscribed = false;
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e) => ResetTransientKeyState();

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is PowerModes.Suspend or PowerModes.Resume)
        {
            ResetTransientKeyState();
        }
    }

    private static Action<Action> CreateDefaultDispatcher()
    {
        var syncContext = SynchronizationContext.Current;
        if (syncContext is not null)
        {
            return action => syncContext.Post(static state => ((Action)state!)(), action);
        }

        return static action => ThreadPool.QueueUserWorkItem(static state => ((Action)state!)(), action);
    }

    private IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode < 0 || IsSuspended)
            {
                return User32.CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
            }

            var message = wParam.ToInt32();
            var keyboardInput = Marshal.PtrToStructure<User32.KeyboardLowLevelHookStruct>(lParam);
            if ((keyboardInput.Flags & Win32Constants.LlkHfInjected) != 0)
            {
                return User32.CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
            }

            var virtualKey = keyboardInput.VirtualKeyCode;

            if (message is Win32Constants.WmKeyup or Win32Constants.WmSyskeyup)
            {
                return HandleKeyUp(nCode, wParam, lParam, virtualKey);
            }

            if (message is Win32Constants.WmKeydown or Win32Constants.WmSyskeydown)
            {
                return HandleKeyDown(nCode, wParam, lParam, virtualKey);
            }
        }
        catch
        {
            // 저수준 훅 콜백에서 예외가 전파되면 훅 체인이 손상되거나 OS가 훅을 강제 해제하므로 반드시 다음 훅으로 넘긴다.
        }

        return User32.CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
    }

    private IntPtr HandleKeyDown(int nCode, IntPtr wParam, IntPtr lParam, uint virtualKey)
    {
        return ProcessKeyDown(virtualKey)
            ? new IntPtr(1)
            : User32.CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
    }

    private IntPtr HandleKeyUp(int nCode, IntPtr wParam, IntPtr lParam, uint virtualKey)
    {
        return ProcessKeyUp(virtualKey)
            ? new IntPtr(1)
            : User32.CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
    }

    private bool ProcessKeyDown(uint virtualKey)
    {
        // 등록되지 않은 키는 GetAsyncKeyState 5회 호출을 생략해 OS 전체 타이핑 부하를 제거한다.
        lock (_syncRoot)
        {
            if (!_registeredVirtualKeys.Contains(virtualKey))
            {
                return false;
            }
        }

        var gesture = new HotkeyGesture(virtualKey, GetCurrentModifiers());
        Guid hotkeyActionId;
        var shouldRaise = false;

        lock (_syncRoot)
        {
            if (!_hotkeysByGesture.TryGetValue(gesture, out hotkeyActionId))
            {
                return false;
            }
        }

        if (ShouldPassThrough(gesture))
        {
            return false;
        }

        lock (_syncRoot)
        {
            if (!_hotkeysByGesture.TryGetValue(gesture, out hotkeyActionId))
            {
                return false;
            }

            shouldRaise = _pressedGestures.Add(gesture);
        }

        if (shouldRaise)
        {
            var args = new DirectHotkeyPressedEventArgs(hotkeyActionId);
            _dispatchEvent(() => DirectHotkeyPressed?.Invoke(this, args));
        }

        return true;
    }

    private bool ShouldPassThrough(HotkeyGesture gesture)
    {
        try
        {
            return _shouldPassThrough(gesture);
        }
        catch
        {
            return false;
        }
    }

    private bool ProcessKeyUp(uint virtualKey)
    {
        var shouldBlock = false;
        var releasedModifier = ToModifierFlag(virtualKey);
        lock (_syncRoot)
        {
            // 눌린 단축키가 없을 때(대부분의 OS 전체 KeyUp) 힙 할당 없이 즉시 반환한다.
            if (_pressedGestures.Count == 0)
            {
                return false;
            }

            shouldBlock = _pressedGestures.RemoveWhere(gesture => gesture.VirtualKey == virtualKey) > 0;

            // 조합키의 보조키(Ctrl/Shift/Alt/Win)가 먼저 올라온 경우 누락된 KeyUp 고착을 방지한다.
            if (releasedModifier != HotkeyModifiers.None)
            {
                _pressedGestures.RemoveWhere(gesture => (gesture.Modifiers & releasedModifier) != 0);
            }
        }

        return shouldBlock;
    }

    private static HotkeyModifiers ToModifierFlag(uint virtualKey) => virtualKey switch
    {
        Win32Constants.VkControl or Win32Constants.VkLControl or Win32Constants.VkRControl => HotkeyModifiers.Control,
        Win32Constants.VkShift or Win32Constants.VkLShift or Win32Constants.VkRShift => HotkeyModifiers.Shift,
        Win32Constants.VkMenu or Win32Constants.VkLMenu or Win32Constants.VkRMenu => HotkeyModifiers.Alt,
        Win32Constants.VkLWin or Win32Constants.VkRWin => HotkeyModifiers.Windows,
        _ => HotkeyModifiers.None
    };

    private HotkeyModifiers GetCurrentModifiers()
    {
        var modifiers = HotkeyModifiers.None;
        if (_isKeyDown(Win32Constants.VkControl))
        {
            modifiers |= HotkeyModifiers.Control;
        }

        if (_isKeyDown(Win32Constants.VkShift))
        {
            modifiers |= HotkeyModifiers.Shift;
        }

        if (_isKeyDown(Win32Constants.VkMenu))
        {
            modifiers |= HotkeyModifiers.Alt;
        }

        if (_isKeyDown(Win32Constants.VkLWin) || _isKeyDown(Win32Constants.VkRWin))
        {
            modifiers |= HotkeyModifiers.Windows;
        }

        return modifiers;
    }

    private static bool IsKeyDown(int virtualKey)
    {
        return (User32.GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    }
}
