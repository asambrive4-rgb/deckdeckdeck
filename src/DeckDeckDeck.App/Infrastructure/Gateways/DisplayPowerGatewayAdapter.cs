// 역할: 앱 자체 최상위 창 핸들(HWND)을 우선 사용해 모니터 화면 끄기 신호(SC_MONITORPOWER)를 안전하게 전달합니다.
using System.Windows;
using System.Windows.Interop;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class DisplayPowerGatewayAdapter : IDisplayPowerGateway
{
    private readonly Func<IntPtr, uint, IntPtr, IntPtr, bool> _postMessage;
    private readonly Func<IntPtr> _resolveTargetWindowHandle;

    public DisplayPowerGatewayAdapter()
        : this(User32.PostMessage, ResolveOwnTopLevelHandle)
    {
    }

    internal DisplayPowerGatewayAdapter(Func<IntPtr, uint, IntPtr, IntPtr, bool> postMessage)
        : this(postMessage, static () => Win32Constants.HwndBroadcast)
    {
    }

    internal DisplayPowerGatewayAdapter(
        Func<IntPtr, uint, IntPtr, IntPtr, bool> postMessage,
        Func<IntPtr> resolveTargetWindowHandle)
    {
        _postMessage = postMessage;
        _resolveTargetWindowHandle = resolveTargetWindowHandle;
    }

    public bool TryTurnOffDisplay() =>
        _postMessage(
            _resolveTargetWindowHandle(),
            Win32Constants.WmSyscommand,
            Win32Constants.ScMonitorpower,
            Win32Constants.MonitorPowerOff);

    private static IntPtr ResolveOwnTopLevelHandle()
    {
        try
        {
            var mainWindow = Application.Current?.MainWindow;
            if (mainWindow is not null)
            {
                var hwnd = new WindowInteropHelper(mainWindow).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    return hwnd;
                }
            }
        }
        catch
        {
            // Fall back to broadcast handle when called off UI thread without a window.
        }

        return Win32Constants.HwndBroadcast;
    }
}
