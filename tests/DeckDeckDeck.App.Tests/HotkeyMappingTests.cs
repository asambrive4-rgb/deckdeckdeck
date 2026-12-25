// 역할: 슬롯과 단축키 간의 매핑 데이터 생성 및 변환이 정확한지 검증하는 단위 테스트 모음입니다.
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;
using DeckDeckDeck.App.Composition;
using DeckDeckDeck.App.Infrastructure.Gateways;
using DeckDeckDeck.App.Infrastructure.Persistence;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Infrastructure.Storage;
using DeckDeckDeck.App.UseCases.Ports;
using DeckDeckDeck.App.ViewModels;
using DeckDeckDeck.App.Views;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using static DeckDeckDeck.App.Tests.TestAppFactory;

namespace DeckDeckDeck.App.Tests;
public sealed class HotkeyMappingTests
{
    private const int AsyncEventTimeoutMilliseconds = 5000;

    [Fact]
    public void GlobalHotkeyRegistrarRegistersDirectCategorySymbolHotkeys()
    {
        var registeredSlotKeys = GlobalHotkeyRegistrar.GetRegisteredHotkeys()
            .Select(hotkey => hotkey.SlotKey)
            .ToArray();

        Assert.Equal(SlotKeyCatalog.All, registeredSlotKeys);
    }

    [Fact]
    public void HomeHotkeyShortPressDoesNotRaiseLongPress()
    {
        var keysDown = new HashSet<int>
        {
            Win32Constants.VkControl,
            (int)Win32Constants.VkNumpad0
        };
        using var service = CreateTestGlobalHotkeyRegistrar(
            keysDown,
            (_, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                keysDown.Remove((int)Win32Constants.VkNumpad0);
                return Task.CompletedTask;
            });
        var events = new List<string>();

        service.HotkeyPressed += (_, e) => events.Add($"pressed:{e.SlotKey}");
        service.HotkeyLongPressed += (_, e) => events.Add($"long:{e.SlotKey}");

        service.RaiseHotkeyPressed(SlotKey.Numpad0);

        Assert.True(SpinWait.SpinUntil(
            () => !keysDown.Contains((int)Win32Constants.VkNumpad0),
            AsyncEventTimeoutMilliseconds));
        Assert.Equal(["pressed:Numpad0"], events);
    }

    [Fact]
    public void HomeHotkeyLongPressRaisesLongPressOnceAfterImmediatePress()
    {
        var keysDown = new HashSet<int>
        {
            Win32Constants.VkControl,
            (int)Win32Constants.VkNumpad0
        };
        using var service = CreateTestGlobalHotkeyRegistrar(keysDown);
        var events = new List<string>();

        service.HotkeyPressed += (_, e) => events.Add($"pressed:{e.SlotKey}");
        service.HotkeyLongPressed += (_, e) =>
        {
            events.Add($"long:{e.SlotKey}");
            keysDown.Remove((int)Win32Constants.VkNumpad0);
        };

        service.RaiseHotkeyPressed(SlotKey.Numpad0);

        Assert.True(SpinWait.SpinUntil(() => events.Count == 2, AsyncEventTimeoutMilliseconds));
        Assert.Equal(["pressed:Numpad0", "long:Numpad0"], events);
    }

    [Fact]
    public void HomeHotkeyLongPressTrackingStartsBeforePressedHandlerReturns()
    {
        var keysDown = new HashSet<int>
        {
            Win32Constants.VkControl,
            (int)Win32Constants.VkNumpad0
        };
        var delayStarted = false;
        using var service = CreateTestGlobalHotkeyRegistrar(
            keysDown,
            (_, cancellationToken) =>
            {
                delayStarted = true;
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            });
        var trackingStartedBeforeHandlerReturned = false;

        service.HotkeyPressed += (_, _) =>
        {
            trackingStartedBeforeHandlerReturned = SpinWait.SpinUntil(
                () => delayStarted,
                AsyncEventTimeoutMilliseconds);
            keysDown.Remove((int)Win32Constants.VkNumpad0);
        };

        service.RaiseHotkeyPressed(SlotKey.Numpad0);

        Assert.True(trackingStartedBeforeHandlerReturned);
    }

    [Fact]
    public void HomeHotkeyLongPressSuppressesRetriggerUntilReleased()
    {
        var keysDown = new HashSet<int>
        {
            Win32Constants.VkControl,
            (int)Win32Constants.VkNumpad0
        };
        using var service = CreateTestGlobalHotkeyRegistrar(keysDown);
        var events = new List<string>();

        service.HotkeyPressed += (_, e) => events.Add($"pressed:{e.SlotKey}");
        service.HotkeyLongPressed += (_, e) =>
        {
            events.Add($"long:{e.SlotKey}");
            service.RaiseHotkeyPressed(SlotKey.Numpad0);
            keysDown.Remove((int)Win32Constants.VkNumpad0);
        };

        service.RaiseHotkeyPressed(SlotKey.Numpad0);
        Assert.True(SpinWait.SpinUntil(() => events.Count == 2, AsyncEventTimeoutMilliseconds));
        keysDown.Add((int)Win32Constants.VkNumpad0);
        service.RaiseHotkeyPressed(SlotKey.Numpad0);
        Assert.True(SpinWait.SpinUntil(() => events.Count == 4, AsyncEventTimeoutMilliseconds));

        Assert.Equal(
            ["pressed:Numpad0", "long:Numpad0", "pressed:Numpad0", "long:Numpad0"],
            events);
    }

    [Fact]
    public void OtherHotkeysDoNotRaiseLongPress()
    {
        var keysDown = new HashSet<int>
        {
            Win32Constants.VkControl,
            (int)Win32Constants.VkNumpad0 + 1
        };
        using var service = CreateTestGlobalHotkeyRegistrar(keysDown);
        var events = new List<string>();

        service.HotkeyPressed += (_, e) => events.Add($"pressed:{e.SlotKey}");
        service.HotkeyLongPressed += (_, e) => events.Add($"long:{e.SlotKey}");

        service.RaiseHotkeyPressed(SlotKey.Numpad1);

        Assert.Equal(["pressed:Numpad1"], events);
    }

    [Fact]
    public void HookFallbackRecoversAfterMissedKeyUpWhenControlReleased()
    {
        var keysDown = new HashSet<int> { Win32Constants.VkControl };
        using var service = CreateTestGlobalHotkeyRegistrar(keysDown);
        const uint numpad1Vk = (uint)Win32Constants.VkNumpad0 + 1;
        service.RegisterHookFallbackForTests(numpad1Vk, SlotKey.Numpad1);

        var pressed = new List<SlotKey>();
        service.HotkeyPressed += (_, e) => pressed.Add(e.SlotKey);

        Assert.True(service.HandleHookFallbackKeyEvent(Win32Constants.WmKeydown, numpad1Vk));
        // 키 반복은 차단
        Assert.True(service.HandleHookFallbackKeyEvent(Win32Constants.WmKeydown, numpad1Vk));
        Assert.Single(pressed);

        // Numpad1 키업이 누락된 채 Ctrl만 떼어도 눌림 상태가 복구되어야 함
        keysDown.Remove(Win32Constants.VkControl);
        service.HandleHookFallbackKeyEvent(Win32Constants.WmKeyup, Win32Constants.VkLControl);

        keysDown.Add(Win32Constants.VkControl);
        Assert.True(service.HandleHookFallbackKeyEvent(Win32Constants.WmKeydown, numpad1Vk));
        Assert.Equal([SlotKey.Numpad1, SlotKey.Numpad1], pressed);
    }

    [Fact]
    public void HookFallbackRecoversAfterSessionReset()
    {
        var keysDown = new HashSet<int> { Win32Constants.VkControl };
        using var service = CreateTestGlobalHotkeyRegistrar(keysDown);
        const uint numpad2Vk = (uint)Win32Constants.VkNumpad0 + 2;
        service.RegisterHookFallbackForTests(numpad2Vk, SlotKey.Numpad2);

        var pressed = new List<SlotKey>();
        service.HotkeyPressed += (_, e) => pressed.Add(e.SlotKey);

        Assert.True(service.HandleHookFallbackKeyEvent(Win32Constants.WmKeydown, numpad2Vk));
        Assert.Single(pressed);

        service.ResetTransientKeyState();

        Assert.True(service.HandleHookFallbackKeyEvent(Win32Constants.WmKeydown, numpad2Vk));
        Assert.Equal([SlotKey.Numpad2, SlotKey.Numpad2], pressed);
    }

    private static GlobalHotkeyRegistrar CreateTestGlobalHotkeyRegistrar(
        ISet<int> keysDown,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        return new GlobalHotkeyRegistrar(
            TimeSpan.FromMilliseconds(40),
            TimeSpan.FromMilliseconds(5),
            keysDown.Contains,
            delayAsync ?? CompleteDelay);
    }

    private static async Task CompleteDelay(TimeSpan delay, CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
    }
}
