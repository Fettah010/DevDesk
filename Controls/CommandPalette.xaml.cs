using System;
using System.Collections.Generic;
using DevDesk.Models;
using DevDesk.Services;
using DevDesk.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace DevDesk.Controls;

public sealed partial class CommandPalette : UserControl
{
    private readonly CommandPaletteViewModel _viewModel =
        new(AppServices.Commands, AppServices.Organization);

    public event EventHandler<CommandPaletteResult>? CommandRequested;
    public event EventHandler? DismissRequested;

    public CommandPalette()
    {
        InitializeComponent();
        ResultsList.ItemsSource = _viewModel.Results;
    }

    public bool IsOpen => Overlay.Visibility == Visibility.Visible;

    public void Open(IEnumerable<ProjectModel> projects)
    {
        _viewModel.SetProjects(projects);
        Overlay.Visibility = Visibility.Visible;
        QueryBox.Text = string.Empty;
        _viewModel.Search(string.Empty);
        UpdateEmptyState();
        SelectFirstResult();
        QueryBox.Focus(FocusState.Programmatic);
    }

    public void Close()
    {
        Overlay.Visibility = Visibility.Collapsed;
        ResultsList.SelectedItem = null;
        QueryBox.Text = string.Empty;
    }

    private void QueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _viewModel.Search(QueryBox.Text);
        UpdateEmptyState();
        SelectFirstResult();
    }

    private void Overlay_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            DismissRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Enter)
        {
            InvokeSelection();
            e.Handled = true;
        }
    }

    private void QueryBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Escape:
                DismissRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.Down:
                MoveSelection(1);
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.Enter:
                InvokeSelection();
                e.Handled = true;
                break;
        }
    }

    private void ResultsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CommandPaletteRow row)
        {
            CommandRequested?.Invoke(this, row.Result);
        }
    }

    private void Overlay_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Overlay))
        {
            DismissRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void SelectFirstResult()
    {
        ResultsList.SelectedIndex = ResultsList.Items.Count > 0 ? 0 : -1;
    }

    private void UpdateEmptyState()
    {
        var empty = _viewModel.Results.Count == 0;
        ResultsList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyResultsText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MoveSelection(int delta)
    {
        if (ResultsList.Items.Count == 0)
        {
            return;
        }

        var index = ResultsList.SelectedIndex < 0 ? 0 : ResultsList.SelectedIndex + delta;
        ResultsList.SelectedIndex = Math.Clamp(index, 0, ResultsList.Items.Count - 1);
        ResultsList.ScrollIntoView(ResultsList.SelectedItem);
    }

    private void InvokeSelection()
    {
        if (ResultsList.SelectedItem is CommandPaletteRow row)
        {
            CommandRequested?.Invoke(this, row.Result);
        }
    }
}
