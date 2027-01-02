// 역할: WinForms 없이 Win32 Shell_NotifyIconW와 WPF ContextMenu로 시스템 트레이 아이콘 및 탐색기 재시작 복구를 제공합니다.
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using DeckDeckDeck.App.Native;

namespace DeckDeckDeck.App.Infrastructure.Platform;

internal sealed class WindowsTrayIcon : IDisposable
{
    private const uint TrayCallbackMessage = 0x8001;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const uint NimAdd = 0x00000000;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint TrayIconId = 1;

    private readonly IntPtr _iconHandle;
    private readonly bool _ownsIconHandle;
    private readonly string _tooltip;
    private readonly Action _onOpenRequested;
    private readonly Action _onExitRequested;
    private readonly uint _taskbarCreatedMessage;
    private readonly HwndSource _messageWindow;
    private readonly ContextMenu _contextMenu;
    private bool _added;
    private bool _disposed;

    public WindowsTrayIcon(
        AppIconProvider iconProvider,
        string tooltip,
        Action onOpenRequested,
        Action onExitRequested)
    {
        _tooltip = tooltip;
        _onOpenRequested = onOpenRequested;
        _onExitRequested = onExitRequested;
        _iconHandle = iconProvider.CreateTrayIconHandle(out _ownsIconHandle);
        _taskbarCreatedMessage = User32.RegisterWindowMessage("TaskbarCreated");

        var parameters = new HwndSourceParameters("DeckDeckDeck.TrayIconWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _messageWindow = new HwndSource(parameters);
        _messageWindow.AddHook(WndProc);

        _contextMenu = BuildContextMenu();
        AddOrRestoreIcon();
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        var openItem = new MenuItem { Header = "열기" };
        openItem.Click += (_, _) => _onOpenRequested();
        var exitItem = new MenuItem { Header = "종료" };
        exitItem.Click += (_, _) => _onExitRequested();
        menu.Items.Add(openItem);
        menu.Items.Add(exitItem);
        return menu;
    }

    private void AddOrRestoreIcon()
    {
        var data = CreateNotifyIconData();
        _added = Shell_NotifyIconW(NimAdd, ref data);
    }

    private NotifyIconData CreateNotifyIconData() => new()
    {
        CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        Hwnd = _messageWindow.Handle,
        UId = TrayIconId,
        UFlags = NifMessage | NifIcon | NifTip,
        UCallbackMessage = TrayCallbackMessage,
        HIcon = _iconHandle,
        SzTip = _tooltip
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed)
        {
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMessage != 0 && (uint)msg == _taskbarCreatedMessage)
        {
            AddOrRestoreIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg != TrayCallbackMessage)
        {
            return IntPtr.Zero;
        }

        var eventCode = (int)(lParam.ToInt64() & 0xFFFF);
        if (eventCode == WmLButtonDblClk)
        {
            _onOpenRequested();
            handled = true;
        }
        else if (eventCode is WmRButtonUp or WmContextMenu)
        {
            // 트레이 메뉴 밖 클릭 시 정상적으로 닫히도록 메시지 창을 먼저 활성화한다.
            User32.SetForegroundWindow(_messageWindow.Handle);
            _contextMenu.Placement = PlacementMode.MousePoint;
            _contextMenu.IsOpen = true;
            handled = true;
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _contextMenu.IsOpen = false;

        if (_added)
        {
            try
            {
                var data = CreateNotifyIconData();
                Shell_NotifyIconW(NimDelete, ref data);
            }
            catch
            {
            }

            _added = false;
        }

        _messageWindow.RemoveHook(WndProc);
        _messageWindow.Dispose();

        if (_ownsIconHandle && _iconHandle != IntPtr.Zero)
        {
            User32.DestroyIcon(_iconHandle);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint CbSize;
        public IntPtr Hwnd;
        public uint UId;
        public uint UFlags;
        public uint UCallbackMessage;
        public IntPtr HIcon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string SzTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);
}
