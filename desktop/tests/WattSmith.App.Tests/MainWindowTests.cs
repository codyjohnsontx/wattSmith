using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Xunit;

namespace WattSmith.App.Tests;

public class MainWindowTests
{
    [AvaloniaFact]
    public void Main_window_shows_an_open_file_button()
    {
        var window = new MainWindow();
        window.Show();

        var button = window.GetVisualDescendants()
            .OfType<Button>()
            .Single(b => b.Name == "OpenFileButton");

        Assert.Equal("WattSmith", window.Title);
        Assert.Equal("Open file", button.Content);
        Assert.True(button.IsEffectivelyVisible);
        Assert.True(button.IsEffectivelyEnabled);
    }
}
