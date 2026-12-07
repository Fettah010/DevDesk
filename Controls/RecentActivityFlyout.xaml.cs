using System;
using System.Collections.Generic;
using DevDesk.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DevDesk.Controls;

public sealed partial class RecentActivityFlyout : UserControl
{
    public RecentActivityFlyout()
    {
        InitializeComponent();
    }

    public event EventHandler? OpenActivityRequested;

    public void Load(IReadOnlyList<ActivityRow> rows)
    {
        RecentList.ItemsSource = rows;
        RecentList.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RecentEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenActivityButton_Click(object sender, RoutedEventArgs e) =>
        OpenActivityRequested?.Invoke(this, EventArgs.Empty);
}
