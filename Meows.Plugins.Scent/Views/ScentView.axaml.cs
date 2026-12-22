using Avalonia.Controls;
using Meows.Plugins.Scent.ViewModels;

namespace Meows.Plugins.Scent.Views;

public partial class ScentView : UserControl
{
    public ScentView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => (DataContext as LookingViewModel)?.Seen();
    }
}
