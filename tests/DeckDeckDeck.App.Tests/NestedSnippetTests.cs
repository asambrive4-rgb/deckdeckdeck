// 역할: 다단계 폴더 스니펫의 DB 마이그레이션, 재귀 CRUD, 계층 간 이동·복사, 내비게이션 및 삭제 안전장치를 검증하는 테스트 모음입니다.
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using DeckDeckDeck.App.ViewModels;
using Microsoft.Data.Sqlite;
using static DeckDeckDeck.App.Tests.TestAppFactory;

namespace DeckDeckDeck.App.Tests;

public sealed class NestedSnippetTests
{
    [Fact]
    public void LegacyDatabaseMigratesParentSnippetIdAndAllowsSameSlotInDifferentFolders()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"deck-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var storage = new AppStoragePaths(tempRoot);
            storage.EnsureCreated();

            var categoryId = Guid.NewGuid().ToString();
            var now = DateTime.UtcNow.ToString("O");
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = storage.DatabasePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();

            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = $"""
                    CREATE TABLE Categories (
                        Id TEXT NOT NULL PRIMARY KEY,
                        SlotKey TEXT NOT NULL UNIQUE,
                        Name TEXT NOT NULL,
                        Description TEXT NULL,
                        ImagePath TEXT NULL,
                        ThumbnailPath TEXT NULL,
                        CreatedAt TEXT NOT NULL,
                        UpdatedAt TEXT NOT NULL
                    );
                    CREATE TABLE Snippets (
                        Id TEXT NOT NULL PRIMARY KEY,
                        CategoryId TEXT NOT NULL,
                        SlotKey TEXT NOT NULL,
                        Title TEXT NOT NULL,
                        Content TEXT NOT NULL,
                        Description TEXT NULL,
                        ImagePath TEXT NULL,
                        ThumbnailPath TEXT NULL,
                        ActionType TEXT NOT NULL DEFAULT 'PasteText',
                        CreatedAt TEXT NOT NULL,
                        UpdatedAt TEXT NOT NULL,
                        FOREIGN KEY (CategoryId) REFERENCES Categories (Id) ON DELETE CASCADE
                    );
                    CREATE UNIQUE INDEX IX_Snippets_CategoryId_SlotKey ON Snippets (CategoryId, SlotKey);
                    CREATE TABLE Settings (Key TEXT NOT NULL PRIMARY KEY, Value TEXT NOT NULL);
                    INSERT INTO Categories (Id, SlotKey, Name, CreatedAt, UpdatedAt)
                    VALUES ('{categoryId}', 'Numpad1', '웹', '{now}', '{now}');
                    """;
                cmd.ExecuteNonQuery();
            }

            var factory = new AppDbContextFactory(storage.DatabasePath);
            factory.EnsureCreated();
            var repo = new SnippetRepository(factory);
            var parsedCatId = Guid.Parse(categoryId);

            var folder = repo.Create(
                parsedCatId,
                SlotKey.Numpad1,
                new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.Folder));
            var childSameSlot = repo.Create(
                parsedCatId,
                SlotKey.Numpad1,
                new SnippetSaveData("작가 A", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://patreon.com/a"),
                parentSnippetId: folder.Id);

            Assert.Single(repo.GetByCategoryId(parsedCatId));
            Assert.Single(repo.GetChildren(parsedCatId, folder.Id));
            Assert.Equal(folder.Id, childSameSlot.ParentSnippetId);

            // 같은 폴더 안의 같은 슬롯 중복은 차단되어야 함
            Assert.ThrowsAny<Exception>(() => repo.Create(
                parsedCatId,
                SlotKey.Numpad1,
                new SnippetSaveData("작가 B", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://patreon.com/b"),
                parentSnippetId: folder.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void SupportsMultiLevelNestingAndAllActionTypesInsideFolders()
    {
        var services = CreateServices();
        var category = services.CategoryRepository.Create(SlotKey.Numpad1, "웹", null);

        var patreon = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.Folder));
        var subFolder = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad2,
            new SnippetSaveData("일러스트", string.Empty, null, null, null, SnippetActionType.Folder),
            parentSnippetId: patreon.Id);
        var urlItem = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("크리에이터1", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://youtube.com/@creator1"),
            parentSnippetId: subFolder.Id);
        var pasteItem = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad3,
            new SnippetSaveData("인사말", "안녕하세요!", null, null, null, SnippetActionType.PasteText),
            parentSnippetId: subFolder.Id);

        Assert.Single(services.SnippetRepository.GetByCategoryId(category.Id));
        Assert.Single(services.SnippetRepository.GetChildren(category.Id, patreon.Id));
        Assert.Equal(2, services.SnippetRepository.GetChildren(category.Id, subFolder.Id).Count);
        Assert.Equal(4, services.SnippetRepository.GetAllByCategoryId(category.Id).Count);
        Assert.Equal(3, services.SnippetRepository.CountDescendants(patreon.Id));
        Assert.Equal(subFolder.Id, urlItem.ParentSnippetId);
        Assert.Equal(subFolder.Id, pasteItem.ParentSnippetId);
    }

    [Fact]
    public void DeletingFolderDeletesAllDescendantsAndTheirImageFiles()
    {
        var services = CreateServices();
        var category = services.CategoryRepository.Create(SlotKey.Numpad1, "웹", null);
        var sourcePng = CreateTempPngFile(services.Storage.TempPath);

        var parentImage = services.ImageFileRepository.StoreImage(sourcePng);
        var childImage = services.ImageFileRepository.StoreImage(sourcePng);

        var folder = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("Patreon", string.Empty, null, parentImage.ImagePath, parentImage.ThumbnailPath, SnippetActionType.Folder));
        var subFolder = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("하위", string.Empty, null, null, null, SnippetActionType.Folder),
            parentSnippetId: folder.Id);
        var leaf = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad2,
            new SnippetSaveData("작가", string.Empty, null, childImage.ImagePath, childImage.ThumbnailPath, SnippetActionType.LaunchUrl, LaunchUrl: "https://example.com"),
            parentSnippetId: subFolder.Id);

        var deleteUseCase = new DeleteSnippetUseCase(services.SnippetRepository, services.ImageFileRepository);
        deleteUseCase.Execute(folder.Id);

        Assert.Null(services.SnippetRepository.GetById(folder.Id));
        Assert.Null(services.SnippetRepository.GetById(subFolder.Id));
        Assert.Null(services.SnippetRepository.GetById(leaf.Id));
        Assert.False(File.Exists(services.Storage.ToAbsolutePath(parentImage.ImagePath)));
        Assert.False(File.Exists(services.Storage.ToAbsolutePath(childImage.ImagePath)));
    }

    [Fact]
    public void ChangingFolderTypeToUrlRequiresConfirmationAndDeletesChildrenWhenConfirmed()
    {
        var services = CreateServices();
        var category = services.CategoryRepository.Create(SlotKey.Numpad1, "웹", null);
        var sourcePng = CreateTempPngFile(services.Storage.TempPath);
        var childImage = services.ImageFileRepository.StoreImage(sourcePng);

        var folder = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.Folder));
        var child = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("작가", string.Empty, null, childImage.ImagePath, childImage.ThumbnailPath, SnippetActionType.LaunchUrl, LaunchUrl: "https://example.com"),
            parentSnippetId: folder.Id);

        var saveUseCase = new SaveSnippetUseCase(
            services.SnippetRepository,
            services.SettingsRepository,
            autoBackupRequester: null,
            services.ImageFileRepository);

        var unconfirmed = saveUseCase.Execute(new SaveSnippetRequest(
            category.Id,
            SlotKey.Numpad1,
            folder.Id,
            true,
            true,
            new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://patreon.com"),
            ConfirmDeleteChildren: false));

        Assert.False(unconfirmed.Succeeded);
        Assert.NotNull(services.SnippetRepository.GetById(child.Id));

        var confirmed = saveUseCase.Execute(new SaveSnippetRequest(
            category.Id,
            SlotKey.Numpad1,
            folder.Id,
            true,
            true,
            new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://patreon.com"),
            ConfirmDeleteChildren: true));

        Assert.True(confirmed.Succeeded);
        Assert.Equal(SnippetActionType.LaunchUrl, confirmed.Snippet!.ActionType);
        Assert.Null(services.SnippetRepository.GetById(child.Id));
        Assert.False(File.Exists(services.Storage.ToAbsolutePath(childImage.ImagePath)));
    }

    [Fact]
    public void TransferUseCaseMovesSnippetIntoFolderAndBlocksCircularFolderMove()
    {
        var services = CreateServices();
        var cat1 = services.CategoryRepository.Create(SlotKey.Numpad1, "웹", null);
        var cat2 = services.CategoryRepository.Create(SlotKey.Numpad2, "보관", null);

        var folder1 = services.SnippetRepository.Create(
            cat1.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.Folder));
        var subFolder = services.SnippetRepository.Create(
            cat1.Id,
            SlotKey.Numpad2,
            new SnippetSaveData("음악", string.Empty, null, null, null, SnippetActionType.Folder),
            parentSnippetId: folder1.Id);
        var rootItem = services.SnippetRepository.Create(
            cat1.Id,
            SlotKey.Numpad3,
            new SnippetSaveData("작가X", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://patreon.com/x"));

        var saveUseCase = new SaveSnippetUseCase(services.SnippetRepository, services.SettingsRepository, null, services.ImageFileRepository);
        var transferUseCase = new TransferSnippetUseCase(services.SnippetRepository, services.SettingsRepository, saveUseCase, services.ImageFileRepository);

        // 루트 스니펫 -> 하위 폴더 안으로 이동
        var moveIntoFolder = transferUseCase.Execute(new TransferSnippetRequest(
            cat1.Id,
            rootItem.Id,
            SlotKey.Numpad3,
            SlotKey.Numpad4,
            true,
            SnippetTransferOperation.Move,
            new SaveSnippetRequest(
                cat1.Id,
                SlotKey.Numpad3,
                rootItem.Id,
                true,
                true,
                new SnippetSaveData("작가X", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://patreon.com/x")),
            OverwriteConfirmed: false,
            ParentSnippetId: null,
            TargetCategoryId: cat1.Id,
            TargetParentSnippetId: subFolder.Id,
            HasExplicitTargetContainer: true));

        Assert.True(moveIntoFolder.Succeeded);
        Assert.Equal(subFolder.Id, moveIntoFolder.Snippet!.ParentSnippetId);
        Assert.Equal(SlotKey.Numpad4, moveIntoFolder.Snippet.SlotKey);

        // 상위 폴더를 자기 하위 폴더 안으로 이동 시도 -> 차단
        var circularResult = transferUseCase.Execute(new TransferSnippetRequest(
            cat1.Id,
            folder1.Id,
            SlotKey.Numpad1,
            SlotKey.Numpad5,
            true,
            SnippetTransferOperation.Move,
            new SaveSnippetRequest(
                cat1.Id,
                SlotKey.Numpad1,
                folder1.Id,
                true,
                true,
                new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.Folder)),
            OverwriteConfirmed: false,
            ParentSnippetId: null,
            TargetCategoryId: cat1.Id,
            TargetParentSnippetId: subFolder.Id,
            HasExplicitTargetContainer: true));

        Assert.False(circularResult.Succeeded);

        // 폴더를 다른 카테고리로 이동 시 자손들의 CategoryId도 함께 갱신
        var crossCategoryMove = transferUseCase.Execute(new TransferSnippetRequest(
            cat1.Id,
            folder1.Id,
            SlotKey.Numpad1,
            SlotKey.Numpad9,
            true,
            SnippetTransferOperation.Move,
            new SaveSnippetRequest(
                cat1.Id,
                SlotKey.Numpad1,
                folder1.Id,
                true,
                true,
                new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.Folder)),
            OverwriteConfirmed: false,
            ParentSnippetId: null,
            TargetCategoryId: cat2.Id,
            TargetParentSnippetId: null,
            HasExplicitTargetContainer: true));

        Assert.True(crossCategoryMove.Succeeded);
        Assert.Equal(cat2.Id, services.SnippetRepository.GetById(folder1.Id)!.CategoryId);
        Assert.Equal(cat2.Id, services.SnippetRepository.GetById(subFolder.Id)!.CategoryId);
        Assert.Equal(cat2.Id, services.SnippetRepository.GetById(rootItem.Id)!.CategoryId);
    }

    [Fact]
    public void CopyingCategoryPreservesNestedFolderHierarchy()
    {
        var services = CreateServices();
        var sourceCat = services.CategoryRepository.Create(SlotKey.Numpad1, "원본", null);
        var folder = services.SnippetRepository.Create(
            sourceCat.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.Folder));
        services.SnippetRepository.Create(
            sourceCat.Id,
            SlotKey.Numpad2,
            new SnippetSaveData("작가A", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://patreon.com/a"),
            parentSnippetId: folder.Id);

        var copyResult = services.CategoryRepository.CopyToSlot(
            sourceCat.Id,
            SlotKey.Numpad2,
            imageFiles => imageFiles);

        var copiedRoot = Assert.Single(services.SnippetRepository.GetByCategoryId(copyResult.Category.Id));
        Assert.NotEqual(folder.Id, copiedRoot.Id);
        var copiedChild = Assert.Single(services.SnippetRepository.GetChildren(copyResult.Category.Id, copiedRoot.Id));
        Assert.Equal("작가A", copiedChild.Title);
        Assert.Equal(copyResult.Category.Id, copiedChild.CategoryId);
    }

    [Fact]
    public void MainViewModelNavigatesIntoNestedFoldersShowsFolderNameOnlyAndNavigatesBackStepByStep()
    {
        var services = CreateServices();
        var category = services.CategoryRepository.Create(SlotKey.Numpad1, "웹", null);
        var folder1 = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.Folder));
        var folder2 = services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad2,
            new SnippetSaveData("일러스트", string.Empty, null, null, null, SnippetActionType.Folder),
            parentSnippetId: folder1.Id);
        services.SnippetRepository.Create(
            category.Id,
            SlotKey.Numpad3,
            new SnippetSaveData("유튜브", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://youtube.com/@test"),
            parentSnippetId: folder2.Id);

        var launchedUrl = string.Empty;
        var urlGateway = new RecordingUrlLaunchGatewayAdapter(url => launchedUrl = url);
        var mainVm = CreateMainViewModel(services, urlLaunchService: urlGateway);

        mainVm.OpenCategoryFromHotkey(SlotKey.Numpad1);
        var rootView = Assert.IsType<CategoryViewModel>(mainVm.CurrentViewModel);
        Assert.Equal("웹", mainVm.TopBarTitle);
        var folder1Slot = rootView.NumpadGrid.Slots.First(s => s.SlotKey == SlotKey.Numpad1);
        Assert.True(folder1Slot.IsFolderSlot);
        Assert.Equal(1, folder1Slot.FolderChildCount);

        // 넘패드로 폴더1 진입
        Assert.True(mainVm.SelectSlot(SlotKey.Numpad1));
        var level1View = Assert.IsType<CategoryViewModel>(mainVm.CurrentViewModel);
        Assert.Equal("Patreon", mainVm.TopBarTitle);
        Assert.Equal(folder1.Id, level1View.ParentSnippetId);

        // 넘패드로 폴더2 진입
        Assert.True(mainVm.SelectSlot(SlotKey.Numpad2));
        var level2View = Assert.IsType<CategoryViewModel>(mainVm.CurrentViewModel);
        Assert.Equal("일러스트", mainVm.TopBarTitle);
        Assert.Equal(folder2.Id, level2View.ParentSnippetId);

        // 넘패드로 내부 URL 실행
        Assert.True(mainVm.SelectSlot(SlotKey.Numpad3));
        Assert.Equal("https://youtube.com/@test", launchedUrl);

        // 뒤로가기 -> 폴더1 -> 카테고리 루트 -> 홈
        mainVm.TopBarBackCommand!.Execute(null);
        Assert.Equal("Patreon", mainVm.TopBarTitle);
        mainVm.TopBarBackCommand!.Execute(null);
        Assert.Equal("웹", mainVm.TopBarTitle);
        mainVm.TopBarBackCommand!.Execute(null);
        Assert.IsType<HomeViewModel>(mainVm.CurrentViewModel);
    }

    private static string CreateTempPngFile(string tempDirectory)
    {
        Directory.CreateDirectory(tempDirectory);
        var path = Path.Combine(tempDirectory, $"{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, WebPageMetadataTests.MinimalValidPngBytes);
        return path;
    }

    private sealed class RecordingUrlLaunchGatewayAdapter(Action<string> onLaunch) : IUrlLaunchGateway
    {
        public bool TryLaunch(string url)
        {
            onLaunch(url);
            return true;
        }
    }
}
