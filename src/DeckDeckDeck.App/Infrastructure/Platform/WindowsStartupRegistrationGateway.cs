// 역할: Windows Task Scheduler 2.0 COM API를 우선 사용해 시작프로그램을 빠르게 조회·등록·해제하고, 권한 상승이나 예외 환경에서는 schtasks.exe 폴백으로 안전하게 처리합니다.
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using DeckDeckDeck.App.UseCases.Ports;
using Microsoft.Win32;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public sealed class WindowsStartupRegistrationGateway : IStartupRegistrationGateway
{
    private const string AppName = "DeckDeckDeck";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupTaskName = "DeckDeckDeck Startup";
    private const int SchtasksTimeoutMilliseconds = 30_000;
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonInteractiveToken = 3;
    private const int HResultFileNotFound = unchecked((int)0x80070002);
    private const int HResultPathNotFound = unchecked((int)0x80070003);
    private const int HResultAccessDenied = unchecked((int)0x80070005);

    private readonly Func<ComTaskQueryResult> _queryTaskViaCom;
    private readonly Func<ComTaskOperationResult> _deleteTaskViaCom;
    private readonly Func<string, ComTaskOperationResult> _registerTaskViaCom;
    private readonly Func<string, bool, SchtasksResult> _runSchtasks;
    private readonly Func<bool> _isCurrentProcessElevated;

    public WindowsStartupRegistrationGateway()
        : this(
            QueryScheduledTaskViaCom,
            DeleteScheduledTaskViaCom,
            RegisterScheduledTaskViaCom,
            RunSchtasks,
            IsCurrentProcessElevated)
    {
    }

    internal WindowsStartupRegistrationGateway(
        Func<ComTaskQueryResult> queryTaskViaCom,
        Func<ComTaskOperationResult> deleteTaskViaCom,
        Func<string, ComTaskOperationResult> registerTaskViaCom,
        Func<string, bool, SchtasksResult> runSchtasks,
        Func<bool> isCurrentProcessElevated)
    {
        _queryTaskViaCom = queryTaskViaCom;
        _deleteTaskViaCom = deleteTaskViaCom;
        _registerTaskViaCom = registerTaskViaCom;
        _runSchtasks = runSchtasks;
        _isCurrentProcessElevated = isCurrentProcessElevated;
    }

    public StartupRegistrationState GetState()
    {
        return TryReadScheduledTaskState(out var taskState)
            ? taskState
            : new StartupRegistrationState(IsRegistryStartupEnabled(), false);
    }

    public StartupRegistrationResult Save(StartupRegistrationSettings settings)
    {
        if (!settings.IsEnabled)
        {
            DeleteRegistryStartupValue();
            return DeleteScheduledTaskIfExists();
        }

        var executablePath = GetExecutablePath();
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return StartupRegistrationResult.Failure(
                "시작프로그램에 등록할 실행 파일을 찾지 못했습니다.");
        }

        if (settings.RunAsAdministrator)
        {
            DeleteRegistryStartupValue();
            return CreateOrUpdateScheduledTask(executablePath);
        }

        var deleteTaskResult = DeleteScheduledTaskIfExists();
        if (!deleteTaskResult.Succeeded)
        {
            return deleteTaskResult;
        }

        SetRegistryStartupValue(executablePath);
        return StartupRegistrationResult.Success();
    }

    private static string? GetExecutablePath() => Environment.ProcessPath;

    private static bool IsRegistryStartupEnabled()
    {
        using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return !string.IsNullOrWhiteSpace(runKey?.GetValue(AppName) as string);
    }

    private static void SetRegistryStartupValue(string executablePath)
    {
        using var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        runKey.SetValue(AppName, QuoteArgument(executablePath), RegistryValueKind.String);
    }

    private static void DeleteRegistryStartupValue()
    {
        using var runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (runKey?.GetValue(AppName) is not null)
        {
            runKey.DeleteValue(AppName, throwOnMissingValue: false);
        }
    }

    internal bool TryReadScheduledTaskState(out StartupRegistrationState state)
    {
        var comResult = _queryTaskViaCom();
        switch (comResult.Status)
        {
            case ComTaskQueryStatus.Found:
                state = new StartupRegistrationState(comResult.IsEnabled, true);
                return true;
            case ComTaskQueryStatus.NotFound:
                state = StartupRegistrationState.Disabled;
                return false;
        }

        // COM 접근 불가 환경에서는 기존 schtasks.exe XML 조회 폴백으로 안전하게 복구한다.
        var queryResult = _runSchtasks(
            $"/Query /TN {QuoteArgument(StartupTaskName)} /XML",
            false);
        if (!queryResult.Succeeded || string.IsNullOrWhiteSpace(queryResult.Output))
        {
            state = StartupRegistrationState.Disabled;
            return false;
        }

        try
        {
            var document = XDocument.Parse(queryResult.Output);
            var task = document.Root;
            var ns = task?.Name.Namespace ?? XNamespace.None;
            var enabledText = task?
                .Element(ns + "Settings")?
                .Element(ns + "Enabled")?
                .Value;

            var isEnabled = !string.Equals(
                enabledText,
                "false",
                StringComparison.OrdinalIgnoreCase);
            state = new StartupRegistrationState(isEnabled, true);
            return true;
        }
        catch
        {
            state = StartupRegistrationState.Disabled;
            return false;
        }
    }

    internal StartupRegistrationResult DeleteScheduledTaskIfExists()
    {
        var comResult = _deleteTaskViaCom();
        switch (comResult)
        {
            case ComTaskOperationResult.Succeeded:
            case ComTaskOperationResult.NotFound:
                return StartupRegistrationResult.Success();
            case ComTaskOperationResult.AccessDenied:
            {
                var elevatedDelete = _runSchtasks(
                    $"/Delete /TN {QuoteArgument(StartupTaskName)} /F",
                    true);
                return elevatedDelete.Succeeded
                    ? StartupRegistrationResult.Success()
                    : StartupRegistrationResult.Failure(
                        elevatedDelete.ErrorMessage
                        ?? "관리자 시작 작업을 제거하지 못했습니다.");
            }
        }

        // COM 사용 불가 시 기존 schtasks.exe 폴백 경로 유지
        if (!ScheduledTaskExists())
        {
            return StartupRegistrationResult.Success();
        }

        var deleteResult = _runSchtasks(
            $"/Delete /TN {QuoteArgument(StartupTaskName)} /F",
            false);
        if (deleteResult.Succeeded)
        {
            return StartupRegistrationResult.Success();
        }

        deleteResult = _runSchtasks(
            $"/Delete /TN {QuoteArgument(StartupTaskName)} /F",
            true);
        return deleteResult.Succeeded
            ? StartupRegistrationResult.Success()
            : StartupRegistrationResult.Failure(
                deleteResult.ErrorMessage
                ?? "관리자 시작 작업을 제거하지 못했습니다.");
    }

    private bool ScheduledTaskExists() =>
        _runSchtasks($"/Query /TN {QuoteArgument(StartupTaskName)}", false).Succeeded;

    internal StartupRegistrationResult CreateOrUpdateScheduledTask(string executablePath)
    {
        var taskXmlDocument = CreateStartupTaskXml(executablePath);

        // 이미 관리자 권한으로 실행 중이면 COM API로 프로세스 생성 없이 즉시 등록한다.
        if (_isCurrentProcessElevated()
            && _registerTaskViaCom(SerializeTaskXml(taskXmlDocument)) == ComTaskOperationResult.Succeeded)
        {
            return StartupRegistrationResult.Success();
        }

        var taskXmlPath = Path.Combine(
            Path.GetTempPath(),
            $"DeckDeckDeck-startup-{Guid.NewGuid():N}.xml");

        try
        {
            taskXmlDocument.Save(taskXmlPath);
            var createResult = _runSchtasks(
                $"/Create /TN {QuoteArgument(StartupTaskName)} /XML {QuoteArgument(taskXmlPath)} /F",
                true);

            return createResult.Succeeded
                ? StartupRegistrationResult.Success()
                : StartupRegistrationResult.Failure(
                    createResult.ErrorMessage
                    ?? "관리자 시작 작업을 만들지 못했습니다.");
        }
        finally
        {
            TryDeleteFile(taskXmlPath);
        }
    }

    private static string SerializeTaskXml(XDocument document)
    {
        using var writer = new StringWriter();
        document.Save(writer);
        return writer.ToString();
    }

    private static bool IsCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static ComTaskQueryResult QueryScheduledTaskViaCom()
    {
        object? serviceObj = null;
        object? rootFolderObj = null;
        object? taskObj = null;

        try
        {
            var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedulerType is null)
            {
                return ComTaskQueryResult.Unavailable;
            }

            serviceObj = Activator.CreateInstance(schedulerType);
            if (serviceObj is null)
            {
                return ComTaskQueryResult.Unavailable;
            }

            dynamic service = serviceObj;
            service.Connect();
            rootFolderObj = service.GetFolder("\\");
            if (rootFolderObj is null)
            {
                return ComTaskQueryResult.Unavailable;
            }

            dynamic rootFolder = rootFolderObj;
            taskObj = rootFolder.GetTask(StartupTaskName);
            if (taskObj is null)
            {
                return ComTaskQueryResult.NotFound;
            }

            dynamic task = taskObj;
            bool isEnabled = task.Enabled;
            return ComTaskQueryResult.Found(isEnabled);
        }
        catch (FileNotFoundException)
        {
            return ComTaskQueryResult.NotFound;
        }
        catch (DirectoryNotFoundException)
        {
            return ComTaskQueryResult.NotFound;
        }
        catch (COMException ex) when (ex.HResult is HResultFileNotFound or HResultPathNotFound)
        {
            return ComTaskQueryResult.NotFound;
        }
        catch
        {
            return ComTaskQueryResult.Unavailable;
        }
        finally
        {
            ReleaseCom(taskObj);
            ReleaseCom(rootFolderObj);
            ReleaseCom(serviceObj);
        }
    }

    private static ComTaskOperationResult DeleteScheduledTaskViaCom()
    {
        object? serviceObj = null;
        object? rootFolderObj = null;

        try
        {
            var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedulerType is null)
            {
                return ComTaskOperationResult.Unavailable;
            }

            serviceObj = Activator.CreateInstance(schedulerType);
            if (serviceObj is null)
            {
                return ComTaskOperationResult.Unavailable;
            }

            dynamic service = serviceObj;
            service.Connect();
            rootFolderObj = service.GetFolder("\\");
            if (rootFolderObj is null)
            {
                return ComTaskOperationResult.Unavailable;
            }

            dynamic rootFolder = rootFolderObj;
            rootFolder.DeleteTask(StartupTaskName, 0);
            return ComTaskOperationResult.Succeeded;
        }
        catch (FileNotFoundException)
        {
            return ComTaskOperationResult.NotFound;
        }
        catch (DirectoryNotFoundException)
        {
            return ComTaskOperationResult.NotFound;
        }
        catch (UnauthorizedAccessException)
        {
            return ComTaskOperationResult.AccessDenied;
        }
        catch (COMException ex) when (ex.HResult is HResultFileNotFound or HResultPathNotFound)
        {
            return ComTaskOperationResult.NotFound;
        }
        catch (COMException ex) when (ex.HResult == HResultAccessDenied)
        {
            return ComTaskOperationResult.AccessDenied;
        }
        catch
        {
            return ComTaskOperationResult.Unavailable;
        }
        finally
        {
            ReleaseCom(rootFolderObj);
            ReleaseCom(serviceObj);
        }
    }

    private static ComTaskOperationResult RegisterScheduledTaskViaCom(string xmlText)
    {
        object? serviceObj = null;
        object? rootFolderObj = null;
        object? registeredTaskObj = null;

        try
        {
            var schedulerType = Type.GetTypeFromProgID("Schedule.Service");
            if (schedulerType is null)
            {
                return ComTaskOperationResult.Unavailable;
            }

            serviceObj = Activator.CreateInstance(schedulerType);
            if (serviceObj is null)
            {
                return ComTaskOperationResult.Unavailable;
            }

            dynamic service = serviceObj;
            service.Connect();
            rootFolderObj = service.GetFolder("\\");
            if (rootFolderObj is null)
            {
                return ComTaskOperationResult.Unavailable;
            }

            dynamic rootFolder = rootFolderObj;
            registeredTaskObj = rootFolder.RegisterTask(
                StartupTaskName,
                xmlText,
                TaskCreateOrUpdate,
                null,
                null,
                TaskLogonInteractiveToken,
                null);
            return ComTaskOperationResult.Succeeded;
        }
        catch (UnauthorizedAccessException)
        {
            return ComTaskOperationResult.AccessDenied;
        }
        catch (COMException ex) when (ex.HResult == HResultAccessDenied)
        {
            return ComTaskOperationResult.AccessDenied;
        }
        catch
        {
            return ComTaskOperationResult.Unavailable;
        }
        finally
        {
            ReleaseCom(registeredTaskObj);
            ReleaseCom(rootFolderObj);
            ReleaseCom(serviceObj);
        }
    }

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            try
            {
                Marshal.ReleaseComObject(comObject);
            }
            catch
            {
            }
        }
    }

    private static XDocument CreateStartupTaskXml(string executablePath)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        using var identity = WindowsIdentity.GetCurrent();
        var userName = identity.Name;

        return new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(ns + "Task",
                new XAttribute("version", "1.4"),
                new XElement(ns + "RegistrationInfo",
                    new XElement(ns + "Author", userName),
                    new XElement(ns + "Description", "Start DeckDeckDeck when Windows user logs on.")),
                new XElement(ns + "Triggers",
                    new XElement(ns + "LogonTrigger",
                        new XElement(ns + "Enabled", "true"))),
                new XElement(ns + "Principals",
                    new XElement(ns + "Principal",
                        new XAttribute("id", "Author"),
                        new XElement(ns + "UserId", userName),
                        new XElement(ns + "LogonType", "InteractiveToken"),
                        new XElement(ns + "RunLevel", "HighestAvailable"))),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(ns + "AllowHardTerminate", "true"),
                    new XElement(ns + "StartWhenAvailable", "false"),
                    new XElement(ns + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(ns + "IdleSettings",
                        new XElement(ns + "StopOnIdleEnd", "true"),
                        new XElement(ns + "RestartOnIdle", "false")),
                    new XElement(ns + "AllowStartOnDemand", "true"),
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "Hidden", "false"),
                    new XElement(ns + "RunOnlyIfIdle", "false"),
                    new XElement(ns + "WakeToRun", "false"),
                    new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(ns + "Priority", "7")),
                new XElement(ns + "Actions",
                    new XAttribute("Context", "Author"),
                    new XElement(ns + "Exec",
                        new XElement(ns + "Command", executablePath)))));
    }

    private static SchtasksResult RunSchtasks(
        string arguments,
        bool requireAdministrator)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            WindowStyle = ProcessWindowStyle.Hidden,
            UseShellExecute = requireAdministrator
        };

        if (requireAdministrator)
        {
            startInfo.Verb = "runas";
        }
        else
        {
            startInfo.CreateNoWindow = true;
            startInfo.RedirectStandardError = true;
            startInfo.RedirectStandardOutput = true;
            var oemEncoding = ResolveOemEncoding();
            startInfo.StandardOutputEncoding = oemEncoding;
            startInfo.StandardErrorEncoding = oemEncoding;
        }

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return SchtasksResult.Failure("Windows 작업 스케줄러를 실행하지 못했습니다.");
            }

            var outputTask = requireAdministrator
                ? Task.FromResult(string.Empty)
                : process.StandardOutput.ReadToEndAsync();
            var errorTask = requireAdministrator
                ? Task.FromResult(string.Empty)
                : process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(SchtasksTimeoutMilliseconds))
            {
                TryKill(process);
                return SchtasksResult.Failure("Windows 작업 스케줄러 응답 시간이 초과되었습니다.");
            }

            var output = outputTask.GetAwaiter().GetResult();
            var error = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode == 0)
            {
                return SchtasksResult.Success(output);
            }

            return SchtasksResult.Failure(
                string.IsNullOrWhiteSpace(error)
                    ? "Windows 작업 스케줄러 명령이 실패했습니다."
                    : error.Trim(),
                output);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return SchtasksResult.Failure(
                "Windows 권한 확인이 취소되어 시작프로그램 설정을 바꾸지 못했습니다.");
        }
        catch (Exception ex)
        {
            return SchtasksResult.Failure(ex.Message);
        }
    }

    private static int _codePagesRegistered;

    private static Encoding ResolveOemEncoding()
    {
        try
        {
            if (Interlocked.Exchange(ref _codePagesRegistered, 1) == 0)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            }

            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private static string QuoteArgument(string value)
    {
        return $"\"{value.Replace("\"", "\\\"")}\"";
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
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

    internal enum ComTaskQueryStatus
    {
        Found,
        NotFound,
        Unavailable
    }

    internal readonly record struct ComTaskQueryResult(ComTaskQueryStatus Status, bool IsEnabled)
    {
        public static ComTaskQueryResult Found(bool isEnabled) => new(ComTaskQueryStatus.Found, isEnabled);
        public static ComTaskQueryResult NotFound { get; } = new(ComTaskQueryStatus.NotFound, false);
        public static ComTaskQueryResult Unavailable { get; } = new(ComTaskQueryStatus.Unavailable, false);
    }

    internal enum ComTaskOperationResult
    {
        Succeeded,
        NotFound,
        AccessDenied,
        Unavailable
    }

    internal sealed record SchtasksResult(bool Succeeded, string Output, string? ErrorMessage)
    {
        public static SchtasksResult Success(string output) => new(true, output, null);

        public static SchtasksResult Failure(string errorMessage, string output = "") =>
            new(false, output, errorMessage);
    }
}
