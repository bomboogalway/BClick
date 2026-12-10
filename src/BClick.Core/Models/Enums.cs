namespace BClick.Core.Models;

public enum AppMode
{
    Host = 0,
    Client = 1
}

public enum ScreenEdge
{
    None = 0,
    Left = 1,
    Right = 2,
    Top = 3,
    Bottom = 4
}

public enum MouseButtonKind : byte
{
    Left = 1,
    Right = 2,
    Middle = 3,
    XButton1 = 4,
    XButton2 = 5
}

public enum SystemCommandKind : byte
{
    LockWorkStation = 1,
    StartScreenSaver = 2
}

[Flags]
public enum KeyModifiers : uint
{
    None = 0,
    Alt = 1,
    Control = 2,
    Shift = 4,
    Win = 8
}
