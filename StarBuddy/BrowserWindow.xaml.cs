using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using StarBuddy.Services;

namespace StarBuddy;

public partial class BrowserWindow : Window
{
    public BrowserWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
    }

    public void Refresh()
    {
        var files = ScreenshotService.GetAll()
                        .Select(p => new FileInfo(p))
                        .ToList();

        FileList.ItemsSource = files;

        if (files.Count > 0)
            FileList.SelectedIndex = 0;
    }

    private void FileList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is not FileInfo fi) return;

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource      = new Uri(fi.FullName);
            bmp.CacheOption    = BitmapCacheOption.OnLoad;
            bmp.EndInit();

            Preview.Source   = bmp;
            EmptyHint.Visibility = Visibility.Collapsed;
        }
        catch
        {
            Preview.Source = null;
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        System.Diagnostics.Process.Start("explorer.exe", ScreenshotService.ScreenshotFolder);
    }
}
