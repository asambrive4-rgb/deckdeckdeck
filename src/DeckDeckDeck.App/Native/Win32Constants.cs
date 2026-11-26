// 역할: 윈도우 운영체제 시스템 API 호출 시 사용되는 상수 및 메시지 코드들을 정의합니다.
namespace DeckDeckDeck.App.Native;

public static class Win32Constants
{
    public static readonly IntPtr HwndTopmost = new(-1);

    public static readonly IntPtr HwndNotopmost = new(-2);

    public static readonly IntPtr HwndBottom = new(1);

    public static readonly IntPtr HwndBroadcast = new(0xFFFF);

    public const uint WmSyscommand = 0x0112;

    public static readonly IntPtr ScMonitorpower = new(0xF170);

    public static readonly IntPtr MonitorPowerOff = new(2);

    public const int WmHotkey = 0x0312;

    public const int WmKeydown = 0x0100;

    public const int WmKeyup = 0x0101;

    public const int WmSyskeydown = 0x0104;

    public const int WmSyskeyup = 0x0105;

    public const int WhKeyboardLl = 13;

    public const uint LlkHfInjected = 0x10;

    public const int GwlExstyle = -20;

    public const int WsExToolwindow = 0x00000080;

    public const int WsExNoactivate = 0x08000000;

    public const uint MonitorDefaultToNearest = 2;

    public const int SwShownoactivate = 4;

    public const uint RdwInvalidate = 0x0001;

    public const uint RdwErase = 0x0004;

    public const uint RdwAllchildren = 0x0080;

    public const uint RdwUpdatenow = 0x0100;

    public const int SwShow = 5;

    public const int SwRestore = 9;

    public const uint SwpNosize = 0x0001;

    public const uint SwpNomove = 0x0002;

    public const uint SwpNoactivate = 0x0010;

    public const uint SwpShowwindow = 0x0040;

    public const uint InputKeyboard = 1;

    public const uint ModControl = 0x0002;

    public const uint ModNoRepeat = 0x4000;

    public const uint KeyeventfExtendedkey = 0x0001;

    public const uint KeyeventfKeyup = 0x0002;

    public const ushort VkControl = 0x11;

    public const ushort VkLControl = 0xA2;

    public const ushort VkRControl = 0xA3;

    public const ushort VkShift = 0x10;

    public const ushort VkLShift = 0xA0;

    public const ushort VkRShift = 0xA1;

    public const ushort VkMenu = 0x12;

    public const ushort VkLMenu = 0xA4;

    public const ushort VkRMenu = 0xA5;

    public const ushort VkLWin = 0x5B;

    public const ushort VkRWin = 0x5C;

    public const ushort VkV = 0x56;

    public const uint VkLeft = 0x25;

    public const uint VkUp = 0x26;

    public const uint VkRight = 0x27;

    public const uint VkDown = 0x28;

    public const ushort VkVolumeMute = 0xAD;

    public const ushort VkVolumeDown = 0xAE;

    public const ushort VkVolumeUp = 0xAF;

    public const ushort VkMediaNextTrack = 0xB0;

    public const ushort VkMediaPreviousTrack = 0xB1;

    public const ushort VkMediaStop = 0xB2;

    public const ushort VkMediaPlayPause = 0xB3;

    public const uint VkNumpad0 = 0x60;

    public const uint VkMultiply = 0x6A;

    public const uint VkAdd = 0x6B;

    public const uint VkSubtract = 0x6D;

    public const uint VkDecimal = 0x6E;

    public const uint VkDivide = 0x6F;
}
