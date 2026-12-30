// 역할: 시작프로그램 등록 게이트웨이의 Task Scheduler COM API 우선 경로와 schtasks.exe 폴백 경로를 검증하는 단위 테스트입니다.
using DeckDeckDeck.App.Infrastructure.Platform;

namespace DeckDeckDeck.App.Tests;

public sealed class WindowsStartupRegistrationGatewayTests
{
    [Fact]
    public void TryReadScheduledTaskStateUsesComResultWithoutSpawningSchtasks()
    {
        var schtasksCalls = 0;
        var gateway = new WindowsStartupRegistrationGateway(
            queryTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskQueryResult.Found(isEnabled: true),
            deleteTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskOperationResult.Succeeded,
            registerTaskViaCom: _ => WindowsStartupRegistrationGateway.ComTaskOperationResult.Succeeded,
            runSchtasks: (_, _) =>
            {
                schtasksCalls++;
                return WindowsStartupRegistrationGateway.SchtasksResult.Success(string.Empty);
            },
            isCurrentProcessElevated: () => false);

        var found = gateway.TryReadScheduledTaskState(out var state);

        Assert.True(found);
        Assert.True(state.IsEnabled);
        Assert.True(state.RunAsAdministrator);
        Assert.Equal(0, schtasksCalls);
    }

    [Fact]
    public void TryReadScheduledTaskStateReturnsFalseDirectlyWhenComReportsNotFound()
    {
        var schtasksCalls = 0;
        var gateway = new WindowsStartupRegistrationGateway(
            queryTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskQueryResult.NotFound,
            deleteTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskOperationResult.NotFound,
            registerTaskViaCom: _ => WindowsStartupRegistrationGateway.ComTaskOperationResult.Unavailable,
            runSchtasks: (_, _) =>
            {
                schtasksCalls++;
                return WindowsStartupRegistrationGateway.SchtasksResult.Success(string.Empty);
            },
            isCurrentProcessElevated: () => false);

        var found = gateway.TryReadScheduledTaskState(out var state);

        Assert.False(found);
        Assert.False(state.IsEnabled);
        Assert.Equal(0, schtasksCalls);
    }

    [Fact]
    public void TryReadScheduledTaskStateFallsBackToSchtasksWhenComUnavailable()
    {
        var schtasksCalls = 0;
        const string xml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Settings><Enabled>true</Enabled></Settings>
            </Task>
            """;
        var gateway = new WindowsStartupRegistrationGateway(
            queryTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskQueryResult.Unavailable,
            deleteTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskOperationResult.Unavailable,
            registerTaskViaCom: _ => WindowsStartupRegistrationGateway.ComTaskOperationResult.Unavailable,
            runSchtasks: (_, _) =>
            {
                schtasksCalls++;
                return WindowsStartupRegistrationGateway.SchtasksResult.Success(xml);
            },
            isCurrentProcessElevated: () => false);

        var found = gateway.TryReadScheduledTaskState(out var state);

        Assert.True(found);
        Assert.True(state.IsEnabled);
        Assert.True(state.RunAsAdministrator);
        Assert.Equal(1, schtasksCalls);
    }

    [Fact]
    public void DeleteScheduledTaskElevatesOnceWhenComReturnsAccessDenied()
    {
        var calls = new List<(string Args, bool Admin)>();
        var gateway = new WindowsStartupRegistrationGateway(
            queryTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskQueryResult.Found(true),
            deleteTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskOperationResult.AccessDenied,
            registerTaskViaCom: _ => WindowsStartupRegistrationGateway.ComTaskOperationResult.Unavailable,
            runSchtasks: (args, admin) =>
            {
                calls.Add((args, admin));
                return WindowsStartupRegistrationGateway.SchtasksResult.Success(string.Empty);
            },
            isCurrentProcessElevated: () => false);

        var result = gateway.DeleteScheduledTaskIfExists();

        Assert.True(result.Succeeded);
        var call = Assert.Single(calls);
        Assert.True(call.Admin);
        Assert.Contains("/Delete", call.Args, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateOrUpdateScheduledTaskUsesComDirectlyWhenElevated()
    {
        var schtasksCalls = 0;
        var registeredXml = string.Empty;
        var gateway = new WindowsStartupRegistrationGateway(
            queryTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskQueryResult.NotFound,
            deleteTaskViaCom: () => WindowsStartupRegistrationGateway.ComTaskOperationResult.NotFound,
            registerTaskViaCom: xml =>
            {
                registeredXml = xml;
                return WindowsStartupRegistrationGateway.ComTaskOperationResult.Succeeded;
            },
            runSchtasks: (_, _) =>
            {
                schtasksCalls++;
                return WindowsStartupRegistrationGateway.SchtasksResult.Success(string.Empty);
            },
            isCurrentProcessElevated: () => true);

        var result = gateway.CreateOrUpdateScheduledTask(@"C:\Apps\DeckDeckDeck.exe");

        Assert.True(result.Succeeded);
        Assert.Equal(0, schtasksCalls);
        Assert.Contains(@"C:\Apps\DeckDeckDeck.exe", registeredXml, StringComparison.Ordinal);
    }
}
