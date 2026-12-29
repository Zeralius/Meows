using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Meows.Plugins.Kibble.ViewModels;
using Meows.Plugins.Kibble.Views;

namespace Meows.Tests;

/// <summary>Sorting takes keys from the whole window, which must not cost anybody the buttons.</summary>
public sealed class KibbleKeyTests : IDisposable
{
    private readonly TempWorkspace _temp = new();

    public void Dispose() => _temp.Dispose();

    [AvaloniaFact]
    public void Space_skips_except_on_a_button_reached_with_the_keyboard()
    {
        TestStrings.Install();
        _temp.WriteConfig(_temp.AddGroup("Alpha"));
        var folder = Path.Combine(_temp.Root, "intake");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "a.png", "b.png", "c.png" })
            File.WriteAllBytes(Path.Combine(folder, name), [1, 2, 3]);

        using var model = new KibbleViewModel(new FakeHost(Path.Combine(_temp.Root, "hostdata")));
        model.SetBotRoot(_temp.Workspace.Root);
        model.LoadFolder(folder);
        var view = new KibbleView { DataContext = model };
        var window = new Window { Width = 1200, Height = 700, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var first = model.Selected;
            Assert.NotNull(first);

            var button = view.FindControl<Button>("OpenFolderButton")!;
            button.Focus(NavigationMethod.Tab);
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Assert.Same(first, model.Selected);
            Assert.True(button.IsFocused);

            button = view.FindControl<Button>("ChooseBotButton")!; // another one: focus that stays put says nothing
            button.Focus(NavigationMethod.Pointer);
            window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            Assert.NotSame(first, model.Selected);

            // A digit that belongs to a shortcut sends nothing.
            window.KeyPressQwerty(PhysicalKey.Digit1, RawInputModifiers.Alt);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, Directory.GetFiles(folder).Length);
        }
        finally
        {
            window.Close();
        }
    }
}
