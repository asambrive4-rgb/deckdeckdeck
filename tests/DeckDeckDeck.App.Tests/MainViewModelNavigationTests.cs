// 역할: 메인 화면에서 서브 화면(카테고리, 설정 등)으로의 전환 및 뒤로 가기 동작을 검증하는 단위 테스트 모음입니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.Composition;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.UseCases.Ports;
using DeckDeckDeck.App.ViewModels;
using DeckDeckDeck.App.Views;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using static DeckDeckDeck.App.Tests.TestAppFactory;

namespace DeckDeckDeck.App.Tests;
public sealed class MainViewModelNavigationTests
{
    [Fact]
    public void MainViewModelLoadsHomeOnlyAfterExplicitInitialization()
    {
        var services = CreateServices();
        var viewModel = CreateMainViewModel(services, initializeHome: false);

        Assert.Null(viewModel.CurrentViewModel);

        viewModel.InitializeHome();

        Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);
    }

    [Fact]
    public void HomeHotkeyAlwaysReturnsToHome()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);
        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);

        viewModel.OpenHomeFromHotkey();

        Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);
    }

    [Fact]
    public void HomeHotkeyDoesNotRebuildHomeWhenAlreadyVisible()
    {
        var services = CreateServices();
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);

        viewModel.OpenHomeFromHotkey();

        Assert.Same(home, viewModel.CurrentViewModel);
    }

    [Fact]
    public void DirectCategoryHotkeyOpensExistingCategory()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);

        var category = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        Assert.Equal("Writing", category.Title);
        Assert.Equal("Writing", viewModel.TopBarTitle);
    }

    [Fact]
    public void DirectCategoryHotkeyDoesNotRebuildCurrentCategory()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);
        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var category = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);

        Assert.Same(category, viewModel.CurrentViewModel);
    }

    [Fact]
    public void DirectCategoryHotkeyOpensExistingSymbolCategory()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.NumpadAdd, "Symbols", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.NumpadAdd);

        var category = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        Assert.Equal("Symbols", category.Title);
        Assert.Equal("Symbols", viewModel.TopBarTitle);
    }

    [Fact]
    public void DirectCategoryHotkeyOpensCategoryEditorForEmptySlot()
    {
        var services = CreateServices();
        var enteredEditMode = false;
        var viewModel = CreateMainViewModel(
            services,
            enterEditMode: () => enteredEditMode = true);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad2);

        var editor = Assert.IsType<CategoryEditViewModel>(viewModel.CurrentViewModel);
        Assert.Equal("2", editor.KeyText);
        Assert.Equal("카테고리 · 2", viewModel.TopBarTitle);
        Assert.False(viewModel.ShowTopBarBluetoothButton);
        Assert.True(enteredEditMode);
    }

    [Fact]
    public void DirectCategoryHotkeyDoesNotNavigateWhenSlotIsDisabled()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        services.SettingsRepository.SetCategorySlotEnabled(SlotKey.Numpad1, false);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);

        Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);
        Assert.Equal("슬롯 1은 사용 안 함 상태입니다.", viewModel.StatusMessage);
    }

    [Fact]
    public void HomeSettingsCommandOpensSettingsViewModel()
    {
        var services = CreateServices();
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);

        home.SettingsCommand.Execute(null);

        Assert.IsType<SettingsViewModel>(viewModel.CurrentViewModel);
        Assert.Equal("설정", viewModel.TopBarTitle);
    }

    [Fact]
    public void HomeHotkeyTileOpensHotkeyList()
    {
        var services = CreateServices();
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);

        Assert.True(home.NumpadGrid.HotkeyTile.IsEnabled);
        home.NumpadGrid.HotkeyTile.SelectCommand.Execute(null);

        var list = Assert.IsType<HotkeyListViewModel>(viewModel.CurrentViewModel);
        Assert.True(list.IsEmpty);
        Assert.True(viewModel.ShowTopBarBackButton);
        Assert.Same(list.BackCommand, viewModel.TopBarBackCommand);
    }

    [Fact]
    public void CategoryHotkeyTileIsDisabled()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var category = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);

        Assert.False(category.NumpadGrid.HotkeyTile.IsEnabled);
        Assert.False(category.NumpadGrid.HotkeyTile.SelectCommand.CanExecute(null));
    }

    [Fact]
    public void HomeTopBarShowsSettingsWithoutTitleOrBack()
    {
        var services = CreateServices();
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);

        Assert.Equal(string.Empty, viewModel.TopBarTitle);
        Assert.Equal(BluetoothAudioStatusRules.DisconnectedText, viewModel.TopBarStatusMessage);
        Assert.False(viewModel.ShowTopBarTitle);
        Assert.False(viewModel.ShowTopBarBackButton);
        Assert.True(viewModel.ShowTopBarSettingsButton);
        Assert.Null(viewModel.TopBarBackCommand);
        Assert.Same(home.SettingsCommand, viewModel.TopBarSettingsCommand);
    }

    [Fact]
    public void CategoryTopBarShowsCategoryNameBackAndSettings()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var category = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);

        Assert.Equal("Writing", viewModel.TopBarTitle);
        Assert.True(viewModel.ShowTopBarTitle);
        Assert.True(viewModel.ShowTopBarBackButton);
        Assert.True(viewModel.ShowTopBarSettingsButton);
        Assert.Same(category.BackCommand, viewModel.TopBarBackCommand);
        Assert.Same(category.SettingsCommand, viewModel.TopBarSettingsCommand);
    }

    [Fact]
    public void SettingsTopBarShowsTitleAndBackWithoutSettings()
    {
        var services = CreateServices();
        var viewModel = CreateMainViewModel(services);

        viewModel.TopBarSettingsCommand!.Execute(null);
        var settings = Assert.IsType<SettingsViewModel>(viewModel.CurrentViewModel);

        Assert.Equal("설정", viewModel.TopBarTitle);
        Assert.True(viewModel.ShowTopBarTitle);
        Assert.True(viewModel.ShowTopBarBackButton);
        Assert.False(viewModel.ShowTopBarSettingsButton);
        Assert.Same(settings.BackCommand, viewModel.TopBarBackCommand);
        Assert.Null(viewModel.TopBarSettingsCommand);
    }

    [Fact]
    public void CategoryEditorTopBarShowsSlotTitleAndBackWithoutSettings()
    {
        var services = CreateServices();
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);

        home.NumpadGrid.Numpad2.EditCommand.Execute(null);
        var editor = Assert.IsType<CategoryEditViewModel>(viewModel.CurrentViewModel);

        Assert.Equal("카테고리 · 2", viewModel.TopBarTitle);
        Assert.True(viewModel.ShowTopBarTitle);
        Assert.True(viewModel.ShowTopBarBackButton);
        Assert.False(viewModel.ShowTopBarSettingsButton);
        Assert.False(viewModel.ShowTopBarBluetoothButton);
        Assert.Same(editor.CancelCommand, viewModel.TopBarBackCommand);
        Assert.Null(viewModel.TopBarSettingsCommand);
    }

    [Fact]
    public void SnippetEditorTopBarShowsSlotTitleAndBackWithoutSettings()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var category = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        Assert.True(viewModel.ShowTopBarBluetoothButton);
        category.NumpadGrid.Numpad3.EditCommand.Execute(null);
        var editor = Assert.IsType<SnippetEditViewModel>(viewModel.CurrentViewModel);

        Assert.Equal("슬롯 3 편집", viewModel.TopBarTitle);
        Assert.True(viewModel.ShowTopBarTitle);
        Assert.True(viewModel.ShowTopBarBackButton);
        Assert.False(viewModel.ShowTopBarSettingsButton);
        Assert.False(viewModel.ShowTopBarBluetoothButton);
        Assert.Same(editor.CancelCommand, viewModel.TopBarBackCommand);
        Assert.Null(viewModel.TopBarSettingsCommand);
    }

    [Fact]
    public void HomeSlotEditCommandOpensCategoryEditor()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);
        Assert.True(viewModel.ShowTopBarBluetoothButton);

        home.NumpadGrid.Numpad1.EditCommand.Execute(null);

        var editor = Assert.IsType<CategoryEditViewModel>(viewModel.CurrentViewModel);
        Assert.Equal("카테고리 · 1", viewModel.TopBarTitle);
        Assert.Equal("1", editor.KeyText);
    }

    [Fact]
    public void CategoryEditorCancelReturnsHome()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);
        home.NumpadGrid.Numpad1.EditCommand.Execute(null);
        var editor = Assert.IsType<CategoryEditViewModel>(viewModel.CurrentViewModel);

        editor.CancelCommand.Execute(null);

        Assert.Same(home, viewModel.CurrentViewModel);
    }

    [Fact]
    public void CategoryEditorSaveReturnsHome()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);
        home.NumpadGrid.Numpad1.EditCommand.Execute(null);
        var editor = Assert.IsType<CategoryEditViewModel>(viewModel.CurrentViewModel);
        editor.Name = "Writing Updated";

        editor.SaveCommand.Execute(null);

        var refreshedHome = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);
        Assert.NotSame(home, refreshedHome);
        Assert.Equal("Writing Updated", Assert.Single(services.CategoryRepository.GetAll()).Name);
        Assert.Equal("Writing Updated", refreshedHome.NumpadGrid.Numpad1.Title);
    }

    [Fact]
    public void ReturningHomeFromCategoryReusesHomeViewModel()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var category = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        category.BackCommand.Execute(null);

        Assert.Same(home, viewModel.CurrentViewModel);
    }

    [Fact]
    public void ReopeningSameCategoryReusesCategoryViewModel()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var first = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        first.BackCommand.Execute(null);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var second = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);

        Assert.Same(first, second);
    }

    [Fact]
    public void SwitchingBetweenTwoCategoriesReusesBothViewModels()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        services.CategoryRepository.Create(SlotKey.Numpad2, "Research", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var writing = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        writing.BackCommand.Execute(null);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad2);
        var research = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        research.BackCommand.Execute(null);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        Assert.Same(writing, viewModel.CurrentViewModel);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad2);
        Assert.Same(research, viewModel.CurrentViewModel);
    }

    [Fact]
    public void SnippetEditorSaveRebuildsCategoryViewModel()
    {
        var services = CreateServices();
        var category = services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        services.SnippetRepository.Create(category.Id, SlotKey.Numpad3, "Structure", "Make this clearer.", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var categoryViewModel = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        categoryViewModel.NumpadGrid.Numpad3.EditCommand.Execute(null);
        var editor = Assert.IsType<SnippetEditViewModel>(viewModel.CurrentViewModel);
        editor.SnippetTitle = "Structure Updated";

        editor.SaveCommand.Execute(null);

        var refreshedCategory = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        Assert.NotSame(categoryViewModel, refreshedCategory);
        Assert.Equal("Structure Updated", refreshedCategory.NumpadGrid.Numpad3.Title);
    }

    [Fact]
    public void SnippetEditorCancelReusesCategoryViewModel()
    {
        var services = CreateServices();
        var category = services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        services.SnippetRepository.Create(category.Id, SlotKey.Numpad3, "Structure", "Make this clearer.", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var categoryViewModel = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        categoryViewModel.NumpadGrid.Numpad3.EditCommand.Execute(null);
        var editor = Assert.IsType<SnippetEditViewModel>(viewModel.CurrentViewModel);

        editor.CancelCommand.Execute(null);

        Assert.Same(categoryViewModel, viewModel.CurrentViewModel);
    }

    [Fact]
    public void CategorySlotEditCommandOpensSnippetEditor()
    {
        var services = CreateServices();
        var category = services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        services.SnippetRepository.Create(category.Id, SlotKey.Numpad3, "Structure", "Make this clearer.", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var categoryViewModel = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        categoryViewModel.NumpadGrid.Numpad3.EditCommand.Execute(null);

        Assert.IsType<SnippetEditViewModel>(viewModel.CurrentViewModel);
        Assert.Equal("슬롯 3 편집", viewModel.TopBarTitle);
    }

    [Fact]
    public void DisabledSlotEditCommandStillOpensCategoryEditor()
    {
        var services = CreateServices();
        services.SettingsRepository.SetCategorySlotEnabled(SlotKey.Numpad2, false);
        var viewModel = CreateMainViewModel(services);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);

        Assert.False(home.NumpadGrid.Numpad2.SelectCommand.CanExecute(null));
        home.NumpadGrid.Numpad2.EditCommand.Execute(null);

        var editor = Assert.IsType<CategoryEditViewModel>(viewModel.CurrentViewModel);
        Assert.Equal("2", editor.KeyText);
        Assert.Equal("카테고리 · 2", viewModel.TopBarTitle);
    }

    [Fact]
    public void EmptyCategorySlotEditorCanSaveSlotEnabledOnly()
    {
        var services = CreateServices();
        var autoBackup = new RecordingAutoBackupCoordinator();
        var viewModel = CreateMainViewModel(services, autoBackupCoordinator: autoBackup);
        var home = Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);

        home.NumpadGrid.Numpad2.EditCommand.Execute(null);
        var editor = Assert.IsType<CategoryEditViewModel>(viewModel.CurrentViewModel);
        editor.IsSlotEnabled = false;
        editor.SaveCommand.Execute(null);

        var settings = services.SettingsRepository.Load();
        Assert.False(settings.EnabledCategorySlotKeys[SlotKey.Numpad2]);
        Assert.True(settings.EnabledSnippetSlotKeys[SlotKey.Numpad2]);
        Assert.IsType<HomeViewModel>(viewModel.CurrentViewModel);
        Assert.Equal(1, autoBackup.RequestCount);
    }

    [Fact]
    public void EmptySnippetSlotEditorCanSaveSlotEnabledOnly()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        var autoBackup = new RecordingAutoBackupCoordinator();
        var viewModel = CreateMainViewModel(services, autoBackupCoordinator: autoBackup);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var categoryViewModel = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        categoryViewModel.NumpadGrid.Numpad4.EditCommand.Execute(null);
        var editor = Assert.IsType<SnippetEditViewModel>(viewModel.CurrentViewModel);
        editor.IsSlotEnabled = false;
        editor.SaveCommand.Execute(null);

        var settings = services.SettingsRepository.Load();
        Assert.True(settings.EnabledCategorySlotKeys[SlotKey.Numpad4]);
        Assert.False(settings.EnabledSnippetSlotKeys[SlotKey.Numpad4]);
        Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        Assert.Equal(1, autoBackup.RequestCount);
    }

    [Fact]
    public void DisabledCategorySlotDoesNotDisableSameSnippetSlot()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "Writing", null);
        services.SettingsRepository.SetCategorySlotEnabled(SlotKey.Numpad4, false);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var categoryViewModel = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);

        Assert.True(categoryViewModel.NumpadGrid.Numpad4.SelectCommand.CanExecute(null));
        viewModel.SelectSlot(SlotKey.Numpad4);

        Assert.IsType<SnippetEditViewModel>(viewModel.CurrentViewModel);
    }

    [Fact]
    public void DisabledSnippetSlotDoesNotDisableSameCategorySlot()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad4, "Writing", null);
        services.SettingsRepository.SetSnippetSlotEnabled(SlotKey.Numpad4, false);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad4);

        var category = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        Assert.Equal("Writing", category.Title);
        Assert.Equal("Writing", viewModel.TopBarTitle);
    }

    [Fact]
    public void TopBarStatusMessageShowsBluetoothAudioFromGateway()
    {
        var services = CreateServices();
        var gateway = new StubBluetoothAudioStatusGateway(
            new BluetoothAudioStatusSnapshot(true, "Buds3 Pro", 69));
        var viewModel = CreateMainViewModel(services, bluetoothAudioStatusGateway: gateway);

        Assert.Equal("Buds3 Pro · 69%", viewModel.TopBarStatusMessage);
        Assert.Equal("Buds3 Pro · 69%", viewModel.TopBarStatusToolTip);
    }

    [Fact]
    public void Numpad8CategoryHotkeyAlwaysBypassesCacheAndRebuildsCategory()
    {
        var services = CreateServices();
        services.CategoryRepository.Create(SlotKey.Numpad1, "General", null);
        services.CategoryRepository.Create(SlotKey.Numpad8, "Android", null);
        var viewModel = CreateMainViewModel(services);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var cachedGeneral = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        viewModel.OpenHomeFromHotkey();
        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad1);
        Assert.Same(cachedGeneral, viewModel.CurrentViewModel);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad8);
        var first = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);

        // Ctrl + 8 while already on category 8 still creates a fresh instance.
        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad8);
        var second = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        Assert.NotSame(first, second);

        // Ctrl + 8 after returning to Home also ignores LRU cache.
        viewModel.OpenHomeFromHotkey();
        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad8);
        var third = Assert.IsType<CategoryViewModel>(viewModel.CurrentViewModel);
        Assert.NotSame(second, third);
    }

    [Fact]
    public async Task Numpad8CategoryHotkeyRescansAndroidDevicesOnEveryPress()
    {
        var services = CreateServices();
        var category = services.CategoryRepository.Create(SlotKey.Numpad8, "Android", null);
        services.SnippetRepository.Create(category.Id, SlotKey.Numpad4, new SnippetSaveData(
            Title: "폰 원격설치",
            Content: string.Empty,
            Description: null,
            ImagePath: null,
            ThumbnailPath: null,
            ActionType: SnippetActionType.RemoteInstall,
            RemoteInstallProjectPath: @"C:\Projects\SampleApp",
            RemoteInstallModule: ":app",
            RemoteInstallDeviceKind: RemoteInstallDeviceKind.Phone));

        var spyGateway = new SpyAndroidGateway();
        var composition = AppComposition.Create(
            services.CategoryRepository,
            services.BackupGateway,
            new DialogAdapter(),
            services.SettingsRepository,
            services.SnippetRepository,
            services.HotkeyActionRepository,
            services.SnippetImageResolver,
            new RecordingClipboardPasteGateway(),
            new RecordingFileLaunchGatewayAdapter(),
            new RecordingUrlLaunchGatewayAdapter(),
            new RecordingSystemMediaActionGatewayAdapter(),
            new RecordingTerminalCommandGatewayAdapter(),
            new SpotifyConnectionGatewayAdapter(new RecordingUrlLaunchGatewayAdapter()),
            new RecordingSpotifyMediaActionGatewayAdapter(),
            new RecordingStartupRegistrationGateway(),
            services.StoredImagePathResolver,
            services.FileLogger,
            services.ImageFileRepository,
            new SlotGridViewModelFactory(services.StoredImagePathResolver, services.SnippetImageResolver),
            new FakeClipboardAdapter(null),
            new RecordingFilePasteGateway(),
            androidRemoteInstallGateway: spyGateway);

        using var viewModel = new MainViewModel(
            composition.CreateMainViewModelDependencies(
                autoBackupCoordinator: null,
                executeActionAsync: _ => Task.CompletedTask,
                bluetoothAudioStatusGateway: new StubBluetoothAudioStatusGateway()));
        viewModel.InitializeHome();

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad8);
        await spyGateway.WaitForScanCountAsync(1);

        viewModel.OpenHomeFromHotkey();
        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad8);
        await spyGateway.WaitForScanCountAsync(2);

        viewModel.OpenCategoryFromHotkey(SlotKey.Numpad8);
        await spyGateway.WaitForScanCountAsync(3);

        Assert.Equal(3, spyGateway.ScanCallCount);
    }

    private sealed class SpyAndroidGateway : IAndroidRemoteInstallGateway
    {
        private int _scanCallCount;

        public int ScanCallCount => Volatile.Read(ref _scanCallCount);

        public IReadOnlyList<AndroidAppModuleInfo> ScanProjectModules(string? projectPath) => [];

        public Task<IReadOnlyList<AndroidConnectedDeviceInfo>> ScanConnectedDevicesAsync(
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _scanCallCount);
            return Task.FromResult<IReadOnlyList<AndroidConnectedDeviceInfo>>([]);
        }

        public Task<bool> TryStartRemoteInstallAsync(
            AndroidRemoteInstallRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public async Task WaitForScanCountAsync(int expectedCount)
        {
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (ScanCallCount < expectedCount && DateTime.UtcNow < deadline)
            {
                await Task.Delay(15);
            }

            Assert.True(ScanCallCount >= expectedCount, $"Expected at least {expectedCount} scans, got {ScanCallCount}.");
        }
    }

    [Fact]
    public void SaveWindowPlacementDoesNotRequestAutoBackup()
    {
        var services = CreateServices();
        var autoBackup = new RecordingAutoBackupCoordinator();
        var viewModel = CreateMainViewModel(services, autoBackupCoordinator: autoBackup);

        viewModel.SaveWindowPlacement(10, 20, "Monitor1");

        var settings = services.SettingsRepository.Load();
        Assert.Equal(10, settings.LastWindowLeft);
        Assert.Equal(20, settings.LastWindowTop);
        Assert.Equal("Monitor1", settings.LastWindowScreenDeviceName);
        Assert.Equal(0, autoBackup.RequestCount);
    }
}

