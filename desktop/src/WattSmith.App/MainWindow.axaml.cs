using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace WattSmith.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private async void OnOpenFileClick(object? sender, RoutedEventArgs e)
    {
        IReadOnlyList<IStorageFile> files;
        try
        {
            files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open file",
                AllowMultiple = false,
            });
        }
        catch (Exception ex)
        {
            // An exception must not escape an async void handler, or it can
            // close the app. Show it and let the user try again.
            SelectedFileText.Text = $"Could not open the file picker: {ex.Message}";
            return;
        }

        // A cancelled picker returns an empty list.
        SelectedFileText.Text = files.Count > 0 ? files[0].Name : "No file chosen";
    }

    // One check window at a time: two would compete for the same trainer.
    private void OnKickrCheckClick(object? sender, RoutedEventArgs e)
    {
        if (OwnedWindows.OfType<KickrCheckWindow>().FirstOrDefault() is { } open) open.Activate();
        else new KickrCheckWindow().Show(this);
    }
}
