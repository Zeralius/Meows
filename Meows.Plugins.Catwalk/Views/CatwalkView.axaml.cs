using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Meows.Plugins.Catwalk.Views;

public partial class CatwalkView : UserControl, IDisposable
{
    public CatwalkView()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    public void Dispose() => (DataContext as IDisposable)?.Dispose();
}
