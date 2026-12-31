using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MOSMOS.Desktop.ViewModels;

namespace MOSMOS.Desktop;

public partial class WorkspacePanelView : UserControl
{
    public WorkspacePanelView()
    {
        InitializeComponent();
    }

    private async void WorkspaceTabsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != WorkspaceTabs || !IsLoaded || DataContext is not WorkspacePanelViewModel viewModel)
        {
            return;
        }

        try
        {
            await viewModel.EnsureActiveTabLoadedAsync();
        }
        catch
        {
            // The panel view model reports load failures through its status text.
        }
    }

    private void FilesTreeMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FilesTree.SelectedItem is WorkspaceTreeNodeViewModel { IsDirectory: false, IsPlaceholder: false } node
            && DataContext is WorkspacePanelViewModel viewModel)
        {
            viewModel.OpenNodeCommand.Execute(node);
            e.Handled = true;
        }
    }

    private void FilesTreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter
            && FilesTree.SelectedItem is WorkspaceTreeNodeViewModel node
            && DataContext is WorkspacePanelViewModel viewModel)
        {
            viewModel.OpenNodeCommand.Execute(node);
            e.Handled = true;
        }
    }

    private void SearchResultsMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SearchResultsList.SelectedItem is WorkspaceSearchResultViewModel match
            && DataContext is WorkspacePanelViewModel viewModel)
        {
            viewModel.OpenSearchMatchCommand.Execute(match);
            e.Handled = true;
        }
    }

    private void ProblemsMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ProblemsList.SelectedItem is WorkspaceProblemViewModel problem
            && DataContext is WorkspacePanelViewModel viewModel)
        {
            viewModel.OpenProblemCommand.Execute(problem);
            e.Handled = true;
        }
    }
}
