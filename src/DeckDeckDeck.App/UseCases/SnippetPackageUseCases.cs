// 역할: 단일 스니펫 또는 폴더 트리 전체를 .zip 패키지로 내보내고, 다른 PC에서 가져와 대상 슬롯에 저장하는 유스케이스입니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.UseCases;

public sealed class ExportSnippetPackageUseCase
{
    private readonly ISnippetPackageGateway _packageGateway;
    private readonly ISnippetRepository _snippetRepository;

    public ExportSnippetPackageUseCase(
        ISnippetRepository snippetRepository,
        ISnippetPackageGateway packageGateway)
    {
        _snippetRepository = snippetRepository;
        _packageGateway = packageGateway;
    }

    public ExportSnippetPackageResult Execute(ExportSnippetPackageRequest request)
    {
        var subtree = _snippetRepository.GetSubtree(request.SnippetId);
        if (subtree.Count == 0)
        {
            return ExportSnippetPackageResult.Failure("내보낼 실행 항목 또는 폴더를 찾을 수 없습니다.");
        }

        var gatewayResult = _packageGateway.Export(subtree, request.DestinationZipPath);
        return gatewayResult.Succeeded
            ? ExportSnippetPackageResult.Success(subtree.Count)
            : ExportSnippetPackageResult.Failure(gatewayResult.ErrorMessage ?? "내보내기에 실패했습니다.");
    }
}

public sealed class ImportSnippetPackageUseCase
{
    private readonly IAutoBackupRequester? _autoBackupRequester;
    private readonly IImageFileRepository? _imageFileRepository;
    private readonly ISnippetPackageGateway _packageGateway;
    private readonly ISnippetRepository _snippetRepository;

    public ImportSnippetPackageUseCase(
        ISnippetRepository snippetRepository,
        ISnippetPackageGateway packageGateway,
        IImageFileRepository? imageFileRepository = null,
        IAutoBackupRequester? autoBackupRequester = null)
    {
        _snippetRepository = snippetRepository;
        _packageGateway = packageGateway;
        _imageFileRepository = imageFileRepository;
        _autoBackupRequester = autoBackupRequester;
    }

    public ImportSnippetPackageResult Execute(ImportSnippetPackageRequest request)
    {
        var readResult = _packageGateway.ReadForImport(request.SourceZipPath);
        if (!readResult.Succeeded || readResult.Root is null)
        {
            return ImportSnippetPackageResult.Failure(readResult.ErrorMessage ?? "스니펫 패키지를 열지 못했습니다.");
        }

        try
        {
            var existingTarget = _snippetRepository
                .GetChildren(request.TargetCategoryId, request.TargetParentSnippetId)
                .FirstOrDefault(snippet => snippet.SlotKey == request.TargetSlotKey);

            if (existingTarget is not null && !request.OverwriteConfirmed)
            {
                var descendantCount = existingTarget.ActionType == SnippetActionType.Folder
                    ? _snippetRepository.CountDescendants(existingTarget.Id)
                    : 0;
                return ImportSnippetPackageResult.RequiresConfirmation(existingTarget.Title, descendantCount);
            }

            var createdImages = new List<ImageFileReference>();
            var materialized = new List<Snippet>();
            var now = DateTime.UtcNow;

            try
            {
                MaterializeNode(
                    readResult.Root,
                    request.TargetCategoryId,
                    request.TargetParentSnippetId,
                    request.TargetSlotKey,
                    now,
                    materialized,
                    createdImages);

                var rootEntity = materialized[0];
                var descendants = materialized.Skip(1).ToList();
                var importResult = _snippetRepository.ImportSubtree(
                    request.TargetCategoryId,
                    request.TargetParentSnippetId,
                    request.TargetSlotKey,
                    rootEntity,
                    descendants);

                DeleteImages(importResult.OverwrittenImageFiles);
                _autoBackupRequester?.RequestAutoBackup();

                return ImportSnippetPackageResult.Success(importResult.ImportedRoot, materialized.Count);
            }
            catch
            {
                DeleteImages(createdImages);
                throw;
            }
        }
        finally
        {
            _packageGateway.CleanupTempDirectory(readResult.TempExtractDirectory);
        }
    }

    private void MaterializeNode(
        SnippetPackageNode node,
        Guid targetCategoryId,
        Guid? parentSnippetId,
        SlotKey slotKey,
        DateTime now,
        List<Snippet> materialized,
        List<ImageFileReference> createdImages)
    {
        string? imagePath = null;
        string? thumbnailPath = null;
        var slotImageMode = node.SlotImageMode;

        if (!string.IsNullOrWhiteSpace(node.TempImagePath) && _imageFileRepository is not null)
        {
            var stored = _imageFileRepository.StoreImage(node.TempImagePath);
            imagePath = stored.ImagePath;
            thumbnailPath = stored.ThumbnailPath;
            createdImages.Add(new ImageFileReference(imagePath, thumbnailPath));
        }
        else if (slotImageMode == SlotImageMode.Custom)
        {
            slotImageMode = SlotImageMode.Auto;
        }

        var normalized = ExecutableActionStorageRules.Normalize(
            node.Title,
            node.Content,
            node.Description,
            imagePath,
            node.ActionType,
            node.LaunchPath,
            slotImageMode,
            autoIcon: null,
            node.LaunchUrl,
            node.MediaProvider,
            node.MediaCommand,
            node.PasteShortcutMode,
            node.TerminalCommand,
            node.TerminalShell,
            node.RunAsAdministrator,
            node.FileActionMode,
            node.OpenTerminalWindow,
            node.TerminalWorkingDirectory,
            node.AdbDeviceIp,
            node.RemoteInstallProjectPath,
            node.RemoteInstallModule,
            node.RemoteInstallDeviceKind,
            node.RemoteInstallTargetDevice,
            node.RemoteInstallLaunchAfterInstall,
            node.RemoteInstallPromptProject);

        var entity = new Snippet
        {
            Id = Guid.NewGuid(),
            CategoryId = targetCategoryId,
            ParentSnippetId = parentSnippetId,
            SlotKey = slotKey,
            Title = normalized.Title,
            Content = normalized.Content,
            Description = normalized.Description,
            ActionType = normalized.ActionType,
            PasteShortcutMode = normalized.PasteShortcutMode,
            LaunchPath = normalized.LaunchPath,
            FileActionMode = normalized.FileActionMode,
            LaunchUrl = normalized.LaunchUrl,
            MediaProvider = normalized.MediaProvider,
            MediaCommand = normalized.MediaCommand,
            TerminalCommand = normalized.TerminalCommand,
            TerminalShell = normalized.TerminalShell,
            OpenTerminalWindow = normalized.OpenTerminalWindow,
            TerminalWorkingDirectory = normalized.TerminalWorkingDirectory,
            AdbDeviceIp = normalized.AdbDeviceIp,
            RunAsAdministrator = normalized.RunAsAdministrator,
            RemoteInstallProjectPath = normalized.RemoteInstallProjectPath,
            RemoteInstallModule = normalized.RemoteInstallModule,
            RemoteInstallDeviceKind = normalized.RemoteInstallDeviceKind,
            RemoteInstallTargetDevice = normalized.RemoteInstallTargetDevice,
            RemoteInstallLaunchAfterInstall = normalized.RemoteInstallLaunchAfterInstall,
            RemoteInstallPromptProject = normalized.RemoteInstallPromptProject,
            SlotImageMode = normalized.SlotImageMode,
            ImagePath = imagePath,
            ThumbnailPath = thumbnailPath,
            CreatedAt = now,
            UpdatedAt = now
        };

        materialized.Add(entity);

        foreach (var child in node.Children)
        {
            MaterializeNode(
                child,
                targetCategoryId,
                entity.Id,
                child.SlotKey,
                now,
                materialized,
                createdImages);
        }
    }

    private void DeleteImages(IEnumerable<ImageFileReference> imageFiles)
    {
        if (_imageFileRepository is null)
        {
            return;
        }

        foreach (var file in imageFiles)
        {
            _imageFileRepository.DeleteImageFiles(file);
        }
    }
}

public sealed record ExportSnippetPackageRequest(
    Guid SnippetId,
    string DestinationZipPath);

public sealed record ExportSnippetPackageResult(
    bool Succeeded,
    int ItemCount = 0,
    string? ErrorMessage = null)
{
    public static ExportSnippetPackageResult Success(int itemCount) =>
        new(true, ItemCount: itemCount);

    public static ExportSnippetPackageResult Failure(string errorMessage) =>
        new(false, ErrorMessage: errorMessage);
}

public sealed record ImportSnippetPackageRequest(
    Guid TargetCategoryId,
    Guid? TargetParentSnippetId,
    SlotKey TargetSlotKey,
    string SourceZipPath,
    bool OverwriteConfirmed);

public sealed record ImportSnippetPackageResult(
    bool Succeeded,
    Snippet? ImportedRoot = null,
    int ImportedItemCount = 0,
    string? ErrorMessage = null,
    bool NeedsOverwriteConfirmation = false,
    string? ExistingTargetTitle = null,
    int ExistingTargetDescendantCount = 0)
{
    public static ImportSnippetPackageResult Success(Snippet importedRoot, int importedItemCount) =>
        new(true, ImportedRoot: importedRoot, ImportedItemCount: importedItemCount);

    public static ImportSnippetPackageResult Failure(string errorMessage) =>
        new(false, ErrorMessage: errorMessage);

    public static ImportSnippetPackageResult RequiresConfirmation(
        string existingTargetTitle,
        int existingTargetDescendantCount = 0) =>
        new(
            false,
            NeedsOverwriteConfirmation: true,
            ExistingTargetTitle: existingTargetTitle,
            ExistingTargetDescendantCount: existingTargetDescendantCount);
}
