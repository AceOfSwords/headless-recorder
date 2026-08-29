namespace Recorder;

/// <summary>
/// Virtual-key codes, replacing System.Windows.Forms.Keys.
///
/// The values are the Win32 VK_* constants, which is exactly what the WinForms enum was too -
/// so hotkey strings that worked before still parse to the same code, and a config written
/// against the old build keeps working.
///
/// Only the keys a person would plausibly bind are listed. An unknown name is rejected with a
/// message rather than guessed at.
/// </summary>
internal enum Keys
{
    None = 0,

    // Mouse buttons are real VK codes and will happily parse, but they can never arrive as a
    // WM_HOTKEY. They are listed so the parser can recognise and REFUSE them, which is better
    // than registering a hotkey that silently never fires.
    LButton = 0x01, RButton = 0x02, Cancel = 0x03, MButton = 0x04,
    XButton1 = 0x05, XButton2 = 0x06,

    Back = 0x08, Tab = 0x09, Clear = 0x0C, Enter = 0x0D,
    Pause = 0x13, CapsLock = 0x14, Escape = 0x1B, Space = 0x20,
    PageUp = 0x21, PageDown = 0x22, End = 0x23, Home = 0x24,
    Left = 0x25, Up = 0x26, Right = 0x27, Down = 0x28,
    PrintScreen = 0x2C, Insert = 0x2D, Delete = 0x2E,

    D0 = 0x30, D1 = 0x31, D2 = 0x32, D3 = 0x33, D4 = 0x34,
    D5 = 0x35, D6 = 0x36, D7 = 0x37, D8 = 0x38, D9 = 0x39,

    A = 0x41, B = 0x42, C = 0x43, D = 0x44, E = 0x45, F = 0x46, G = 0x47,
    H = 0x48, I = 0x49, J = 0x4A, K = 0x4B, L = 0x4C, M = 0x4D, N = 0x4E,
    O = 0x4F, P = 0x50, Q = 0x51, R = 0x52, S = 0x53, T = 0x54, U = 0x55,
    V = 0x56, W = 0x57, X = 0x58, Y = 0x59, Z = 0x5A,

    NumPad0 = 0x60, NumPad1 = 0x61, NumPad2 = 0x62, NumPad3 = 0x63, NumPad4 = 0x64,
    NumPad5 = 0x65, NumPad6 = 0x66, NumPad7 = 0x67, NumPad8 = 0x68, NumPad9 = 0x69,
    Multiply = 0x6A, Add = 0x6B, Subtract = 0x6D, Decimal = 0x6E, Divide = 0x6F,

    F1 = 0x70, F2 = 0x71, F3 = 0x72, F4 = 0x73, F5 = 0x74, F6 = 0x75,
    F7 = 0x76, F8 = 0x77, F9 = 0x78, F10 = 0x79, F11 = 0x7A, F12 = 0x7B,
    F13 = 0x7C, F14 = 0x7D, F15 = 0x7E, F16 = 0x7F, F17 = 0x80, F18 = 0x81,
    F19 = 0x82, F20 = 0x83, F21 = 0x84, F22 = 0x85, F23 = 0x86, F24 = 0x87,

    NumLock = 0x90, ScrollLock = 0x91,

    OemSemicolon = 0xBA, Oemplus = 0xBB, Oemcomma = 0xBC, OemMinus = 0xBD,
    OemPeriod = 0xBE, OemQuestion = 0xBF, Oemtilde = 0xC0,
    OemOpenBrackets = 0xDB, OemPipe = 0xDC, OemCloseBrackets = 0xDD, OemQuotes = 0xDE,
}
