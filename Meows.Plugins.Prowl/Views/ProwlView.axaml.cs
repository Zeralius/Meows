using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Meows.Plugins.Prowl.Views;

public partial class ProwlView : UserControl, IDisposable
{
    public ProwlView()
    {
        InitializeComponent();
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    public void Dispose() => (DataContext as IDisposable)?.Dispose();
}
