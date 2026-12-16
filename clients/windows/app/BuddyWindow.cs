using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Freefall.Desktop;

/// A small click-through surface, not a full-monitor transparent window.
/// Per-monitor physical positions match the Rust capture frame, including
/// displays to the left of or above the primary display.
internal sealed class BuddyWindow : Window
{
    private readonly TextBlock label = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.NoWrap };
    private readonly Border pill = new() { CornerRadius = new CornerRadius(13), Padding = new Thickness(10, 4, 10, 4) };
    private readonly Path drop = new() { Stroke = Brushes.White, StrokeThickness = 1.6 };
    private readonly ScaleTransform scale = new();
    private readonly RotateTransform tilt = new();
    private readonly Canvas scene = new();
    private nint handle;
    private Point point, start, end, control;
    private double began, duration;

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetStyle(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetStyle(nint window, int index, nint style);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    internal static bool Exclude(nint hwnd) => SetWindowDisplayAffinity(hwnd, 0x11); // WDA_EXCLUDEFROMCAPTURE

    private BuddyWindow()
    {
        Title = "Freefall";
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        IsHitTestVisible = false;
        Topmost = true;
        Background = Brushes.Transparent;
        Width = 218;
        Height = 54;
        drop.Data = (Geometry)FindResource("DropShape");
        drop.Fill = (Brush)FindResource("DropFill");
        drop.RenderTransformOrigin = new Point(0.5, 0.5);
        var transform = new TransformGroup();
        transform.Children.Add(tilt);
        transform.Children.Add(scale);
        drop.RenderTransform = transform;
        drop.Effect = new DropShadowEffect { Direction = 270, ShadowDepth = 2, BlurRadius = 6, Opacity = .28 };
        pill.SetResourceReference(BackgroundProperty, "Popover");
        pill.BorderThickness = new Thickness(1);
        pill.SetResourceReference(Border.BorderBrushProperty, "Line");
        label.SetResourceReference(ForegroundProperty, "Ink");
        label.MaxWidth = 150;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.Text = "Thinking";
        pill.Child = label;
        Canvas.SetLeft(pill, 39);
        Canvas.SetTop(pill, 10);
        Canvas.SetLeft(drop, 8);
        Canvas.SetTop(drop, 9);
        scene.Children.Add(drop);
        scene.Children.Add(pill);
        Content = scene;
        Closed += (_, _) => CompositionTarget.Rendering -= Tick;
    }

    public static BuddyWindow? Create()
    {
        var w = new BuddyWindow();
        w.handle = new WindowInteropHelper(w).EnsureHandle();
        const int extended = -20;
        const int extra = 0x20 | 0x08000000 | 0x80; // transparent, no-activate, tool window
        SetStyle(w.handle, extended, GetStyle(w.handle, extended) | extra);
        if ((GetStyle(w.handle, extended) & extra) != extra || !Exclude(w.handle))
        {
            w.Close();
            return null;
        }
        w.Show();
        var work = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(w);
        w.Place(new Point(work.Right - w.Width * dpi.DpiScaleX - 26, work.Bottom - w.Height * dpi.DpiScaleY - 22));
        return w;
    }

    public void Status(string text)
    {
        label.Text = text;
        drop.Fill = (Brush)FindResource(text switch
        {
            "Waiting for you" or "Paused" => "Hold", "Done" => "Landed", "Error" => "Error", _ => "DropFill"
        });
    }

    public void FlyTo(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) return;
        CompositionTarget.Rendering -= Tick;
        start = point;
        end = new Point(x, y);
        var delta = end - start;
        var distance = delta.Length;
        if (!SystemParameters.ClientAreaAnimation || distance < 1)
        {
            Place(end);
            return;
        }
        // Same lifted quadratic path, cubic easing and speed envelope as Flight.swift.
        var normal = new Vector(-delta.Y, delta.X) / distance;
        if (normal.Y > 0 || (normal.Y == 0 && normal.X > 0)) normal = -normal;
        control = start + delta * .5 + normal * Math.Min(110, distance * .22);
        began = Environment.TickCount64;
        duration = Math.Clamp(distance / 900, .55, 1.2) * 1000;
        CompositionTarget.Rendering += Tick;
    }

    private void Tick(object? sender, EventArgs e)
    {
        var u = Math.Clamp((Environment.TickCount64 - began) / duration, 0, 1);
        var t = u < .5 ? 4 * u * u * u : 1 - Math.Pow(2 - 2 * u, 3) / 2;
        var p = start + (control - start) * (2 * t * (1 - t)) + (end - start) * (t * t);
        var spring = Math.Sin(Math.PI * u);
        tilt.Angle = Math.Sign(end.X - start.X) * spring * 32;
        scale.ScaleX = scale.ScaleY = 1 + .12 * spring;
        Place(p);
        if (u == 1) CompositionTarget.Rendering -= Tick;
    }

    private void Place(Point p)
    {
        point = p;
        var dpi = VisualTreeHelper.GetDpi(this);
        var area = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)p.X, (int)p.Y)).Bounds;
        // Do not shift the pointer off a target to make room for text.
        pill.Visibility = p.X + 205 * dpi.DpiScaleX > area.Right ? Visibility.Hidden : Visibility.Visible;
        SetWindowPos(handle, 0, (int)Math.Round(p.X - 11 * dpi.DpiScaleX),
            (int)Math.Round(p.Y - 12 * dpi.DpiScaleY), 0, 0, 0x15); // no size/z-order/activation
    }
}
