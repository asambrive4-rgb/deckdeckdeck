// 역할: 포커스를 빼앗지 않는(WS_EX_NOACTIVATE) Bibata 스타일의 공용 플로팅 스낵바·토스트 창입니다.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DeckDeckDeck.App.Native;

namespace DeckDeckDeck.App.Infrastructure.Platform;

internal enum SnackbarTone
{
    Info,
    Success,
    Alert
}

internal enum SnackbarAnchor
{
    BottomCenter,
    BottomRight
}

internal readonly record struct SnackbarAction(string Label, Action OnClick, bool IsAccent);

public partial class FloatingSnackbarWindow : Window
{
    private static readonly SolidColorBrush SurfaceSoftBrush = CreateFrozenBrush("#F4EFE6");
    private static readonly SolidColorBrush BorderDarkBrush = CreateFrozenBrush("#1E1B18");
    private static readonly SolidColorBrush SkyAccentBrush = CreateFrozenBrush("#C7D7E8");
    private static readonly SolidColorBrush MintSuccessBrush = CreateFrozenBrush("#BEEAD8");
    private static readonly SolidColorBrush PeachAlertBrush = CreateFrozenBrush("#FFC6A8");

    private DispatcherTimer? _autoHideTimer;
    private SnackbarAnchor _anchor = SnackbarAnchor.BottomCenter;
    private bool _dismissOnClick = true;
    private bool _closeOnHide;
    private int _operationId;

    public FloatingSnackbarWindow()
    {
        InitializeComponent();

        MouseLeftButtonUp += OnMouseLeftButtonUp;
        SizeChanged += (_, _) => UpdatePosition();
        Closed += (_, _) => StopAutoHideTimer();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var exStyle = User32.GetWindowLong(hwnd, Win32Constants.GwlExstyle);
        User32.SetWindowLong(
            hwnd,
            Win32Constants.GwlExstyle,
            exStyle | Win32Constants.WsExNoactivate | Win32Constants.WsExToolwindow);
    }

    internal void ShowContent(
        string? badgeText,
        SnackbarTone tone,
        string title,
        string? subtitle,
        SnackbarAnchor anchor,
        IReadOnlyList<SnackbarAction>? actions = null,
        bool dismissOnClick = true,
        TimeSpan? autoHideAfter = null,
        bool closeOnHide = false)
    {
        var currentOp = ++_operationId;
        StopAutoHideTimer();

        _anchor = anchor;
        _dismissOnClick = dismissOnClick;
        _closeOnHide = closeOnHide;

        var hasBadge = !string.IsNullOrWhiteSpace(badgeText);
        BadgeBorder.Visibility = hasBadge ? Visibility.Visible : Visibility.Collapsed;
        BadgeSpacer.Visibility = hasBadge ? Visibility.Visible : Visibility.Collapsed;
        if (hasBadge)
        {
            BadgeBorder.Background = ResolveToneBrush(tone);
            BadgeText.Text = badgeText;
        }

        OuterBorder.BorderBrush = BorderDarkBrush;
        TitleText.Text = title;
        Title = title;

        var hasSubtitle = !string.IsNullOrWhiteSpace(subtitle);
        SubtitleText.Visibility = hasSubtitle ? Visibility.Visible : Visibility.Collapsed;
        SubtitleText.Text = subtitle ?? string.Empty;

        RebuildActionButtons(actions);

        UpdatePosition();
        if (!IsVisible)
        {
            Show();
        }

        if (autoHideAfter is { TotalMilliseconds: > 0 } delay)
        {
            _autoHideTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
            {
                Interval = delay
            };
            _autoHideTimer.Tick += (_, _) =>
            {
                StopAutoHideTimer();
                if (_operationId == currentOp)
                {
                    DismissWindow();
                }
            };
            _autoHideTimer.Start();
        }
    }

    internal void UpdateBadgeText(string badgeText)
    {
        BadgeText.Text = badgeText;
    }

    internal void HideAndStopTimer()
    {
        _operationId++;
        StopAutoHideTimer();
        DismissWindow();
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dismissOnClick)
        {
            return;
        }

        HideAndStopTimer();
    }

    private void DismissWindow()
    {
        if (_closeOnHide)
        {
            Close();
            return;
        }

        Hide();
    }

    private void StopAutoHideTimer()
    {
        if (_autoHideTimer is null)
        {
            return;
        }

        _autoHideTimer.Stop();
        _autoHideTimer = null;
    }

    private void RebuildActionButtons(IReadOnlyList<SnackbarAction>? actions)
    {
        ActionPanel.Children.Clear();
        if (actions is null || actions.Count == 0)
        {
            ActionPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ActionPanel.Visibility = Visibility.Visible;
        foreach (var action in actions)
        {
            var button = new Button
            {
                Content = action.Label,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = BorderDarkBrush,
                Background = action.IsAccent ? SkyAccentBrush : SurfaceSoftBrush,
                BorderBrush = BorderDarkBrush,
                BorderThickness = new Thickness(1.5),
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(6, 0, 0, 0),
                Cursor = Cursors.Hand,
                Focusable = false
            };

            button.Click += (_, e) =>
            {
                e.Handled = true;
                action.OnClick();
            };

            ActionPanel.Children.Add(button);
        }
    }

    private void UpdatePosition()
    {
        var workArea = WindowPlacementResolver.GetActiveMonitorWorkArea(this);
        var width = ActualWidth;
        var height = ActualHeight;

        if (width <= 0 || height <= 0)
        {
            Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            width = DesiredSize.Width;
            height = DesiredSize.Height;
        }

        if (width <= 0)
        {
            width = 240;
        }

        if (height <= 0)
        {
            height = 56;
        }

        Left = _anchor == SnackbarAnchor.BottomRight
            ? workArea.Right - width - 20
            : workArea.Left + (workArea.Width - width) / 2;
        Top = workArea.Bottom - height - 28;
    }

    private static SolidColorBrush ResolveToneBrush(SnackbarTone tone) => tone switch
    {
        SnackbarTone.Success => MintSuccessBrush,
        SnackbarTone.Alert => PeachAlertBrush,
        _ => SkyAccentBrush
    };

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFrom(hex)!;
        brush.Freeze();
        return brush;
    }
}
