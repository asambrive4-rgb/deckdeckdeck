// 역할: 파일 열기, 앱 선택, 블루투스 기기 선택, 저장 확인, 알림 메시지 등 윈도우 대화상자를 화면에 띄웁니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public class DialogAdapter : IDialogAdapter
{
    private readonly Dictionary<string, string> _lastTextInputValues = new(StringComparer.Ordinal);

    public virtual bool Confirm(string title, string message)
    {
        return MessageBox.Show(
            message,
            title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    public virtual SlotConflictResolution ConfirmSnippetSlotConflict(string title, string message)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            var captured = SlotConflictResolution.None;
            dispatcher.Invoke(() =>
            {
                captured = ConfirmSnippetSlotConflict(title, message);
            });
            return captured;
        }

        var window = new SlotConflictChoiceWindow(title, message);
        var owner = Application.Current?.MainWindow;
        if (owner is { IsLoaded: true, IsVisible: true })
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        window.ShowDialog();
        return window.Resolution;
    }

    public virtual void ShowInformation(string title, string message)
    {
        MessageBox.Show(
            message,
            title,
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    public virtual bool TryPromptTextInputs(
        string title,
        string message,
        IReadOnlyList<string> fieldNames,
        out IReadOnlyDictionary<string, string> values)
    {
        if (fieldNames.Count == 0)
        {
            values = new Dictionary<string, string>(StringComparer.Ordinal);
            return true;
        }

        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            IReadOnlyDictionary<string, string>? captured = null;
            var confirmed = false;
            dispatcher.Invoke(() =>
            {
                confirmed = TryPromptTextInputs(title, message, fieldNames, out captured!);
            });
            values = captured ?? new Dictionary<string, string>(StringComparer.Ordinal);
            return confirmed;
        }

        var initialValues = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in fieldNames)
        {
            if (_lastTextInputValues.TryGetValue(name, out var previous))
            {
                initialValues[name] = previous;
            }
        }

        var window = new TextInputPromptWindow(title, message, fieldNames, initialValues);
        var owner = Application.Current?.MainWindow;
        if (owner is { IsLoaded: true, IsVisible: true })
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        var confirmedResult = window.ShowDialog() == true;
        if (!confirmedResult)
        {
            values = new Dictionary<string, string>(StringComparer.Ordinal);
            return false;
        }

        var collected = window.CollectValues();
        foreach (var (name, value) in collected)
        {
            _lastTextInputValues[name] = value;
        }

        values = collected;
        return true;
    }

    public virtual bool TryPromptAdbAction(
        string title,
        string fixedIp,
        out AdbPromptResult result)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            AdbPromptResult? capturedResult = null;
            var confirmed = false;
            dispatcher.Invoke(() =>
            {
                confirmed = TryPromptAdbAction(title, fixedIp, out capturedResult!);
            });
            result = capturedResult ?? new AdbPromptResult(AdbPromptMode.Connect, string.Empty);
            return confirmed;
        }

        var window = new AdbConnectPromptWindow(title, fixedIp);
        var owner = Application.Current?.MainWindow;
        if (owner is { IsLoaded: true, IsVisible: true })
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        var dialogResult = window.ShowDialog();
        result = window.Result;
        return dialogResult == true;
    }

    public virtual bool TryPromptAdbPort(
        string title,
        string fixedIp,
        out string port)
    {
        var confirmed = TryPromptAdbAction(title, fixedIp, out var result);
        port = confirmed ? result.Port : string.Empty;
        return confirmed;
    }

    public virtual string? SelectImageFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "이미지 선택",
            Filter = "이미지 파일 (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public virtual string? SelectLaunchFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "실행할 파일 또는 바로 가기 선택",
            Filter = "모든 파일 (*.*)|*.*|실행 파일 및 바로 가기 (*.exe;*.lnk)|*.exe;*.lnk",
            CheckFileExists = true,
            Multiselect = false
        };

        return dialog.ShowDialog() == true
            ? LaunchPathRules.ToPortablePath(dialog.FileName)
            : null;
    }

    public virtual string? SelectPasteFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "붙여넣을 파일 선택",
            Filter = "모든 파일 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public virtual string? SelectLaunchFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "실행할 폴더 선택"
        };

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public virtual string? SelectBackupFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "백업 폴더 선택"
        };

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    public virtual string? SelectBackupZipFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "백업 ZIP 선택",
            Filter = "DeckDeckDeck 백업 ZIP (*.zip)|*.zip|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public virtual string? SelectSnippetExportZipPath(string defaultFileName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "스니펫/폴더 내보내기",
            Filter = "DeckDeckDeck 스니펫 패키지 (*.zip)|*.zip",
            DefaultExt = ".zip",
            FileName = defaultFileName,
            OverwritePrompt = true
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public virtual string? SelectSnippetImportZipFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "스니펫/폴더 가져오기",
            Filter = "DeckDeckDeck 스니펫 패키지 (*.zip)|*.zip|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public virtual InstalledAppSelection? SelectInstalledApp()
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            InstalledAppSelection? result = null;
            dispatcher.Invoke(() =>
            {
                result = SelectInstalledApp();
            });
            return result;
        }

        var window = new InstalledAppPickerWindow();
        var owner = Application.Current?.MainWindow;
        if (owner is { IsLoaded: true, IsVisible: true })
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        if (window.ShowDialog() == true && window.SelectedApp is { } app)
        {
            return new InstalledAppSelection(app.DisplayName, app.LaunchPath);
        }

        return null;
    }

    public virtual BluetoothDeviceSelection? SelectPairedBluetoothDevice()
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            BluetoothDeviceSelection? result = null;
            dispatcher.Invoke(() =>
            {
                result = SelectPairedBluetoothDevice();
            });
            return result;
        }

        // UI 스레드 프리징 방지를 위해 페어링된 블루투스 기기 목록을 피커 창이 열린 뒤 백그라운드에서 비동기 로드한다.
        var window = new InstalledAppPickerWindow(
            preloadedApps: null,
            windowTitle: "블루투스 기기 선택",
            windowSubtitle: "페어링된 블루투스 오디오 기기를 선택하세요.",
            searchPlaceholder: "기기 이름 또는 MAC 주소 검색...",
            emptyMessage: "페어링된 블루투스 기기를 찾을 수 없습니다.",
            asyncLoader: () => WindowsBluetoothDeviceControlGateway.GetPairedDevices()
                .Select(d => new InstalledAppEntry(
                    d.DisplayName,
                    d.MacAddress,
                    d.IsConnected ? $"{d.MacAddress} · 현재 연결됨" : d.MacAddress))
                .ToList(),
            loadingMessage: "페어링된 블루투스 기기 목록을 불러오는 중...");

        var owner = Application.Current?.MainWindow;
        if (owner is { IsLoaded: true, IsVisible: true })
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }

        if (window.ShowDialog() == true && window.SelectedApp is { } app)
        {
            return new BluetoothDeviceSelection(app.DisplayName, app.LaunchPath);
        }

        return null;
    }

    public virtual RemoteInstallProjectSelection? SelectRemoteInstallProject(
        RemoteInstallProjectPromptRequest request)
    {
        if (Application.Current?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            RemoteInstallProjectSelection? result = null;
            dispatcher.Invoke(() =>
            {
                result = SelectRemoteInstallProject(request);
            });
            return result;
        }

        var window = new RemoteInstallProjectPickerWindow(request);
        var owner = Application.Current?.MainWindow;
        if (owner is { IsLoaded: true, IsVisible: true })
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            window.Topmost = true;
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return window.ShowDialog() == true ? window.Selection : null;
    }

    private sealed class SlotConflictChoiceWindow : Window
    {
        public SlotConflictResolution Resolution { get; private set; } = SlotConflictResolution.None;

        public SlotConflictChoiceWindow(string title, string message)
        {
            Title = title;
            Width = 420;
            MinWidth = 360;
            SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = true;
            Topmost = true;
            Background = Application.Current?.TryFindResource("Deck.Brush.Background.App") as Brush
                ?? new SolidColorBrush(Color.FromRgb(0xF2, 0xEE, 0xE7));

            var root = new DockPanel { Margin = new Thickness(20) };

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 16, 0, 0)
            };

            var cancelButton = CreateButton("취소", isCancel: true);
            cancelButton.Margin = new Thickness(0, 0, 8, 0);
            cancelButton.Click += (_, _) => Choose(SlotConflictResolution.None);

            var overwriteButton = CreateButton("덮어쓰기");
            overwriteButton.Margin = new Thickness(0, 0, 8, 0);
            overwriteButton.Click += (_, _) => Choose(SlotConflictResolution.Overwrite);

            var swapButton = CreateButton("교체", isDefault: true);
            swapButton.Click += (_, _) => Choose(SlotConflictResolution.Swap);

            buttons.Children.Add(cancelButton);
            buttons.Children.Add(overwriteButton);
            buttons.Children.Add(swapButton);

            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);

            root.Children.Add(new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 14,
                Foreground = Application.Current?.TryFindResource("Deck.Brush.Text.Primary") as Brush
                    ?? new SolidColorBrush(Color.FromRgb(0x1E, 0x1B, 0x18))
            });

            Content = root;

            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape)
                {
                    return;
                }

                Choose(SlotConflictResolution.None);
                e.Handled = true;
            };
            Loaded += (_, _) =>
            {
                Activate();
                swapButton.Focus();
            };
        }

        private void Choose(SlotConflictResolution resolution)
        {
            Resolution = resolution;
            DialogResult = resolution != SlotConflictResolution.None;
            Close();
        }

        private static Button CreateButton(string text, bool isDefault = false, bool isCancel = false) => new()
        {
            Content = text,
            MinWidth = 88,
            MinHeight = 36,
            IsDefault = isDefault,
            IsCancel = isCancel,
            Padding = new Thickness(12, 6, 12, 6)
        };
    }
}
