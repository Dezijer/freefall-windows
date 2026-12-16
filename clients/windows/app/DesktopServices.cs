using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Freefall.Desktop;

/// WPF and the headless runner share no credentials or persistent request log.
internal sealed class DesktopServices : IDisposable
{
    private readonly DesktopVoice voice = new();
    private readonly DesktopSession session = new(AppContext.BaseDirectory);
    private readonly CancellationTokenSource shutdown = new();
    private bool busy;

    public Task<string> ListenAsync(CancellationToken cancellation, CancellationToken released, Action onListening)
        => voice.ListenAsync(cancellation, released, onListening);
    public void Stop() => voice.Stop();

    public async Task RunAsync(RunRequest request, IProgress<RunUpdate> progress, CancellationToken cancellation)
    {
        if (busy) throw new InvalidOperationException("Finish the current task first.");
        busy = true;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, shutdown.Token);
        var token = linked.Token;
        BuddyWindow? buddy = null;
        ApprovalWindow? prompt = null;
        voice.Stop();
        try
        {
            progress.Report(new("status", "Starting…"));
            if (request.ShowBuddy)
                buddy = BuddyWindow.Create();
            await session.RunAsync(request, (e, reply) =>
            {
                switch (e.Kind)
                {
                    case "confirm":
                        prompt?.Dismiss();
                        prompt = new ApprovalWindow(e, reply);
                        prompt.Show();
                        buddy?.Status("Waiting for you");
                        break;
                    case "point":
                        buddy?.FlyTo(e.X, e.Y);
                        break;
                    case "status":
                        buddy?.Status(e.Text);
                        progress.Report(new(e.Kind, e.Text));
                        break;
                    case "answer":
                        if (request.SpeakAnswers) voice.Speak(e.Text);
                        progress.Report(new(e.Kind, e.Text));
                        break;
                    default:
                        progress.Report(new(e.Kind, e.Text));
                        break;
                }
            }, token);
        }
        catch
        {
            voice.Stop();
            throw;
        }
        finally
        {
            prompt?.Dismiss();
            buddy?.Close();
            busy = false;
        }
    }

    public void Dispose()
    {
        shutdown.Cancel();
        voice.Dispose();
        shutdown.Dispose();
    }
}

/// A non-modal gate: Esc, Stop and incoming events stay live. Only a deliberate
/// click on "Allow once" can approve. Expiration or loss of the dialog denies.
internal sealed class ApprovalWindow : Window
{
    private bool closed;
    private bool approved;
    private readonly DispatcherTimer timer = new();
    private readonly TextBlock remaining = new();
    private readonly long expires;

    internal ApprovalWindow(SessionEvent e, Action<bool> reply)
    {
        Style = (Style)FindResource("SurfaceWindow");
        Title = "Freefall · Confirm action";
        Topmost = true;
        Width = 462;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        var content = new StackPanel { Margin = new Thickness(24) };
        content.Children.Add(new TextBlock { Text = "Allow this action?", FontSize = 21, FontWeight = FontWeights.SemiBold });
        content.Children.Add(new TextBox
        {
            Text = e.Text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 190,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 12, 0, 12)
        });
        remaining.Style = (Style)FindResource("Hint");
        content.Children.Add(remaining);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var no = new Button { Content = "Decline", IsDefault = true, Margin = new Thickness(0, 12, 10, 0) };
        var yes = new Button { Content = "Allow once", Margin = new Thickness(0, 12, 0, 0), Style = (Style)FindResource("Primary") };
        buttons.Children.Add(no);
        buttons.Children.Add(yes);
        content.Children.Add(buttons);
        Content = content;
        expires = Environment.TickCount64 + (long)(e.Seconds * 1000);
        no.Click += (_, _) => Dismiss();
        yes.Click += (_, _) => { approved = Environment.TickCount64 < expires; Dismiss(); };
        PreviewKeyDown += (_, key) => { if (key.Key == Key.Escape) Dismiss(); };
        Closed += (_, _) => { closed = true; timer.Stop(); reply(approved); };
        timer.Interval = TimeSpan.FromMilliseconds(200);
        timer.Tick += (_, _) => UpdateTimer();
        // Set affinity before the first paint. If Windows refuses, leave
        // the window hidden and deny the request.
        Opacity = 0;
        SourceInitialized += (_, _) =>
        {
            if (BuddyWindow.Exclude(new WindowInteropHelper(this).Handle)) Opacity = 1;
        };
        Loaded += (_, _) =>
        {
            if (Opacity == 0) { Dismiss(); return; }
            no.Focus();
            timer.Start();
            UpdateTimer();
        };
    }

    public void Dismiss() { if (!closed) Close(); }

    private void UpdateTimer()
    {
        var left = expires - Environment.TickCount64;
        remaining.Text = $"Declines automatically in {Math.Max(0, (left + 999) / 1000)} seconds.";
        if (left <= 0) Dismiss();
    }
}
