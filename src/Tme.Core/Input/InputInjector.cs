using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Tme.Core.Protocol;
using Tme.Core.Screen;
using static Tme.Core.Input.InputNative;

namespace Tme.Core.Input;

/// <summary>
/// Host tarafında girdi mesajlarını SendInput ile uygular. Fare konumları seçili monitöre göre
/// 0–65535 normalizedir ve sanal masaüstü mutlak koordinatına çevrilir. docs/PROTOKOL.md §6.
/// </summary>
public sealed class InputInjector
{
    private MonitorInfo _monitor;
    private readonly HashSet<ushort> _pressedKeys = new();
    private readonly HashSet<byte> _pressedButtons = new();
    private readonly object _lock = new();

    public InputInjector(MonitorInfo monitor) => _monitor = monitor;
    public void SetMonitor(MonitorInfo monitor) => _monitor = monitor;

    /// <summary>Tek bir girdi mesajını (type baytı olmadan, sadece payload) uygular.</summary>
    public void Apply(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty) return;
        var kind = (InputKind)payload[0];
        var body = payload[1..];
        switch (kind)
        {
            case InputKind.MouseMove:
                MouseMove(BinaryPrimitives.ReadUInt16LittleEndian(body), BinaryPrimitives.ReadUInt16LittleEndian(body[2..]));
                break;
            case InputKind.MouseButton:
                MouseButton(body[0], body[1] != 0);
                break;
            case InputKind.Wheel:
                Wheel(BinaryPrimitives.ReadInt16LittleEndian(body), BinaryPrimitives.ReadInt16LittleEndian(body[2..]));
                break;
            case InputKind.Key:
                Key(BinaryPrimitives.ReadUInt16LittleEndian(body), body[2] != 0);
                break;
            case InputKind.Text:
                TypeText(Encoding.UTF8.GetString(body));
                break;
            case InputKind.ReleaseAll:
                ReleaseAll();
                break;
            case InputKind.SecureAttention:
                // Ctrl+Alt+Del yalnızca bir hizmet/SAS üzerinden güvenli masaüstüne gönderilebilir;
                // kullanıcı oturumundan mümkün değil. Güvenli alternatif: Ctrl+Shift+Esc (Görev Yöneticisi).
                SendCtrlShiftEsc();
                break;
        }
    }

    private void MouseMove(ushort nx, ushort ny)
    {
        // Monitör-göreli normalize → sanal masaüstü mutlak (0–65535)
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        double screenX = _monitor.X + nx / 65535.0 * _monitor.W;
        double screenY = _monitor.Y + ny / 65535.0 * _monitor.H;
        int absX = (int)Math.Round((screenX - vx) / vw * 65535.0);
        int absY = (int)Math.Round((screenY - vy) / vh * 65535.0);

        SendMouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
            Math.Clamp(absX, 0, 65535), Math.Clamp(absY, 0, 65535), 0);
    }

    private void MouseButton(byte button, bool down)
    {
        uint flags = button switch
        {
            0 => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
            1 => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            2 => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            3 or 4 => down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP,
            _ => 0,
        };
        if (flags == 0) return;
        uint data = button == 3 ? XBUTTON1 : button == 4 ? XBUTTON2 : 0;
        lock (_lock) { if (down) _pressedButtons.Add(button); else _pressedButtons.Remove(button); }
        SendMouse(flags, 0, 0, data);
    }

    private void Wheel(short dx, short dy)
    {
        if (dy != 0) SendMouse(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)dy));
        if (dx != 0) SendMouse(MOUSEEVENTF_HWHEEL, 0, 0, unchecked((uint)dx));
    }

    private void Key(ushort scan, bool down)
    {
        bool extended = (scan & 0x100) != 0;
        ushort code = (ushort)(scan & 0xFF);
        uint flags = KEYEVENTF_SCANCODE | (down ? 0 : KEYEVENTF_KEYUP) | (extended ? KEYEVENTF_EXTENDEDKEY : 0);
        lock (_lock) { if (down) _pressedKeys.Add(scan); else _pressedKeys.Remove(scan); }
        SendKey(0, code, flags);
    }

    private void TypeText(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (var ch in text)
        {
            foreach (var unit in SurrogateUnits(ch))
            {
                inputs.Add(KeyInput(0, unit, KEYEVENTF_UNICODE));
                inputs.Add(KeyInput(0, unit, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
            }
        }
        if (inputs.Count > 0) SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private static IEnumerable<ushort> SurrogateUnits(char ch) { yield return ch; }

    public void ReleaseAll()
    {
        ushort[] keys;
        byte[] buttons;
        lock (_lock) { keys = _pressedKeys.ToArray(); buttons = _pressedButtons.ToArray(); _pressedKeys.Clear(); _pressedButtons.Clear(); }
        foreach (var k in keys)
        {
            bool ext = (k & 0x100) != 0;
            SendKey(0, (ushort)(k & 0xFF), KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP | (ext ? KEYEVENTF_EXTENDEDKEY : 0));
        }
        foreach (var b in buttons) MouseButton(b, false);
    }

    private void SendCtrlShiftEsc()
    {
        const ushort ctrl = 0x1D, shift = 0x2A, esc = 0x01;
        var inputs = new[]
        {
            KeyInput(0, ctrl, KEYEVENTF_SCANCODE), KeyInput(0, shift, KEYEVENTF_SCANCODE), KeyInput(0, esc, KEYEVENTF_SCANCODE),
            KeyInput(0, esc, KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP), KeyInput(0, shift, KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP), KeyInput(0, ctrl, KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP),
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    // ---- SendInput sarmalayıcıları ----
    private static void SendMouse(uint flags, int x, int y, uint data)
    {
        var inp = new INPUT { type = INPUT_MOUSE, u = { mi = new MOUSEINPUT { dx = x, dy = y, mouseData = data, dwFlags = flags } } };
        SendInput(1, [inp], Marshal.SizeOf<INPUT>());
    }

    private static void SendKey(ushort vk, ushort scan, uint flags)
        => SendInput(1, [KeyInput(vk, scan, flags)], Marshal.SizeOf<INPUT>());

    private static INPUT KeyInput(ushort vk, ushort scan, uint flags)
        => new() { type = INPUT_KEYBOARD, u = { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } } };
}
