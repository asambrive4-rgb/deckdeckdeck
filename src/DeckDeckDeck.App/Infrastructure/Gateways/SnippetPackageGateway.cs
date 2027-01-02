// 역할: 단일 스니펫 또는 폴더 트리 전체를 이미지와 함께 .zip 패키지로 내보내고, 다른 PC에서 가져올 수 있도록 검증·압축 해제합니다.
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.Infrastructure.Gateways;

public sealed class SnippetPackageGateway : ISnippetPackageGateway
{
    private const int CurrentFormatVersion = 1;
    private const string ManifestEntryName = "snippet-package.json";
    private const string ImagesDirectoryName = "images";
    private const int MaxEntries = 300;
    private const long MaxManifestBytes = 2 * 1024 * 1024;
    private const long MaxTotalUncompressedBytes = 100 * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IAppLogger? _logger;
    private readonly AppStoragePaths _storagePaths;

    public SnippetPackageGateway(AppStoragePaths storagePaths, IAppLogger? logger = null)
    {
        _storagePaths = storagePaths;
        _logger = logger;
    }

    public SnippetPackageExportGatewayResult Export(
        IReadOnlyList<Snippet> subtree,
        string destinationZipPath)
    {
        if (subtree.Count == 0)
        {
            return new SnippetPackageExportGatewayResult(false, "내보낼 스니펫 또는 폴더를 찾을 수 없습니다.");
        }

        if (string.IsNullOrWhiteSpace(destinationZipPath))
        {
            return new SnippetPackageExportGatewayResult(false, "저장할 파일 경로를 선택해 주세요.");
        }

        var fullDestination = Path.GetFullPath(destinationZipPath);
        var destinationDirectory = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrWhiteSpace(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        var tempZipPath = $"{fullDestination}.{Guid.NewGuid():N}.tmp";
        try
        {
            var root = subtree[0];
            var childrenByParent = subtree
                .Skip(1)
                .Where(item => item.ParentSnippetId.HasValue)
                .GroupBy(item => item.ParentSnippetId!.Value)
                .ToDictionary(
                    group => group.Key,
                    group => group.OrderBy(item => item.SlotKey.GetSortOrder()).ToList());

            var imagesToPack = new List<(string EntryName, string SourceAbsolutePath)>();
            var imageCounter = 0;

            PackageSnippetDto BuildDto(Snippet snippet)
            {
                string? imageEntryName = null;
                if (!string.IsNullOrWhiteSpace(snippet.ImagePath)
                    && _storagePaths.ManagedFileExists(snippet.ImagePath))
                {
                    var absPath = _storagePaths.ToAbsolutePath(snippet.ImagePath);
                    var ext = Path.GetExtension(absPath);
                    if (string.IsNullOrWhiteSpace(ext))
                    {
                        ext = ".png";
                    }

                    imageCounter++;
                    imageEntryName = $"{ImagesDirectoryName}/item-{imageCounter}{ext.ToLowerInvariant()}";
                    imagesToPack.Add((imageEntryName, absPath));
                }

                var childDtos = childrenByParent.TryGetValue(snippet.Id, out var children)
                    ? children.Select(BuildDto).ToList()
                    : [];

                return new PackageSnippetDto
                {
                    SlotKey = snippet.SlotKey,
                    Title = snippet.Title,
                    Content = snippet.Content,
                    Description = snippet.Description,
                    ActionType = snippet.ActionType,
                    PasteShortcutMode = snippet.PasteShortcutMode,
                    LaunchPath = snippet.LaunchPath,
                    FileActionMode = snippet.FileActionMode,
                    LaunchUrl = snippet.LaunchUrl,
                    MediaProvider = snippet.MediaProvider,
                    MediaCommand = snippet.MediaCommand,
                    TerminalCommand = snippet.TerminalCommand,
                    TerminalShell = snippet.TerminalShell,
                    OpenTerminalWindow = snippet.OpenTerminalWindow,
                    TerminalWorkingDirectory = snippet.TerminalWorkingDirectory,
                    AdbDeviceIp = snippet.AdbDeviceIp,
                    RunAsAdministrator = snippet.RunAsAdministrator,
                    RemoteInstallProjectPath = snippet.RemoteInstallProjectPath,
                    RemoteInstallModule = snippet.RemoteInstallModule,
                    RemoteInstallDeviceKind = snippet.RemoteInstallDeviceKind,
                    RemoteInstallTargetDevice = snippet.RemoteInstallTargetDevice,
                    RemoteInstallLaunchAfterInstall = snippet.RemoteInstallLaunchAfterInstall,
                    RemoteInstallPromptProject = snippet.RemoteInstallPromptProject,
                    SlotImageMode = snippet.SlotImageMode,
                    ImageEntryName = imageEntryName,
                    Children = childDtos
                };
            }

            var manifest = new SnippetPackageManifest
            {
                FormatVersion = CurrentFormatVersion,
                ExportedAtUtc = DateTime.UtcNow,
                RootSnippet = BuildDto(root)
            };

            using (var stream = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var manifestEntry = archive.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
                using (var entryStream = manifestEntry.Open())
                {
                    JsonSerializer.Serialize(entryStream, manifest, JsonOptions);
                }

                foreach (var (entryName, sourceAbsolutePath) in imagesToPack)
                {
                    archive.CreateEntryFromFile(sourceAbsolutePath, entryName, CompressionLevel.Optimal);
                }
            }

            File.Move(tempZipPath, fullDestination, overwrite: true);
            return new SnippetPackageExportGatewayResult(true);
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempZipPath);
            _logger?.Log("Snippet package export failed.", ex);
            return new SnippetPackageExportGatewayResult(false, "스니펫 패키지를 내보내지 못했습니다.");
        }
    }

    public SnippetPackageReadGatewayResult ReadForImport(string sourceZipPath)
    {
        if (string.IsNullOrWhiteSpace(sourceZipPath) || !File.Exists(sourceZipPath))
        {
            return new SnippetPackageReadGatewayResult(false, ErrorMessage: "선택한 .zip 파일을 찾을 수 없습니다.");
        }

        Directory.CreateDirectory(_storagePaths.TempPath);
        var tempExtractDir = Path.Combine(_storagePaths.TempPath, $"snippet-import-{Guid.NewGuid():N}");

        try
        {
            using var archive = ZipFile.OpenRead(sourceZipPath);
            if (archive.Entries.Count > MaxEntries)
            {
                return new SnippetPackageReadGatewayResult(false, ErrorMessage: "패키지 파일 항목 수가 허용 범위를 초과했습니다.");
            }

            var entriesByPath = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                var normalized = NormalizeSafeRelativePath(entry.FullName);
                if (normalized is null)
                {
                    return new SnippetPackageReadGatewayResult(false, ErrorMessage: "패키지 안에 안전하지 않은 파일 경로가 있습니다.");
                }

                if (normalized.Length > 0 && !entry.FullName.EndsWith('/'))
                {
                    entriesByPath[normalized] = entry;
                }
            }

            if (!entriesByPath.TryGetValue(ManifestEntryName, out var manifestEntry))
            {
                return new SnippetPackageReadGatewayResult(false, ErrorMessage: "DeckDeckDeck 스니펫 패키지(snippet-package.json)가 아닙니다.");
            }

            // ZIP 헤더에 적힌 선언 크기 대신 실제 읽은 바이트 수로 메타데이터 크기를 제한한다.
            SnippetPackageManifest? manifest;
            using (var manifestStream = manifestEntry.Open())
            using (var boundedMemory = new MemoryStream())
            {
                var buffer = new byte[4096];
                var totalManifestBytes = 0;
                int read;
                while ((read = manifestStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    totalManifestBytes += read;
                    if (totalManifestBytes > MaxManifestBytes)
                    {
                        return new SnippetPackageReadGatewayResult(false, ErrorMessage: "패키지 메타데이터 크기가 너무 큽니다.");
                    }

                    boundedMemory.Write(buffer, 0, read);
                }

                boundedMemory.Position = 0;
                manifest = JsonSerializer.Deserialize<SnippetPackageManifest>(boundedMemory, JsonOptions);
            }

            if (manifest is null || manifest.FormatVersion != CurrentFormatVersion || manifest.RootSnippet is null)
            {
                return new SnippetPackageReadGatewayResult(false, ErrorMessage: "지원하지 않는 스니펫 패키지 형식입니다.");
            }

            if (string.IsNullOrWhiteSpace(manifest.RootSnippet.Title))
            {
                return new SnippetPackageReadGatewayResult(false, ErrorMessage: "패키지 안의 항목 이름이 비어 있습니다.");
            }

            Directory.CreateDirectory(tempExtractDir);
            var fullTempRoot = Path.GetFullPath(tempExtractDir);
            if (!fullTempRoot.EndsWith(Path.DirectorySeparatorChar))
            {
                fullTempRoot += Path.DirectorySeparatorChar;
            }

            long totalExtractedBytes = 0;

            SnippetPackageNode MapDto(PackageSnippetDto dto)
            {
                string? tempImagePath = null;
                if (!string.IsNullOrWhiteSpace(dto.ImageEntryName))
                {
                    var normalizedImageEntry = NormalizeSafeRelativePath(dto.ImageEntryName);
                    if (normalizedImageEntry is null
                        || !normalizedImageEntry.StartsWith($"{ImagesDirectoryName}/", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidDataException("패키지 이미지 경로가 올바르지 않습니다.");
                    }

                    if (entriesByPath.TryGetValue(normalizedImageEntry, out var imageEntry))
                    {
                        var destinationPath = Path.GetFullPath(Path.Combine(
                            tempExtractDir,
                            normalizedImageEntry.Replace('/', Path.DirectorySeparatorChar)));
                        if (!destinationPath.StartsWith(fullTempRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException("안전하지 않은 이미지 추출 경로입니다.");
                        }

                        var parentDir = Path.GetDirectoryName(destinationPath);
                        if (!string.IsNullOrWhiteSpace(parentDir))
                        {
                            Directory.CreateDirectory(parentDir);
                        }

                        using var input = imageEntry.Open();
                        using var output = File.Create(destinationPath);
                        var buffer = new byte[16 * 1024];
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            totalExtractedBytes += read;
                            if (totalExtractedBytes > MaxTotalUncompressedBytes)
                            {
                                throw new InvalidDataException("패키지 총 용량이 제한을 초과했습니다.");
                            }

                            output.Write(buffer, 0, read);
                        }

                        tempImagePath = destinationPath;
                    }
                }

                var children = (dto.Children ?? []).Select(MapDto).ToList();
                return new SnippetPackageNode(
                    dto.SlotKey,
                    dto.Title,
                    dto.Content ?? string.Empty,
                    dto.Description,
                    dto.ActionType,
                    dto.PasteShortcutMode,
                    dto.LaunchPath,
                    dto.FileActionMode,
                    dto.LaunchUrl,
                    dto.MediaProvider,
                    dto.MediaCommand,
                    dto.TerminalCommand,
                    dto.TerminalShell,
                    dto.OpenTerminalWindow,
                    dto.TerminalWorkingDirectory,
                    dto.AdbDeviceIp,
                    dto.RunAsAdministrator,
                    dto.RemoteInstallProjectPath,
                    dto.RemoteInstallModule,
                    dto.RemoteInstallDeviceKind,
                    dto.RemoteInstallTargetDevice,
                    dto.RemoteInstallLaunchAfterInstall,
                    dto.RemoteInstallPromptProject,
                    dto.SlotImageMode,
                    tempImagePath,
                    children);
            }

            var rootNode = MapDto(manifest.RootSnippet);
            return new SnippetPackageReadGatewayResult(true, rootNode, tempExtractDir);
        }
        catch (InvalidDataException ex)
        {
            CleanupTempDirectory(tempExtractDir);
            return new SnippetPackageReadGatewayResult(false, ErrorMessage: ex.Message);
        }
        catch (JsonException)
        {
            CleanupTempDirectory(tempExtractDir);
            return new SnippetPackageReadGatewayResult(false, ErrorMessage: "스니펫 패키지 정보를 읽을 수 없습니다.");
        }
        catch (Exception ex)
        {
            CleanupTempDirectory(tempExtractDir);
            _logger?.Log("Snippet package import read failed.", ex);
            return new SnippetPackageReadGatewayResult(false, ErrorMessage: "패키지 파일을 열지 못했습니다.");
        }
    }

    public void CleanupTempDirectory(string? tempDirectory)
    {
        if (string.IsNullOrWhiteSpace(tempDirectory) || !Directory.Exists(tempDirectory))
        {
            return;
        }

        try
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
        catch
        {
        }
    }

    private static string? NormalizeSafeRelativePath(string rawEntryName)
    {
        var normalized = rawEntryName.Replace('\\', '/').Trim();
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        if (normalized.StartsWith('/') || normalized.Contains(':'))
        {
            return null;
        }

        var trimmed = normalized.TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var parts = trimmed.Split('/');
        if (parts.Any(part => string.IsNullOrEmpty(part) || part is "." or ".."))
        {
            return null;
        }

        return string.Join('/', parts);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private sealed class SnippetPackageManifest
    {
        public int FormatVersion { get; set; }
        public DateTime ExportedAtUtc { get; set; }
        public PackageSnippetDto? RootSnippet { get; set; }
    }

    private sealed class PackageSnippetDto
    {
        public SlotKey SlotKey { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? Content { get; set; }
        public string? Description { get; set; }
        public SnippetActionType ActionType { get; set; }
        public PasteShortcutMode PasteShortcutMode { get; set; }
        public string? LaunchPath { get; set; }
        public FileActionMode FileActionMode { get; set; }
        public string? LaunchUrl { get; set; }
        public SnippetMediaProvider? MediaProvider { get; set; }
        public SnippetMediaCommand? MediaCommand { get; set; }
        public string? TerminalCommand { get; set; }
        public SnippetTerminalShell? TerminalShell { get; set; }
        public bool OpenTerminalWindow { get; set; }
        public string? TerminalWorkingDirectory { get; set; }
        public string? AdbDeviceIp { get; set; }
        public bool RunAsAdministrator { get; set; }
        public string? RemoteInstallProjectPath { get; set; }
        public string? RemoteInstallModule { get; set; }
        public RemoteInstallDeviceKind? RemoteInstallDeviceKind { get; set; }
        public string? RemoteInstallTargetDevice { get; set; }
        public bool RemoteInstallLaunchAfterInstall { get; set; }
        public bool RemoteInstallPromptProject { get; set; }
        public SlotImageMode SlotImageMode { get; set; }
        public string? ImageEntryName { get; set; }
        public List<PackageSnippetDto>? Children { get; set; }
    }
}
