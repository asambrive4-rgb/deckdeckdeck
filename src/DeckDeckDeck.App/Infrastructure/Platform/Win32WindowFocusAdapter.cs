// 역할: 윈도우 API를 이용해 최소화 창 복원과 스레드 입력 부착 폴백으로 대상 창을 안정적으로 활성화합니다.
using DeckDeckDeck.App.Native;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public sealed class Win32WindowFocusAdapter : IWin32WindowFocusAdapter
{
    public IntPtr GetForegroundWindow() => User32.GetForegroundWindow();

    public bool TryActivate(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero)
        {
            return false;
        }

        if (User32.IsIconic(windowHandle))
        {
            User32.ShowWindow(windowHandle, Win32Constants.SwRestore);
        }

        if (User32.SetForegroundWindow(windowHandle))
        {
            return true;
        }

        // Windows 포그라운드 잠금으로 1차 호출이 거절되면 대상 스레드 입력 큐를 잠시 부착해 재시도한다.
        var foreground = User32.GetForegroundWindow();
        var foregroundThread = foreground != IntPtr.Zero
            ? User32.GetWindowThreadProcessId(foreground, out _)
            : 0u;
        var currentThread = User32.GetCurrentThreadId();
        var attached = false;

        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attached = User32.AttachThreadInput(currentThread, foregroundThread, true);
            }

            return User32.SetForegroundWindow(windowHandle);
        }
        finally
        {
            if (attached)
            {
                User32.AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
    }
}
