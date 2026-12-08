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
        view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(KnowledgeFileItem.GroupKey), System.ComponentModel.ListSortDirection.Ascending));
        view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(KnowledgeFileItem.Rank), System.ComponentModel.ListSortDirection.Ascending));
        view.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(KnowledgeFileItem.Name), System.ComponentModel.ListSortDirection.Ascending));
        FilesList.ItemsSource = view;
        PathText.Text = KnowledgeContextProvider.KnowledgeRoot;
        PathText.ToolTip = KnowledgeContextProvider.KnowledgeRoot;
        Refresh();
    }

    /// <summary>The repository app knowledge is shared through (Settings → Sharing); empty = not shared.</summary>
    public Func<string>? ShareRepository { get; set; }

    private string Repository => ShareRepository?.Invoke() ?? "";

    public void Refresh()
    {
        if (_dirty && FilesList.SelectedItem is KnowledgeFileItem editing) Save(editing); // never lose an edit
        var selected = _selectAfterRefresh ?? (FilesList.SelectedItem as KnowledgeFileItem)?.Path;
        _selectAfterRefresh = null;
        _files.Clear();
        new AppProfiles().MigrateLayout(); // older one-file-per-app notes get their folders
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in ListedFiles())
            _files.Add(Describe(path, titles));

        var apps = _files.Where(f => f is { Order: 1, IsShared: false }).Select(f => f.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        SummaryText.Text = _files.Count == 0 ? "No knowledge files yet."
            : $"{Count(_files.Count, "file")}" + (apps > 0 ? $" · {Count(apps, "app folder")}" : "");
        FilesList.SelectedItem = _files.FirstOrDefault(f => f.Path == selected)
                                 ?? (FilesList.ItemsSource as System.ComponentModel.ICollectionView)?.Cast<KnowledgeFileItem>().FirstOrDefault();
        ShowSelected();
    }

    private string? _selectAfterRefresh;

    /// <summary>Notes everywhere, plus the scripts kept in app folders (local and shared).</summary>
    private static IEnumerable<string> ListedFiles()
    {
        var root = KnowledgeContextProvider.KnowledgeRoot;
        var notes = KnowledgeContextProvider.EnumerateKnowledgeFiles();
        var scripts = new List<string>();
        foreach (var apps in new[] { Path.Combine(root, "apps"), Path.Combine(root, SharedKnowledge.FolderName, "apps") })
        {
            if (!Directory.Exists(apps)) continue;
            foreach (var app in Directory.EnumerateDirectories(apps))
            {
                var folder = Path.Combine(app, SharedKnowledge.ScriptsFolder);
                if (!Directory.Exists(folder)) continue;
                scripts.AddRange(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .Where(f => !notes.Contains(f, StringComparer.OrdinalIgnoreCase)));
            }
        }
        var sharedRoot = Path.Combine(root, SharedKnowledge.FolderName) + Path.DirectorySeparatorChar;
        var sharedApps = Path.Combine(sharedRoot, "apps") + Path.DirectorySeparatorChar;
        // Only the shared app folders are shown from the checkout (not its README or other files).
        return notes.Concat(scripts)
            .Where(f => !f.StartsWith(sharedRoot, StringComparison.OrdinalIgnoreCase) || f.StartsWith(sharedApps, StringComparison.OrdinalIgnoreCase));
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    /// <summary>
    /// Sorts a file into its group: General (root), an app folder (named after the overview's
    /// "# Title" when it has one; its behaviours\ and scripts\ inside it), what others shared about
    /// an app, or any other folder by its path.
    /// </summary>
    private static KnowledgeFileItem Describe(string path, Dictionary<string, string> titles)
    {
        var root = KnowledgeContextProvider.KnowledgeRoot;
        var folder = Path.GetDirectoryName(path)!;
        var relative = Path.GetRelativePath(root, folder);
        if (relative == ".")
            return new KnowledgeFileItem(Path.GetFileName(path), path, "General · every question", 0, folder, "General");

        var parts = relative.Split(Path.DirectorySeparatorChar);
        var shared = parts.Length >= 3 && parts[0].Equals(SharedKnowledge.FolderName, StringComparison.OrdinalIgnoreCase)
                     && parts[1].Equals("apps", StringComparison.OrdinalIgnoreCase);
        var local = parts.Length >= 2 && parts[0].Equals("apps", StringComparison.OrdinalIgnoreCase);
        if (local || shared)
        {
            var appFolder = Path.Combine(root, string.Join(Path.DirectorySeparatorChar, parts.Take(shared ? 3 : 2)));
            var localFolder = Path.Combine(root, "apps", parts[shared ? 2 : 1]);
            if (!titles.TryGetValue(localFolder, out var title))
                titles[localFolder] = title = AppTitle(localFolder) ?? AppTitle(appFolder) ?? parts[shared ? 2 : 1];
            var name = Path.GetRelativePath(appFolder, path).Replace('\\', '/');
            return shared
                ? new KnowledgeFileItem(name, path, $"{title} · shared by others", 1, appFolder, title, AppFolder: localFolder, IsShared: true)
                : new KnowledgeFileItem(name, path, $"{title} · when it's in front", 1, appFolder, title, AppFolder: appFolder);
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

    /// <summary>
    /// Where "Add files" and "New" put things: the selected file's app folder (its own, for a file
    /// others shared), else that file's folder, else General.
    /// </summary>
    private (string Folder, string Name) AddTarget =>
        FilesList.SelectedItem is KnowledgeFileItem item
            ? (item.AppFolder ?? item.Folder, item.FolderName)
            : (KnowledgeContextProvider.KnowledgeRoot, "General");

    private bool _dirty;
    private bool _loading;

    private void ShowSelected()
    {
        var item = FilesList.SelectedItem as KnowledgeFileItem;
        AddButton.Content = _files.Count == 0 ? "Add files…" : $"Add to {AddTarget.Name}…";
        RemoveButton.IsEnabled = item is { IsShared: false };
        EmptyText.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FilesPane.Visibility = _files.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        FilePane.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        NewBehaviourItem.Header = item?.AppFolder is not null ? $"Behaviour note for {item.FolderName}" : "Behaviour note";
        NewScriptsItem.IsEnabled = item?.AppFolder is not null;

        _loading = true;
        _dirty = false;
        SaveFileButton.Visibility = Visibility.Collapsed;
        if (item is null) { PreviewBox.Text = ""; _loading = false; UpdateShare(null); return; }
        try { PreviewBox.Text = File.ReadAllText(item.Path); }
        catch (Exception ex) { PreviewBox.Text = $"Could not read file: {ex.Message}"; }
        // What others shared is theirs: read it here, change your own copy instead.
        PreviewBox.IsReadOnly = item.IsShared;
        FileStatus.Text = item.IsShared ? $"{item.Name} · shared by others, read only" : item.Name;
        _loading = false;
        UpdateShare(item);
    }

    /// <summary>Share shows on the user's own app folders once a repository is set.</summary>
    private void UpdateShare(KnowledgeFileItem? item)
    {
        var can = item is { IsShared: false, AppFolder: not null } && Repository.Length > 0;
        ShareButton.Visibility = can ? Visibility.Visible : Visibility.Collapsed;
        if (can) ShareButton.Content = $"Share {item!.FolderName}";
        ShareButton.ToolTip = "Push this app's overview, guides, behaviours and scripts to " + Repository +
                              ". Your own notes stay here; names, paths and file names are taken out.";
    }

    private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_dirty && e.RemovedItems.Count > 0 && e.RemovedItems[0] is KnowledgeFileItem left) Save(left);
        ShowSelected();
    }

    private void PreviewBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || PreviewBox.IsReadOnly) return;
        _dirty = true;
        SaveFileButton.Visibility = Visibility.Visible;
    }

    private void SaveFile_Click(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is KnowledgeFileItem item) Save(item);
    }

    private void Save(KnowledgeFileItem item)
    {
        if (item.IsShared) return;
        try
        {
            File.WriteAllText(item.Path, PreviewBox.Text, new System.Text.UTF8Encoding(false));
            _dirty = false;
            SaveFileButton.Visibility = Visibility.Collapsed;
            FileStatus.Text = $"{item.Name} · saved";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileStatus.Text = $"Could not save: {ex.Message}";
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (NewButton.ContextMenu is not { } menu) return;
        menu.PlacementTarget = NewButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.IsOpen = true;
    }

    /// <summary>A new note in the app folder's behaviours\ (several per app: one per habit or mode).</summary>
    private void NewBehaviour_Click(object sender, RoutedEventArgs e)
    {
        var (folder, name) = AddTarget;
        var target = FilesList.SelectedItem is KnowledgeFileItem { AppFolder: not null }
            ? Path.Combine(folder, SharedKnowledge.BehavioursFolder)
            : folder;
        Directory.CreateDirectory(target);
        var path = AvailablePath(Path.Combine(target, "new-behaviour.md"));
        File.WriteAllText(path, $"# How Clicky should work in {name}{Environment.NewLine}{Environment.NewLine}- ", new System.Text.UTF8Encoding(false));
        _selectAfterRefresh = path;
        Refresh();
        PreviewBox.Focus();
        PreviewBox.CaretIndex = PreviewBox.Text.Length;
    }

    /// <summary>The app folder's scripts\: opened in Explorer, since scripts are made elsewhere and dropped in.</summary>
    private void NewScripts_Click(object sender, RoutedEventArgs e)
    {
        var folder = Path.Combine(AddTarget.Folder, SharedKnowledge.ScriptsFolder);
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = AvailableFolder(Path.Combine(AddTarget.Folder, "New folder"));
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = Path.GetDirectoryName(folder)!, UseShellExecute = true });
    }

    private async void Share_Click(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is not KnowledgeFileItem { AppFolder: { } appFolder } item) return;
        if (_dirty) Save(item);
        ShareButton.IsEnabled = false;
        FileStatus.Text = $"Sharing {item.FolderName}…";
        try
        {
            var message = await new SharedKnowledge().ShareAsync(Repository, appFolder);
            FileStatus.Text = message;
        }
        catch (Exception ex)
        {
            FileStatus.Text = "Couldn't share: " + ex.Message;
            DebugLog.Write("[SHARE] failed", ex);
        }
        finally
        {
            ShareButton.IsEnabled = true;
        }
    }

    private static string AvailableFolder(string path)
    {
        if (!Directory.Exists(path)) return path;
        for (var i = 2; ; i++)
            if (!Directory.Exists($"{path} {i}")) return $"{path} {i}";
    }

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
        var folder = FilesList.SelectedItem is KnowledgeFileItem item ? item.Folder : KnowledgeContextProvider.KnowledgeRoot;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (FilesList.SelectedItem is not KnowledgeFileItem { IsShared: false } item) return;
        var owner = Window.GetWindow(this);
        if (MessageBox.Show(owner, $"Remove {item.Name} from Clicky's knowledge?", "Remove knowledge file",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try { File.Delete(item.Path); }
        catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Could not remove file", MessageBoxButton.OK, MessageBoxImage.Error); }
        _dirty = false;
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
    /// <paramref name="AppFolder"/> is the user's own folder for the app (null outside apps\); <paramref name="IsShared"/> marks
    /// files from the shared checkout, which are read only here.
    public sealed record KnowledgeFileItem(string Name, string Path, string Group, int Order, string Folder, string FolderName,
        string? AppFolder = null, bool IsShared = false)
    {
        /// <summary>An app's overview leads its group: it is the map the other notes add to; subfolders come last.</summary>
        public int Rank => Name.Equals(AppProfiles.OverviewFile, StringComparison.OrdinalIgnoreCase) ? 0 : Name.Contains('/') ? 2 : 1;

        /// <summary>General first, then each app with its shared group right after the user's own.</summary>
        public string GroupKey => $"{Order}|{FolderName.ToLowerInvariant()}|{(IsShared ? 1 : 0)}|{Group}";
    }
}
