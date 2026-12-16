using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Freefall.Desktop;

public partial class App : Application
{
    private EventWaitHandle? _open;
    private RegisteredWaitHandle? _wake;
    private MainWindow? _shell;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Skin.Apply();
        if (e.Args is ["--smoke-test"] or ["--render-ui", _])
        {
            try { Preview(e.Args.Length == 2 ? e.Args[1] : null); Shutdown(0); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
            return;
        }
        if (e.Args.Length != 0) { Shutdown(2); return; }

        // Launching again brings the existing popover forward, never creates
        // a second controller or changes its capture/consent state.
        _open = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Freefall.Desktop.Open", out bool first);
        if (!first) { _open.Set(); Shutdown(0); return; }
        _wake = ThreadPool.RegisterWaitForSingleObject(_open, (_, _) => Dispatcher.InvokeAsync(() =>
        {
            if (_shell != null) _shell.Reveal();
            else MainWindow?.Activate();
        }), null, Timeout.Infinite, false);

        var p = LocalStore.Read();
        if (p.Stage != Page.Complete)
        {
            if (new OnboardingWindow(p).ShowDialog() != true) { Shutdown(0); return; }
            if (!LocalStore.Save(p))
                MessageBox.Show("Settings could not be saved. Freefall will repeat setup next time.", "Freefall");
        }
        _shell = new MainWindow(p);
        MainWindow = _shell;
        _shell.Reveal();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wake?.Unregister(null);
        _open?.Dispose();
        _shell?.Dispose();
        base.OnExit(e);
    }

    internal static void Copy(string text, Window owner)
    {
        try { Clipboard.SetText(text); }
        catch (ExternalException) { MessageBox.Show(owner, "The clipboard is busy. Try again.", "Freefall"); }
    }

    // Comparable to --render-onboarding in the Mac client. No windows are
    // shown. No tray, saved settings, key, mic, screen or service is opened.
    private static void Preview(string? folder)
    {
        if (folder != null) Directory.CreateDirectory(folder);
        void Render(Window window, string name, int width, int height)
        {
            var view = (FrameworkElement)window.Content;
            var size = new Size(width, height);
            view.Measure(size);
            view.Arrange(new Rect(size));
            view.UpdateLayout();
            // Rendering Content alone omits the Window chrome and its theme
            // surface. Keep chrome out but include the real opaque backdrop so
            // light text survives both dark and light preview applications.
            var content = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            content.Render(view);
            var frame = new DrawingVisual();
            using (var dc = frame.RenderOpen())
            {
                dc.DrawRectangle(window.Background ?? SystemColors.WindowBrush, null, new Rect(size));
                dc.DrawImage(content, new Rect(size));
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(frame);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            int changed = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] != 255)
                    throw new InvalidOperationException($"Missing window background: {name}");
                if (pixels[i] != pixels[0] || pixels[i + 1] != pixels[1] || pixels[i + 2] != pixels[2])
                    changed++;
            }
            if (changed < 256) throw new InvalidOperationException($"Empty window: {name}");
            if (folder == null) return;
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, name + ".png"));
            png.Save(file);
        }

        var p = new Preferences();
        var setup = new OnboardingWindow(p, preview: true);
        foreach (var page in new[] { Page.Agent, Page.Share, Page.Permissions, Page.Voice, Page.Practice })
        {
            setup.Preview(page);
            Render(setup, "onboarding-" + page, 720, 700);
        }
        // Exercise the real Share button, not just Preferences.Advance.
        // Reviewing Whole screen must preserve Guide, but can never enable
        // Background on an unspecified target.
        foreach (string mode in new[] { "guide", "background" })
        {
            var review = new Preferences
            {
                Vendor = "ollama", Model = "qwen2.5vl:7b", Mode = mode, Stage = Page.Share, PrivateApp = null
            };
            var window = new OnboardingWindow(review, preview: true);
            window.Next.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if (review.Stage != Page.Permissions || review.Mode != (mode == "guide" ? "guide" : "dry-run"))
                throw new InvalidOperationException("Unexpected mode after reviewing sharing.");
        }
        var normal = new Preferences { Vendor = "ollama", Model = "qwen2.5vl:7b", PrivateApp = "notepad" };
        while (normal.Stage != Page.Complete)
            if (!normal.Advance(accept: true)) throw new InvalidOperationException("Onboarding gate failed.");
        using var popover = new MainWindow(normal, preview: true);
        Render(popover, "command", 360, 380);
        var settings = new SettingsWindow(normal, preview: true);
        for (int n = 0; n < 7; n++) { settings.Preview(n); Render(settings, "settings-" + n, 700, 520); }
        Render(new TaskReview(normal, "Search the directory for Jev"), "review", 480, 390);
        var example = new TaskEntry("Search for Jev", "dry-run", DateTime.Today, TimeSpan.FromSeconds(8),
            "Done", ["Clicked the practice search field", "Typed Jev", "Results for Jev: Jev Lindqvist"]);
        Render(new HistoryWindow([example]), "history", 780, 520);
    }
}
