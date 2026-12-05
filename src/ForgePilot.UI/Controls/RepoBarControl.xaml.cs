using System.Windows;
using System.Windows.Controls;
using ForgePilot.UI.ViewModels;

namespace ForgePilot.UI.Controls;

/// <summary>
/// Code-behind for the repo bar. Holds nothing but the first refresh: the
/// control is otherwise entirely bindings.
/// </summary>
public partial class RepoBarControl : UserControl
{
    public RepoBarControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Loaded rather than the constructor: in the tool window the DataContext
        // is set after construction, and a refresh with no view model is a
        // silent no-op that would leave the bar blank until the first turn ended.
        (DataContext as RepoBarViewModel)?.Refresh();
    }
}
