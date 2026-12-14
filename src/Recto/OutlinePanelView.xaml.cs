using Microsoft.UI.Xaml.Controls;
using Recto.Controls;

namespace Recto;

/// <summary>Sidebar outline TreeView, built lazily when the outline tab is first opened.</summary>
public sealed partial class OutlinePanelView : UserControl
{
    private readonly MainWindow _window;

    public OutlinePanelView(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        ScrollBarHideFix.Attach(OutlineTree);
    }

    internal TreeView Tree => OutlineTree;

    private void OnOutlineInvoked(TreeView sender, TreeViewItemInvokedEventArgs args) => _window.HandleOutlineInvoked(sender, args);
}
