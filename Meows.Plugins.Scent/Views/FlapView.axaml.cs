using Avalonia.Controls;
using Meows.Plugins.Scent.ViewModels;

namespace Meows.Plugins.Scent.Views;

public partial class FlapView : UserControl
{
    public FlapView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => (DataContext as LookingViewModel)?.Seen();
    }
}
