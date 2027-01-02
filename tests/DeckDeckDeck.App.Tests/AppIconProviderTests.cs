// 역할: System.Drawing 없이 앱 윈도우 아이콘과 Win32 트레이 HICON 핸들이 정상 제공되는지 검증하는 단위 테스트입니다.
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Native;
using static DeckDeckDeck.App.Tests.TestAppFactory;

namespace DeckDeckDeck.App.Tests;

public sealed class AppIconProviderTests
{
    [Fact]
    public void WindowIconIsLoadedOnceAndReused()
    {
        RunInSta(() =>
        {
            var provider = new AppIconProvider();

            var first = provider.GetWindowIcon();
            var second = provider.GetWindowIcon();

            Assert.NotNull(first);
            Assert.Same(first, second);
            return true;
        });
    }

    [Fact]
    public void TrayIconHandleCanBeCreatedFromSharedProvider()
    {
        RunInSta(() =>
        {
            var provider = new AppIconProvider();

            var first = provider.CreateTrayIconHandle(out var ownsFirst);
            var second = provider.CreateTrayIconHandle(out var ownsSecond);
            try
            {
                Assert.NotEqual(IntPtr.Zero, first);
                Assert.NotEqual(IntPtr.Zero, second);
                Assert.True(ownsFirst);
                Assert.True(ownsSecond);
                Assert.NotEqual(first, second);
            }
            finally
            {
                if (ownsFirst && first != IntPtr.Zero)
                {
                    User32.DestroyIcon(first);
                }

                if (ownsSecond && second != IntPtr.Zero)
                {
                    User32.DestroyIcon(second);
                }
            }

            return true;
        });
    }
}
