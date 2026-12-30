// 역할: 백업 파일 생성, 사용자 대화상자 알림, 로깅, 클립보드 제어, 웹 메타데이터 조회, 블루투스 기기 제어 및 Android 원격설치 등 외부 시스템 연동에 필요한 규격을 정의합니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;

namespace DeckDeckDeck.App.UseCases.Ports;

public interface IBackupGateway
{
    string? ValidateBackupFolder(string? backupFolderPath);

    BackupGatewayResult CreateManualBackup(string backupFolderPath);

    RestoreBackupGatewayResult RestoreBackup(string backupZipPath);
}

public interface IDialogAdapter
{
    bool Confirm(string title, string message);

    SlotConflictResolution ConfirmSnippetSlotConflict(string title, string message) =>
        Confirm(title, message) ? SlotConflictResolution.Overwrite : SlotConflictResolution.None;

    void ShowInformation(string title, string message);

    string? SelectImageFile();

    string? SelectLaunchFile();

    string? SelectPasteFile();

    string? SelectLaunchFolder();

    string? SelectBackupFolder();

    string? SelectBackupZipFile();

    string? SelectSnippetExportZipPath(string defaultFileName) => null;

    string? SelectSnippetImportZipFile() => null;

    /// <summary>
    /// Shows a modal form for named text fields. Returns false when the user cancels.
    /// </summary>
    bool TryPromptTextInputs(
        string title,
        string message,
        IReadOnlyList<string> fieldNames,
        out IReadOnlyDictionary<string, string> values);

    /// <summary>
    /// Shows an ADB connect or pair form. Returns false when the user cancels.
    /// </summary>
    bool TryPromptAdbAction(
        string title,
        string fixedIp,
        out AdbPromptResult result)
    {
        if (TryPromptAdbPort(title, fixedIp, out var port))
        {
            result = new AdbPromptResult(AdbPromptMode.Connect, port);
            return true;
        }

        result = new AdbPromptResult(AdbPromptMode.Connect, string.Empty);
        return false;
    }

    /// <summary>
    /// Shows an ADB connect form for port only. Returns false when the user cancels.
    /// </summary>
    bool TryPromptAdbPort(
        string title,
        string fixedIp,
        out string port);

    InstalledAppSelection? SelectInstalledApp() => null;

    BluetoothDeviceSelection? SelectPairedBluetoothDevice() => null;

    RemoteInstallProjectSelection? SelectRemoteInstallProject(RemoteInstallProjectPromptRequest request) => null;
}

public interface IAppLogger
{
    void Log(string message, Exception? exception = null);
}

public interface IClipboardTextWriter
{
    void SetText(string text);
}

public interface IClipboardPasteGateway
{
    Task<bool> PasteActionAsync(ExecutableAction action, IntPtr targetWindowHandle, AppSettings settings);
}

public interface IFilePasteGateway
{
    Task<FilePasteGatewayResult> PasteFileAsync(
        string filePath,
        IntPtr targetWindowHandle,
        AppSettings settings);
}

public interface IFileLaunchGateway
{
    bool TryLaunch(string path);
}

public interface IUrlLaunchGateway
{
    bool TryLaunch(string url);
}

public interface IMediaActionGateway
{
    bool TryExecute(SnippetMediaCommand command);

    Task<bool> TryExecuteAsync(
        SnippetMediaCommand command,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(TryExecute(command));
}

public interface ISpotifyMediaActionGateway
{
    Task<SpotifyMediaActionGatewayResult> TryExecuteAsync(
        SnippetMediaCommand command,
        CancellationToken cancellationToken = default);
}

public interface ITerminalCommandGateway
{
    bool TryExecute(
        string command,
        SnippetTerminalShell shell,
        bool runAsAdministrator,
        bool openTerminalWindow = false,
        string? workingDirectory = null);
}

public interface IDisplayPowerGateway
{
    bool TryTurnOffDisplay();
}

public interface IDefaultBrowserGateway
{
    bool TryOpenDefaultBrowserSettings(DefaultBrowserPreset preset);
}

public interface ISpotifyConnectionGateway
{
    string DashboardUrl { get; }

    string RedirectUri { get; }

    Task<SpotifyConnectionGatewayResult> ConnectAsync(
        string clientId,
        CancellationToken cancellationToken = default);
}

public interface IBluetoothDeviceControlGateway
{
    Task<bool> TryControlAsync(BluetoothAudioCommand command, CancellationToken cancellationToken = default);
}

public interface IAndroidRemoteInstallGateway
{
    IReadOnlyList<AndroidAppModuleInfo> ScanProjectModules(string? projectPath);

    Task<IReadOnlyList<AndroidConnectedDeviceInfo>> ScanConnectedDevicesAsync(
        CancellationToken cancellationToken = default);

    Task<bool> TryStartRemoteInstallAsync(
        AndroidRemoteInstallRequest request,
        CancellationToken cancellationToken = default);

    IReadOnlyList<string> DiscoverLocalProjects() => [];
}

public interface IWebPageMetadataGateway
{
    Task<WebPageMetadataFetchResult> FetchAsync(
        string url,
        CancellationToken cancellationToken = default);
}

public interface IClipboardImageReader
{
    string? TryReadImageToTempFile();
}

public interface ISnippetPackageGateway
{
    SnippetPackageExportGatewayResult Export(
        IReadOnlyList<Snippet> subtree,
        string destinationZipPath);

    SnippetPackageReadGatewayResult ReadForImport(string sourceZipPath);

    void CleanupTempDirectory(string? tempDirectory);
}
