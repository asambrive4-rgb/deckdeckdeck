// 역할: 활성 모니터 모서리에 키보드 포커스를 빼앗지 않는(WS_EX_NOACTIVATE) 비방해 알림 토스트 팝업을 표시합니다.
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class WpfToastNotificationGateway : IToastNotificationPort
{
    private static readonly SolidColorBrush BackgroundBrush = CreateFrozenBrush("#2B2523");
    private static readonly SolidColorBrush BorderBrush = CreateFrozenBrush("#D97448");
    private static readonly SolidColorBrush MessageBrush = CreateFrozenBrush("#E5DFD5");

    private readonly Dispatcher _dispatcher;

    public WpfToastNotificationGateway(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    public void ShowToast(string title, string message)
    {
        if (_dispatcher.HasShutdownStarted)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                ShowCustomToastWindow(title, message);
            }
            catch
            {
            }
        });
    }

    public void PlayCompletionSound()
    {
        try
        {
            SystemSounds.Asterisk.Play();
        }
        catch
        {
        }
    }

    private static void ShowCustomToastWindow(string title, string message)
    {
        var toast = new Window
        {
            Title = title,
            Width = 300,
            Height = 70,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            WindowStartupLocation = WindowStartupLocation.Manual
        };

        var border = new Border
        {
            Background = BackgroundBrush,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 10, 14, 10),
            BorderThickness = new Thickness(1.5),
            BorderBrush = BorderBrush
        };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            FontSize = 13
        });
        stack.Children.Add(new TextBlock
        {
            Text = message,
            Foreground = MessageBrush,
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0)
        });

        border.Child = stack;
        toast.Content = border;

        // 포커스를 빼앗지 않도록 WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW 적용
        var hwnd = new WindowInteropHelper(toast).EnsureHandle();
        if (hwnd != IntPtr.Zero)
        {
            var exStyle = User32.GetWindowLong(hwnd, Win32Constants.GwlExstyle);
            User32.SetWindowLong(
                hwnd,
                Win32Constants.GwlExstyle,
                exStyle | Win32Constants.WsExNoactivate | Win32Constants.WsExToolwindow);
        }

        var workArea = WindowPlacementResolver.GetActiveMonitorWorkArea(toast);
        toast.Left = workArea.Right - 320;
        toast.Top = workArea.Bottom - 85;
        toast.MouseLeftButtonUp += (_, _) => toast.Close();

        toast.Show();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            toast.Close();
        };
        toast.Closed += (_, _) => timer.Stop();
        timer.Start();
    }

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFrom(hex)!;
        brush.Freeze();
        return brush;
    }
}
