using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Recto.Controls;

namespace Recto;

/// <summary>Sidebar attachments list, built lazily when the attachments tab is first opened.</summary>
public sealed partial class AttachmentsPanelView : UserControl
{
    private readonly MainWindow _window;

    public AttachmentsPanelView(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        ScrollBarHideFix.Attach(AttachmentList);
    }

    internal ListView List => AttachmentList;

    private void OnAttachmentClick(object sender, ItemClickEventArgs e) => _window.HandleAttachmentClick(sender, e);
    private void OnAttachmentRightTapped(object sender, RightTappedRoutedEventArgs e) => _window.HandleAttachmentRightTapped(sender, e);
}
