using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Freefall.Desktop;

internal partial class OnboardingWindow : Window
{
    private readonly Preferences _p;
    private readonly bool _preview;
    private readonly DispatcherTimer _timer = new();
    private int _phase;
    private static readonly string[] Captions = ["Watch it search a practice app.",
        "You said: search the directory for Jev.", "Clicking the search field", "Typing Jev",
        "Pressing Search", "Done. Your pointer never moved."];

    public OnboardingWindow(Preferences p, bool preview = false)
    {
        _p = p;
        _preview = preview;
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        Agents.Configure(p, preview);
        Scope.Changed += UpdateSharing;
        TalkKey.IsChecked = p.VoiceShortcut;
        OpenKey.IsChecked = p.OpenShortcut;
        Speak.IsChecked = p.SpeakAnswers;
        Recent.IsChecked = p.KeepRecent;
        foreach (var (symbol, title) in new[] { ("\uE7C9", "Act"), ("\uE7F4", "See"), ("\uE720", "Hear") })
        {
            var tile = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            tile.Children.Add(new Border { Width = 78, Height = 78, Background = Brushes.White, CornerRadius = new(20),
                Child = new TextBlock { Text = symbol, Foreground = Brushes.Black, FontFamily = new("Segoe MDL2 Assets"),
                    FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
            tile.Children.Add(new Border { Style = (Style)FindResource("Tag"), Margin = new(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center, Child = new TextBlock { Text = title } });
            PermissionArt.Children.Add(tile);
        }
        _timer.Interval = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 1100 : 700);
        _timer.Tick += (_, _) => { Phase(++_phase); if (_phase == 5) _timer.Stop(); };
        ShowStep();
    }

    private static Visibility Visible(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
    private Brush Ink(string name) => (Brush)FindResource(name);
    private void UpdateSharing()
    {
        SharedName.Text = _p.Scope;
        Receiver.Text = _p.Recipient;
    }

    private void ShowStep()
    {
        _timer.Stop();
        Note.Text = "";
        Scroll.ScrollToHome();
        var page = _p.Stage;
        Back.Visibility = Visible(page > Page.Agent);
        Skip.Visibility = Visible(page is Page.Agent or Page.Voice);
        Next.Content = page switch { Page.Share => "I understand", Page.Practice => "Done", _ => "Continue" };
        (Heading.Text, Subtitle.Text) = page switch
        {
            Page.Agent => ("Pick your agent", "Use Demo for a first look, or configure a model to plan your tasks."),
            Page.Share => ("What is sent, and to whom", "Setup never sends a screenshot. Each real task asks again."),
            Page.Permissions => ("Let Freefall see, hear and act", "Windows handles these permissions differently. You can continue without a microphone."),
            Page.Voice => ("Talk to it", "Dictate a request or type it in the command box."),
            _ => ("Try it safely", "Optional. A practice app, right here; nothing on your desktop is touched.")
        };
        Agents.Visibility = Visible(page == Page.Agent);
        Scope.Visibility = SharingArt.Visibility = Visible(page == Page.Share);
        if (page == Page.Share) Scope.Configure(_p, _preview);
        Permissions.Visibility = PermissionArt.Visibility = Visible(page == Page.Permissions);
        Voice.Visibility = Visible(page == Page.Voice);
        Practice.Visibility = PracticeArt.Visibility = Visible(page == Page.Practice);
        if (page == Page.Practice) Phase(0);
        int active = page switch { Page.Agent or Page.Share => 0, Page.Permissions => 1, Page.Voice => 2, _ => 3 };
        Tabs.Children.Clear();
        string[] titles = ["Agent", "Permissions", "Voice"];
        for (int n = 0; n < titles.Length; n++)
        {
            var label = new TextBlock { Text = $"{(n < active ? "✓" : (n + 1).ToString())}  {titles[n]}",
                Foreground = Ink(n == active ? "ActionText" : "Muted"), FontWeight = FontWeights.SemiBold };
            Tabs.Children.Add(new Border { CornerRadius = new(20), Padding = new(10, 6, 10, 6),
                Background = n == active ? Ink("Action") : Brushes.Transparent, Child = label });
        }
        if (!_preview && !LocalStore.Save(_p)) Note.Text = "Setup cannot resume after closing. Check local storage.";
    }

    private void Sync()
    {
        _p.SpeakAnswers = Speak.IsChecked == true;
        _p.VoiceShortcut = TalkKey.IsChecked == true;
        _p.OpenShortcut = OpenKey.IsChecked == true;
        _p.KeepRecent = Recent.IsChecked == true;
    }

    private void Forward(object sender, RoutedEventArgs e)
    {
        bool skip = sender == Skip;
        if (_p.Stage == Page.Share)
        {
            Scope.Commit();
            if (_p.PrivateApp == null && _p.Mode == "background") _p.Mode = "dry-run";
        }
        if (_p.Stage == Page.Agent && skip)
        {
            _p.Vendor = "fake"; _p.Model = "demo"; _p.PrivateApp = null; _p.Mode = "dry-run";
            Agents.Configure(_p, _preview);
        }
        if (_p.Stage == Page.Agent && Agents.Error is string error) { Note.Text = error; return; }
        Sync();
        if (!_p.Advance(skip, accept: _p.Stage == Page.Share))
        {
            Note.Text = _p.ValidationError ?? "Review what will be shared.";
            return;
        }
        if (_p.Stage == Page.Complete) { DialogResult = true; return; }
        ShowStep();
    }

    private void Previous(object sender, RoutedEventArgs e)
    {
        if (_p.Stage == Page.Agent) return;
        Sync();
        _p.Stage--;
        // An incomplete app name must not trap the user on the Agent page.
        if (_p.Stage == Page.Agent && _p.ValidationError != null)
        {
            _p.PrivateApp = null;
            _p.Mode = "dry-run";
        }
        ShowStep();
    }

    private void Keys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _p.Stage != Page.Agent) { Previous(this, e); e.Handled = true; }
    }

    private void Leave(object? sender, EventArgs e) => _timer.Stop();

    private void OpenMicrophone(object sender, RoutedEventArgs e)
    {
        if (_preview) return;
        try { Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { Note.Text = "Open Settings > Privacy > Microphone."; }
    }

    private void PracticeRun(object sender, RoutedEventArgs e)
    {
        Phase(1);
        _timer.Start();
    }

    // PracticeStage geometry and five beats from OnboardingArt.swift.
    private void Phase(int i)
    {
        _phase = i;
        Caption.Text = Captions[i];
        ShowDemo.IsEnabled = i is 0 or 5;
        ShowDemo.Content = i == 0 ? "▶  Show me" : "▶  Run again";
        Query.Text = i >= 3 ? "Jev" : "Search people";
        Result.Text = i == 5 ? "✓ Results for Jev: Jev Lindqvist" : "No search yet";
        Speech.Visibility = Visible(i == 1);
        Field.BorderBrush = i is 2 or 3 ? Ink("Action") : Brushes.LightGray;
        Search.BorderBrush = i == 4 ? Ink("Action") : Brushes.LightGray;
        var (x, y) = i < 2 ? (610, 116) : i < 4 ? (316, 77) : (470, 83);
        void Move(DependencyProperty property, double target)
        {
            var old = (double)Pointer.GetValue(property);
            Pointer.BeginAnimation(property, null);
            Pointer.SetValue(property, target);
            if (i > 0 && SystemParameters.ClientAreaAnimation && !double.IsNaN(old))
                Pointer.BeginAnimation(property, new DoubleAnimation(old, target, TimeSpan.FromSeconds(.45))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } });
        }
        Move(Canvas.LeftProperty, x - 4);
        Move(Canvas.TopProperty, y - 4);
    }

    internal void Preview(Page page)
    {
        if (!_preview) throw new InvalidOperationException();
        _p.Stage = page;
        ShowStep();
        if (page == Page.Practice) for (int i = 1; i <= 5; i++) Phase(i);
    }
}
