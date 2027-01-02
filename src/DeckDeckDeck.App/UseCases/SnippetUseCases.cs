// 역할: 슬롯과 다단계 폴더에 지정할 스니펫을 저장, 삭제하거나 같은·다른 폴더/카테고리로 복사/이동하는 업무 흐름을 처리합니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases.Ports;

namespace DeckDeckDeck.App.UseCases;

public sealed class SaveSnippetUseCase
{
    private readonly IAutoBackupRequester? _autoBackupRequester;
    private readonly IImageFileRepository? _imageFileManager;
    private readonly ISettingsRepository? _settingsStore;
    private readonly ISnippetRepository _snippetRepository;

    public SaveSnippetUseCase(
        ISnippetRepository snippetRepository,
        ISettingsRepository? settingsStore = null,
        IAutoBackupRequester? autoBackupRequester = null,
        IImageFileRepository? imageFileManager = null)
    {
        _snippetRepository = snippetRepository;
        _settingsStore = settingsStore;
        _autoBackupRequester = autoBackupRequester;
        _imageFileManager = imageFileManager;
    }

    public SaveSnippetResult Execute(SaveSnippetRequest request) =>
        Execute(request, requestAutoBackup: true);

    internal SaveSnippetResult Execute(
        SaveSnippetRequest request,
        bool requestAutoBackup)
    {
        var data = request.Data;
        var validation = SnippetRules.ValidateForSave(
            data.Title,
            data.Content,
            data.ActionType,
            data.LaunchPath,
            data.LaunchUrl,
            data.MediaProvider ?? SnippetMediaProvider.System,
            data.MediaCommand ?? SnippetMediaCommand.PlayPause,
            data.TerminalCommand,
            data.TerminalShell ?? SnippetTerminalShell.Cmd,
            data.RunAsAdministrator,
            data.OpenTerminalWindow,
            data.TerminalWorkingDirectory,
            data.AdbDeviceIp,
            data.RemoteInstallProjectPath,
            data.RemoteInstallModule,
            data.RemoteInstallDeviceKind,
            data.RemoteInstallTargetDevice,
            data.RemoteInstallLaunchAfterInstall,
            data.RemoteInstallPromptProject);

        if (!validation.Succeeded)
        {
            if (ShouldTrySaveSlotOnly(request, validation.ErrorMessage)
                && TrySaveSlotOnly(request, requestAutoBackup) is { } slotOnlyResult)
            {
                return slotOnlyResult;
            }

            return SaveSnippetResult.Failure(validation.ErrorMessage!);
        }

        var targetSnippetId = request.SnippetId
            ?? _snippetRepository
                .GetChildren(request.CategoryId, request.ParentSnippetId)
                .FirstOrDefault(s => s.SlotKey == request.SlotKey)?.Id;

        IReadOnlyList<ImageFileReference> deletedChildImages = [];
        if (targetSnippetId is { } existingId)
        {
            var existingSnippet = _snippetRepository.GetById(existingId);
            if (existingSnippet is { ActionType: SnippetActionType.Folder }
                && data.ActionType != SnippetActionType.Folder
                && _snippetRepository.CountDescendants(existingId) > 0)
            {
                if (!request.ConfirmDeleteChildren)
                {
                    return SaveSnippetResult.Failure("폴더를 다른 실행 타입으로 변경하려면 하위 항목 삭제를 확인해 주세요.");
                }

                deletedChildImages = _snippetRepository.DeleteChildren(existingId);
            }
        }

        var slotSaveResult = SaveSlotEnabled(request);
        if (!slotSaveResult.Succeeded)
        {
            return SaveSnippetResult.Failure(slotSaveResult.ErrorMessage!);
        }

        var saveData = (data with
        {
            LaunchUrl = validation.NormalizedLaunchUrl,
            MediaProvider = validation.MediaProvider,
            MediaCommand = validation.MediaCommand,
            TerminalCommand = validation.NormalizedTerminalCommand,
            TerminalShell = validation.TerminalShell,
            RunAsAdministrator = validation.RunAsAdministrator,
            OpenTerminalWindow = validation.OpenTerminalWindow,
            TerminalWorkingDirectory = validation.TerminalWorkingDirectory,
            AdbDeviceIp = validation.AdbDeviceIp,
            RemoteInstallProjectPath = validation.RemoteInstallProjectPath,
            RemoteInstallModule = validation.RemoteInstallModule,
            RemoteInstallDeviceKind = validation.RemoteInstallDeviceKind,
            RemoteInstallTargetDevice = validation.RemoteInstallTargetDevice,
            RemoteInstallLaunchAfterInstall = validation.RemoteInstallLaunchAfterInstall,
            RemoteInstallPromptProject = validation.RemoteInstallPromptProject
        })
            .NormalizeForStorage();

        var snippet = targetSnippetId is { } id
            ? _snippetRepository.Update(id, saveData)
            : _snippetRepository.Create(request.CategoryId, request.SlotKey, saveData, request.ParentSnippetId);

        if (_imageFileManager is not null)
        {
            foreach (var imageFile in deletedChildImages)
            {
                _imageFileManager.DeleteImageFiles(imageFile);
            }
        }

        if (requestAutoBackup)
        {
            _autoBackupRequester?.RequestAutoBackup();
        }

        return SaveSnippetResult.Success(snippet, validation.NormalizedLaunchUrl);
    }

    private static bool ShouldTrySaveSlotOnly(
        SaveSnippetRequest request,
        string? validationError) =>
        !request.SnippetId.HasValue
        && request.IsSlotEnabled != request.OriginalIsSlotEnabled
        && validationError is SnippetRules.TitleRequiredMessage or SnippetRules.PasteContentRequiredMessage;

    private SaveSnippetResult? TrySaveSlotOnly(
        SaveSnippetRequest request,
        bool requestAutoBackup)
    {
        if (request.SnippetId.HasValue || request.IsSlotEnabled == request.OriginalIsSlotEnabled)
        {
            return null;
        }

        var slotSaveResult = SaveSlotEnabled(request);
        if (!slotSaveResult.Succeeded)
        {
            return SaveSnippetResult.Failure(slotSaveResult.ErrorMessage!);
        }

        if (requestAutoBackup)
        {
            _autoBackupRequester?.RequestAutoBackup();
        }

        return SaveSnippetResult.SlotOnly();
    }

    private SlotSettingSaveResult SaveSlotEnabled(SaveSnippetRequest request) =>
        SlotSettingSaveResult.TrySave(
            _settingsStore,
            request.SlotKey,
            request.IsSlotEnabled,
            request.OriginalIsSlotEnabled,
            (store, slotKey, enabled) => store.SetSnippetSlotEnabled(slotKey, enabled));
}

public sealed class DeleteSnippetUseCase
{
    private readonly IAutoBackupRequester? _autoBackupRequester;
    private readonly IImageFileRepository? _imageFileManager;
    private readonly ISnippetRepository _snippetRepository;

    public DeleteSnippetUseCase(
        ISnippetRepository snippetRepository,
        IImageFileRepository? imageFileManager = null,
        IAutoBackupRequester? autoBackupRequester = null)
    {
        _snippetRepository = snippetRepository;
        _imageFileManager = imageFileManager;
        _autoBackupRequester = autoBackupRequester;
    }

    public void Execute(Guid snippetId)
    {
        var deletedImageFiles = _snippetRepository.Delete(snippetId);
        if (_imageFileManager is not null)
        {
            foreach (var imageFile in deletedImageFiles)
            {
                _imageFileManager.DeleteImageFiles(imageFile);
            }
        }

        _autoBackupRequester?.RequestAutoBackup();
    }
}

public sealed class TransferSnippetUseCase
{
    private const string ImageStorageMissingMessage = "이미지 저장소가 준비되지 않았습니다.";

    private readonly IAutoBackupRequester? _autoBackupRequester;
    private readonly IImageFileRepository? _imageFileManager;
    private readonly SaveSnippetUseCase _saveSnippetUseCase;
    private readonly ISettingsRepository _settingsStore;
    private readonly ISnippetRepository _snippetRepository;

    public TransferSnippetUseCase(
        ISnippetRepository snippetRepository,
        ISettingsRepository settingsStore,
        SaveSnippetUseCase saveSnippetUseCase,
        IImageFileRepository? imageFileManager = null,
        IAutoBackupRequester? autoBackupRequester = null)
    {
        _snippetRepository = snippetRepository;
        _settingsStore = settingsStore;
        _saveSnippetUseCase = saveSnippetUseCase;
        _imageFileManager = imageFileManager;
        _autoBackupRequester = autoBackupRequester;
    }

    public TransferSnippetResult Execute(TransferSnippetRequest request)
    {
        if (!request.SnippetId.HasValue)
        {
            return TransferSnippetResult.Failure(
                "저장된 실행 항목만 복사하거나 이동할 수 있습니다.");
        }

        var targetCategoryId = request.HasExplicitTargetContainer
            ? (request.TargetCategoryId ?? request.CategoryId)
            : request.CategoryId;
        var targetParentSnippetId = request.HasExplicitTargetContainer
            ? request.TargetParentSnippetId
            : request.ParentSnippetId;

        if (targetCategoryId == request.CategoryId
            && targetParentSnippetId == request.ParentSnippetId
            && request.TargetSlotKey == request.SourceSlotKey)
        {
            return TransferSnippetResult.Failure("같은 위치의 같은 슬롯으로는 복사하거나 이동할 수 없습니다.");
        }

        if (targetParentSnippetId.HasValue && IsSelfOrDescendant(request.SnippetId.Value, targetParentSnippetId.Value))
        {
            return TransferSnippetResult.Failure("폴더를 자기 자신이나 하위 폴더 안으로 옮길 수 없습니다.");
        }

        var targetSnippet = _snippetRepository
            .GetChildren(targetCategoryId, targetParentSnippetId)
            .FirstOrDefault(snippet => snippet.SlotKey == request.TargetSlotKey);
        if (targetSnippet is not null
            && targetSnippet.Id != request.SnippetId.Value
            && !request.OverwriteConfirmed)
        {
            var descendantCount = targetSnippet.ActionType == SnippetActionType.Folder
                ? _snippetRepository.CountDescendants(targetSnippet.Id)
                : 0;
            return TransferSnippetResult.RequiresConfirmation(targetSnippet.Title, descendantCount);
        }

        var saveResult = _saveSnippetUseCase.Execute(request.SaveRequest, requestAutoBackup: false);
        if (!saveResult.Succeeded)
        {
            return TransferSnippetResult.Failure(saveResult.ErrorMessage!);
        }

        var transferredSnippet = request.Operation == SnippetTransferOperation.Copy
            ? CopySnippet(request, targetCategoryId, targetParentSnippetId)
            : MoveSnippet(request, targetCategoryId, targetParentSnippetId);

        _autoBackupRequester?.RequestAutoBackup();
        return TransferSnippetResult.Success(transferredSnippet, saveResult.NormalizedLaunchUrl);
    }

    private bool IsSelfOrDescendant(Guid sourceId, Guid candidateParentId)
    {
        // 깊이별 N+1 DB 조회 대신 해당 카테고리 스니펫을 1회 로드해 메모리에서 부모 체인을 추적한다.
        var source = _snippetRepository.GetById(sourceId);
        if (source is null)
        {
            return false;
        }

        var parentById = _snippetRepository.GetAllByCategoryId(source.CategoryId)
            .ToDictionary(item => item.Id, item => item.ParentSnippetId);
        var currentId = (Guid?)candidateParentId;
        var visited = new HashSet<Guid>();
        while (currentId.HasValue && visited.Add(currentId.Value))
        {
            if (currentId.Value == sourceId)
            {
                return true;
            }

            currentId = parentById.TryGetValue(currentId.Value, out var parentId)
                ? parentId
                : null;
        }

        return false;
    }

    private Snippet CopySnippet(
        TransferSnippetRequest request,
        Guid targetCategoryId,
        Guid? targetParentSnippetId)
    {
        var createdImageFiles = new List<ImageFileReference>();
        SnippetTransferRepositoryResult result;

        try
        {
            result = _snippetRepository.CopyToContainer(
                request.SnippetId!.Value,
                targetCategoryId,
                targetParentSnippetId,
                request.TargetSlotKey,
                imageFiles => CopyImageFiles(imageFiles, createdImageFiles));
        }
        catch
        {
            DeleteImageFiles(createdImageFiles);
            throw;
        }

        try
        {
            _settingsStore.SetSnippetSlotEnabled(request.TargetSlotKey, request.SourceSlotEnabled);
            return result.Snippet;
        }
        finally
        {
            DeleteImageFiles(result.OverwrittenImageFiles);
        }
    }

    private Snippet MoveSnippet(
        TransferSnippetRequest request,
        Guid targetCategoryId,
        Guid? targetParentSnippetId)
    {
        var result = _snippetRepository.MoveToContainer(
            request.SnippetId!.Value,
            targetCategoryId,
            targetParentSnippetId,
            request.TargetSlotKey);

        try
        {
            _settingsStore.SetSnippetSlotEnabled(request.TargetSlotKey, request.SourceSlotEnabled);
            _settingsStore.SetSnippetSlotEnabled(request.SourceSlotKey, true);
            return result.Snippet;
        }
        finally
        {
            DeleteImageFiles(result.OverwrittenImageFiles);
        }
    }

    private ImageFileReference CopyImageFiles(
        ImageFileReference imageFiles,
        List<ImageFileReference> createdImageFiles)
    {
        if (string.IsNullOrWhiteSpace(imageFiles.ImagePath))
        {
            return new ImageFileReference(null, null);
        }

        if (_imageFileManager is null)
        {
            throw new InvalidOperationException(ImageStorageMissingMessage);
        }

        var storedImage = _imageFileManager.StoreImage(imageFiles.ImagePath);
        var copiedImageFiles = new ImageFileReference(storedImage.ImagePath, storedImage.ThumbnailPath);
        createdImageFiles.Add(copiedImageFiles);

        return copiedImageFiles;
    }

    private void DeleteImageFiles(IEnumerable<ImageFileReference> imageFiles)
    {
        if (_imageFileManager is null) return;
        foreach (var file in imageFiles) _imageFileManager.DeleteImageFiles(file);
    }
}

public sealed record SaveSnippetRequest(
    Guid CategoryId,
    SlotKey SlotKey,
    Guid? SnippetId,
    bool IsSlotEnabled,
    bool OriginalIsSlotEnabled,
    SnippetSaveData Data,
    Guid? ParentSnippetId = null,
    bool ConfirmDeleteChildren = false);

public sealed record SaveSnippetResult(
    bool Succeeded,
    Snippet? Snippet = null,
    string? ErrorMessage = null,
    bool SavedSlotOnly = false,
    string? NormalizedLaunchUrl = null)
{
    public static SaveSnippetResult Success(Snippet snippet, string? normalizedLaunchUrl) =>
        new(true, snippet, NormalizedLaunchUrl: normalizedLaunchUrl);

    public static SaveSnippetResult SlotOnly() => new(true, SavedSlotOnly: true);

    public static SaveSnippetResult Failure(string errorMessage) => new(false, ErrorMessage: errorMessage);
}

public enum SnippetTransferOperation
{
    Copy,
    Move
}

public sealed record TransferSnippetRequest(
    Guid CategoryId,
    Guid? SnippetId,
    SlotKey SourceSlotKey,
    SlotKey TargetSlotKey,
    bool SourceSlotEnabled,
    SnippetTransferOperation Operation,
    SaveSnippetRequest SaveRequest,
    bool OverwriteConfirmed,
    Guid? ParentSnippetId = null,
    Guid? TargetCategoryId = null,
    Guid? TargetParentSnippetId = null,
    bool HasExplicitTargetContainer = false);

public sealed record TransferSnippetResult(
    bool Succeeded,
    Snippet? Snippet = null,
    string? ErrorMessage = null,
    bool NeedsOverwriteConfirmation = false,
    string? ExistingTargetTitle = null,
    string? NormalizedLaunchUrl = null,
    int ExistingTargetDescendantCount = 0)
{
    public static TransferSnippetResult Success(Snippet snippet, string? normalizedLaunchUrl) =>
        new(true, snippet, NormalizedLaunchUrl: normalizedLaunchUrl);

    public static TransferSnippetResult Failure(string errorMessage) =>
        new(false, ErrorMessage: errorMessage);

    public static TransferSnippetResult RequiresConfirmation(
        string existingTargetTitle,
        int existingTargetDescendantCount = 0) =>
        new(
            false,
            NeedsOverwriteConfirmation: true,
            ExistingTargetTitle: existingTargetTitle,
            ExistingTargetDescendantCount: existingTargetDescendantCount);
}

