using System.Runtime.InteropServices;

namespace Recorder;

/// <summary>
/// A second way for hotkeys to arrive, for games that block the first.
///
/// RegisterHotKey is how Windows delivers hotkeys, and a game can switch that off for every
/// other program while it has the focus - raw keyboard input registered with RIDEV_NOHOTKEYS,
/// typically to stop the Windows key dropping it to the desktop. Seen in a field log: the
/// record-monitor keys worked on the desktop and arrived not at all inside a game that was not
/// running as administrator. That is exactly the case where these keys matter most.
///
/// So the keyboard state is also read directly, every 15 ms, as OBS does. A combination seen
/// going down is handed to the UI thread a moment later, and acted on only if RegisterHotKey
/// did not deliver the same hotkey around that time - so a hotkey that works the normal way
/// never fires twice. Only combinations that RegisterHotKey accepted are watched: one that
/// another program owns stays that program's.
/// </summary>
internal sealed class HotkeyPoller : IDisposable
{
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);

    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
    private const int PollMs = 15;

    /// <summary>How long after the key goes down a normal delivery may still come in.</summary>
    public const int SettleMs = 150;

    private readonly Dictionary<int, (uint Mods, uint Vk)> _combos = new();
    private readonly Dictionary<int, bool> _wasDown = new();
    private readonly Lock _gate = new();
    private readonly Action<int, long> _onDown;
    private readonly Thread _thread;
    private volatile bool _stop;

    /// <param name="onDown">Called on the polling thread with the hotkey id and the
    /// Environment.TickCount64 at which its combination went down.</param>
    public HotkeyPoller(Action<int, long> onDown)
    {
        _onDown = onDown;
        _thread = new Thread(Run) { IsBackground = true, Name = "hotkey poller" };
        _thread.Start();
    }

    public void Set(int id, uint mods, uint vk)
    {
        lock (_gate) { _combos[id] = (mods, vk); _wasDown[id] = true; }   // true: no edge until released
    }

    public void Remove(int id)
    {
        lock (_gate) { _combos.Remove(id); _wasDown.Remove(id); }
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private void Run()
    {
        while (!_stop)
        {
            try
            {
                bool ctrl = Down(VK_CONTROL), shift = Down(VK_SHIFT), alt = Down(VK_MENU),
                     win = Down(VK_LWIN) || Down(VK_RWIN);
                List<int>? fired = null;
                lock (_gate)
                {
                    foreach (var (id, c) in _combos)
                    {
                        // Exactly the modifiers asked for, as RegisterHotKey matches them.
                        bool down = Down((int)c.Vk) &&
                                    ctrl == ((c.Mods & Win32.MOD_CONTROL) != 0) &&
                                    shift == ((c.Mods & Win32.MOD_SHIFT) != 0) &&
                                    alt == ((c.Mods & Win32.MOD_ALT) != 0) &&
                                    win == ((c.Mods & Win32.MOD_WIN) != 0);
                        if (down && !_wasDown[id]) (fired ??= []).Add(id);
                        _wasDown[id] = down;
                    }
                }
                if (fired != null)
                {
                    long now = Environment.TickCount64;
                    foreach (var id in fired) _onDown(id, now);
                }
            }
            catch { }
            Thread.Sleep(PollMs);
        }
    }

    public void Dispose()
    {
        _stop = true;
        try { _thread.Join(200); } catch { }
    }
}
