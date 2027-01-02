// 역할: 훅 중지 복구, 클립보드 시퀀스 보호, PowerShell UTF-8 BOM 및 예외 정리, 타이머 해제 안전성, 로거 스택트레이스 기록 등 안정성 개선 사항을 검증합니다.
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using DeckDeckDeck.App.Data;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.UseCases;
using DeckDeckDeck.App.UseCases.Ports;
using Microsoft.Data.Sqlite;

namespace DeckDeckDeck.App.Tests;

public sealed class StabilityAndModernApiUpgradesTests
{
    [Fact]
    public async Task ClipboardPasteGateway_SkipsRestoreWhenUserCopiedNewContentDuringDelay()
    {
        var sequence = 10u;
        var restored = false;
        var clipboard = new FakeClipboardAdapter(
            onSetText: _ => sequence++,
            onSetDataObject: _ => restored = true);
        var keyboard = new FakeKeyboardAdapter();
        var focus = new FakeFocusAdapter();

        var gateway = new ClipboardPasteGateway(
            clipboard,
            keyboard,
            focus,
            restoreDelay: TimeSpan.FromMilliseconds(30),
            pasteDelay: TimeSpan.Zero,
            getClipboardSequenceNumber: () => sequence);

        var settings = new AppSettings { RestoreClipboardAfterPaste = true };
        var action = ExecutableAction.FromSnippet(new Snippet
        {
            Id = Guid.NewGuid(),
            Title = "Test",
            Content = "Hello"
        });

        var pasteTask = gateway.PasteActionAsync(action, new IntPtr(1234), settings);
        await Task.Delay(10);
        sequence++; // 사용자가 복원 대기 중 새 내용을 복사함
        var succeeded = await pasteTask;

        Assert.True(succeeded);
        Assert.False(restored);
    }

    [Fact]
    public void DirectHotkeyRegistrar_SuspendingMidPress_ClearsPressedStateSoResumeStillFires()
    {
        var actionId = Guid.NewGuid();
        var raisedCount = 0;
        var registrar = new DirectHotkeyRegistrar(isKeyDown: vk => vk == Win32Constants.VkControl);
        registrar.DirectHotkeyPressed += (_, _) => raisedCount++;
        registrar.Refresh([new DirectHotkeyRegistration(actionId, new HotkeyGesture((uint)'K', HotkeyModifiers.Control))]);

        Assert.True(registrar.HandleKeyboardEventForTest(Win32Constants.WmKeydown, (uint)'K'));
        Assert.Equal(1, raisedCount);

        // 키를 누른 채로 일시 정지 후 해제 (KeyUp을 놓친 상황)
        registrar.IsSuspended = true;
        registrar.IsSuspended = false;

        // 재개 후 다시 누르면 정상적으로 발동되어야 한다.
        Assert.True(registrar.HandleKeyboardEventForTest(Win32Constants.WmKeydown, (uint)'K'));
        Assert.Equal(2, raisedCount);
    }

    [Fact]
    public void TerminalCommandGatewayAdapter_PowerShellWritesUtf8BomAndCleansUpOnLaunchFailure()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"deck-test-{Guid.NewGuid():N}");
        try
        {
            byte[]? writtenBytes = null;
            string? capturedScriptPath = null;

            var gateway = new TerminalCommandGatewayAdapter(
                tempDir,
                psi =>
                {
                    var arg = psi.Arguments;
                    var startQuote = arg.IndexOf('"');
                    var endQuote = arg.LastIndexOf('"');
                    capturedScriptPath = arg[(startQuote + 1)..endQuote];
                    writtenBytes = File.ReadAllBytes(capturedScriptPath);
                    throw new Win32Exception(1223, "User cancelled UAC");
                });

            var result = gateway.TryExecute("Write-Host '한글 테스트'", SnippetTerminalShell.PowerShell, runAsAdministrator: true);

            Assert.False(result);
            Assert.NotNull(writtenBytes);
            Assert.True(writtenBytes!.Length >= 3);
            Assert.Equal(0xEF, writtenBytes[0]);
            Assert.Equal(0xBB, writtenBytes[1]);
            Assert.Equal(0xBF, writtenBytes[2]);
            Assert.NotNull(capturedScriptPath);
            Assert.False(File.Exists(capturedScriptPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SlotTimerUseCases_DisposeAndStopDoNotThrowObjectDisposedException()
    {
        var useCases = new SlotTimerUseCases(new NoopToastPort());
        useCases.StartTimer(SlotKey.Numpad1, TimeSpan.FromSeconds(10));
        useCases.Dispose();

        // 해제 후 호출해도 안전해야 한다.
        useCases.StopTimer(SlotKey.Numpad1);
        useCases.Dispose();
    }

    [Fact]
    public void FileLogger_LogsFullExceptionDetailsSafelyUnderConcurrency()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"deck-log-test-{Guid.NewGuid():N}");
        try
        {
            var paths = new AppStoragePaths(tempRoot);
            var logger = new FileLogger(paths);

            Parallel.For(0, 12, i =>
            {
                try
                {
                    throw new InvalidOperationException($"boom-{i}", new ArgumentException("inner-cause"));
                }
                catch (Exception ex)
                {
                    logger.Log($"concurrent-{i}", ex);
                }
            });

            var logPath = Path.Combine(paths.LogsPath, "app.log");
            Assert.True(File.Exists(logPath));
            var content = File.ReadAllText(logPath);
            Assert.Contains("inner-cause", content);
            Assert.Contains(nameof(FileLogger_LogsFullExceptionDetailsSafelyUnderConcurrency), content);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void WpfClipboardAdapter_CleanupStaleTempFiles_DeletesOnlyExpiredClipboardPngs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"deck-clip-clean-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
            var staleClip = Path.Combine(tempDir, "deckdeckdeck-clip-old.png");
            var freshClip = Path.Combine(tempDir, "deckdeckdeck-clip-new.png");
            var unrelatedFile = Path.Combine(tempDir, "other-old.png");

            File.WriteAllBytes(staleClip, [1, 2, 3]);
            File.WriteAllBytes(freshClip, [1, 2, 3]);
            File.WriteAllBytes(unrelatedFile, [1, 2, 3]);

            File.SetLastWriteTimeUtc(staleClip, now - TimeSpan.FromHours(30));
            File.SetLastWriteTimeUtc(freshClip, now - TimeSpan.FromHours(2));
            File.SetLastWriteTimeUtc(unrelatedFile, now - TimeSpan.FromHours(30));

            WpfClipboardAdapter.CleanupStaleTempFiles(tempDir, TimeSpan.FromHours(24), now);

            Assert.False(File.Exists(staleClip));
            Assert.True(File.Exists(freshClip));
            Assert.True(File.Exists(unrelatedFile));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void WindowsInstalledAppCatalog_CachesWithinTtlAndRefreshesOnExpiryOrForceRefresh()
    {
        WindowsInstalledAppCatalog.ClearCache();
        try
        {
            var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
            var loadCount = 0;

            IReadOnlyList<InstalledAppEntry> Loader()
            {
                loadCount++;
                return [new InstalledAppEntry($"App {loadCount}", $"shell:AppsFolder\\App{loadCount}", "Windows 등록 앱")];
            }

            var first = WindowsInstalledAppCatalog.GetInstalledAppsCore(false, Loader, () => now, TimeSpan.FromSeconds(60));
            var cached = WindowsInstalledAppCatalog.GetInstalledAppsCore(false, Loader, () => now.AddSeconds(30), TimeSpan.FromSeconds(60));
            var forced = WindowsInstalledAppCatalog.GetInstalledAppsCore(true, Loader, () => now.AddSeconds(35), TimeSpan.FromSeconds(60));
            var expired = WindowsInstalledAppCatalog.GetInstalledAppsCore(false, Loader, () => now.AddSeconds(100), TimeSpan.FromSeconds(60));

            Assert.Equal("App 1", first[0].DisplayName);
            Assert.Equal("App 1", cached[0].DisplayName);
            Assert.Equal("App 2", forced[0].DisplayName);
            Assert.Equal("App 3", expired[0].DisplayName);
            Assert.Equal(3, loadCount);
        }
        finally
        {
            WindowsInstalledAppCatalog.ClearCache();
        }
    }

    [Fact]
    public async Task SystemMediaActionGatewayAdapter_TryExecuteAsync_InvokesDelegateWithoutBlocking()
    {
        SnippetMediaCommand? executed = null;
        var adapter = new SystemMediaActionGatewayAdapter(cmd =>
        {
            executed = cmd;
            return true;
        });

        var result = await adapter.TryExecuteAsync(SnippetMediaCommand.NextTrack);

        Assert.True(result);
        Assert.Equal(SnippetMediaCommand.NextTrack, executed);
    }

    [Theory]
    [InlineData(Win32Constants.VkRMenu)]
    [InlineData(Win32Constants.VkLWin)]
    [InlineData(Win32Constants.VkRWin)]
    public void Win32KeyboardInputAdapter_ExtendedModifierRelease_SetsExtendedKeyFlag(ushort virtualKey)
    {
        var input = Win32KeyboardInputAdapter.CreateKeyInput(virtualKey, keyUp: true);
        var flags = input.Data.Keyboard.Flags;

        Assert.NotEqual(0u, flags & Win32Constants.KeyeventfKeyup);
        Assert.NotEqual(0u, flags & Win32Constants.KeyeventfExtendedkey);
    }

    [Fact]
    public void SettingsRepository_Save_PreservesCorruptedSpotifyTokensWhenSavingUnrelatedPreference()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"deck-dpapi-test-{Guid.NewGuid():N}");
        try
        {
            var paths = new AppStoragePaths(tempRoot);
            paths.EnsureCreated();
            var factory = new AppDbContextFactory(paths.DatabasePath);
            factory.EnsureCreated();

            var repo = new SettingsRepository(factory);
            var initial = repo.Load();
            initial.SpotifyClientId = "client-id";
            repo.Save(initial);

            // 다른 PC/계정의 손상된 DPAPI 암호문을 시뮬레이션한다.
            const string foreignCiphertext = "NOT_DECRYPTABLE_ON_THIS_PC===";
            var entries = new SettingEntryRepository(factory);
            entries.UpsertMany([
                new(SettingsKeys.SpotifyAccessToken, foreignCiphertext),
                new(SettingsKeys.SpotifyRefreshToken, foreignCiphertext)
            ]);

            var reloaded = new SettingsRepository(factory).Load();
            Assert.True(reloaded.SpotifyTokenDecryptionFailed);
            Assert.Equal(string.Empty, reloaded.SpotifyAccessToken);

            // 무관한 설정 저장
            reloaded.AutoHideAfterPaste = false;
            var saveRepo = new SettingsRepository(factory);
            saveRepo.Save(reloaded);

            var stored = entries.LoadAll();
            Assert.Equal(foreignCiphertext, stored[SettingsKeys.SpotifyAccessToken]);
            Assert.Equal(foreignCiphertext, stored[SettingsKeys.SpotifyRefreshToken]);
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
    public void BackupGateway_CreateBackup_ScrubsSpotifyTokensFromSnapshotDatabase()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"deck-backup-scrub-{Guid.NewGuid():N}");
        var backupDir = $"{tempRoot}-backups";
        var extractDir = $"{tempRoot}-extracted";
        try
        {
            var paths = new AppStoragePaths(tempRoot);
            paths.EnsureCreated();
            Directory.CreateDirectory(backupDir);
            Directory.CreateDirectory(extractDir);

            var factory = new AppDbContextFactory(paths.DatabasePath);
            factory.EnsureCreated();
            var settingsRepo = new SettingsRepository(factory);
            var settings = settingsRepo.Load();
            settings.SpotifyClientId = "client-id";
            settings.SpotifyAccessToken = "secret-access-token";
            settings.SpotifyRefreshToken = "secret-refresh-token";
            settingsRepo.Save(settings);

            var gateway = new BackupGateway(paths, settingsRepo);
            var backupResult = gateway.CreateManualBackup(backupDir);
            Assert.True(backupResult.Succeeded, backupResult.ErrorMessage);

            var extractResult = new BackupArchive().ExtractRestoreArchive(backupResult.BackupPath!, extractDir);
            Assert.True(extractResult.Succeeded, extractResult.ErrorMessage);

            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = extractResult.DatabasePath!,
                Pooling = false
            }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Key, Value FROM Settings WHERE Key IN ('spotifyAccessToken', 'spotifyRefreshToken');";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                Assert.Equal(string.Empty, reader.GetString(1));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }

            if (Directory.Exists(backupDir))
            {
                Directory.Delete(backupDir, recursive: true);
            }

            if (Directory.Exists(extractDir))
            {
                Directory.Delete(extractDir, recursive: true);
            }
        }
    }

    [Fact]
    public void BackupArchive_ExtractRestoreArchive_RejectsTooManyEntries()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"deck-zipbomb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var zipPath = Path.Combine(tempRoot, "many.zip");
        var extractDir = Path.Combine(tempRoot, "out");
        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                for (var i = 0; i < BackupArchive.MaxRestoreEntries + 1; i++)
                {
                    var entry = zip.CreateEntry($"images/f{i}.txt");
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write("x");
                }
            }

            var result = new BackupArchive().ExtractRestoreArchive(zipPath, extractDir);
            Assert.False(result.Succeeded);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WebPageMetadataGateway_LargeHtmlOver512Kb_ExtractsHeadMetadata()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"deck-web-large-{Guid.NewGuid():N}");
        try
        {
            var head = "<!doctype html><html><head><title>Large Page Title</title></head><body>";
            var padding = new string('A', 600 * 1024);
            var html = head + padding + "</body></html>";

            var handler = new StubHttpMessageHandler(req =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(html, Encoding.UTF8, "text/html")
                };
                response.RequestMessage = req;
                return Task.FromResult(response);
            });

            using var client = new HttpClient(handler);
            var gateway = new WebPageMetadataGateway(new AppStoragePaths(tempRoot), client);

            var result = await gateway.FetchAsync("https://example.com/large");

            Assert.Equal("Large Page Title", result.Title);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WebPageMetadataGateway_RedirectToLoopback_IsBlockedBeforeSecondRequest()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"deck-web-ssrf-{Guid.NewGuid():N}");
        var requestCount = 0;
        try
        {
            var handler = new StubHttpMessageHandler(req =>
            {
                requestCount++;
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri("http://127.0.0.1:8080/internal");
                response.RequestMessage = req;
                return Task.FromResult(response);
            });

            using var client = new HttpClient(handler);
            var gateway = new WebPageMetadataGateway(new AppStoragePaths(tempRoot), client);

            var result = await gateway.FetchAsync("https://example.com/redirect");

            Assert.Equal(WebPageMetadataFetchStatus.Failed, result.Status);
            Assert.Equal(1, requestCount);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SpotifyAuthorizationCallbackListener_IdlePreconnectDoesNotBlockRealCallback()
    {
        // 비어 있는 임시 포트 번호 확보
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var redirectUri = new Uri($"http://127.0.0.1:{port}/callback");
        var listener = new SpotifyAuthorizationCallbackListener();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var waitTask = listener.WaitForCallbackAsync(redirectUri, "expected-state", cts.Token);
        await Task.Delay(100);

        // 아무 바이트도 보내지 않는 유휴 프리커넥트 소켓 개방
        using var idlePreconnect = new TcpClient();
        await idlePreconnect.ConnectAsync(IPAddress.Loopback, port, cts.Token);

        // 뒤이어 실제 콜백 요청 전송
        using var realClient = new HttpClient();
        var callbackResponse = await realClient.GetStringAsync(
            $"http://127.0.0.1:{port}/callback?code=abc123&state=expected-state",
            cts.Token);

        var result = await waitTask;
        Assert.True(result.Succeeded);
        Assert.Equal("abc123", result.Code);
        Assert.Contains("Spotify connection is complete", callbackResponse);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }

    private sealed class FakeClipboardAdapter(Action<string> onSetText, Action<IDataObject> onSetDataObject)
        : IClipboardAdapter
    {
        private readonly IDataObject _backup = new DataObject("original");

        public IDataObject? GetDataObject() => _backup;

        public void SetText(string text) => onSetText(text);

        public void SetDataObject(IDataObject dataObject) => onSetDataObject(dataObject);

        public void SetFileDropList(string filePath) => onSetText(filePath);
    }

    private sealed class FakeKeyboardAdapter : IWin32KeyboardInputAdapter
    {
        public bool SendCtrlV() => true;

        public bool SendCtrlShiftV() => true;
    }

    private sealed class FakeFocusAdapter : IWin32WindowFocusAdapter
    {
        public IntPtr GetForegroundWindow() => new(1234);

        public bool TryActivate(IntPtr windowHandle) => true;
    }

    private sealed class NoopToastPort : IToastNotificationPort
    {
        public void ShowToast(string title, string message)
        {
        }

        public void PlayCompletionSound()
        {
        }
    }
}
