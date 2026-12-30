// 역할: 스니펫 편집 화면의 실행 타입 전환, 파일/앱/폴더 선택, 시스템·편의 프리셋 및 자동 제목·설명 채우기를 담당하는 부분 클래스입니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;

namespace DeckDeckDeck.App.ViewModels;

public sealed partial class SnippetEditViewModel
{
    private void ChooseLaunchFile()
    {
        var selectedPath = IsFilePasteMode ? _dialogService.SelectPasteFile() : _dialogService.SelectLaunchFile();
        if (selectedPath is null) return;

        LaunchPath = selectedPath;
        ErrorMessage = string.Empty;
    }

    private void ChooseInstalledApp()
    {
        var selected = _dialogService.SelectInstalledApp();
        if (selected is null) return;

        LaunchPath = selected.LaunchPath;
        if (string.IsNullOrWhiteSpace(SnippetTitle) || SnippetTitle == "새 실행 항목")
        {
            SnippetTitle = selected.DisplayName;
        }

        ErrorMessage = string.Empty;
    }

    private void ChooseLaunchFolder()
    {
        var selectedPath = _dialogService.SelectLaunchFolder();
        if (selectedPath is null) return;

        _draft.SetLaunchFolderPath(selectedPath);
        OnPropertyChanged(nameof(LaunchPath));
        ErrorMessage = string.Empty;
        NotifyImageChanged();
    }

    private void ChooseTerminalWorkingDirectory()
    {
        var selectedPath = _dialogService.SelectLaunchFolder();
        if (selectedPath is null) return;

        TerminalWorkingDirectory = selectedPath;
        ErrorMessage = string.Empty;
    }

    private void ActivatePasteTextMode() => SwitchActionMode(_draft.ActivatePasteText);

    private void ActivatePasteFileMode() => SwitchActionMode(_draft.ActivatePasteFile);

    private void ActivateOpenFileMode() => SwitchActionMode(_draft.ActivateOpenFile);

    private void ActivateOpenUrlMode() => SwitchActionMode(_draft.ActivateOpenUrl);

    private void ActivateMediaMode() => SwitchActionMode(_draft.ActivateMedia);

    private void ActivateTurnOffDisplayMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = false;
            _showAdvancedTerminalSettings = false;
            _draft.ActivateTurnOffDisplay();
            if (CanApplyAutoTitle())
            {
                ApplyAutoTitle("화면 끄기");
            }

            if (CanApplyAutoDescription())
            {
                ApplyAutoDescription(TurnOffDisplayDefaultDescription);
            }
        });
    }

    private void ActivateBluetoothMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = true;
            _isDefaultBrowserPresetSelected = false;
            _showAdvancedTerminalSettings = false;
            _draft.ActivateBluetoothControl(_bluetoothControlAction, _bluetoothTarget);
        });
    }

    private void ActivateDefaultBrowserMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = true;
            _showAdvancedTerminalSettings = false;
            _draft.ActivateDefaultBrowser(_selectedDefaultBrowserKey);
            ApplyDefaultBrowserAutoCopy();
        });
    }

    private void SyncDefaultBrowserTerminalCommand()
    {
        _draft.ApplyDefaultBrowserDefaults(_selectedDefaultBrowserKey);
        ApplyDefaultBrowserAutoCopy();
        OnPropertyChanged(nameof(TerminalCommand));
        OnPropertyChanged(nameof(ActionType));
        NotifyActionTypePresentationChanged();
    }

    private void ApplyDefaultBrowserAutoCopy()
    {
        var preset = TerminalCommandParameterRules.FindDefaultBrowserPreset(_selectedDefaultBrowserKey)
            ?? TerminalCommandParameterRules.DefaultBrowserPresets[0];
        if (CanApplyAutoTitle())
        {
            ApplyAutoTitle($"기본 브라우저 · {preset.SearchName}");
        }

        if (CanApplyAutoDescription())
        {
            ApplyAutoDescription($"{preset.SearchName} 이름을 클립보드에 복사하고 Windows 기본 앱 설정 창을 엽니다.");
        }
    }

    private void ActivateTimerMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = false;
            _draft.ActivateTimer();
            if (CanApplyAutoTitle())
            {
                ApplyAutoTitle("타이머");
            }
        });
    }

    private void ActivateCustomTerminalMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = false;
            _showAdvancedTerminalSettings = true;
            _draft.ActivateCustomTerminalCommand();
        });
    }

    private void ActivateAdbConnectMode()
    {
        SwitchActionMode(() =>
        {
            _isBluetoothPresetSelected = false;
            _isDefaultBrowserPresetSelected = false;
            _showAdvancedTerminalSettings = false;
            _draft.ActivateAdbConnect();
        });
    }

    private void ActivateRemoteInstallAction()
    {
        ClearUntouchedAutoFilledPresetCopy();
        _isBluetoothPresetSelected = false;
        _isDefaultBrowserPresetSelected = false;
        _draft.ActivateRemoteInstall();

        if (!RemoteInstallPromptProject && string.IsNullOrWhiteSpace(RemoteInstallProjectPath))
        {
            var candidatePath = ResolveInitialRemoteInstallProjectPath();
            if (!string.IsNullOrWhiteSpace(candidatePath))
            {
                RemoteInstallProjectPath = candidatePath;
            }
        }
        else if (!RemoteInstallPromptProject)
        {
            RefreshRemoteInstallModules(autoRecommendModule: string.IsNullOrWhiteSpace(RemoteInstallModule));
        }

        if (RemoteInstallRules.IsAutoGeneratedSlotTitle(SnippetTitle))
        {
            SnippetTitle = RemoteInstallRules.RecommendDefaultSlotTitle(
                RemoteInstallProjectPath,
                RemoteInstallDeviceKind,
                RemoteInstallPromptProject);
        }

        NotifyActionModeTransition();
        _ = RefreshRemoteInstallDevicesAsync();
    }

    private void ActivateFolderMode() => SwitchActionMode(_draft.ActivateFolder);

    private void SwitchActionMode(Action apply)
    {
        ClearUntouchedAutoFilledPresetCopy();
        apply();
        NotifyActionModeTransition();
    }

    private bool CanApplyAutoTitle() =>
        string.IsNullOrWhiteSpace(SnippetTitle) || SnippetTitle == "새 실행 항목" || _hasAutoFilledTitle;

    private bool CanApplyAutoDescription() =>
        string.IsNullOrWhiteSpace(Description) || _hasAutoFilledDescription;

    private void ApplyAutoTitle(string title)
    {
        _draft.Title = title;
        _hasAutoFilledTitle = true;
        OnPropertyChanged(nameof(SnippetTitle));
        NotifyDetectedAudioIconChanged();
    }

    private void ApplyAutoDescription(string description)
    {
        _draft.Description = description;
        _hasAutoFilledDescription = true;
        OnPropertyChanged(nameof(Description));
    }

    private void ClearUntouchedAutoFilledPresetCopy()
    {
        if (_hasAutoFilledTitle)
        {
            _draft.Title = string.Empty;
            _hasAutoFilledTitle = false;
            OnPropertyChanged(nameof(SnippetTitle));
            NotifyDetectedAudioIconChanged();
        }

        if (_hasAutoFilledDescription)
        {
            _draft.Description = string.Empty;
            _hasAutoFilledDescription = false;
            OnPropertyChanged(nameof(Description));
        }
    }

    private void SyncBluetoothTerminalCommand()
    {
        _draft.ApplyBluetoothControlDefaults(_bluetoothControlAction, _bluetoothTarget);
        NotifyTerminalPropertiesChanged();
    }

    private void ChooseBluetoothDevice()
    {
        var selected = _dialogService.SelectPairedBluetoothDevice();
        if (selected is null) return;

        BluetoothTarget = selected.MacAddress;
        if (CanApplyAutoTitle())
        {
            var suffix = IsBluetoothDisconnectAction ? "off" : "on";
            SnippetTitle = $"{selected.DisplayName} {suffix}";
        }

        ErrorMessage = string.Empty;
    }

    private void ToggleAdvancedTerminalSettings() =>
        ShowAdvancedTerminalSettings = !_showAdvancedTerminalSettings;

    private void NotifyActionModeTransition()
    {
        OnPropertyChanged(nameof(ActionType));
        OnPropertyChanged(nameof(SelectedFileActionMode));
        NotifyActionTypePresentationChanged();
        NotifyFileActionModeChanged();
        NotifyTerminalPropertiesChanged();
        OnPropertyChanged(nameof(ShowSpotifyMediaConnectionNotice));
        NotifyImageChanged();
        NotifyDetectedAudioIconChanged();
    }

    private void NotifyTerminalPropertiesChanged()
    {
        OnPropertyChanged(nameof(TerminalCommand));
        OnPropertyChanged(nameof(SelectedTerminalShell));
        OnPropertyChanged(nameof(OpenTerminalWindow));
        OnPropertyChanged(nameof(RunAsAdministrator));
        OnPropertyChanged(nameof(IsTurnOffDisplayPresetActive));
        OnPropertyChanged(nameof(IsAdbPairingPresetActive));
        OnPropertyChanged(nameof(IsBluetoothPresetActive));
        OnPropertyChanged(nameof(IsDefaultBrowserPresetActive));
        OnPropertyChanged(nameof(SelectedDefaultBrowserKey));
        OnPropertyChanged(nameof(IsBluetoothConnectAction));
        OnPropertyChanged(nameof(IsBluetoothDisconnectAction));
        OnPropertyChanged(nameof(BluetoothTarget));
        OnPropertyChanged(nameof(IsCustomTerminalCommandActive));
        OnPropertyChanged(nameof(ShowAdvancedTerminalSettings));
        OnPropertyChanged(nameof(ShowTerminalCommandEditor));
        ErrorMessage = string.Empty;
    }

    private void RestoreLastNonFolderActionMode()
    {
        switch (_lastNonFolderPanel)
        {
            case ActionEditorPanel.OpenLaunch:
                IsOpenLaunchAction = true;
                break;
            case ActionEditorPanel.Media:
                IsMediaAction = true;
                break;
            case ActionEditorPanel.SystemUtility:
                IsSystemUtilityAction = true;
                break;
            case ActionEditorPanel.Terminal:
                IsTerminalAction = true;
                break;
            case ActionEditorPanel.Android:
                IsAndroidAction = true;
                break;
            default:
                IsPasteAction = true;
                break;
        }
    }

    private void NotifyActionTypePresentationChanged()
    {
        if (EditorPanel != ActionEditorPanel.Folder)
        {
            _lastNonFolderPanel = EditorPanel;
        }

        OnPropertyChanged(nameof(EditorPanel));
        OnPropertyChanged(nameof(IsActionSlotMode));
        OnPropertyChanged(nameof(IsPasteAction));
        OnPropertyChanged(nameof(IsOpenLaunchAction));
        OnPropertyChanged(nameof(IsMediaAction));
        OnPropertyChanged(nameof(IsSystemUtilityAction));
        OnPropertyChanged(nameof(IsTerminalAction));
        OnPropertyChanged(nameof(IsAndroidAction));
        OnPropertyChanged(nameof(IsFolderAction));
        OnPropertyChanged(nameof(ShowTestExecuteButton));
        OnPropertyChanged(nameof(CanTestExecute));
        _testExecuteCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsPasteTextMode));
        OnPropertyChanged(nameof(IsLaunchUrlMode));
        OnPropertyChanged(nameof(IsTimerMode));
        OnPropertyChanged(nameof(IsRemoteInstallMode));
    }

    private void NotifyFileActionModeChanged()
    {
        OnPropertyChanged(nameof(IsFileLaunchMode));
        OnPropertyChanged(nameof(IsFilePasteMode));
        OnPropertyChanged(nameof(FilePathLabel));
        OnPropertyChanged(nameof(FilePickerButtonText));
    }
}
