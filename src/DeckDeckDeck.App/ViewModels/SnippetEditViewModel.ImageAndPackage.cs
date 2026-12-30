// 역할: 스니펫 편집 화면의 슬롯 이미지(선택·드롭·클립보드), 슬롯 복사/이동, 패키지 내보내기/가져오기 동작을 담당하는 부분 클래스입니다.
using System.IO;
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;

namespace DeckDeckDeck.App.ViewModels;

public sealed partial class SnippetEditViewModel
{
    public void DropImageFiles(IReadOnlyList<string> sourcePaths)
    {
        if (SlotEditCommon.TryDropSingleImage(sourcePaths, ReplaceImageFromPath, out var error)) return;

        ErrorMessage = error ?? string.Empty;
    }

    private void CopySnippet() => TransferSnippet(SnippetTransferOperation.Copy);

    private void MoveSnippet() => TransferSnippet(SnippetTransferOperation.Move);

    private void TransferSnippet(SnippetTransferOperation operation)
    {
        if (!_snippetId.HasValue)
        {
            ErrorMessage = "저장된 실행 항목만 복사하거나 이동할 수 있습니다.";
            return;
        }

        if (SelectedTransferTarget is null)
        {
            ErrorMessage = "대상 슬롯을 선택해 주세요.";
            return;
        }

        var isCopy = operation == SnippetTransferOperation.Copy;
        var (actionText, particle) = SlotEditCommon.GetTransferText(isCopy);
        var targetSlotKey = SelectedTransferTarget.SlotKey;
        var targetCategoryId = SelectedTransferContainer?.CategoryId ?? CategoryId;
        var targetParentSnippetId = SelectedTransferContainer is not null
            ? SelectedTransferContainer.ParentSnippetId
            : _parentSnippetId;
        var hasExplicitContainer = SelectedTransferContainer is not null;
        var autoIcon = _draft.PrepareAutoIconForSave();
        NotifyImageChanged();

        var existingDescendantCount = 0;
        SlotEditCommon.ExecuteTransferWithConfirmation(
            _dialogService,
            _loggingService,
            SlotKey,
            "실행 항목",
            isCopy,
            overwriteConfirmed =>
            {
                var transferResult = ExecuteTransferSnippet(
                    operation,
                    targetCategoryId,
                    targetParentSnippetId,
                    hasExplicitContainer,
                    targetSlotKey,
                    autoIcon,
                    overwriteConfirmed);
                existingDescendantCount = transferResult.ExistingTargetDescendantCount;
                return transferResult;
            },
            r => (r.NeedsOverwriteConfirmation, r.ExistingTargetTitle, r.Succeeded, r.ErrorMessage),
            existing => existingDescendantCount > 0
                ? $"슬롯 {targetSlotKey.GetDisplayText()}에 이미 '{existing}' 폴더가 있습니다.\n기존 폴더와 하위 항목 {existingDescendantCount}개를 덮어쓸까요?"
                : $"슬롯 {targetSlotKey.GetDisplayText()}에 이미 '{existing}' 실행 항목이 있습니다.\n기존 실행 항목을 덮어쓸까요?",
            result =>
            {
                if (ActionType == SnippetActionType.LaunchUrl && !string.IsNullOrWhiteSpace(result.NormalizedLaunchUrl))
                {
                    ApplyNormalizedLaunchUrl(result.NormalizedLaunchUrl);
                }

                _draft.MarkSaved();
                _originalIsSlotEnabled = IsSlotEnabled;
                _afterSave(result.Snippet!);
                _showStatus($"슬롯 {targetSlotKey.GetDisplayText()}{particle} 실행 항목을 {actionText}했습니다.");
            },
            msg => ErrorMessage = msg);
    }

    private TransferSnippetResult ExecuteTransferSnippet(
        SnippetTransferOperation operation,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        bool hasExplicitContainer,
        SlotKey targetSlotKey,
        AutoIconCacheEntry? autoIcon,
        bool overwriteConfirmed) =>
        _transferSnippetUseCase.Execute(new TransferSnippetRequest(
            CategoryId,
            _snippetId,
            SlotKey,
            targetSlotKey,
            IsSlotEnabled,
            operation,
            BuildSaveRequest(autoIcon),
            overwriteConfirmed,
            _parentSnippetId,
            targetCategoryId,
            targetParentSnippetId,
            hasExplicitContainer));

    private void ChooseImage()
    {
        if (SlotEditCommon.TryChooseImage(_draft.CanStoreImages, _dialogService, ReplaceImageFromPath, out var error)) return;
        if (error is not null) ErrorMessage = error;
    }

    private void ReplaceImageFromPath(string sourcePath)
    {
        ReplaceImageFromPath(sourcePath, isAutoFetched: false);
    }

    private void ReplaceImageFromPath(string sourcePath, bool isAutoFetched)
    {
        try
        {
            _draft.ReplaceImageFromPath(sourcePath);
            _hasAutoFetchedWebImage = isAutoFetched;
            NotifyImageChanged();
            ErrorMessage = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            _loggingService?.Log($"Image processing failed for snippet slot {SlotKey}.", ex);
        }
    }

    private void RemoveImage()
    {
        _hasAutoFetchedWebImage = false;
        _draft.RemoveImage();
        NotifyImageChanged();
    }

    private void PasteImageFromClipboard()
    {
        if (!_draft.CanStoreImages)
        {
            ErrorMessage = "이미지 저장소가 준비되지 않았습니다.";
            return;
        }

        if (_clipboardImageReader is null)
        {
            ErrorMessage = "클립보드 이미지 읽기가 준비되지 않았습니다.";
            return;
        }

        string? tempPath = null;
        try
        {
            tempPath = _clipboardImageReader.TryReadImageToTempFile();
            if (string.IsNullOrWhiteSpace(tempPath))
            {
                WebMetadataStatusMessage = "클립보드에 붙여넣을 이미지가 없습니다.";
                return;
            }

            ReplaceImageFromPath(tempPath, isAutoFetched: false);
            if (string.IsNullOrEmpty(ErrorMessage))
            {
                WebMetadataStatusMessage = "클립보드 이미지를 적용했습니다.";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = "클립보드 이미지를 처리하지 못했습니다.";
            _loggingService?.Log($"Clipboard image paste failed for snippet slot {SlotKey}.", ex);
        }
        finally
        {
            TryDeleteTempFile(tempPath);
        }
    }

    private async Task ExportSnippetPackageAsync()
    {
        if (!_snippetId.HasValue || _exportSnippetPackageUseCase is null || _isPackageTransferBusy)
        {
            return;
        }

        var defaultFileName = $"{SanitizeFileName(SnippetTitle)}.zip";
        var destinationPath = _dialogService.SelectSnippetExportZipPath(defaultFileName);
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return;
        }

        var snippetId = _snippetId.Value;
        SetPackageTransferBusy(true);
        try
        {
            var result = await RunOffUiThreadAsync(() => _exportSnippetPackageUseCase.Execute(
                new ExportSnippetPackageRequest(snippetId, destinationPath)));
            if (_isDeactivated)
            {
                return;
            }

            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "내보내기에 실패했습니다.";
                return;
            }

            ErrorMessage = string.Empty;
            var summary = $"{SnippetTitle} (총 {result.ItemCount}개 항목)을(를) 내보냈습니다.";
            _showStatus(summary);
            _dialogService.ShowInformation("내보내기 완료", $"{summary}\n다른 PC의 DeckDeckDeck에서 원하는 슬롯을 열어 '파일에서 가져오기 (.zip)'를 눌러 주세요.");
        }
        catch (Exception ex)
        {
            _loggingService?.Log($"Snippet package export failed for slot {SlotKey}.", ex);
            if (!_isDeactivated)
            {
                ErrorMessage = "내보내기 중 오류가 발생했습니다.";
            }
        }
        finally
        {
            SetPackageTransferBusy(false);
        }
    }

    private async Task ImportSnippetPackageAsync()
    {
        if (_importSnippetPackageUseCase is null || _isPackageTransferBusy)
        {
            return;
        }

        var sourcePath = _dialogService.SelectSnippetImportZipFile();
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        SetPackageTransferBusy(true);
        try
        {
            var result = await RunOffUiThreadAsync(() => _importSnippetPackageUseCase.Execute(new ImportSnippetPackageRequest(
                CategoryId,
                _parentSnippetId,
                SlotKey,
                sourcePath,
                OverwriteConfirmed: false)));
            if (_isDeactivated)
            {
                return;
            }

            if (result.NeedsOverwriteConfirmation)
            {
                var childNotice = result.ExistingTargetDescendantCount > 0
                    ? $"\n폴더 안의 하위 항목 {result.ExistingTargetDescendantCount}개도 함께 삭제됩니다."
                    : string.Empty;
                if (!_dialogService.Confirm(
                    "스니펫/폴더 가져오기",
                    $"슬롯 {KeyText}에 이미 '{result.ExistingTargetTitle}' 항목이 있습니다.\n기존 항목을 덮어쓰고 가져올까요?{childNotice}"))
                {
                    return;
                }

                result = await RunOffUiThreadAsync(() => _importSnippetPackageUseCase.Execute(new ImportSnippetPackageRequest(
                    CategoryId,
                    _parentSnippetId,
                    SlotKey,
                    sourcePath,
                    OverwriteConfirmed: true)));
                if (_isDeactivated)
                {
                    return;
                }
            }

            if (!result.Succeeded)
            {
                ErrorMessage = result.ErrorMessage ?? "가져오기에 실패했습니다.";
                return;
            }

            CancelWebMetadataFetch();
            CancelRemoteInstallDeviceScan();
            _draft.DeleteCurrentUnsavedImage();
            ErrorMessage = string.Empty;
            _showStatus($"{result.ImportedRoot!.Title} (총 {result.ImportedItemCount}개 항목)을(를) 가져왔습니다.");
            _afterSave(result.ImportedRoot);
        }
        catch (Exception ex)
        {
            _loggingService?.Log($"Snippet package import failed for slot {SlotKey}.", ex);
            if (!_isDeactivated)
            {
                ErrorMessage = "가져오기 중 오류가 발생했습니다.";
            }
        }
        finally
        {
            SetPackageTransferBusy(false);
        }
    }

    private void SetPackageTransferBusy(bool isBusy)
    {
        if (_isPackageTransferBusy == isBusy)
        {
            return;
        }

        _isPackageTransferBusy = isBusy;
        _exportSnippetPackageCommand.NotifyCanExecuteChanged();
        _importSnippetPackageCommand.NotifyCanExecuteChanged();
    }

    private Task<T> RunOffUiThreadAsync<T>(Func<T> work) =>
        _runOffUiThread ? Task.Run(work) : Task.FromResult(work());

    private static string SanitizeFileName(string? rawName)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var cleaned = string.IsNullOrWhiteSpace(rawName)
            ? "snippet"
            : new string(rawName.Trim().Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "snippet" : cleaned;
    }

    private void NotifyImageChanged()
    {
        OnPropertyChanged(nameof(ThumbnailPath));
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(SlotImageMode));
    }

    private static void TryDeleteTempFile(string? tempPath)
    {
        if (string.IsNullOrWhiteSpace(tempPath))
        {
            return;
        }

        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
        }
    }

    private static IReadOnlyList<SnippetTransferTargetContainer> BuildTransferContainers(
        Guid currentCategoryId,
        string currentCategoryName,
        Guid? currentParentSnippetId,
        SnippetEditorState editorState)
    {
        if (editorState.TransferContainers is { Count: > 0 } containers)
        {
            return containers
                .Select(container => new SnippetTransferTargetContainer(
                    container.CategoryId,
                    container.ParentSnippetId,
                    container.Label,
                    SlotEditCommon.BuildTransferTargetSlots(container.Slots)
                        .Select(slot => new SnippetTransferTargetSlot(slot.SlotKey, slot.Label))
                        .ToList()))
                .ToList();
        }

        return
        [
            new SnippetTransferTargetContainer(
                currentCategoryId,
                currentParentSnippetId,
                currentCategoryName,
                SlotEditCommon.BuildTransferTargetSlots(editorState.TransferTargets)
                    .Select(slot => new SnippetTransferTargetSlot(slot.SlotKey, slot.Label))
                    .ToList())
        ];
    }
}
