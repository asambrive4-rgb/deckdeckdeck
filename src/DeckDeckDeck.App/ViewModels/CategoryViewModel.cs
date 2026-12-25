// 역할: 선택된 카테고리 또는 폴더에 속한 슬롯 상태와 Android ADB 연결 요약 배지를 화면에 표시하고 클릭·폴더 진입 입력을 처리하는 화면 모델입니다.
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.ViewModels;

public sealed class CategoryViewModel : ObservableObject
{
    private readonly Category _category;
    private readonly Snippet? _currentFolder;
    private readonly Action<Category, SlotKey, Snippet?> _editSnippet;
    private readonly Action<Category, Snippet>? _openFolder;
    private readonly Func<Snippet, Task> _pasteSnippet;
    private readonly ISlotTimerCoordinator? _timerCoordinator;
    private readonly IAndroidRemoteInstallGateway? _androidRemoteInstallGateway;
    private string _androidConnectionSummaryText = "ADB 연결 확인 중...";

    public CategoryViewModel(
        Category category,
        CategoryGridState gridState,
        SlotGridViewModelFactory slotGridViewModelFactory,
        Action showHome,
        Action showSettings,
        Action<Category, SlotKey, Snippet?> editSnippet,
        Func<Snippet, Task> pasteSnippet,
        Action<SlotKey, SlotKey>? reorderSnippet = null,
        ISlotTimerCoordinator? timerCoordinator = null,
        IAndroidRemoteInstallGateway? androidRemoteInstallGateway = null,
        Snippet? currentFolder = null,
        Action<Category, Snippet>? openFolder = null,
        Action<SlotKey, ExternalSlotDropPayload>? onExternalDrop = null)
    {
        _category = category;
        _currentFolder = currentFolder;
        _editSnippet = editSnippet;
        _openFolder = openFolder;
        _pasteSnippet = pasteSnippet;
        _timerCoordinator = timerCoordinator;
        _androidRemoteInstallGateway = androidRemoteInstallGateway;

        Title = currentFolder?.Title ?? category.Name;
        Subtitle = currentFolder is null
            ? $"슬롯 {category.SlotKey.GetDisplayText()} 카테고리"
            : $"슬롯 {currentFolder.SlotKey.GetDisplayText()} 폴더";
        BackCommand = new RelayCommand(showHome);
        SettingsCommand = new RelayCommand(showSettings);
        RefreshAndroidConnectionCommand = new RelayCommand(() => _ = RefreshAndroidConnectionAsync());

        HasAndroidDeviceSlots = gridState.Snippets.Any(static snippet =>
            snippet.ActionType == SnippetActionType.RemoteInstall
            || TerminalCommandParameterRules.IsAdbWirelessConnectCommand(snippet.TerminalCommand));

        NumpadGrid = slotGridViewModelFactory.BuildSnippetGrid(
            gridState.Snippets,
            gridState.Settings,
            SelectSnippetSlot,
            EditSnippetSlot,
            reorderSnippet,
            gridState.FolderChildCounts,
            onExternalDrop);

        if (ShowAndroidConnectionSummary)
        {
            _ = RefreshAndroidConnectionAsync();
        }
    }

    public string Title { get; }

    public Guid CategoryId => _category.Id;

    public Guid? ParentSnippetId => _currentFolder?.Id;

    public string Subtitle { get; }

    public NumpadGridViewModel NumpadGrid { get; }

    public ICommand BackCommand { get; }

    public ICommand SettingsCommand { get; }

    public ICommand RefreshAndroidConnectionCommand { get; }

    public bool HasAndroidDeviceSlots { get; }

    public bool ShowAndroidConnectionSummary => HasAndroidDeviceSlots && _androidRemoteInstallGateway is not null;

    public string AndroidConnectionSummaryText
    {
        get => _androidConnectionSummaryText;
        private set => SetProperty(ref _androidConnectionSummaryText, value);
    }

    public bool SelectSlot(SlotKey slotKey)
    {
        NumpadGrid.SelectSlot(slotKey);
        return true;
    }

    public async Task RefreshAndroidConnectionAsync()
    {
        if (_androidRemoteInstallGateway is null)
        {
            return;
        }

        try
        {
            AndroidConnectionSummaryText = "ADB 연결 확인 중...";
            var devices = await _androidRemoteInstallGateway.ScanConnectedDevicesAsync();
            if (devices.Count == 0)
            {
                AndroidConnectionSummaryText = "ADB 연결: 없음 (1·2·3 슬롯으로 기기 연결)";
                return;
            }

            var tabletCount = devices.Count(static d => d.DeviceKind == RemoteInstallDeviceKind.Tablet);
            var phoneCount = devices.Count(static d => d.DeviceKind == RemoteInstallDeviceKind.Phone);
            var watchCount = devices.Count(static d => d.DeviceKind == RemoteInstallDeviceKind.Watch);
            var models = string.Join(", ", devices.Select(static d => d.Model));
            AndroidConnectionSummaryText =
                $"ADB 연결: 태블릿 {tabletCount} · 폰 {phoneCount} · 워치 {watchCount} ({models})";
        }
        catch
        {
            AndroidConnectionSummaryText = "ADB 연결 상태를 확인하지 못했습니다.";
        }
    }

    private void SelectSnippetSlot(SlotKey slotKey, Snippet? snippet)
    {
        if (snippet is null)
        {
            _editSnippet(_category, slotKey, snippet);
            return;
        }

        if (snippet.ActionType == SnippetActionType.Folder)
        {
            _openFolder?.Invoke(_category, snippet);
            return;
        }

        _ = PasteSnippetSafely(snippet);
    }

    private void EditSnippetSlot(SlotKey slotKey, Snippet? snippet)
    {
        _editSnippet(_category, slotKey, snippet);
    }

    private async Task PasteSnippetSafely(Snippet snippet)
    {
        try
        {
            await _pasteSnippet(snippet);
        }
        catch
        {
            // Paste failures are intentionally silent in this stage.
        }
    }
}
