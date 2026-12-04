using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Input;

namespace SoundShelf;

internal sealed class Hotkeys : IDisposable
{
    private const int HotkeyMessage = 0x0312;
    private const uint NoRepeat = 0x4000;
    private readonly HwndSource source;
    private readonly Dictionary<int, Action> handlers = [];
    private int nextId = 1;

    public Hotkeys(HwndSource source)
    {
        this.source = source;
        source.AddHook(OnMessage);
    }

    public int? Register(Shortcut shortcut, Action action)
    {
        int id = nextId++;
        if (!RegisterHotKey(source.Handle, id, (uint)shortcut.Modifiers | NoRepeat,
                (uint)KeyInterop.VirtualKeyFromKey(shortcut.Key)))
            return null;
        handlers.Add(id, action);
        return id;
    }

    public void Remove(int id)
    {
        if (handlers.Remove(id))
            UnregisterHotKey(source.Handle, id);
    }

    public void Dispose()
    {
        foreach (int id in handlers.Keys.ToArray())
            Remove(id);
        source.RemoveHook(OnMessage);
    }

    private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == HotkeyMessage && handlers.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            action();
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
