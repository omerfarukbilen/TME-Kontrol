namespace Tme.Core.Input;

/// <summary>
/// Tarayıcı KeyboardEvent.code → PS/2 Set 1 tarama kodu (0x100 biti = extended/E0).
/// UI-API.md §5 ("backend scan code'a çevirir").
/// </summary>
public static class ScanCodeMap
{
    private static readonly Dictionary<string, ushort> Map = new(StringComparer.Ordinal)
    {
        ["Escape"] = 0x01,
        ["Digit1"] = 0x02, ["Digit2"] = 0x03, ["Digit3"] = 0x04, ["Digit4"] = 0x05, ["Digit5"] = 0x06,
        ["Digit6"] = 0x07, ["Digit7"] = 0x08, ["Digit8"] = 0x09, ["Digit9"] = 0x0A, ["Digit0"] = 0x0B,
        ["Minus"] = 0x0C, ["Equal"] = 0x0D, ["Backspace"] = 0x0E, ["Tab"] = 0x0F,
        ["KeyQ"] = 0x10, ["KeyW"] = 0x11, ["KeyE"] = 0x12, ["KeyR"] = 0x13, ["KeyT"] = 0x14,
        ["KeyY"] = 0x15, ["KeyU"] = 0x16, ["KeyI"] = 0x17, ["KeyO"] = 0x18, ["KeyP"] = 0x19,
        ["BracketLeft"] = 0x1A, ["BracketRight"] = 0x1B, ["Enter"] = 0x1C, ["ControlLeft"] = 0x1D,
        ["KeyA"] = 0x1E, ["KeyS"] = 0x1F, ["KeyD"] = 0x20, ["KeyF"] = 0x21, ["KeyG"] = 0x22,
        ["KeyH"] = 0x23, ["KeyJ"] = 0x24, ["KeyK"] = 0x25, ["KeyL"] = 0x26,
        ["Semicolon"] = 0x27, ["Quote"] = 0x28, ["Backquote"] = 0x29, ["ShiftLeft"] = 0x2A, ["Backslash"] = 0x2B,
        ["KeyZ"] = 0x2C, ["KeyX"] = 0x2D, ["KeyC"] = 0x2E, ["KeyV"] = 0x2F, ["KeyB"] = 0x30,
        ["KeyN"] = 0x31, ["KeyM"] = 0x32, ["Comma"] = 0x33, ["Period"] = 0x34, ["Slash"] = 0x35,
        ["ShiftRight"] = 0x36, ["NumpadMultiply"] = 0x37, ["AltLeft"] = 0x38, ["Space"] = 0x39, ["CapsLock"] = 0x3A,
        ["F1"] = 0x3B, ["F2"] = 0x3C, ["F3"] = 0x3D, ["F4"] = 0x3E, ["F5"] = 0x3F, ["F6"] = 0x40,
        ["F7"] = 0x41, ["F8"] = 0x42, ["F9"] = 0x43, ["F10"] = 0x44, ["F11"] = 0x57, ["F12"] = 0x58,
        ["NumLock"] = 0x45, ["ScrollLock"] = 0x46,
        ["Numpad7"] = 0x47, ["Numpad8"] = 0x48, ["Numpad9"] = 0x49, ["NumpadSubtract"] = 0x4A,
        ["Numpad4"] = 0x4B, ["Numpad5"] = 0x4C, ["Numpad6"] = 0x4D, ["NumpadAdd"] = 0x4E,
        ["Numpad1"] = 0x4F, ["Numpad2"] = 0x50, ["Numpad3"] = 0x51, ["Numpad0"] = 0x52, ["NumpadDecimal"] = 0x53,
        ["IntlBackslash"] = 0x56,

        // Extended (E0) tuşları
        ["NumpadEnter"] = 0x11C, ["ControlRight"] = 0x11D, ["NumpadDivide"] = 0x135, ["AltRight"] = 0x138,
        ["Home"] = 0x147, ["ArrowUp"] = 0x148, ["PageUp"] = 0x149,
        ["ArrowLeft"] = 0x14B, ["ArrowRight"] = 0x14D, ["End"] = 0x14F, ["ArrowDown"] = 0x150,
        ["PageDown"] = 0x151, ["Insert"] = 0x152, ["Delete"] = 0x153,
        ["MetaLeft"] = 0x15B, ["MetaRight"] = 0x15C, ["ContextMenu"] = 0x15D,
    };

    public static bool TryGet(string code, out ushort scan) => Map.TryGetValue(code, out scan);
}
