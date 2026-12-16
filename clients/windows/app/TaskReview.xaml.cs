using System.Windows;

namespace Freefall.Desktop;

internal partial class TaskReview : Window
{
    public TaskReview(Preferences p, string task)
    {
        InitializeComponent();
        Request.Text = task;
        Mode.Text = p.Mode == "background" ? "Background can click and type in your apps."
            : p.Mode == "guide" ? "Guide: you click. Freefall does not act."
            : "Dry-run: nothing will be clicked or typed.";
        Scope.Text = $"{p.Scope}  ·  {p.Provider.Name}  ·  {p.Model}";
        Disclosure.Text = p.Disclosure;
        Loaded += (_, _) => Cancel.Focus();
    }

    // No default affirmative action. A Return from the command box must
    // never grant screen sharing.
    private void Confirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
