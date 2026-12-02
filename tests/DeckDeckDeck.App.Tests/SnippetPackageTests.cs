// 역할: 단일 슬롯/폴더 부분 내보내기 및 가져오기(.zip)의 계층·이미지 복원, 덮어쓰기 확인, 보안 검증 및 편집 화면 연동을 검증하는 테스트 모음입니다.
using System.IO.Compression;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using DeckDeckDeck.App.ViewModels;
using static DeckDeckDeck.App.Tests.TestAppFactory;

namespace DeckDeckDeck.App.Tests;

public sealed class SnippetPackageTests
{
    [Fact]
    public void ExportAndImportPreservesNestedFolderHierarchyAndImagesAcrossIndependentPcDatabases()
    {
        var sourcePc = CreateServices();
        var targetPc = CreateServices();

        var sourceCat = sourcePc.CategoryRepository.Create(SlotKey.Numpad4, "웹사이트", null);
        var sourcePng = CreateTempPngFile(sourcePc.Storage.TempPath);
        var folderImg = sourcePc.ImageFileRepository.StoreImage(sourcePng);
        var creatorImg = sourcePc.ImageFileRepository.StoreImage(sourcePng);

        var patreonFolder = sourcePc.SnippetRepository.Create(
            sourceCat.Id,
            SlotKey.NumpadAdd,
            new SnippetSaveData(
                "Patreon",
                string.Empty,
                "후원 작가 모음",
                folderImg.ImagePath,
                folderImg.ThumbnailPath,
                SnippetActionType.Folder,
                SlotImageMode: SlotImageMode.Custom));
        var subFolder = sourcePc.SnippetRepository.Create(
            sourceCat.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("일러스트", string.Empty, null, null, null, SnippetActionType.Folder),
            parentSnippetId: patreonFolder.Id);
        sourcePc.SnippetRepository.Create(
            sourceCat.Id,
            SlotKey.Numpad4,
            new SnippetSaveData(
                "Zukiverse",
                string.Empty,
                null,
                creatorImg.ImagePath,
                creatorImg.ThumbnailPath,
                SnippetActionType.LaunchUrl,
                LaunchUrl: "https://www.patreon.com/cw/ZukiVerse/posts",
                SlotImageMode: SlotImageMode.Custom),
            parentSnippetId: subFolder.Id);
        sourcePc.SnippetRepository.Create(
            sourceCat.Id,
            SlotKey.Numpad2,
            new SnippetSaveData("메모", "감사합니다", null, null, null, SnippetActionType.PasteText),
            parentSnippetId: patreonFolder.Id);

        // 다른 PC에는 이미 다른 카테고리와 스니펫이 들어 있다고 가정
        var targetCat = targetPc.CategoryRepository.Create(SlotKey.Numpad4, "웹사이트", null);
        var existingOther = targetPc.SnippetRepository.Create(
            targetCat.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("ChatGPT", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://chatgpt.com"));

        var packageZipPath = Path.Combine(sourcePc.Storage.TempPath, "Patreon.zip");
        var exportUseCase = new ExportSnippetPackageUseCase(
            sourcePc.SnippetRepository,
            new SnippetPackageGateway(sourcePc.Storage));
        var exportResult = exportUseCase.Execute(new ExportSnippetPackageRequest(patreonFolder.Id, packageZipPath));

        Assert.True(exportResult.Succeeded);
        Assert.Equal(4, exportResult.ItemCount);
        Assert.True(File.Exists(packageZipPath));

        var importUseCase = new ImportSnippetPackageUseCase(
            targetPc.SnippetRepository,
            new SnippetPackageGateway(targetPc.Storage),
            targetPc.ImageFileRepository);
        var importResult = importUseCase.Execute(new ImportSnippetPackageRequest(
            targetCat.Id,
            TargetParentSnippetId: null,
            SlotKey.NumpadAdd,
            packageZipPath,
            OverwriteConfirmed: false));

        Assert.True(importResult.Succeeded);
        Assert.Equal(4, importResult.ImportedItemCount);

        // 기존 다른 PC 데이터는 그대로 보존
        Assert.NotNull(targetPc.SnippetRepository.GetById(existingOther.Id));

        // 가져온 폴더 및 하위 트리·이미지 검증
        var importedRoot = importResult.ImportedRoot!;
        Assert.Equal("Patreon", importedRoot.Title);
        Assert.Equal(SnippetActionType.Folder, importedRoot.ActionType);
        Assert.Equal(SlotKey.NumpadAdd, importedRoot.SlotKey);
        Assert.True(targetPc.Storage.ManagedFileExists(importedRoot.ImagePath));
        Assert.True(targetPc.Storage.ManagedFileExists(importedRoot.ThumbnailPath));

        var rootChildren = targetPc.SnippetRepository.GetChildren(targetCat.Id, importedRoot.Id);
        Assert.Equal(2, rootChildren.Count);
        var importedSub = Assert.Single(rootChildren, s => s.SlotKey == SlotKey.Numpad1);
        Assert.Equal("일러스트", importedSub.Title);
        Assert.Equal(SnippetActionType.Folder, importedSub.ActionType);

        var importedMemo = Assert.Single(rootChildren, s => s.SlotKey == SlotKey.Numpad2);
        Assert.Equal("감사합니다", importedMemo.Content);

        var subChildren = targetPc.SnippetRepository.GetChildren(targetCat.Id, importedSub.Id);
        var importedCreator = Assert.Single(subChildren);
        Assert.Equal("Zukiverse", importedCreator.Title);
        Assert.Equal(SlotKey.Numpad4, importedCreator.SlotKey);
        Assert.Equal("https://www.patreon.com/cw/ZukiVerse/posts", importedCreator.LaunchUrl);
        Assert.True(targetPc.Storage.ManagedFileExists(importedCreator.ImagePath));
        Assert.True(targetPc.Storage.ManagedFileExists(importedCreator.ThumbnailPath));
    }

    [Fact]
    public void ImportRequiresConfirmationAndReplacesOccupiedFolderWithImages()
    {
        var sourcePc = CreateServices();
        var targetPc = CreateServices();

        var sourceCat = sourcePc.CategoryRepository.Create(SlotKey.Numpad1, "소스", null);
        var newItem = sourcePc.SnippetRepository.Create(
            sourceCat.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("새 항목", "내용", null, null, null, SnippetActionType.PasteText));
        var zipPath = Path.Combine(sourcePc.Storage.TempPath, "item.zip");
        new ExportSnippetPackageUseCase(sourcePc.SnippetRepository, new SnippetPackageGateway(sourcePc.Storage))
            .Execute(new ExportSnippetPackageRequest(newItem.Id, zipPath));

        var targetCat = targetPc.CategoryRepository.Create(SlotKey.Numpad1, "대상", null);
        var oldPng = CreateTempPngFile(targetPc.Storage.TempPath);
        var oldImg = targetPc.ImageFileRepository.StoreImage(oldPng);
        var oldFolder = targetPc.SnippetRepository.Create(
            targetCat.Id,
            SlotKey.Numpad5,
            new SnippetSaveData("기존 폴더", string.Empty, null, null, null, SnippetActionType.Folder));
        targetPc.SnippetRepository.Create(
            targetCat.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("기존 자식", "old", null, oldImg.ImagePath, oldImg.ThumbnailPath, SnippetActionType.PasteText),
            parentSnippetId: oldFolder.Id);

        var importUseCase = new ImportSnippetPackageUseCase(
            targetPc.SnippetRepository,
            new SnippetPackageGateway(targetPc.Storage),
            targetPc.ImageFileRepository);

        var unconfirmed = importUseCase.Execute(new ImportSnippetPackageRequest(
            targetCat.Id,
            null,
            SlotKey.Numpad5,
            zipPath,
            OverwriteConfirmed: false));

        Assert.False(unconfirmed.Succeeded);
        Assert.True(unconfirmed.NeedsOverwriteConfirmation);
        Assert.Equal("기존 폴더", unconfirmed.ExistingTargetTitle);
        Assert.Equal(1, unconfirmed.ExistingTargetDescendantCount);

        var confirmed = importUseCase.Execute(new ImportSnippetPackageRequest(
            targetCat.Id,
            null,
            SlotKey.Numpad5,
            zipPath,
            OverwriteConfirmed: true));

        Assert.True(confirmed.Succeeded);
        Assert.Equal("새 항목", confirmed.ImportedRoot!.Title);
        Assert.Null(targetPc.SnippetRepository.GetById(oldFolder.Id));
        Assert.False(File.Exists(targetPc.Storage.ToAbsolutePath(oldImg.ImagePath!)));
    }

    [Fact]
    public void GatewayRejectsInvalidOrUnsafeZipArchives()
    {
        var services = CreateServices();
        var gateway = new SnippetPackageGateway(services.Storage);

        var missingManifestZip = Path.Combine(services.Storage.TempPath, "no-manifest.zip");
        using (var archive = ZipFile.Open(missingManifestZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("other.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("hello");
        }

        var missingResult = gateway.ReadForImport(missingManifestZip);
        Assert.False(missingResult.Succeeded);

        var traversalZip = Path.Combine(services.Storage.TempPath, "traversal.zip");
        using (var archive = ZipFile.Open(traversalZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../evil.png");
            using var stream = entry.Open();
            stream.Write(WebPageMetadataTests.MinimalValidPngBytes);
        }

        var traversalResult = gateway.ReadForImport(traversalZip);
        Assert.False(traversalResult.Succeeded);
    }

    [Fact]
    public void SnippetEditViewModelExportsAndImportsThroughCommands()
    {
        var sourcePc = CreateServices();
        var targetPc = CreateServices();
        var cat1 = sourcePc.CategoryRepository.Create(SlotKey.Numpad4, "웹", null);
        var folder = sourcePc.SnippetRepository.Create(
            cat1.Id,
            SlotKey.NumpadAdd,
            new SnippetSaveData("Patreon", string.Empty, null, null, null, SnippetActionType.Folder));
        sourcePc.SnippetRepository.Create(
            cat1.Id,
            SlotKey.Numpad1,
            new SnippetSaveData("작가1", string.Empty, null, null, null, SnippetActionType.LaunchUrl, LaunchUrl: "https://patreon.com/1"),
            parentSnippetId: folder.Id);

        var zipPath = Path.Combine(sourcePc.Storage.TempPath, "exported-patreon.zip");

        var sourceDialog = new StubPackageDialogAdapter { ExportPath = zipPath };
        var sourceSave = new SaveSnippetUseCase(sourcePc.SnippetRepository, sourcePc.SettingsRepository, null, sourcePc.ImageFileRepository);
        var sourceEditVm = new SnippetEditViewModel(
            cat1,
            SlotKey.NumpadAdd,
            folder,
            new LoadSnippetEditorStateUseCase(sourcePc.SnippetRepository, sourcePc.SettingsRepository, sourcePc.CategoryRepository)
                .Execute(new LoadSnippetEditorStateRequest(cat1.Id, SlotKey.NumpadAdd, folder.Id)),
            sourceSave,
            new DeleteSnippetUseCase(sourcePc.SnippetRepository, sourcePc.ImageFileRepository),
            new TransferSnippetUseCase(sourcePc.SnippetRepository, sourcePc.SettingsRepository, sourceSave, sourcePc.ImageFileRepository),
            sourceDialog,
            () => { },
            _ => { },
            () => { },
            _ => { },
            sourcePc.ImageFileRepository,
            sourcePc.FileLogger,
            sourcePc.SnippetImageResolver,
            sourcePc.StoredImagePathResolver,
            exportSnippetPackageUseCase: new ExportSnippetPackageUseCase(
                sourcePc.SnippetRepository,
                new SnippetPackageGateway(sourcePc.Storage)));

        Assert.True(sourceEditVm.CanExportPackage);
        sourceEditVm.ExportSnippetPackageCommand.Execute(null);
        Assert.True(File.Exists(zipPath));

        var cat2 = targetPc.CategoryRepository.Create(SlotKey.Numpad4, "웹", null);
        Snippet? importedFromVm = null;
        var targetDialog = new StubPackageDialogAdapter { ImportPath = zipPath };
        var targetSave = new SaveSnippetUseCase(targetPc.SnippetRepository, targetPc.SettingsRepository, null, targetPc.ImageFileRepository);
        var targetEditVm = new SnippetEditViewModel(
            cat2,
            SlotKey.NumpadAdd,
            snippet: null,
            new LoadSnippetEditorStateUseCase(targetPc.SnippetRepository, targetPc.SettingsRepository, targetPc.CategoryRepository)
                .Execute(new LoadSnippetEditorStateRequest(cat2.Id, SlotKey.NumpadAdd, null)),
            targetSave,
            new DeleteSnippetUseCase(targetPc.SnippetRepository, targetPc.ImageFileRepository),
            new TransferSnippetUseCase(targetPc.SnippetRepository, targetPc.SettingsRepository, targetSave, targetPc.ImageFileRepository),
            targetDialog,
            () => { },
            saved => importedFromVm = saved,
            () => { },
            _ => { },
            targetPc.ImageFileRepository,
            targetPc.FileLogger,
            targetPc.SnippetImageResolver,
            targetPc.StoredImagePathResolver,
            importSnippetPackageUseCase: new ImportSnippetPackageUseCase(
                targetPc.SnippetRepository,
                new SnippetPackageGateway(targetPc.Storage),
                targetPc.ImageFileRepository));

        Assert.False(targetEditVm.CanExportPackage);
        Assert.True(targetEditVm.CanImportPackage);
        targetEditVm.ImportSnippetPackageCommand.Execute(null);

        Assert.NotNull(importedFromVm);
        Assert.Equal("Patreon", importedFromVm!.Title);
        var importedChild = Assert.Single(targetPc.SnippetRepository.GetChildren(cat2.Id, importedFromVm.Id));
        Assert.Equal("작가1", importedChild.Title);
    }

    private static string CreateTempPngFile(string tempDirectory)
    {
        Directory.CreateDirectory(tempDirectory);
        var path = Path.Combine(tempDirectory, $"{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, WebPageMetadataTests.MinimalValidPngBytes);
        return path;
    }

    private sealed class StubPackageDialogAdapter : IDialogAdapter
    {
        public string? ExportPath { get; set; }
        public string? ImportPath { get; set; }

        public bool Confirm(string title, string message) => true;
        public void ShowInformation(string title, string message) { }
        public string? SelectImageFile() => null;
        public string? SelectLaunchFile() => null;
        public string? SelectPasteFile() => null;
        public string? SelectLaunchFolder() => null;
        public string? SelectBackupFolder() => null;
        public string? SelectBackupZipFile() => null;
        public string? SelectSnippetExportZipPath(string defaultFileName) => ExportPath;
        public string? SelectSnippetImportZipFile() => ImportPath;

        public bool TryPromptTextInputs(
            string title,
            string message,
            IReadOnlyList<string> fieldNames,
            out IReadOnlyDictionary<string, string> values)
        {
            values = new Dictionary<string, string>();
            return false;
        }

        public bool TryPromptAdbPort(string title, string fixedIp, out string port)
        {
            port = string.Empty;
            return false;
        }
    }
}
