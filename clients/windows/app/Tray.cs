using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Freefall.Desktop;

internal sealed class Tray : IDisposable
{
    private const int TalkId = 1, OpenId = 2;
    private const int HotkeyMessage = 0x0312, ControlKey = 0x11;
    private const uint Ctrl = 2, Alt = 1, NoRepeat = 0x4000, Space = 0x20;
    private readonly HwndSource _source;
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Drawing.Icon _image;
    private readonly Action _open, _stop;
    private readonly Func<bool> _canTalk;
    private readonly Func<CancellationToken, Task> _talk;
    private readonly PushToTalkGesture _hold = new();
    private readonly DispatcherTimer _releaseClock = new(DispatcherPriority.Input)
    {
        Interval = TimeSpan.FromMilliseconds(25)
    };
    private readonly Forms.ToolStripItem _stopItem;
    private bool _openReady;
    public bool TalkReady { get; private set; }

    public Tray(Window window, Action open, Func<bool> canTalk, Func<CancellationToken, Task> talk,
        Action stop, Action quit)
    {
        _open = open;
        _canTalk = canTalk;
        _talk = talk;
        _stop = stop;
        _source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)
            ?? throw new InvalidOperationException("Freefall needs a window handle.");
        _source.AddHook(Hotkey);
        _menu.Items.Add("Open Freefall", null, (_, _) => open());
        _stopItem = _menu.Items.Add("Stop", null, (_, _) => stop());
        _releaseClock.Tick += (_, _) =>
        {
            if (!_hold.StillHeld(ChordDown)) _releaseClock.Stop();
        };
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("Quit Freefall", null, (_, _) => quit());
        _image = MakeIcon((ImageSource)window.FindResource("DropIcon"));
        _icon = new Forms.NotifyIcon { Icon = _image, Text = "Freefall", ContextMenuStrip = _menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) open(); };
    }

    private static Drawing.Icon MakeIcon(ImageSource image)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawImage(image, new Rect(1, 1, 30, 30));
        var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        png.Save(stream); stream.Position = 0;
        using var icon = new Drawing.Bitmap(stream);
        var handle = icon.GetHicon();
        try { return (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    public void SetStatus(string label)
    {
        _icon.Text = "Freefall · " + label[..Math.Min(48, label.Length)];
        _stopItem.Text = label is "Opening mic" or "Listening" or "Finishing" ? "Cancel dictation" : "Stop";
    }

    public string Configure(Preferences p)
    {
        Unregister();
        TalkReady = p.VoiceShortcut && RegisterHotKey(_source.Handle, TalkId, Ctrl | NoRepeat, Space);
        _openReady = p.OpenShortcut && RegisterHotKey(_source.Handle, OpenId, Ctrl | Alt | NoRepeat, Space);
        return (p.VoiceShortcut && !TalkReady ? "Ctrl + Space is in use. Click the mic to talk. " : "")
            + (p.OpenShortcut && !_openReady ? "Open from the tray: Ctrl + Alt + Space is in use." : "");
    }

    private IntPtr Hotkey(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != HotkeyMessage) return IntPtr.Zero; // WM_HOTKEY
        if (wParam == TalkId && TalkReady) { handled = true; HoldTalk(); }
        if (wParam == OpenId && _openReady) { handled = true; _open(); }
        return IntPtr.Zero;
    }

    private async void HoldTalk()
    {
        if (!_hold.TryBegin(TalkReady && _canTalk(), ChordDown, out var released)) return;
        _releaseClock.Start();
        try { await _talk(released); }
        finally
        {
            _releaseClock.Stop();
            _hold.End();
        }
    }

    // RegisterHotKey reports presses, not releases. Sample just these two
    // keys while a hold is active. No keyboard hook or history.
    private static bool ChordDown() => GetAsyncKeyState(ControlKey) < 0 && GetAsyncKeyState((int)Space) < 0;

    private void Unregister()
    {
        _releaseClock.Stop();
        if (_hold.HasSession) _stop();
        if (!_source.IsDisposed)
        {
            if (TalkReady) UnregisterHotKey(_source.Handle, TalkId);
            if (_openReady) UnregisterHotKey(_source.Handle, OpenId);
        }
        _openReady = TalkReady = false;
    }

    public void Dispose()
    {
        Unregister();
        if (!_source.IsDisposed) _source.RemoveHook(Hotkey);
        _icon.Visible = false;
        _icon.Dispose();
        _image.Dispose();
        _menu.Dispose();
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
}
