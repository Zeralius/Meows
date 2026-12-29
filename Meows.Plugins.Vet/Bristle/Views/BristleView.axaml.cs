using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Meows.Plugins.Bristle.Views;

public partial class BristleView : UserControl, IDisposable
{
    public BristleView()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    public void Dispose() => (DataContext as IDisposable)?.Dispose();
}
