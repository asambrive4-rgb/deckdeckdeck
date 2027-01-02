// 역할: 하드웨어 스캔코드와 충돌 수식키 해제를 포함해 윈도우 SendInput API로 안정적인 붙여넣기 키 입력을 전달합니다.
using System.Runtime.InteropServices;
using DeckDeckDeck.App.Native;

namespace DeckDeckDeck.App.Infrastructure.Platform;

public sealed class Win32KeyboardInputAdapter : IWin32KeyboardInputAdapter
{
    public bool SendCtrlV() => SendPasteShortcut(includeShift: false);

    public bool SendCtrlShiftV() => SendPasteShortcut(includeShift: true);

    private static bool SendPasteShortcut(bool includeShift)
    {
        var inputs = new List<User32.Input>(10);

        // 핫키 실행 직후 Alt/Win 키가 아직 눌려 있으면 Ctrl+Alt+V 등으로 변질되지 않게 먼저 해제한다.
        AppendReleaseIfPressed(inputs, Win32Constants.VkLMenu);
        AppendReleaseIfPressed(inputs, Win32Constants.VkRMenu);
        AppendReleaseIfPressed(inputs, Win32Constants.VkLWin);
        AppendReleaseIfPressed(inputs, Win32Constants.VkRWin);

        inputs.Add(CreateKeyInput(Win32Constants.VkControl, keyUp: false));
        if (includeShift)
        {
            inputs.Add(CreateKeyInput(Win32Constants.VkShift, keyUp: false));
        }

        inputs.Add(CreateKeyInput(Win32Constants.VkV, keyUp: false));
        inputs.Add(CreateKeyInput(Win32Constants.VkV, keyUp: true));

        if (includeShift)
        {
            inputs.Add(CreateKeyInput(Win32Constants.VkShift, keyUp: true));
        }

        inputs.Add(CreateKeyInput(Win32Constants.VkControl, keyUp: true));

        var array = inputs.ToArray();
        var sent = User32.SendInput((uint)array.Length, array, Marshal.SizeOf<User32.Input>());
        return sent == array.Length;
    }

    private static void AppendReleaseIfPressed(List<User32.Input> inputs, ushort virtualKey)
    {
        if ((User32.GetAsyncKeyState(virtualKey) & 0x8000) != 0)
        {
            inputs.Add(CreateKeyInput(virtualKey, keyUp: true));
        }
    }

    internal static User32.Input CreateKeyInput(ushort virtualKey, bool keyUp)
    {
        var scanCode = (ushort)(User32.MapVirtualKey(virtualKey, 0) & 0xFF);
        var flags = keyUp ? Win32Constants.KeyeventfKeyup : 0u;
        if (IsExtendedKey(virtualKey))
        {
            // 오른쪽 Alt·좌/우 Win은 확장 키 플래그가 빠져 있으면 대상 앱에서 키 고착이 발생할 수 있다.
            flags |= Win32Constants.KeyeventfExtendedkey;
        }

        return new User32.Input
        {
            Type = Win32Constants.InputKeyboard,
            Data = new User32.InputUnion
            {
                Keyboard = new User32.KeyboardInput
                {
                    VirtualKey = virtualKey,
                    ScanCode = scanCode,
                    Flags = flags
                }
            }
        };
    }

    private static bool IsExtendedKey(ushort virtualKey) =>
        virtualKey is Win32Constants.VkRMenu
            or Win32Constants.VkLWin
            or Win32Constants.VkRWin;
}
