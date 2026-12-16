using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace Freefall.Desktop;

internal partial class HistoryWindow : Window
{
    private readonly IReadOnlyList<TaskEntry> _tasks;
    public string? ReplayText { get; private set; }

    public HistoryWindow(IReadOnlyList<TaskEntry> tasks)
    {
        _tasks = tasks;
        InitializeComponent();
        Refresh();
    }

    private void Search(object sender, TextChangedEventArgs e) => Refresh();
    private void Refresh()
    {
        var found = TaskEntry.Search(_tasks, Query.Text).ToArray();
        var view = new ListCollectionView(found);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(TaskEntry.Group)));
        Tasks.ItemsSource = view;
        Tasks.SelectedIndex = found.Length == 0 ? -1 : 0;
        Display();
    }

    private void Selected(object sender, SelectionChangedEventArgs e) => Display();
    private void Display()
    {
        var item = Tasks.SelectedItem as TaskEntry;
        Replay.IsEnabled = Copy.IsEnabled = item != null;
        Heading.Text = item?.Title ?? (Query.Text.Trim().Length == 0 ? "No tasks yet" : "No tasks match your search");
        Meta.Text = item?.Detail ?? "";
        Log.Text = item == null ? "" : string.Join(Environment.NewLine, item.Lines);
    }

    private void RunAgain(object sender, RoutedEventArgs e)
    {
        if (Tasks.SelectedItem is not TaskEntry task) return;
        ReplayText = task.Title;
        DialogResult = true;
    }

    private void CopyLog(object sender, RoutedEventArgs e) => App.Copy(Log.Text, this);
}
