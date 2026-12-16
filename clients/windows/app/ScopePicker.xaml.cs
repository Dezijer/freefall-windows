using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace Freefall.Desktop;

internal partial class ScopePicker : UserControl
{
    private Preferences? _p;
    private bool _preview;
    public event Action? Changed;
    public ScopePicker()
    {
        InitializeComponent();
        Target.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler(Edit));
    }

    public void Configure(Preferences p, bool preview)
    {
        _preview = preview;
        _p = null;
        Target.Text = p.PrivateApp ?? "";
        Private.IsChecked = p.PrivateApp != null;
        Whole.IsChecked = p.PrivateApp == null;
        _p = p;
        Refresh();
    }

    private void Change(object sender, RoutedEventArgs e) => Refresh();
    private void Edit(object sender, TextChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (_p == null) return;
        _p.PrivateApp = Private.IsChecked == true ? Target.Text.Trim() : null;
        Controls.Visibility = _p.Provider.Demo ? Visibility.Collapsed : Visibility.Visible;
        TargetRow.Visibility = _p.PrivateApp != null ? Visibility.Visible : Visibility.Collapsed;
        Disclosure.Text = _p.Disclosure;
        Changed?.Invoke();
    }

    // Enumerate only on explicit demand, never during a preview. The Rust
    // backend still validates the executable, PID and creation time itself.
    public void Commit() => Refresh();

    private void RefreshApps(object? sender, EventArgs e)
    {
        if (_preview) return;
        string current = Target.Text;
        Target.ItemsSource = VisibleApps();
        Target.Text = current;
        Refresh();
    }

    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);

    // Called on Submit's task-local copy, before displaying TaskReview.
    // No key, prompt, image, title, hook or brain is needed to resolve it.
    internal static string? PinForReview(Preferences p)
    {
        p.Review = null;
        if (p.Provider.Demo) return null;
        if (p.ValidationError is string error) return error;
        p.Review = DesktopSession.ResolveScope(AppContext.BaseDirectory, p.PrivateApp);
        if (p.Review != null) return null;
        return p.PrivateApp == null
            ? "Could not verify the primary display. Try Private mode or check your installation."
            : $"Could not verify {p.PrivateApp}. Open or restore it and try again.";
    }

    // Friendly preflight only. PID binding, capture ownership and visibility
    // checks still happen independently in the Windows backend at run time.
    internal static string? BackgroundError(Preferences p)
    {
        if (p.Provider.Demo || p.Mode != "background") return null;
        if (p.ValidationError is string invalid) return invalid;
        string name = p.PrivateApp!;
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return VisibleApps().Contains(name) ? null
            : $"Open or restore {name} first. Background needs a visible app.";
    }

    private static SortedSet<string> VisibleApps()
    {
        var choices = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        { return choices; }
        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    if (process.Id != Environment.ProcessId && process.MainWindowHandle != IntPtr.Zero
                        && !IsIconic(process.MainWindowHandle)
                        && !process.ProcessName.Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase))
                        choices.Add(process.ProcessName);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        return choices;
    }
}
