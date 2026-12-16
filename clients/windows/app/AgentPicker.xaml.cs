using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;

namespace Freefall.Desktop;

internal partial class AgentPicker : UserControl
{
    private Preferences? _p;
    private bool _preview;
    public event Action? Changed;

    public AgentPicker()
    {
        InitializeComponent();
        Providers.ItemsSource = Agent.Choices;
    }

    public void Configure(Preferences p, bool preview)
    {
        _preview = preview;
        _p = null;
        Providers.SelectedItem = p.Provider;
        Model.Text = p.Model;
        _p = p;
        Refresh();
    }

    public string? Error => _p?.Provider.NeedsKey == true && !_preview
        ? Secret.SecurePassword.Length > 0 ? "Choose Save key or clear the new key first."
        : !LocalStore.HasKey(_p.Provider) ? $"Save a {_p.Provider.Name} key or choose Demo." : null
        : null;

    private void ChooseDemo(object sender, RoutedEventArgs e) => Providers.SelectedIndex = 0;

    private void Choose(object sender, SelectionChangedEventArgs e)
    {
        if (_p == null || Providers.SelectedItem is not Agent a) return;
        _p.Vendor = a.Id;
        _p.Model = Model.Text = a.DefaultModel;
        if (a.Demo) _p.Mode = "dry-run";
        Refresh();
        Changed?.Invoke();
    }

    private void EditModel(object sender, TextChangedEventArgs e)
    {
        if (_p == null) return;
        _p.Model = Model.Text.Trim();
        Destination.Text = "Data goes to: " + _p.Recipient;
        Changed?.Invoke();
    }

    private void Refresh()
    {
        var p = _p!;
        var agent = p.Provider;
        Model.IsReadOnly = agent.Demo;
        KeyRow.Visibility = agent.NeedsKey ? Visibility.Visible : Visibility.Collapsed;
        Demo.Visibility = agent.Demo ? Visibility.Collapsed : Visibility.Visible;
        ModelHint.Text = agent.Demo ? "Demo plays a fixed example. It never reads your desktop or acts on your request."
            : agent.NeedsKey ? "Use this model ID or enter another vision model supported by your provider."
            : $"Start {agent.Name} on this PC and enter the ID of a model you have installed. Freefall never downloads one automatically.";
        Destination.Text = agent.Demo ? "✓  Demo model · This PC only" : "Data goes to: " + p.Recipient;
        Secret.Clear();
        bool has = !_preview && LocalStore.HasKey(agent);
        Remove.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        Saved.Text = has ? "✓  Key saved. Paste a new value to replace it." : "No saved key.";
    }

    private void SaveKey(object sender, RoutedEventArgs e)
    {
        if (_preview || _p == null || !_p.Provider.NeedsKey) return;
        string key = Secret.Password.Trim();
        if (key.Length == 0 || key.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            Saved.Text = "Paste a single key without spaces.";
            return;
        }
        try { LocalStore.SaveKey(_p.Provider, key); Refresh(); }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            Saved.Text = "Could not encrypt and save this key. Check your Windows login and local storage.";
        }
    }

    private void RemoveKey(object sender, RoutedEventArgs e)
    {
        if (_preview || _p == null || !_p.Provider.NeedsKey) return;
        if (MessageBox.Show(Window.GetWindow(this), $"Remove your saved {_p.Provider.Name} key from this PC?",
            "Freefall", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { LocalStore.EraseKey(_p.Provider); Refresh(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Saved.Text = "Could not remove the key."; }
    }
}
