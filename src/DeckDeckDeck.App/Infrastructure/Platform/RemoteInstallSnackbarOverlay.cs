// 역할: Android 원격설치(스캔·빌드·설치·실행) 진행 상황과 취소·재설치·로그 확인 버튼을 공용 FloatingSnackbarWindow로 표시합니다.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Platform;

internal interface IRemoteInstallFeedbackNotifier
{
    void NotifyProgress(
        string badgeLabel,
        string title,
        string subtitle,
        Action? onCancel = null);

    void NotifyCompleted(
        string title,
        string subtitle,
        TimeSpan elapsed);

    void NotifyFailed(
        string title,
        string subtitle,
        string fullLog,
        Action? onRetry = null,
        Action? onUninstallAndReinstall = null);

    AndroidConnectedDeviceInfo? PromptSelectDevice(
        string slotTitle,
        RemoteInstallDeviceKind targetKind,
        IReadOnlyList<AndroidConnectedDeviceInfo> candidates);
}

internal sealed class WpfRemoteInstallSnackbarNotifier : IRemoteInstallFeedbackNotifier
{
    private static readonly SolidColorBrush SurfaceBrush = CreateFrozenBrush("#FCFAF6");
    private static readonly SolidColorBrush SurfaceSoftBrush = CreateFrozenBrush("#F4EFE6");
    private static readonly SolidColorBrush BorderDarkBrush = CreateFrozenBrush("#1E1B18");
    private static readonly SolidColorBrush SubTextBrush = CreateFrozenBrush("#5C554E");
    private static readonly SolidColorBrush SkyAccentBrush = CreateFrozenBrush("#C7D7E8");

    private readonly Dispatcher? _dispatcher;
    private FloatingSnackbarWindow? _window;
    private DispatcherTimer? _elapsedTimer;
    private DateTime _progressStartedUtc;
    private string _currentBadgePrefix = "빌드";

    public WpfRemoteInstallSnackbarNotifier(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher;
    }

    public void NotifyProgress(
        string badgeLabel,
        string title,
        string subtitle,
        Action? onCancel = null)
    {
        if (_dispatcher is null || _dispatcher.HasShutdownStarted)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                var window = EnsureWindow();
                if (_elapsedTimer is null || !_elapsedTimer.IsEnabled)
                {
                    _progressStartedUtc = DateTime.UtcNow;
                    StartElapsedTimer();
                }

                _currentBadgePrefix = badgeLabel;
                var actions = onCancel is not null
                    ? new[]
                    {
                        new SnackbarAction("취소", () =>
                        {
                            _elapsedTimer?.Stop();
                            onCancel();
                            _window?.HideAndStopTimer();
                        }, IsAccent: false)
                    }
                    : Array.Empty<SnackbarAction>();

                window.ShowContent(
                    badgeText: FormatElapsedBadge(),
                    tone: SnackbarTone.Info,
                    title: title,
                    subtitle: subtitle,
                    anchor: SnackbarAnchor.BottomCenter,
                    actions: actions,
                    dismissOnClick: false,
                    autoHideAfter: null);
            }
            catch
            {
                // Suppress UI exceptions during unexpected WPF teardown
            }
        });
    }

    public void NotifyCompleted(
        string title,
        string subtitle,
        TimeSpan elapsed)
    {
        if (_dispatcher is null || _dispatcher.HasShutdownStarted)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                _elapsedTimer?.Stop();
                EnsureWindow().ShowContent(
                    badgeText: $"완료 {FormatElapsed(elapsed)}",
                    tone: SnackbarTone.Success,
                    title: title,
                    subtitle: subtitle,
                    anchor: SnackbarAnchor.BottomCenter,
                    dismissOnClick: true,
                    autoHideAfter: TimeSpan.FromMilliseconds(3500));
            }
            catch
            {
                // Suppress UI exceptions during unexpected WPF teardown
            }
        });
    }

    public void NotifyFailed(
        string title,
        string subtitle,
        string fullLog,
        Action? onRetry = null,
        Action? onUninstallAndReinstall = null)
    {
        if (_dispatcher is null || _dispatcher.HasShutdownStarted)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                _elapsedTimer?.Stop();
                var actions = new List<SnackbarAction>();
                if (onUninstallAndReinstall is not null)
                {
                    actions.Add(new SnackbarAction("기존 앱 삭제 후 재설치", onUninstallAndReinstall, IsAccent: true));
                }
                else if (onRetry is not null)
                {
                    actions.Add(new SnackbarAction("재시도", onRetry, IsAccent: true));
                }

                if (!string.IsNullOrWhiteSpace(fullLog))
                {
                    actions.Add(new SnackbarAction("로그 보기", () => ShowLogWindow(title, fullLog), IsAccent: false));
                }

                actions.Add(new SnackbarAction("닫기", () => _window?.HideAndStopTimer(), IsAccent: false));

                EnsureWindow().ShowContent(
                    badgeText: "오류 !",
                    tone: SnackbarTone.Alert,
                    title: title,
                    subtitle: subtitle,
                    anchor: SnackbarAnchor.BottomCenter,
                    actions: actions,
                    dismissOnClick: false,
                    autoHideAfter: TimeSpan.FromSeconds(18));
            }
            catch
            {
                // Suppress UI exceptions during unexpected WPF teardown
            }
        });
    }

    public AndroidConnectedDeviceInfo? PromptSelectDevice(
        string slotTitle,
        RemoteInstallDeviceKind targetKind,
        IReadOnlyList<AndroidConnectedDeviceInfo> candidates)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        if (candidates.Count == 1 || _dispatcher is null || _dispatcher.HasShutdownStarted)
        {
            return candidates[0];
        }

        return _dispatcher.Invoke(() => ShowDevicePickerModal(slotTitle, targetKind, candidates));
    }

    private FloatingSnackbarWindow EnsureWindow()
    {
        if (_window is not null)
        {
            return _window;
        }

        _window = new FloatingSnackbarWindow();
        _window.Closed += (_, _) =>
        {
            _elapsedTimer?.Stop();
            _window = null;
        };
        return _window;
    }

    private void StartElapsedTimer()
    {
        if (_dispatcher is null)
        {
            return;
        }

        _elapsedTimer?.Stop();
        _elapsedTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _elapsedTimer.Tick += (_, _) => _window?.UpdateBadgeText(FormatElapsedBadge());
        _elapsedTimer.Start();
    }

    private string FormatElapsedBadge() =>
        $"{_currentBadgePrefix} {FormatElapsed(DateTime.UtcNow - _progressStartedUtc)}";

    private static string FormatElapsed(TimeSpan elapsed)
    {
        var totalSeconds = Math.Max(0, (int)Math.Round(elapsed.TotalSeconds));
        return $"{totalSeconds / 60}:{totalSeconds % 60:D2}";
    }

    private static void ShowLogWindow(string title, string fullLog)
    {
        var window = new Window
        {
            Title = $"{title} - 원격설치 상세 로그",
            Width = 560,
            Height = 400,
            MinWidth = 420,
            MinHeight = 280,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = SurfaceBrush,
            Topmost = true
        };

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new TextBlock
        {
            Text = $"{title} · 상세 빌드/설치 로그",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = BorderDarkBrush,
            Margin = new Thickness(0, 0, 0, 10)
        };

        var logBox = new TextBox
        {
            Text = fullLog,
            IsReadOnly = true,
            FontFamily = new FontFamily("Cascadia Code, Consolas"),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = SurfaceSoftBrush,
            Foreground = BorderDarkBrush,
            BorderBrush = BorderDarkBrush,
            BorderThickness = new Thickness(1.5),
            Padding = new Thickness(10)
        };
        Grid.SetRow(logBox, 1);

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        Grid.SetRow(buttonRow, 2);

        var copyBtn = new Button
        {
            Content = "로그 복사",
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0),
            Background = SkyAccentBrush,
            BorderBrush = BorderDarkBrush,
            BorderThickness = new Thickness(1.5),
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(fullLog);
                copyBtn.Content = "복사됨 ✓";
            }
            catch
            {
                // Ignore clipboard lock errors
            }
        };

        var closeBtn = new Button
        {
            Content = "닫기",
            Padding = new Thickness(12, 5, 12, 5),
            Background = SurfaceSoftBrush,
            BorderBrush = BorderDarkBrush,
            BorderThickness = new Thickness(1.5),
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand
        };
        closeBtn.Click += (_, _) => window.Close();

        buttonRow.Children.Add(copyBtn);
        buttonRow.Children.Add(closeBtn);

        root.Children.Add(header);
        root.Children.Add(logBox);
        root.Children.Add(buttonRow);

        window.Content = root;
        window.Show();
    }

    private static AndroidConnectedDeviceInfo? ShowDevicePickerModal(
        string slotTitle,
        RemoteInstallDeviceKind targetKind,
        IReadOnlyList<AndroidConnectedDeviceInfo> candidates)
    {
        AndroidConnectedDeviceInfo? selected = null;
        var kindLabel = RemoteInstallRules.GetDeviceKindKoreanLabel(targetKind);

        var window = new Window
        {
            Title = $"{slotTitle} - 대상 {kindLabel} 기기 선택",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true
        };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = $"연결된 {kindLabel} 기기가 {candidates.Count}대 감지되었습니다",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = BorderDarkBrush
        });
        stack.Children.Add(new TextBlock
        {
            Text = "설치할 기기를 선택하세요 (숫자키 1~9 또는 클릭)",
            FontSize = 11.5,
            Foreground = SubTextBrush,
            Margin = new Thickness(0, 4, 0, 12)
        });

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var itemButton = new Button
            {
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6),
                Background = SurfaceSoftBrush,
                BorderBrush = BorderDarkBrush,
                BorderThickness = new Thickness(1.5),
                FontWeight = FontWeights.SemiBold,
                Cursor = Cursors.Hand,
                Content = $"{i + 1}. {candidate.DisplaySummary}"
            };
            itemButton.Click += (_, _) =>
            {
                selected = candidate;
                window.DialogResult = true;
                window.Close();
            };
            stack.Children.Add(itemButton);
        }

        var cancelBtn = new Button
        {
            Content = "취소 (Esc)",
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 6, 0, 0),
            Background = SurfaceBrush,
            BorderBrush = BorderDarkBrush,
            BorderThickness = new Thickness(1.5),
            Cursor = Cursors.Hand
        };
        cancelBtn.Click += (_, _) =>
        {
            window.DialogResult = false;
            window.Close();
        };
        stack.Children.Add(cancelBtn);

        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.DialogResult = false;
                window.Close();
                e.Handled = true;
                return;
            }

            var digit = e.Key switch
            {
                >= Key.D1 and <= Key.D9 => e.Key - Key.D1,
                >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1,
                _ => -1
            };

            if (digit >= 0 && digit < candidates.Count)
            {
                selected = candidates[digit];
                window.DialogResult = true;
                window.Close();
                e.Handled = true;
            }
        };

        window.Content = new Border
        {
            Background = SurfaceBrush,
            BorderBrush = BorderDarkBrush,
            BorderThickness = new Thickness(2.5),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(18, 16, 18, 16),
            Child = stack
        };

        window.ShowDialog();
        return selected;
    }

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFrom(hex)!;
        brush.Freeze();
        return brush;
    }
}
