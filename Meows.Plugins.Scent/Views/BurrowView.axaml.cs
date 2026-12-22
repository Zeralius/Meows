using Avalonia.Controls;
using Meows.Plugins.Scent.ViewModels;

namespace Meows.Plugins.Scent.Views;

public partial class BurrowView : UserControl
{
    public BurrowView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => (DataContext as LookingViewModel)?.Seen();
    }
}
