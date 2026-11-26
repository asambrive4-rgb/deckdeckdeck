// 역할: 프로그램의 메인 창 라이프사이클을 제어하고 사용자 및 단축키 입력을 화면 모델로 전달합니다.
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using DeckDeckDeck.App.Composition;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Infrastructure.Diagnostics;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.ViewModels;

namespace DeckDeckDeck.App;

public partial class MainWindow : Window
{
    private readonly GlobalHotkeyRegistrar _globalHotkeyRegistrar = new();
    private DirectHotkeyCoordinator? _directHotkeyCoordinator;
    private readonly NumpadCapture _numpadCapture = new();
    private readonly PasteSelectionSession _pasteSelectionSession = new();
    private readonly PaletteWindowController _paletteWindowController = new();
    private readonly WindowPlacementResolver _windowPlacementResolver = new();
    private readonly Win32WindowFocusAdapter _windowFocusAdapter = new();
    private IntPtr _windowHandle;
    private IntPtr _lastPasteTargetWindowHandle;
    private bool _allowClose;
    private bool _hasAppliedWindowPlacement;
    private DispatcherOperation? _pendingZOrderResetOperation;
    private readonly List<string> _pendingHotkeyFailures = [];
    private readonly AppIconProvider _iconProvider;
    private readonly StartupTimingLog? _startupTiming;

    public MainWindow()
        : this(new AppIconProvider(), startupTiming: null)
    {
    }

    internal MainWindow(AppIconProvider iconProvider, StartupTimingLog? startupTiming)
    {
        _iconProvider = iconProvider;
        _startupTiming = startupTiming;
        using (_startupTiming?.Measure("main window initialize component"))
        {
            InitializeComponent();
        }

        UseApplicationIcon();
        WindowStartupLocation = WindowStartupLocation.Manual;
        SourceInitialized += OnSourceInitialized;
        StateChanged += OnStateChanged;
        Activated += OnActivated;
        Closing += OnClosing;
        Closed += OnClosed;
        _globalHotkeyRegistrar.HotkeyPressed += OnHotkeyPressed;
        _globalHotkeyRegistrar.HotkeyLongPressed += OnHotkeyLongPressed;
        _numpadCapture.SlotCaptured += OnNumpadSlotCaptured;
    }

    internal void AttachViewModel(MainViewModel viewModel)
    {
        DataContext = viewModel;
        _ = viewModel.RefreshBluetoothAudioStatusAsync();
        _directHotkeyCoordinator = new DirectHotkeyCoordinator(
            new DirectHotkeyRegistrar(
                new ShouldPassThroughDirectHotkeyUseCase(new TextInputFocusDetector())),
            viewModel);
        _directHotkeyCoordinator.DirectHotkeyPressed += OnDirectHotkeyPressed;

        // Shell-first: SourceInitialized already placed default bottom-right (no settings yet).
        // Re-apply only when settings carry a real saved position — not empty / (0,0) /
        // near-top-left corruption — so the window does not jump after home load.
        if (_windowHandle == IntPtr.Zero)
        {
            return;
        }

        StartDirectHotkeys(viewModel);
        if (_pendingHotkeyFailures.Count > 0)
        {
            viewModel.ReportHotkeyRegistrationFailure(_pendingHotkeyFailures.ToArray());
            _pendingHotkeyFailures.Clear();
        }

        var settings = viewModel.LoadSettings();
        if (WindowPlacementRules.HasUsableSavedWindowPlacement(settings))
        {
            ApplyWindowPlacement(IntPtr.Zero, settings);
        }
    }

    private void StartDirectHotkeys(MainViewModel viewModel)
    {
        List<string> failures;
        using (_startupTiming?.Measure("direct hotkey registration"))
        {
            failures = _directHotkeyCoordinator?.Start().ToList() ?? [];
        }

        if (failures.Count > 0)
        {
            viewModel.ReportHotkeyRegistrationFailure(failures);
        }
    }

    internal IntPtr GetPasteTargetWindowHandle() => _lastPasteTargetWindowHandle;

    internal Action CreatePasteSelectionCompletion() =>
        _pasteSelectionSession.CreateCompletion(EndPasteSelection);

    private void UseApplicationIcon()
    {
        using (_startupTiming?.Measure("window icon load"))
        {
            var icon = _iconProvider.GetWindowIcon();
            if (icon is null)
            {
                return;
            }

            Icon = icon;
        }
    }

    internal void AllowCloseForExit() => _allowClose = true;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (!NumpadKeyMap.TryGetSlotKey(e.Key, out var slotKey))
        {
            return;
        }

        if (viewModel.CurrentViewModel is not (HomeViewModel or CategoryViewModel))
        {
            return;
        }

        e.Handled = true;
        PostToUiThread(() => SelectCapturedSlot(slotKey));
    }

    private void OnMinimizeButtonClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnMaximizeRestoreButtonClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnCloseButtonClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _windowHandle = new WindowInteropHelper(this).Handle;
        ApplyWindowCornerPreference();
        _paletteWindowController.Attach(_windowHandle);
        ApplyWindowPlacement(IntPtr.Zero);

        List<string> failures;
        using (_startupTiming?.Measure("global hotkey registration"))
        {
            failures = _globalHotkeyRegistrar.Start(_windowHandle).ToList();
        }

        // Direct hotkeys need MainViewModel; when shell-first, AttachViewModel starts them later.
        if (_directHotkeyCoordinator is not null)
        {
            using (_startupTiming?.Measure("direct hotkey registration"))
            {
                failures.AddRange(_directHotkeyCoordinator.Start());
            }
        }

        if (failures.Count > 0)
        {
            if (DataContext is MainViewModel viewModel)
            {
                viewModel.ReportHotkeyRegistrationFailure(failures);
            }
            else
            {
                _pendingHotkeyFailures.AddRange(failures);
            }
        }
    }

    private void ApplyWindowCornerPreference()
    {
        try
        {
            var os = Environment.OSVersion.Version;
            if (os.Major < 10 || os.Build < 22000) return;

            var preference = (int)Native.DwmApi.DWM_WINDOW_CORNER_PREFERENCE.Round;
            Native.DwmApi.DwmSetWindowAttribute(
                _windowHandle,
                Native.DwmApi.DWMWA_WINDOW_CORNER_PREFERENCE,
                ref preference,
                sizeof(int));

            // OS 기본 창 외곽선(1px)을 완전히 비활성화하여 WPF 둥근 테두리와의 이중선(2줄) 간섭 제거
            var borderColor = Native.DwmApi.DWMWA_COLOR_NONE;
            Native.DwmApi.DwmSetWindowAttribute(
                _windowHandle,
                Native.DwmApi.DWMWA_BORDER_COLOR,
                ref borderColor,
                sizeof(int));
        }
        catch
        {
            // Fallback: OS 버전에 따른 P/Invoke 오류 또는 예외 발생 시 안전하게 무시
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        CancelPendingZOrderReset();
        SaveWindowPlacement();
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.Dispose();
        }

        _numpadCapture.Dispose();
        _paletteWindowController.Dispose();
        if (_directHotkeyCoordinator is not null)
        {
            _directHotkeyCoordinator.DirectHotkeyPressed -= OnDirectHotkeyPressed;
            _directHotkeyCoordinator.Dispose();
            _directHotkeyCoordinator = null;
        }
        _globalHotkeyRegistrar.Dispose();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        SaveWindowPlacement();
        HideWindowToTray();
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
        {
            return;
        }

        SaveWindowPlacement();
        HideWindowToTray();
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            _ = viewModel.RefreshBluetoothAudioStatusAsync();
        }
    }

    private void OnHotkeyPressed(object? sender, HotkeyPressedEventArgs e)
    {
        // WH_KEYBOARD_LL 콜백에서 동기 실행되지 않도록 항상 비동기 포스팅하여 OS 훅 타임아웃을 방지한다.
        var targetWindowHandle = _windowFocusAdapter.GetForegroundWindow();
        PostToUiThread(() => HandleHotkey(e.SlotKey, targetWindowHandle));
    }

    internal void OnNumpadSlotCaptured(object? sender, HotkeyPressedEventArgs e)
    {
        PostToUiThread(() => SelectCapturedSlot(e.SlotKey));
    }

    private void OnHotkeyLongPressed(object? sender, HotkeyPressedEventArgs e)
    {
        PostToUiThread(() => HandleHotkeyLongPress(e.SlotKey));
    }

    internal void OnDirectHotkeyPressed(object? sender, DirectHotkeyPressedEventArgs e)
    {
        var targetWindowHandle = _windowFocusAdapter.GetForegroundWindow();
        PostToUiThread(() => HandleDirectHotkey(e.HotkeyActionId, targetWindowHandle));
    }

    private void RunOnUiThread(Action action)
    {
        if (Dispatcher.CheckAccess())
        {
            RunUiActionSafely(action);
            return;
        }

        _ = Dispatcher.BeginInvoke(
            () => RunUiActionSafely(action),
            DispatcherPriority.Normal);
    }

    private void PostToUiThread(Action action)
    {
        _ = Dispatcher.BeginInvoke(
            () => RunUiActionSafely(action),
            DispatcherPriority.Normal);
    }

    private void RunUiActionSafely(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DeckDeckDeck] UI action failed: {ex}");
            if (DataContext is MainViewModel viewModel)
            {
                viewModel.ReportBackgroundStatus("Hotkey handling failed.");
            }
        }
    }

    private void HandleHotkey(SlotKey slotKey, IntPtr targetWindowHandle)
    {
        _lastPasteTargetWindowHandle = targetWindowHandle != IntPtr.Zero
            ? targetWindowHandle
            : _windowFocusAdapter.GetForegroundWindow();
        EnterPasteMode();
        ShowPastePalette();

        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (slotKey == SlotKey.Numpad0)
        {
            viewModel.OpenHomeFromHotkey();
            return;
        }

        viewModel.OpenCategoryFromHotkey(slotKey);
    }

    private void HandleDirectHotkey(Guid hotkeyActionId, IntPtr targetWindowHandle)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        _lastPasteTargetWindowHandle = targetWindowHandle;
        _ = viewModel.ExecuteDirectHotkeyAsync(hotkeyActionId);
    }

    private void HandleHotkeyLongPress(SlotKey slotKey)
    {
        if (slotKey != SlotKey.Numpad0)
        {
            return;
        }

        EndPasteSelection();
        SaveWindowPlacement();
        HideWindowToTray();
    }

    private void SelectCapturedSlot(SlotKey slotKey)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.SelectSlot(slotKey);
        }
    }

    private void EnterPasteMode()
    {
        _pasteSelectionSession.Start();
        _directHotkeyCoordinator?.SetPasteSelectionActive(true);
        _numpadCapture.Start(_windowHandle);
    }

    private void EndPasteSelection()
    {
        _numpadCapture.Stop();
        _directHotkeyCoordinator?.SetPasteSelectionActive(false);
    }

    internal void EnterEditMode()
    {
        EndPasteSelection();
        BringWindowToFrontForEdit();
    }

    internal void HideAfterPaste()
    {
        EndPasteSelection();
        SaveWindowPlacement();
        HideWindowToTray();
    }

    private void HideWindowToTray()
    {
        // 닫기(X)나 최소화 등 모든 트레이 숨김 경로에서 넘패드 전역 캡처 훅을 반드시 해제한다.
        EndPasteSelection();
        CancelPendingZOrderReset();
        _paletteWindowController.ReturnToNormalZOrderWithoutActivation();
        Hide();
    }

    private void CancelPendingZOrderReset()
    {
        var pending = _pendingZOrderResetOperation;
        _pendingZOrderResetOperation = null;
        pending?.Abort();
    }

    internal void ShowPastePalette()
    {
        CancelPendingZOrderReset();

        var settings = DataContext is MainViewModel viewModel
            ? viewModel.LoadSettings()
            : new AppSettings();

        if (!IsVisible)
        {
            ApplyWindowPlacement(_lastPasteTargetWindowHandle, settings);
            ShowWithoutActivating();
        }
        else if (WindowState == WindowState.Minimized)
        {
            _paletteWindowController.ShowWithoutActivation();
        }

        var presentation = new PreparePastePalettePresentationUseCase().Execute(
            new PreparePastePalettePresentationRequest(settings));

        ApplyPastePalettePresentation(presentation);
    }

    private void ShowWithoutActivating()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        var previousShowActivated = ShowActivated;
        ShowActivated = false;
        try
        {
            Show();
        }
        finally
        {
            ShowActivated = previousShowActivated;
        }
    }

    private void ApplyPastePalettePresentation(PreparePastePalettePresentationResult presentation)
    {
        switch (presentation.ZOrderMode)
        {
            case PastePaletteZOrderMode.BringToFrontTemporarily:
                _paletteWindowController.BringToFrontWithoutActivation();
                _pendingZOrderResetOperation = Dispatcher.BeginInvoke(
                    () =>
                    {
                        _pendingZOrderResetOperation = null;
                        if (!IsVisible || WindowState == WindowState.Minimized)
                        {
                            return;
                        }

                        _paletteWindowController.ReturnToNormalZOrderWithoutActivation();
                    },
                    DispatcherPriority.ApplicationIdle);
                break;
            case PastePaletteZOrderMode.SendToBottom:
                _paletteWindowController.SendToBottomWithoutActivation();
                break;
        }
    }

    private void BringWindowToFrontForEdit()
    {
        CancelPendingZOrderReset();

        if (!IsVisible)
        {
            ApplyWindowPlacement(IntPtr.Zero);
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            Show();
        }
        else if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        _paletteWindowController.ReturnToNormalZOrderWithoutActivation();
        Activate();
        Focus();
    }

    private void ApplyWindowPlacement(IntPtr fallbackWindowHandle, AppSettings? settings = null)
    {
        // Shell-first: before DataContext, use empty settings → default bottom-right.
        // After attach, reload settings; (0,0) saved during the Manual default bug is ignored
        // by WindowPlacementResolver so we do not jump back to the top-left.
        var effectiveSettings = settings
            ?? (DataContext is MainViewModel viewModel ? viewModel.LoadSettings() : new AppSettings());

        var placement = _windowPlacementResolver.ResolveForWindow(
            this,
            effectiveSettings,
            fallbackWindowHandle);
        Left = placement.Left;
        Top = placement.Top;
        _hasAppliedWindowPlacement = true;
    }

    private void SaveWindowPlacement()
    {
        if (DataContext is not MainViewModel viewModel
            || _windowHandle == IntPtr.Zero
            || !_hasAppliedWindowPlacement)
        {
            return;
        }

        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, GetWindowWidthForPlacement(), GetWindowHeightForPlacement())
            : RestoreBounds;

        viewModel.SaveWindowPlacement(
            bounds.Left,
            bounds.Top,
            _windowPlacementResolver.GetScreenDeviceName(this));
    }

    private double GetWindowWidthForPlacement() => ActualWidth > 0 ? ActualWidth : Width;

    private double GetWindowHeightForPlacement() => ActualHeight > 0 ? ActualHeight : Height;
}

