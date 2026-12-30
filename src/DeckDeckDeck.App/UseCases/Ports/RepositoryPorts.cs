// 역할: 카테고리, 슬롯, 단축키, 설정 데이터를 영구 저장소에서 관리하기 위한 저장소 인터페이스들을 정의합니다.
using DeckDeckDeck.App.Domain;
using DeckDeckDeck.App.Models;

namespace DeckDeckDeck.App.UseCases.Ports;

public interface ICategoryRepository
{
    IReadOnlyList<Category> GetAll();

    Category? GetById(Guid id);

    Category? GetBySlotKey(SlotKey slotKey);

    Category Create(
        SlotKey slotKey,
        string name,
        string? description,
        string? imagePath = null,
        string? thumbnailPath = null);

    Category Update(
        Guid id,
        string name,
        string? description,
        string? imagePath,
        string? thumbnailPath);

    IReadOnlyList<ImageFileReference> Delete(Guid id);

    CategoryTransferRepositoryResult CopyToSlot(
        Guid sourceId,
        SlotKey targetSlotKey,
        Func<ImageFileReference, ImageFileReference> copyImageFiles);

    CategoryTransferRepositoryResult MoveToSlot(Guid sourceId, SlotKey targetSlotKey);
}

public interface ISnippetRepository
{
    IReadOnlyList<Snippet> GetByCategoryId(Guid categoryId);

    IReadOnlyList<Snippet> GetChildren(Guid categoryId, Guid? parentSnippetId);

    IReadOnlyList<Snippet> GetAllByCategoryId(Guid categoryId);

    IReadOnlyList<Snippet> GetAll();

    int CountDescendants(Guid snippetId);

    Snippet? GetById(Guid id);

    Snippet Create(
        Guid categoryId,
        SlotKey slotKey,
        SnippetSaveData data,
        Guid? parentSnippetId = null);

    Snippet Update(Guid id, SnippetSaveData data);

    IReadOnlyList<ImageFileReference> Delete(Guid id);

    IReadOnlyList<ImageFileReference> DeleteChildren(Guid parentSnippetId);

    SnippetTransferRepositoryResult CopyToSlot(
        Guid sourceId,
        SlotKey targetSlotKey,
        Func<ImageFileReference, ImageFileReference> copyImageFiles);

    SnippetTransferRepositoryResult MoveToSlot(Guid sourceId, SlotKey targetSlotKey);

    Snippet SwapSlots(Guid sourceId, Guid targetId);

    SnippetTransferRepositoryResult CopyToContainer(
        Guid sourceId,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey,
        Func<ImageFileReference, ImageFileReference> copyImageFiles);

    SnippetTransferRepositoryResult MoveToContainer(
        Guid sourceId,
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey);

    IReadOnlyList<Snippet> GetSubtree(Guid rootSnippetId);

    SnippetImportRepositoryResult ImportSubtree(
        Guid targetCategoryId,
        Guid? targetParentSnippetId,
        SlotKey targetSlotKey,
        Snippet rootSnippet,
        IReadOnlyList<Snippet> descendants);
}

public interface IHotkeyActionRepository
{
    IReadOnlyList<HotkeyAction> GetAll();

    HotkeyAction? GetById(Guid id);

    HotkeyAction Create(HotkeyActionSaveData data);

    HotkeyAction Update(Guid id, HotkeyActionSaveData data);

    HotkeyAction SetEnabled(Guid id, bool isEnabled);

    ImageFileReference Delete(Guid id);
}

public interface ISettingsRepository
{
    AppSettings Load();

    void EnsureDefaults();

    void Save(AppSettings settings);

    void SaveWindowPlacement(double left, double top, string screenDeviceName);

    void SetCategorySlotEnabled(SlotKey slotKey, bool enabled);

    void SetSnippetSlotEnabled(SlotKey slotKey, bool enabled);

    void SetPreferredBluetoothDeviceName(string? deviceName);

    void RecordRecentRemoteInstallProject(string projectPath)
    {
        var normalized = RemoteInstallRules.NormalizeProjectPath(projectPath);
        if (normalized is null)
        {
            return;
        }

        var settings = Load();
        settings.RecentRemoteInstallProjects = RemoteInstallRules.PrependRecentProjectPath(
            settings.RecentRemoteInstallProjects,
            normalized);
        Save(settings);
    }
}
