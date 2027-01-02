// 역할: 프로그램 시작 시 필요한 화면, 저장소, 외부 연동 부품들을 하나로 조립하고 초기화합니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Infrastructure.Diagnostics;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using DeckDeckDeck.App.ViewModels;
using DeckDeckDeck.App.Views;
using System.Windows;

namespace DeckDeckDeck.App.Composition;

/// <summary>
/// Storage/DB bootstrap completed before (or off) the UI thread so the shell can show earlier.
/// </summary>
internal sealed class AppCompositionBootstrap
{
    public AppCompositionBootstrap(
        AppStoragePaths storagePaths,
        AppDbContextFactory dbContextFactory,
        FileLogger fileLogger,
        SettingsRepository settingsRepository)
    {
        StoragePaths = storagePaths;
        DbContextFactory = dbContextFactory;
        FileLogger = fileLogger;
        SettingsRepository = settingsRepository;
    }

    public AppStoragePaths StoragePaths { get; }

    public AppDbContextFactory DbContextFactory { get; }

    public FileLogger FileLogger { get; }

    public SettingsRepository SettingsRepository { get; }
}

internal sealed record AppComposition(
    CategoryRepository CategoryRepository,
    BackupGateway? BackupGateway,
    DialogAdapter DialogAdapter,
    SettingsRepository SettingsRepository,
    SnippetRepository SnippetRepository,
    HotkeyActionRepository HotkeyActionRepository,
    SnippetImageResolver? SnippetImageResolver,
    IClipboardPasteGateway ClipboardPasteGateway,
    IFilePasteGateway FilePasteGateway,
    IFileLaunchGateway FileLaunchGatewayAdapter,
    IUrlLaunchGateway UrlLaunchGatewayAdapter,
    IMediaActionGateway SystemMediaActionGatewayAdapter,
    ITerminalCommandGateway TerminalCommandGatewayAdapter,
    ISpotifyConnectionGateway SpotifyConnectionGatewayAdapter,
    ISpotifyMediaActionGateway SpotifyMediaActionGatewayAdapter,
    IStartupRegistrationGateway StartupRegistrationGateway,
    IStoredImagePathResolver StoredImagePathResolver,
    FileLogger? FileLogger,
    ImageFileRepository? ImageFileRepository,
    SlotGridViewModelFactory SlotGridViewModelFactory,
    ExecuteSnippetActionUseCase ExecuteSnippetActionUseCase,
    ResolveCategoryHotkeyUseCase ResolveCategoryHotkeyUseCase,
    ISpotifyConnectionUseCase SpotifyConnectionUseCase,
    IClipboardAdapter ClipboardAdapter,
    SlotTimerUseCases SlotTimerUseCases,
    SlotTimerCoordinator SlotTimerCoordinator,
    IAndroidRemoteInstallGateway? AndroidRemoteInstallGateway = null,
    IBluetoothDeviceControlGateway? BluetoothDeviceControlGateway = null,
    IWebPageMetadataGateway? WebPageMetadataGateway = null,
    ISnippetPackageGateway? SnippetPackageGateway = null)
{
    public static AppComposition CreateDefault(StartupTimingLog? startupTiming = null)
    {
        var bootstrap = PrepareStorageAndDatabase(startupTiming);
        return CreateFromBootstrap(bootstrap, startupTiming);
    }

    /// <summary>
    /// Heavy I/O: directories, SQLite ensure, one-time path migration.
    /// Safe to run on a background thread before UI composition.
    /// </summary>
    public static AppCompositionBootstrap PrepareStorageAndDatabase(StartupTimingLog? startupTiming = null)
    {
        AppStoragePaths appStoragePaths;
        using (startupTiming?.Measure("storage prepare"))
        {
            appStoragePaths = new AppStoragePaths();
            appStoragePaths.EnsureCreated();
            appStoragePaths.CleanupStaleTempDirectories();
        }

        AppDbContextFactory dbContextFactory;
        using (startupTiming?.Measure("database prepare"))
        {
            dbContextFactory = new AppDbContextFactory(appStoragePaths.DatabasePath);
            dbContextFactory.EnsureCreated();
        }

        FileLogger fileLogger;
        SettingsRepository settingsRepository;
        using (startupTiming?.Measure("startup maintenance"))
        {
            fileLogger = new FileLogger(appStoragePaths);
            new StartupMaintenanceUseCase(
                new StartupMaintenanceStateRepository(dbContextFactory),
                new StoredPathMigration(dbContextFactory, appStoragePaths))
                .Execute();

            // 첫 설정 조회와 DPAPI 복호화를 백그라운드 스레드에서 미리 완료해 UI 스레드 DB 대기를 없앤다.
            settingsRepository = new SettingsRepository(dbContextFactory);
            _ = settingsRepository.Load();
        }

        return new AppCompositionBootstrap(appStoragePaths, dbContextFactory, fileLogger, settingsRepository);
    }

    public void Dispose()
    {
        (SlotTimerUseCases as IDisposable)?.Dispose();
        (ClipboardPasteGateway as IDisposable)?.Dispose();
        (AndroidRemoteInstallGateway as IDisposable)?.Dispose();
        (BluetoothDeviceControlGateway as IDisposable)?.Dispose();
    }

    /// <summary>
    /// Builds service graph from a prepared bootstrap. Prefer UI thread for WPF adapters.
    /// </summary>
    public static AppComposition CreateFromBootstrap(
        AppCompositionBootstrap bootstrap,
        StartupTimingLog? startupTiming = null)
    {
        var appStoragePaths = bootstrap.StoragePaths;
        var dbContextFactory = bootstrap.DbContextFactory;
        var fileLogger = bootstrap.FileLogger;

        CategoryRepository categoryRepository;
        SettingsRepository settingsRepository;
        SnippetRepository snippetRepository;
        HotkeyActionRepository hotkeyActionRepository;
        IStoredImagePathResolver storedImagePathResolver;
        SlotGridViewModelFactory slotGridViewModelFactory;
        SnippetImageResolver snippetImageResolver;
        ClipboardPasteGateway clipboardPasteGateway;
        IFileLaunchGateway fileLaunchGatewayAdapter;
        IUrlLaunchGateway urlLaunchGatewayAdapter;
        IMediaActionGateway systemMediaActionGatewayAdapter;
        ITerminalCommandGateway terminalCommandGatewayAdapter;
        IClipboardAdapter clipboardAdapter;
        ISpotifyMediaActionGateway spotifyMediaActionGatewayAdapter;
        ExecuteSnippetActionUseCase executeSnippetActionUseCase;
        ResolveCategoryHotkeyUseCase resolveCategoryHotkeyUseCase;
        SlotTimerUseCases slotTimerUseCases;
        SlotTimerCoordinator slotTimerCoordinator;

        using (startupTiming?.Measure("core composition"))
        {
            categoryRepository = new CategoryRepository(dbContextFactory);
            settingsRepository = bootstrap.SettingsRepository;
            snippetRepository = new SnippetRepository(dbContextFactory);
            hotkeyActionRepository = new HotkeyActionRepository(dbContextFactory);
            storedImagePathResolver = new StoredImagePathResolver(appStoragePaths);

            var fileIconCacheRepository = new FileIconCacheRepository(
                appStoragePaths,
                new ShellFileIconExtractor(),
                fileLogger);
            snippetImageResolver = new SnippetImageResolver(fileIconCacheRepository, storedImagePathResolver);
            
            var toastGateway = new WpfToastNotificationGateway();
            slotTimerUseCases = new SlotTimerUseCases(toastGateway);
            slotTimerCoordinator = new SlotTimerCoordinator(slotTimerUseCases, PromptTimerDuration);
            slotGridViewModelFactory = new SlotGridViewModelFactory(storedImagePathResolver, snippetImageResolver, slotTimerUseCases);

            clipboardAdapter = new WpfClipboardAdapter();
            fileLaunchGatewayAdapter = new FileLaunchGatewayAdapter();
            urlLaunchGatewayAdapter = new UrlLaunchGatewayAdapter();
            terminalCommandGatewayAdapter = new TerminalCommandGatewayAdapter(appStoragePaths.TempPath);
            systemMediaActionGatewayAdapter = new SystemMediaActionGatewayAdapter();
            clipboardPasteGateway = new ClipboardPasteGateway(
                clipboardAdapter,
                new Win32KeyboardInputAdapter(),
                new Win32WindowFocusAdapter());

            // Required by action execution on home; keep with core.
            spotifyMediaActionGatewayAdapter = new SpotifyMediaActionGatewayAdapter(settingsRepository);
            resolveCategoryHotkeyUseCase = new ResolveCategoryHotkeyUseCase(
                categoryRepository,
                settingsRepository);
        }

        BackupGateway backupGateway;
        ImageFileRepository imageFileRepository;
        ISpotifyConnectionGateway spotifyConnectionGatewayAdapter;
        IStartupRegistrationGateway startupRegistrationGateway;
        ISpotifyConnectionUseCase spotifyConnectionUseCase;
        DialogAdapter dialogAdapter;
        IAndroidRemoteInstallGateway androidRemoteInstallGateway;
        IBluetoothDeviceControlGateway bluetoothDeviceControlGateway;
        IWebPageMetadataGateway webPageMetadataGateway;
        ISnippetPackageGateway snippetPackageGateway;

        // Secondary services timed separately for L1; still assembled before first home for a complete graph.
        using (startupTiming?.Measure("deferred composition"))
        {
            backupGateway = new BackupGateway(appStoragePaths, settingsRepository, fileLogger);
            imageFileRepository = new ImageFileRepository(appStoragePaths);
            spotifyConnectionGatewayAdapter = new SpotifyConnectionGatewayAdapter(urlLaunchGatewayAdapter);
            startupRegistrationGateway = new WindowsStartupRegistrationGateway();
            spotifyConnectionUseCase = new SpotifyConnectionUseCase(
                settingsRepository,
                spotifyConnectionGatewayAdapter,
                urlLaunchGatewayAdapter);
            dialogAdapter = new DialogAdapter();
            androidRemoteInstallGateway = new AndroidRemoteInstallGateway(fileLogger);
            bluetoothDeviceControlGateway = new WindowsBluetoothDeviceControlGateway(fileLogger);
            webPageMetadataGateway = new WebPageMetadataGateway(appStoragePaths, logger: fileLogger);
            snippetPackageGateway = new SnippetPackageGateway(appStoragePaths, fileLogger);
            executeSnippetActionUseCase = CreateExecuteSnippetActionUseCase(
                clipboardPasteGateway,
                fileLaunchGatewayAdapter,
                urlLaunchGatewayAdapter,
                systemMediaActionGatewayAdapter,
                spotifyMediaActionGatewayAdapter,
                terminalCommandGatewayAdapter,
                clipboardPasteGateway,
                dialogAdapter,
                slotTimerCoordinator,
                displayPowerGateway: new DisplayPowerGatewayAdapter(),
                bluetoothDeviceControlGateway: bluetoothDeviceControlGateway,
                androidRemoteInstallGateway: androidRemoteInstallGateway,
                settingsRepository: settingsRepository,
                snippetRepository: snippetRepository);
        }

        return new AppComposition(
            categoryRepository,
            backupGateway,
            dialogAdapter,
            settingsRepository,
            snippetRepository,
            hotkeyActionRepository,
            snippetImageResolver,
            clipboardPasteGateway,
            clipboardPasteGateway,
            fileLaunchGatewayAdapter,
            urlLaunchGatewayAdapter,
            systemMediaActionGatewayAdapter,
            terminalCommandGatewayAdapter,
            spotifyConnectionGatewayAdapter,
            spotifyMediaActionGatewayAdapter,
            startupRegistrationGateway,
            storedImagePathResolver,
            fileLogger,
            imageFileRepository,
            slotGridViewModelFactory,
            executeSnippetActionUseCase,
            resolveCategoryHotkeyUseCase,
            spotifyConnectionUseCase,
            clipboardAdapter,
            slotTimerUseCases,
            slotTimerCoordinator,
            androidRemoteInstallGateway,
            bluetoothDeviceControlGateway,
            webPageMetadataGateway,
            snippetPackageGateway);
    }

    public static AppComposition Create(
        CategoryRepository categoryRepository,
        BackupGateway? backupGateway,
        DialogAdapter dialogAdapter,
        SettingsRepository settingsRepository,
        SnippetRepository snippetRepository,
        HotkeyActionRepository hotkeyActionRepository,
        SnippetImageResolver? snippetImageResolver,
        IClipboardPasteGateway? clipboardPasteGateway,
        IFileLaunchGateway? fileLaunchGateway,
        IUrlLaunchGateway? urlLaunchGateway,
        IMediaActionGateway? mediaActionGateway,
        ITerminalCommandGateway? terminalCommandGateway,
        ISpotifyConnectionGateway? spotifyConnectionGateway,
        ISpotifyMediaActionGateway? spotifyMediaActionGateway,
        IStartupRegistrationGateway? startupRegistrationGateway,
        IStoredImagePathResolver? storedImagePathResolver,
        FileLogger? fileLogger,
        ImageFileRepository? imageFileRepository,
        SlotGridViewModelFactory slotGridViewModelFactory,
        IClipboardAdapter? clipboardAdapter,
        IFilePasteGateway? filePasteGateway = null,
        SlotTimerUseCases? slotTimerUseCases = null,
        SlotTimerCoordinator? slotTimerCoordinator = null,
        IDisplayPowerGateway? displayPowerGateway = null,
        IBluetoothDeviceControlGateway? bluetoothDeviceControlGateway = null,
        IAndroidRemoteInstallGateway? androidRemoteInstallGateway = null,
        IWebPageMetadataGateway? webPageMetadataGateway = null,
        ISnippetPackageGateway? snippetPackageGateway = null)
    {
        var effectiveClipboardPasteGateway = clipboardPasteGateway ?? new ClipboardPasteGateway();
        var effectiveFileLaunchGatewayAdapter = fileLaunchGateway ?? new FileLaunchGatewayAdapter();
        var effectiveUrlLaunchGatewayAdapter = urlLaunchGateway ?? new UrlLaunchGatewayAdapter();
        var effectiveSystemMediaActionGatewayAdapter = mediaActionGateway ?? new SystemMediaActionGatewayAdapter();
        var effectiveTerminalCommandGatewayAdapter = terminalCommandGateway ?? new TerminalCommandGatewayAdapter();
        var effectiveSpotifyConnectionGatewayAdapter = spotifyConnectionGateway
            ?? new SpotifyConnectionGatewayAdapter(effectiveUrlLaunchGatewayAdapter);
        var effectiveSpotifyMediaActionGatewayAdapter = spotifyMediaActionGateway
            ?? new SpotifyMediaActionGatewayAdapter(settingsRepository);
        var effectiveStartupRegistrationGateway = startupRegistrationGateway
            ?? new WindowsStartupRegistrationGateway();
        var effectiveStoredImagePathResolver = storedImagePathResolver
            ?? new StoredImagePathResolver(new AppStoragePaths());
        var effectiveClipboardAdapter = clipboardAdapter ?? new WpfClipboardAdapter();
        var effectiveFilePasteGateway = filePasteGateway
            ?? effectiveClipboardPasteGateway as IFilePasteGateway
            ?? new ClipboardPasteGateway(
                effectiveClipboardAdapter,
                new Win32KeyboardInputAdapter(),
                new Win32WindowFocusAdapter());

        var effectiveToastGateway = new WpfToastNotificationGateway();
        var effectiveSlotTimerUseCases = slotTimerUseCases ?? new SlotTimerUseCases(effectiveToastGateway);
        var effectiveSlotTimerCoordinator = slotTimerCoordinator
            ?? new SlotTimerCoordinator(effectiveSlotTimerUseCases, PromptTimerDuration);
        var effectiveAndroidRemoteInstallGateway = androidRemoteInstallGateway
            ?? new AndroidRemoteInstallGateway(fileLogger);
        var effectiveBluetoothDeviceControlGateway = bluetoothDeviceControlGateway
            ?? new WindowsBluetoothDeviceControlGateway(fileLogger);

        return new AppComposition(
            categoryRepository,
            backupGateway,
            dialogAdapter,
            settingsRepository,
            snippetRepository,
            hotkeyActionRepository,
            snippetImageResolver,
            effectiveClipboardPasteGateway,
            effectiveFilePasteGateway,
            effectiveFileLaunchGatewayAdapter,
            effectiveUrlLaunchGatewayAdapter,
            effectiveSystemMediaActionGatewayAdapter,
            effectiveTerminalCommandGatewayAdapter,
            effectiveSpotifyConnectionGatewayAdapter,
            effectiveSpotifyMediaActionGatewayAdapter,
            effectiveStartupRegistrationGateway,
            effectiveStoredImagePathResolver,
            fileLogger,
            imageFileRepository,
            new SlotGridViewModelFactory(effectiveStoredImagePathResolver, snippetImageResolver, effectiveSlotTimerUseCases),
            CreateExecuteSnippetActionUseCase(
                effectiveClipboardPasteGateway,
                effectiveFileLaunchGatewayAdapter,
                effectiveUrlLaunchGatewayAdapter,
                effectiveSystemMediaActionGatewayAdapter,
                effectiveSpotifyMediaActionGatewayAdapter,
                effectiveTerminalCommandGatewayAdapter,
                effectiveFilePasteGateway,
                dialogAdapter,
                effectiveSlotTimerCoordinator,
                displayPowerGateway: displayPowerGateway ?? new DisplayPowerGatewayAdapter(),
                bluetoothDeviceControlGateway: effectiveBluetoothDeviceControlGateway,
                androidRemoteInstallGateway: effectiveAndroidRemoteInstallGateway,
                settingsRepository: settingsRepository,
                snippetRepository: snippetRepository),
            new ResolveCategoryHotkeyUseCase(categoryRepository, settingsRepository),
            new SpotifyConnectionUseCase(
                settingsRepository,
                effectiveSpotifyConnectionGatewayAdapter,
                effectiveUrlLaunchGatewayAdapter),
            effectiveClipboardAdapter,
            effectiveSlotTimerUseCases,
            effectiveSlotTimerCoordinator,
            effectiveAndroidRemoteInstallGateway,
            effectiveBluetoothDeviceControlGateway,
            webPageMetadataGateway ?? new WebPageMetadataGateway(new AppStoragePaths(), logger: fileLogger),
            snippetPackageGateway ?? new SnippetPackageGateway(new AppStoragePaths(), fileLogger));
    }

    public MainViewModelDependencies CreateMainViewModelDependencies(
        IAutoBackupCoordinator? autoBackupCoordinator,
        Func<ExecutableAction, Task> executeActionAsync,
        IBluetoothAudioStatusGateway? bluetoothAudioStatusGateway = null,
        BluetoothAudioStatusUseCase? bluetoothAudioStatusUseCase = null)
    {
        var saveCategoryUseCase = new SaveCategoryUseCase(
            CategoryRepository,
            SettingsRepository,
            autoBackupCoordinator);
        var saveSnippetUseCase = new SaveSnippetUseCase(
            SnippetRepository,
            SettingsRepository,
            autoBackupCoordinator,
            ImageFileRepository);
        var saveHotkeyActionUseCase = new SaveHotkeyActionUseCase(
            HotkeyActionRepository,
            autoBackupCoordinator);
        var setHotkeyActionEnabledUseCase = new SetHotkeyActionEnabledUseCase(
            HotkeyActionRepository,
            autoBackupCoordinator);
        var startupRegistrationUseCase = new StartupRegistrationUseCase(StartupRegistrationGateway);
        var saveAppPreferencesUseCase = new SaveAppPreferencesUseCase(
            new SaveSettingsUseCase(SettingsRepository, BackupGateway, autoBackupCoordinator),
            startupRegistrationUseCase);
        var navigatorDependencies = new MainViewModelNavigatorDependencies(
            new LoadHomeGridUseCase(CategoryRepository, SettingsRepository),
            new LoadCategoryGridUseCase(SnippetRepository, SettingsRepository),
            CategoryRepository,
            SnippetRepository,
            new LoadCategoryEditorStateUseCase(CategoryRepository, SettingsRepository),
            new LoadSnippetEditorStateUseCase(SnippetRepository, SettingsRepository, CategoryRepository),
            HotkeyActionRepository,
            SettingsRepository,
            saveCategoryUseCase,
            new DeleteCategoryUseCase(
                CategoryRepository,
                ImageFileRepository,
                autoBackupCoordinator),
            new TransferCategoryUseCase(
                CategoryRepository,
                SettingsRepository,
                saveCategoryUseCase,
                ImageFileRepository,
                autoBackupCoordinator),
            new MoveCategorySlotUseCase(
                CategoryRepository,
                SettingsRepository,
                ImageFileRepository,
                autoBackupCoordinator),
            saveSnippetUseCase,
            new DeleteSnippetUseCase(
                SnippetRepository,
                ImageFileRepository,
                autoBackupCoordinator),
            new TransferSnippetUseCase(
                SnippetRepository,
                SettingsRepository,
                saveSnippetUseCase,
                ImageFileRepository,
                autoBackupCoordinator),
            new MoveSnippetSlotUseCase(
                SnippetRepository,
                SettingsRepository,
                ImageFileRepository,
                autoBackupCoordinator),
            saveHotkeyActionUseCase,
            setHotkeyActionEnabledUseCase,
            new DeleteHotkeyActionUseCase(
                HotkeyActionRepository,
                ImageFileRepository,
                autoBackupCoordinator),
            saveAppPreferencesUseCase,
            new CreateManualBackupUseCase(BackupGateway),
            new RestoreBackupUseCase(BackupGateway),
            startupRegistrationUseCase,
            DialogAdapter,
            SlotGridViewModelFactory,
            ImageFileRepository,
            FileLogger,
            SnippetImageResolver,
            StoredImagePathResolver,
            SpotifyConnectionUseCase,
            ClipboardAdapter,
            SlotTimerCoordinator,
            AndroidRemoteInstallGateway,
            WebPageMetadataGateway,
            ClipboardAdapter as IClipboardImageReader,
            SnippetPackageGateway is not null
                ? new ExportSnippetPackageUseCase(SnippetRepository, SnippetPackageGateway)
                : null,
            SnippetPackageGateway is not null
                ? new ImportSnippetPackageUseCase(SnippetRepository, SnippetPackageGateway, ImageFileRepository, autoBackupCoordinator)
                : null);

        var effectiveBluetoothGateway = bluetoothAudioStatusGateway ?? new WindowsBluetoothAudioStatusGateway(FileLogger);
        if (effectiveBluetoothGateway is WindowsBluetoothAudioStatusGateway windowsStatusGateway
            && BluetoothDeviceControlGateway is WindowsBluetoothDeviceControlGateway windowsControlGateway)
        {
            windowsStatusGateway.AttachControlGateway(windowsControlGateway);
        }

        var effectiveBluetoothUseCase = bluetoothAudioStatusUseCase
            ?? new BluetoothAudioStatusUseCase(
                effectiveBluetoothGateway,
                SettingsRepository,
                FileLogger);

        return new MainViewModelDependencies(
            navigatorDependencies,
            SettingsRepository,
            new SaveWindowPlacementUseCase(SettingsRepository, FileLogger),
            ResolveCategoryHotkeyUseCase,
            new LoadDirectHotkeyRegistrationsUseCase(HotkeyActionRepository),
            new ResolveExecutableHotkeyActionUseCase(HotkeyActionRepository),
            executeActionAsync,
            FileLogger,
            autoBackupCoordinator,
            effectiveBluetoothUseCase);
    }

    private static ExecuteSnippetActionUseCase CreateExecuteSnippetActionUseCase(
        IClipboardPasteGateway clipboardPasteGateway,
        IFileLaunchGateway fileLaunchGateway,
        IUrlLaunchGateway urlLaunchGateway,
        IMediaActionGateway mediaActionGateway,
        ISpotifyMediaActionGateway spotifyMediaActionGateway,
        ITerminalCommandGateway terminalCommandGateway,
        IFilePasteGateway filePasteGateway,
        IDialogAdapter dialogAdapter,
        ITimerActionGateway? timerActionGateway = null,
        IDisplayPowerGateway? displayPowerGateway = null,
        IBluetoothDeviceControlGateway? bluetoothDeviceControlGateway = null,
        IAndroidRemoteInstallGateway? androidRemoteInstallGateway = null,
        ISettingsRepository? settingsRepository = null,
        ISnippetRepository? snippetRepository = null,
        IDefaultBrowserGateway? defaultBrowserGateway = null)
    {
        return new ExecuteSnippetActionUseCase(
            clipboardPasteGateway,
            fileLaunchGateway,
            urlLaunchGateway,
            mediaActionGateway,
            spotifyMediaActionGateway,
            terminalCommandGateway,
            filePasteGateway,
            dialogAdapter,
            timerActionGateway,
            displayPowerGateway: displayPowerGateway ?? new DisplayPowerGatewayAdapter(),
            bluetoothDeviceControlGateway: bluetoothDeviceControlGateway ?? new WindowsBluetoothDeviceControlGateway(),
            androidRemoteInstallGateway: androidRemoteInstallGateway ?? new AndroidRemoteInstallGateway(),
            settingsRepository: settingsRepository,
            snippetRepository: snippetRepository,
            defaultBrowserGateway: defaultBrowserGateway ?? new DefaultBrowserGatewayAdapter());
    }

    private static TimeSpan? PromptTimerDuration()
    {
        var vm = new TimerTimePickerViewModel();
        var mainWindow = Application.Current?.MainWindow;
        var window = new TimerTimePickerWindow(vm)
        {
            Owner = mainWindow
        };

        var result = window.ShowDialog();
        return result == true && vm.IsValidDuration ? vm.TotalDuration : null;
    }
}
