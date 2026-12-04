using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Clicky.Companion;
using Microsoft.Win32;

namespace Clicky.App;

/// <summary>
/// Knowledge files, one group per folder: General (with every question) and one folder per
/// app (with questions asked while that app is in front; see <see cref="KnowledgeContextProvider"/>).
/// </summary>
public partial class KnowledgeView : UserControl
{
    private readonly ObservableCollection<KnowledgeFileItem> _files = new();

    public KnowledgeView()
    {
        InitializeComponent();
        var view = new System.Windows.Data.CollectionViewSource { Source = _files }.View;
        view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(KnowledgeFileItem.Group)));
        view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(KnowledgeFileItem.Order), System.ComponentModel.ListSortDirection.Ascending));
        view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(KnowledgeFileItem.Group), System.ComponentModel.ListSortDirection.Ascending));
        view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(KnowledgeFileItem.Rank), System.ComponentModel.ListSortDirection.Ascending));
        view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(KnowledgeFileItem.Name), System.ComponentModel.ListSortDirection.Ascending));
        FilesList.ItemsSource = view;
        PathText.Text = KnowledgeContextProvider.KnowledgeRoot;
        PathText.ToolTip = KnowledgeContextProvider.KnowledgeRoot;
        Refresh();
    }

    public void Refresh()
    {
        var selected = (FilesList.SelectedItem as KnowledgeFileItem)?.Path;
        _files.Clear();
        new AppProfiles().MigrateLayout(); // older one-file-per-app notes get their folders
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in KnowledgeContextProvider.EnumerateKnowledgeFiles())
            _files.Add(Describe(path, titles));

        var apps = _files.Where(f => f.Order == 1).Select(f => f.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        SummaryText.Text = _files.Count == 0 ? "No knowledge files yet."
            : $"{Count(_files.Count, "file")}" + (apps > 0 ? $" · {Count(apps, "app folder")}" : "");
        FilesList.SelectedItem = _files.FirstOrDefault(f => f.Path == selected)
                                 ?? (FilesList.ItemsSource as System.ComponentModel.ICollectionView)?.Cast<KnowledgeFileItem>().FirstOrDefault();
        ShowSelected();
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    /// <summary>
    /// Sorts a file into its group: General (root), an app folder (named after the
    /// overview's "# Title" when it has one), or any other folder by its path.
    /// </summary>
    private static KnowledgeFileItem Describe(string path, Dictionary<string, string> titles)
    {
        var root = KnowledgeContextProvider.KnowledgeRoot;
        var folder = Path.GetDirectoryName(path)!;
        var relative = Path.GetRelativePath(root, folder);
        if (relative == ".")
            return new KnowledgeFileItem(Path.GetFileName(path), path, "General · every question", 0, folder, "General");

        var parts = relative.Split(Path.DirectorySeparatorChar);
        if (parts.Length == 2 && parts[0].Equals("apps", StringComparison.OrdinalIgnoreCase))
        {
            if (!titles.TryGetValue(folder, out var title))
                titles[folder] = title = AppTitle(folder) ?? parts[1];
            return new KnowledgeFileItem(Path.GetFileName(path), path, $"{title} · when it's in front", 1, folder, title);
        }
        return new KnowledgeFileItem(Path.GetFileName(path), path, relative + " · every question", 2, folder, relative);
    }

    /// <summary>"Fusion360" from the first line of the folder's overview ("# Fusion360").</summary>
    private static string? AppTitle(string folder)
    {
        try
        {
            var overview = Path.Combine(folder, AppProfiles.OverviewFile);
            if (!File.Exists(overview)) return null;
            var first = File.ReadLines(overview).FirstOrDefault()?.Trim();
            if (first is null || !first.StartsWith("# ")) return null;
            var title = first[2..].Trim();
            return title.Length is > 0 and <= 40 ? title : null;
        }
        catch (IOException) { return null; }
    }

    /// <summary>Where "Add files" puts new files: the selected file's folder, else General.</summary>
    private (string Folder, string Name) AddTarget =>
        FilesList.SelectedItem is KnowledgeFileItem item ? (item.Folder, item.FolderName) : (KnowledgeContextProvider.KnowledgeRoot, "General");

    private void ShowSelected()
    {
        var item = FilesList.SelectedItem as KnowledgeFileItem;
        AddButton.Content = _files.Count == 0 ? "Add files…" : $"Add to {AddTarget.Name}…";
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

        var target = AddTarget.Folder;
        Directory.CreateDirectory(target);
        foreach (var source in dialog.FileNames)
            File.Copy(source, AvailablePath(Path.Combine(target, Path.GetFileName(source))));
        Refresh();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        // The selected file's folder (an app's), else the knowledge root.
        var folder = AddTarget.Folder;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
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

    /// <summary>A file in the list: <paramref name="Group"/> is its header, <paramref name="Order"/> puts General first.</summary>
    public sealed record KnowledgeFileItem(string Name, string Path, string Group, int Order, string Folder, string FolderName)
    {
        /// <summary>An app's overview leads its group: it is the map the other notes add to.</summary>
        public int Rank => Name.Equals(AppProfiles.OverviewFile, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
    }
}
