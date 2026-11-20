// 역할: 팔레트 창의 표시·숨김과 지연 Z-Order 복귀 과정에서 숨겨진 창이 Win32 레벨에서 다시 드러나지 않는지 검증하는 테스트 모음입니다.
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using DeckDeckDeck.App.Infrastructure.Platform;
using DeckDeckDeck.App.Models;
using DeckDeckDeck.App.Native;

namespace DeckDeckDeck.App.Tests;

[Collection(WpfViewRenderingCollection.Name)]
public sealed class PaletteWindowVisibilityTests
{
    [Fact]
    public void ReturnToNormalZOrderDoesNotRevealHiddenWindow()
    {
        RunOnWpfThread(() =>
        {
            var window = new Window
            {
                Width = 200,
                Height = 200,
                Left = -2000,
                Top = -2000,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual
            };

            try
            {
                window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                Assert.True(User32.IsWindowVisible(handle));
                using var controller = new PaletteWindowController();
                controller.Attach(handle);

                controller.BringToFrontWithoutActivation();
                window.Hide();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));

                controller.ReturnToNormalZOrderWithoutActivation();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void SendToBottomDoesNotRevealHiddenWindow()
    {
        RunOnWpfThread(() =>
        {
            var window = new Window
            {
                Width = 200,
                Height = 200,
                Left = -2000,
                Top = -2000,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual
            };

            try
            {
                window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                Assert.True(User32.IsWindowVisible(handle));
                using var controller = new PaletteWindowController();
                controller.Attach(handle);

                window.Hide();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));

                controller.SendToBottomWithoutActivation();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void BringToFrontDoesNotRevealHiddenWindow()
    {
        RunOnWpfThread(() =>
        {
            var window = new Window
            {
                Width = 200,
                Height = 200,
                Left = -2000,
                Top = -2000,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual
            };

            try
            {
                window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                Assert.True(User32.IsWindowVisible(handle));
                using var controller = new PaletteWindowController();
                controller.Attach(handle);

                window.Hide();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));

                controller.BringToFrontWithoutActivation();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void HidingBeforeIdleZOrderResetDoesNotLeaveGhostWindowVisible()
    {
        RunOnWpfThread(() =>
        {
            var window = new MainWindow
            {
                ShowInTaskbar = false,
                Left = -2000,
                Top = -2000
            };

            try
            {
                window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                Assert.True(User32.IsWindowVisible(handle));

                // Simulate hotkey palette open -> immediate HideAfterPaste before ApplicationIdle runs.
                window.ShowPastePalette();
                window.HideAfterPaste();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));

                FlushDispatcherToIdle();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));
            }
            finally
            {
                window.AllowCloseForExit();
                window.Close();
            }
        });
    }

    [Fact]
    public void ClosingToTrayBeforeIdleZOrderResetDoesNotLeaveGhostWindowVisible()
    {
        RunOnWpfThread(() =>
        {
            var window = new MainWindow
            {
                ShowInTaskbar = false,
                Left = -2000,
                Top = -2000
            };

            try
            {
                window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                Assert.True(User32.IsWindowVisible(handle));

                window.ShowPastePalette();
                window.Close();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));

                FlushDispatcherToIdle();

                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));
            }
            finally
            {
                window.AllowCloseForExit();
                window.Close();
            }
        });
    }

    [Fact]
    public void MinimizedHiddenWindowReopensCleanlyViaShowPastePalette()
    {
        RunOnWpfThread(() =>
        {
            var window = new MainWindow
            {
                ShowInTaskbar = false,
                Left = -2000,
                Top = -2000
            };

            try
            {
                window.Show();
                var handle = new WindowInteropHelper(window).Handle;
                Assert.True(User32.IsWindowVisible(handle));

                window.WindowState = WindowState.Minimized;
                Assert.False(window.IsVisible);
                Assert.False(User32.IsWindowVisible(handle));

                window.ShowPastePalette();

                Assert.True(window.IsVisible);
                Assert.True(User32.IsWindowVisible(handle));
                Assert.Equal(WindowState.Normal, window.WindowState);

                FlushDispatcherToIdle();

                Assert.True(window.IsVisible);
                Assert.True(User32.IsWindowVisible(handle));
            }
            finally
            {
                window.AllowCloseForExit();
                window.Close();
            }
        });
    }

    private static void FlushDispatcherToIdle()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    private static void RunOnWpfThread(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                EnsureApplicationResources();
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(exception);
    }

    private static void EnsureApplicationResources()
    {
        var application = Application.Current ?? new Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown
        };
        var themeSource = new Uri(
            "/DeckDeckDeck.App;component/Resources/Theme.xaml",
            UriKind.Relative);

        if (application.Resources.MergedDictionaries.Any(dictionary => dictionary.Source == themeSource))
        {
            return;
        }

        application.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = themeSource
        });
    }
}
