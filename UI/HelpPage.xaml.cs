using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Guanlan.UI;

public sealed partial class HelpPage : Page
{
    public HelpPage()
    {
        InitializeComponent();
        if (App.IsLiteEdition) LiteEditionNotice.Visibility = Visibility.Visible;
    }
}
