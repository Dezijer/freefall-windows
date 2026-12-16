using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Freefall.Desktop;

internal partial class MainWindow : Window, IDisposable
{
    private Preferences _p;
    private readonly DesktopServices? _services;
    private readonly List<TaskEntry> _history = new();
    private readonly List<string> _lines = new();
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Stopwatch _time = new();
    private readonly StartupEscape _escape = new();
    private Tray? _tray;
    private Window? _modal;
    private CancellationTokenSource? _operation;
    private bool _quitting, _listening, _reloading, _failed, _unsaved;
    private string? _retryText;

    public MainWindow(Preferences p, bool preview = false)
    {
        _p = p;
        InitializeComponent();
        MaxHeight = Math.Min(SystemParameters.WorkArea.Height - 20, 720);
        _clock.Tick += (_, _) => Elapsed.Text = $"{(int)_time.Elapsed.TotalMinutes}:{_time.Elapsed.Seconds:00}";
        if (!preview)
        {
            _services = new DesktopServices();
            SourceInitialized += (_, _) =>
            {
                _tray = new Tray(this, Reveal, CanListen, ListenFromShortcut, Cancel, Exit);
                Reload();
            };
        }
        Reload();
    }

    internal void Reveal()
    {
        if (_modal != null) { _modal.Activate(); return; }
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        Activate();
        Draft.Focus();
    }

    private bool Dialog(Window view)
    {
        if (_modal != null || _operation != null) return false;
        _modal = view;
        try
        {
            view.Owner = this;
            view.MaxHeight = SystemParameters.WorkArea.Height;
            view.MaxWidth = SystemParameters.WorkArea.Width;
            return view.ShowDialog() == true;
        }
        finally { _modal = null; }
    }

    private void Reload()
    {
        _reloading = true;
        string? missing = _services == null ? null : ScopePicker.BackgroundError(_p);
        if (_p.Provider.Demo || missing != null) _p.Mode = "dry-run";
        Sharing.Text = $"{_p.Scope}  ·  {_p.Recipient}";
        Sharing.ToolTip = _p.Disclosure;
        Offer.Visibility = Visible(_p.Provider.Demo);
        Guide.IsEnabled = BackgroundMode.IsEnabled = !_p.Provider.Demo;
        ( _p.Mode == "guide" ? Guide : _p.Mode == "background" ? BackgroundMode : Dry ).IsChecked = true;
        ShowMode();
        if (!_p.KeepRecent) _history.Clear();
        Recent();
        UpdateBusy();
        var notes = _tray?.Configure(_p) ?? "";
        Shortcuts.Text = _tray?.TalkReady == true ? "Hold Ctrl + Space to talk. Release to put the text here."
            : "Click the mic to dictate one phrase.";
        if (missing != null) notes += " " + missing;
        if (_unsaved) notes += " Settings could not be saved.";
        Warning.Text = notes.Trim();
        Warning.Visibility = Visible(Warning.Text.Length > 0);
        _reloading = false;
    }

    private void ShowMode()
    {
        ModeNote.Text = _p.Mode switch
        {
            "guide" => "Explains what to do. You do the clicking.",
            "background" => "Keep the target visible. Drag this panel away from controls Freefall needs to click.",
            _ => "Shows what it would do. Nothing is clicked."
        };
    }

    private void ChangeMode(object sender, RoutedEventArgs e)
    {
        if (_reloading || _operation != null || _services == null) return;
        string choice = (string)((RadioButton)sender).Tag;
        if (ScopePicker.BackgroundError(_p with { Mode = choice }) is string missing)
        {
            _reloading = true;
            (_p.Mode == "guide" ? Guide : Dry).IsChecked = true;
            _reloading = false;
            Warning.Text = missing;
            Warning.Visibility = Visibility.Visible;
            return;
        }
        _p.Mode = choice;
        ShowMode();
        if (!LocalStore.Save(_p)) { _unsaved = true; Reload(); }
    }

    private void Settings(object sender, RoutedEventArgs e) => Edit(0);
    private void Models(object sender, RoutedEventArgs e) => Edit(2);
    private void Edit(int section)
    {
        var draft = _p with { };
        var settings = new SettingsWindow(draft, section);
        if (!Dialog(settings)) return;
        if (settings.Restart) draft = _p with { Stage = Page.Agent };
        if (draft.Stage != Page.Complete && !Dialog(new OnboardingWindow(draft)))
        {
            LocalStore.Save(_p); // cancel the setup draft as a transaction
            return;
        }
        _p = draft;
        _unsaved = !LocalStore.Save(_p);
        Reload();
    }

    private void History(object sender, RoutedEventArgs e)
    {
        var history = new HistoryWindow(_history);
        if (!Dialog(history) || history.ReplayText == null) return;
        Dry.IsChecked = true;
        Draft.Text = history.ReplayText;
        Submit();
    }

    private void Recent()
    {
        Recents.Children.Clear();
        Empty.Text = _p.KeepRecent ? "Nothing yet. Ask for something above." : "History is off in Settings > Privacy.";
        Empty.Visibility = Visible(_history.Count == 0);
        foreach (var item in _history.Take(3))
        {
            var row = new DockPanel { Height = 26, ToolTip = item.Detail };
            var duration = new TextBlock { Text = item.Duration, FontFamily = new("Consolas"), FontSize = 11,
                Foreground = Brush("Muted"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(duration, Dock.Right);
            row.Children.Add(duration);
            row.Children.Add(new TextBlock { Text = item.Outcome == "Done" ? "✓" : "×", Width = 20,
                Foreground = Brush(item.Outcome == "Done" ? "Accent" : "Error"), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = item.Title, TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            Recents.Children.Add(row);
        }
    }

    private static Visibility Visible(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
    private void DraftChanged(object sender, TextChangedEventArgs e)
    {
        if (Placeholder != null) Placeholder.Visibility = Visible(Draft.Text.Length == 0);
        Send.IsEnabled = _operation == null && !string.IsNullOrWhiteSpace(Draft.Text);
    }

    private void UpdateBusy()
    {
        bool busy = _operation != null;
        Draft.IsEnabled = ModePanel.IsEnabled = SettingsLink.IsEnabled = Gear.IsEnabled = Choose.IsEnabled =
            SeeAll.IsEnabled = HistoryLink.IsEnabled = !busy;
        Send.IsEnabled = !busy && !string.IsNullOrWhiteSpace(Draft.Text);
        Talk.IsEnabled = !busy || _listening;
        Now.Visibility = Visible(busy);
    }

    private Brush Brush(string name) => (Brush)FindResource(name);
    private void State(string label, string color)
    {
        Dot.Fill = Brush(color);
        Status.Text = label;
        _tray?.SetStatus(label);
    }

    private void Begin(string title, bool listening)
    {
        _escape.Reset();
        _operation = new CancellationTokenSource();
        _listening = listening;
        _retryText = null;
        _failed = false;
        CurrentTask.Text = title;
        Elapsed.Text = "0:00";
        _lines.Clear();
        Activity.Visibility = Visibility.Collapsed;
        _time.Restart();
        _clock.Start();
        UpdateBusy();
        State(listening ? "Opening mic" : "Connecting", "Hold");
    }

    private void End()
    {
        _time.Stop();
        _clock.Stop();
        _operation?.Dispose();
        _operation = null;
        _listening = false;
        UpdateBusy();
        if (_quitting) Application.Current.Shutdown();
        else if (IsVisible) Draft.Focus();
    }

    private void Result(string title, string text)
    {
        Heading.Text = title;
        Answer.Text = text;
        Answer.ScrollToEnd();
        Retry.Visibility = Visible(_retryText != null);
        Activity.Visibility = Visibility.Visible;
    }

    private void OnUpdate(RunUpdate update)
    {
        switch (update.Kind)
        {
            case "status":
                State(update.Text, update.Text is "Waiting for you" or "Paused" ? "Hold" : "Canopy");
                break;
            case "step":
            case "answer":
            case "error":
                if (update.Kind == "error") _failed = true;
                if (_lines.Count >= 150) _lines.RemoveAt(0);
                _lines.Add(update.Text);
                Result(_failed ? "What happened" : update.Kind == "answer" ? "Answer" : "Now",
                    string.Join(Environment.NewLine, _lines));
                break;
        }
    }

    private void Ask(object sender, RoutedEventArgs e) => Submit();
    private void SubmitKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true; Submit();
    }

    private async void Submit()
    {
        string text = Draft.Text.Trim();
        if (_services == null || _operation != null || _modal != null || text.Length == 0 || _quitting) return;
        var p = _p with { };
        bool confirmed = false;
        if (!p.Provider.Demo)
        {
            if (ScopePicker.PinForReview(p) is string missing)
            {
                Result("What happened", missing);
                return;
            }
            if (!Dialog(new TaskReview(p, text))) return;
            confirmed = true;
            // The command box may contain unrelated private history. Do not
            // start whole-screen capture unless Windows can exclude it.
            if (p.PrivateApp == null && !BuddyWindow.Exclude(new WindowInteropHelper(this).Handle))
            {
                Result("What happened", "Windows could not hide Freefall from screen capture. Use Private mode in Settings > Privacy.");
                return;
            }
        }
        RunRequest request;
        try { request = p.Request(text, LocalStore.Key(p.Provider), confirmed); }
        catch (Exception ex) when (ex is CryptographicException or System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            State("Not ready", "Error");
            Result("What happened", ex is InvalidOperationException ? ex.Message : "Could not open the saved key. Replace it in Settings > Models.");
            return;
        }

        Draft.Clear();
        Begin(text, false);
        var session = _operation!;
        var started = DateTime.Now;
        var progress = new Progress<RunUpdate>(update =>
        {
            if (_operation == session && !session.IsCancellationRequested) OnUpdate(update);
        });
        string outcome = "Done";
        try
        {
            await _services.RunAsync(request, progress, session.Token);
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (_failed) outcome = "Error";
            session.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { outcome = "Stopped"; }
        catch (Exception ex)
        {
            outcome = "Error";
            _lines.Add(ex is CryptographicException ? "Could not unlock your key." : ex.Message);
        }
        finally
        {
            _time.Stop();
            if (session.IsCancellationRequested) outcome = "Stopped";
            bool fail = outcome == "Error";
            _retryText = fail ? text : null;
            State(outcome, fail ? "Error" : outcome == "Done" ? "Landed" : "Hold");
            Result(fail ? "What happened" : "Answer", _lines.Count > 0 ? string.Join(Environment.NewLine, _lines) : outcome);
            if (_p.KeepRecent)
            {
                _history.Insert(0, new TaskEntry(text, p.Mode, started, _time.Elapsed, outcome, _lines.ToArray()));
                if (_history.Count > 50) _history.RemoveAt(50);
                Recent();
            }
            End();
        }
    }

    private bool CanListen() => _operation == null && _services != null && _modal == null && !_quitting;

    private async void Dictate(object sender, RoutedEventArgs e)
    {
        if (_listening) { Cancel(); return; }
        await ListenAsync(default);
    }

    private Task ListenFromShortcut(CancellationToken released)
    {
        if (!CanListen()) return Task.CompletedTask;
        Reveal();
        return ListenAsync(released);
    }

    private async Task ListenAsync(CancellationToken released)
    {
        var services = _services;
        if (services == null || !CanListen()) return;
        Begin("Opening microphone…", true);
        var session = _operation!;
        using var finishing = released.Register(() => Dispatcher.InvokeAsync(() =>
        {
            if (_operation != session || session.IsCancellationRequested) return;
            CurrentTask.Text = "Finishing dictation…";
            State("Finishing", "Hold");
        }));
        try
        {
            var text = await services.ListenAsync(session.Token, released, () => Dispatcher.InvokeAsync(() =>
            {
                if (_operation != session || session.IsCancellationRequested || released.IsCancellationRequested) return;
                CurrentTask.Text = released.CanBeCanceled ? "Release Ctrl + Space to finish" : "Listening to one phrase…";
                State("Listening", "Hold");
            }));
            session.Token.ThrowIfCancellationRequested();
            // Turn only the local transcript into an editable draft. No
            // provider, screen or input session starts on release.
            string draft = (Draft.Text + " " + text).Trim();
            if (draft.Length > Draft.MaxLength)
                throw new InvalidOperationException("Shorten your draft before dictating more.");
            Draft.Text = draft;
            Draft.CaretIndex = Draft.Text.Length;
            State("Ready to review", "Landed");
        }
        catch (OperationCanceledException) { State("Stopped", "Hold"); }
        catch (Exception ex) { State("Dictation stopped", "Error"); Result("What happened", ex.Message); }
        finally { End(); }
    }

    private void RetryTask(object sender, RoutedEventArgs e)
    {
        if (_retryText == null || _operation != null) return;
        Draft.Text = _retryText;
        Submit();
    }

    private void Stop(object sender, RoutedEventArgs e) => Cancel();
    private void Cancel()
    {
        _operation?.Cancel();
        _services?.Stop();
    }
    private void Copy(object sender, RoutedEventArgs e) => App.Copy(Answer.Text, this);
    private void Clear(object sender, RoutedEventArgs e)
    {
        Activity.Visibility = Visibility.Collapsed;
        Answer.Clear(); _retryText = null;
    }

    private void Drag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Keys(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (_listening) Cancel();
        else if (_operation == null) { Cancel(); Hide(); }
        else if (_escape.Press(Environment.TickCount64, e.IsRepeat)) Cancel();
        e.Handled = true;
    }

    private void Dismiss(object sender, RoutedEventArgs e) { if (_listening) Cancel(); Hide(); }
    private void ClosingWindow(object? sender, CancelEventArgs e)
    {
        if (_quitting) return;
        e.Cancel = true;
        if (_listening) Cancel();
        Hide();
    }

    private void Quit(object sender, RoutedEventArgs e) => Exit();
    private void Exit()
    {
        _quitting = true;
        if (_operation == null) Application.Current.Shutdown();
        else Cancel(); // wait for the service to release input and stop its brain
    }

    public void Dispose()
    {
        _clock.Stop();
        _tray?.Dispose();
        _services?.Dispose();
        _operation?.Dispose();
    }
}
