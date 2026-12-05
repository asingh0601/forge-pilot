using System.Windows.Controls;

namespace ForgePilot.UI.Controls;

/// <summary>
/// Code-behind for the session-info flyout. Pure bindings; the refresh is
/// driven by whoever opens the popup, since reading the session index on a
/// closed popup is work nobody asked for.
/// </summary>
public partial class SessionInfoControl : UserControl
{
    public SessionInfoControl()
    {
        InitializeComponent();
    }
}
