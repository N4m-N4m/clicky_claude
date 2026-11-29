using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Clicky.Companion;
using Microsoft.Win32;

namespace Clicky.App;

/// <summary>Knowledge files Claude reads with every question (was MainWindow's Knowledge tab).</summary>
public partial class KnowledgeView : UserControl
{
    private readonly ObservableCollection<KnowledgeFileItem> _files = new();

    public KnowledgeView()
    {
        InitializeComponent();
        FilesList.ItemsSource = _files;
        PathText.Text = KnowledgeContextProvider.KnowledgeRoot;
        PathText.ToolTip = KnowledgeContextProvider.KnowledgeRoot;
        Refresh();
    }

    public void Refresh()
    {
        var selected = (FilesList.SelectedItem as KnowledgeFileItem)?.Path;
        _files.Clear();
        foreach (var path in KnowledgeContextProvider.EnumerateKnowledgeFiles())
            _files.Add(new KnowledgeFileItem(Path.GetFileName(path), path));

        SummaryText.Text = _files.Count switch
        {
            0 => "No knowledge files yet.",
            1 => "1 file goes with every question.",
            var n => $"{n} files go with every question.",
        };
        FilesList.SelectedItem = _files.FirstOrDefault(f => f.Path == selected) ?? _files.FirstOrDefault();
        ShowSelected();
    }

    private void ShowSelected()
    {
        var item = FilesList.SelectedItem as KnowledgeFileItem;
        RemoveButton.IsEnabled = item is not null;
        EmptyText.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FilesPane.Visibility = _files.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        PreviewBox.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        if (item is null) { PreviewBox.Text = ""; return; }
        try { PreviewBox.Text = File.ReadAllText(item.Path); }
        catch (Exception ex) { PreviewBox.Text = $"Could not read file: {ex.Message}"; }
    }

    private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e) => ShowSelected();

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Add knowledge files",
            Filter = "Markdown and text files (*.md;*.markdown;*.txt)|*.md;*.markdown;*.txt|All files (*.*)|*.*",
            Multiselect = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        Directory.CreateDirectory(KnowledgeContextProvider.KnowledgeRoot);
        foreach (var source in dialog.FileNames)
            File.Copy(source, AvailablePath(Path.Combine(KnowledgeContextProvider.KnowledgeRoot, Path.GetFileName(source))));
        Refresh();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(KnowledgeContextProvider.KnowledgeRoot);
        Process.Start(new ProcessStartInfo { FileName = KnowledgeContextProvider.KnowledgeRoot, UseShellExecute = true });
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is not KnowledgeFileItem item) return;
        var owner = Window.GetWindow(this);
        if (MessageBox.Show(owner, $"Remove {item.Name} from Clicky's knowledge?", "Remove knowledge file",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try { File.Delete(item.Path); }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Could not remove file", MessageBoxButton.OK, MessageBoxImage.Error); }
        Refresh();
    }

    private static string AvailablePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name}-{i}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private sealed record KnowledgeFileItem(string Name, string Path);
}
