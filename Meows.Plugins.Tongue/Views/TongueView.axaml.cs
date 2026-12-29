using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Meows.Plugins.Tongue.Views;

public partial class TongueView : UserControl, IDisposable
{
    public TongueView()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    public void Dispose() => (DataContext as IDisposable)?.Dispose();
}
