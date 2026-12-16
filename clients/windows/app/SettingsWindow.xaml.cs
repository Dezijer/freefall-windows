using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Freefall.Desktop;

internal partial class SettingsWindow : Window
{
    private readonly Preferences _p;
    private readonly bool _preview;
    private static readonly string[] Sections = ["General", "Voice", "Models", "Safety", "Shortcuts", "Privacy", "About"];
    public bool Restart { get; private set; }

    public SettingsWindow(Preferences p, int start = 0, bool preview = false)
    {
        InitializeComponent();
        _p = p;
        _preview = preview;
        string[] icons = ["\uE713", "\uE720", "\uE950", "\uEA18", "\uE765", "\uE72E", "\uE946"];
        string[] colors = ["#68707C", "#C93C12", "#346BC2", "#976516", "#68707C", "#137A50", "#68707C"];
        for (int i = 0; i < Sections.Length; i++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new Border { Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i])),
                Width = 20, Height = 20, CornerRadius = new(5), Margin = new(0, 0, 8, 0),
                Child = new TextBlock { Foreground = Brushes.White, FontSize = 12, FontFamily = new("Segoe MDL2 Assets"),
                    Text = icons[i], HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
            row.Children.Add(new TextBlock { Text = Sections[i], VerticalAlignment = VerticalAlignment.Center });
            System.Windows.Automation.AutomationProperties.SetName(row, Sections[i]);
            Sidebar.Items.Add(row);
        }
        Modes.SelectedValuePath = "Tag";
        Modes.SelectedValue = p.Mode;
        Seconds.Text = p.Seconds.ToString();
        Speak.IsChecked = p.SpeakAnswers;
        Buddy.IsChecked = p.ShowBuddy;
        TalkKey.IsChecked = p.VoiceShortcut;
        OpenKey.IsChecked = p.OpenShortcut;
        Recent.IsChecked = p.KeepRecent;
        Agents.Configure(p, preview);
        Scope.Configure(p, preview);
        Agents.Changed += () => { Scope.Configure(_p, _preview); Track(); };
        Scope.Changed += Track;
        Track();
        Sidebar.SelectedIndex = start;
    }

    private void Track()
    {
        Modes.IsEnabled = !_p.Provider.Demo;
        if (_p.Provider.Demo) Modes.SelectedIndex = 0;
        Apply.Content = _p.Covered ? "Save" : "Review sharing";
        Note.Text = _p.Covered ? "" : "Review this change before using it.";
    }

    private void SelectPane(object sender, SelectionChangedEventArgs e)
    {
        int index = Sidebar.SelectedIndex;
        if (index < 0) return;
        PaneTitle.Text = Sections[index];
        for (int n = 0; n < Pages.Children.Count; n++)
        {
            Pages.Children[n].Visibility = index == n ? Visibility.Visible : Visibility.Collapsed;
            // The row is a logical ListBox child, not the generated item
            // container. Bind its text to the same palette as the selection.
            if (Sidebar.Items[n] is StackPanel row)
                row.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty,
                    index == n ? "ActionText" : "Ink");
        }
        Scroll.ScrollToHome();
    }

    internal void Preview(int index) => Sidebar.SelectedIndex = index;
    private void RestartSetup(object sender, RoutedEventArgs e) { Restart = true; DialogResult = true; }
    private void Save(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(Seconds.Text, out int seconds) || seconds is < 5 or > 600)
        {
            Sidebar.SelectedIndex = 0; Note.Text = "Choose a timeout from 5 to 600 seconds."; return;
        }
        Scope.Commit();
        _p.Seconds = seconds;
        _p.Mode = (string?)Modes.SelectedValue ?? "dry-run";
        if (Agents.Error is string error) { Sidebar.SelectedIndex = 2; Note.Text = error; return; }
        if (_p.ValidationError is string invalid)
        {
            Sidebar.SelectedIndex = invalid.Contains("model") ? 2 : 5;
            Note.Text = invalid; return;
        }
        if (!_preview && ScopePicker.BackgroundError(_p) is string missing)
        {
            Sidebar.SelectedIndex = 5; Note.Text = missing; return;
        }
        _p.ShowBuddy = Buddy.IsChecked == true;
        _p.SpeakAnswers = Speak.IsChecked == true;
        _p.VoiceShortcut = TalkKey.IsChecked == true;
        _p.OpenShortcut = OpenKey.IsChecked == true;
        _p.KeepRecent = Recent.IsChecked == true;
        _p.Resume(); // changed model/app must pass the Share gate again
        DialogResult = true;
    }
}
