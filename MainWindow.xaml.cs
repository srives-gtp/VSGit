using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using VSGit.Git;
using VSGit.Views;

namespace VSGit;

public partial class MainWindow : Window
{
    private readonly string _startPath;
    private RepoBrowserWindow? _browser;

    public MainWindow(string startPath)
    {
        InitializeComponent();
        _startPath = startPath;
        ChangesColumn.Width = new GridLength(Math.Max(300, App.Settings.ChangesPanelWidth));
        VersionText.Text = "vsg " + AppVersion;
        ShowRepoStatus(null);

        Changes.DiffRequested += node => _ = ShowNodeDiffAsync(node);
        Changes.OpenRequested += node => _ = OpenNodeAsync(node);
        Changes.SelectionCleared += () => Diff.Clear();
        Changes.RepoOpened += OnRepoOpened;
        Changes.StateChanged += ShowRepoStatus;
        Changes.RepoBrowserRequested += OpenRepoBrowser;
        Changes.StashViewRequested += stash =>
        {
            if (Changes.RepoFor(stash.RepoRoot) is { } stashRepo)
            {
                new CommitWindow(stashRepo, stash) { Owner = this }.Show();
            }
        };

        Diff.StageRequested += node => _ = Changes.StageNodeAsync(node);
        Diff.UnstageRequested += node => _ = Changes.UnstageNodeAsync(node);
        Diff.UndoRequested += node => _ = Changes.UndoNodeAsync(node);

        Loaded += async (_, _) => await OpenInitialRepoAsync();
        Closing += (_, _) =>
        {
            App.Settings.ChangesPanelWidth = ChangesColumn.ActualWidth;
            App.Settings.Save();
        };
        StateChanged += (_, _) => OnWindowStateChanged();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private static string AppVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    private async Task OpenInitialRepoAsync()
    {
        if (await Changes.OpenRepoAsync(_startPath))
        {
            return;
        }

        foreach (var recent in App.Settings.RecentRepos.ToList())
        {
            if (await Changes.OpenRepoAsync(recent))
            {
                return;
            }
        }

        Diff.Clear("No Git repository is open. Use File > Open > Repository, or File > Clone Repository.");
    }

    private void OnRepoOpened(GitRepo repo)
    {
        Title = $"vsg - {repo.Name} - {repo.Root}";
        Diff.Clear();
        _browser?.Close();
        _browser = null;
    }

    private void ShowRepoStatus(RepoSummary? summary)
    {
        CloseRepoItem.IsEnabled = summary != null;
        if (summary == null)
        {
            RepoText.Text = "No repository";
            RepoPathText.Text = "";
            BranchText.Text = "";
            BranchIconPath.Visibility = Visibility.Collapsed;
            RepoStatusPanel.ToolTip = null;
            Title = "vsg";
            return;
        }

        RepoText.Text = summary.Name;
        RepoPathText.Text = summary.Root;
        RepoPathText.ToolTip = summary.Details;
        BranchText.Text = summary.Branch;
        BranchIconPath.Visibility = BranchText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RepoStatusPanel.ToolTip = summary.Details;
    }

    // ================================================================== title bar

    private void OnFileMenuClick(object sender, RoutedEventArgs e) => OpenFileMenu();

    private void OpenFileMenu()
    {
        FileMenu.PlacementTarget = FileMenuButton;
        FileMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        FileMenu.IsOpen = true;
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnExit(object sender, RoutedEventArgs e) => Close();

    /// <summary>A maximized custom-chrome window extends past the screen edge by the resize border; pad it back in.</summary>
    private void OnWindowStateChanged()
    {
        if (WindowState == WindowState.Maximized)
        {
            var t = SystemParameters.WindowResizeBorderThickness;
            RootBorder.Margin = new Thickness(t.Left + 4, t.Top + 4, t.Right + 4, t.Bottom + 4);
            MaxButton.Content = "";
            MaxButton.ToolTip = "Restore Down";
        }
        else
        {
            RootBorder.Margin = new Thickness(0);
            MaxButton.Content = "";
            MaxButton.ToolTip = "Maximize";
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Changes.SetFilter(SearchBox.Text);
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (e.Key == Key.F5)
        {
            Changes.RequestRefresh();
            e.Handled = true;
        }
        else if (e.Key == Key.System && e.SystemKey == Key.F && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            OpenFileMenu();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.Q)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (ctrl && shift && e.Key == Key.O)
        {
            OnOpenRepository(this, e);
            e.Handled = true;
        }
        else if (ctrl && !shift && e.Key == Key.O)
        {
            OnOpenFile(this, e);
            e.Handled = true;
        }
    }

    // ================================================================== File menu

    private async void OnNewRepository(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder for the new repository" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var folder = dialog.FolderName;
        var existing = await GitRepo.FindRootAsync(folder);
        if (existing != null && string.Equals(existing, folder, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, $"{folder} is already a Git repository. Opening it.", "vsg - New repository", MessageBoxButton.OK, MessageBoxImage.Information);
            await Changes.OpenRepoAsync(folder);
            return;
        }

        var r = await GitRunner.RunAsync(folder, "init");
        if (!r.Ok)
        {
            MessageBox.Show(this, r.Message, "vsg - New repository", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await Changes.OpenRepoAsync(folder);
    }

    private void OnNewBranch(object sender, RoutedEventArgs e)
    {
        if (Changes.Repo == null)
        {
            MessageBox.Show(this, "Open a repository first.", "vsg - New branch", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        Changes.StartNewBranch();
    }

    private async void OnOpenRepository(object sender, RoutedEventArgs e) => await Changes.PromptOpenRepoAsync();

    private async void OnOpenFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Open file", InitialDirectory = Changes.Repo?.Root ?? "" };
        if (dialog.ShowDialog(this) == true)
        {
            await ViewFileAsync(dialog.FileName);
        }
    }

    private async Task ViewFileAsync(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            MessageBox.Show(this, $"{fullPath} no longer exists.", "vsg - Open file", MessageBoxButton.OK, MessageBoxImage.Warning);
            App.Settings.RecentFiles.RemoveAll(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase));
            App.Settings.Save();
            return;
        }

        App.Settings.AddRecentFile(fullPath);
        await Diff.ShowFileAsync("file:" + fullPath, fullPath, fullPath, () => Task.Run(() => (byte[]?)File.ReadAllBytes(fullPath)));
    }

    private void OnCloneRepository(object sender, RoutedEventArgs e)
    {
        var parent = Changes.Repo != null
            ? Path.GetDirectoryName(Changes.Repo.Root) ?? ""
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "repos");
        var cloned = CloneDialog.Show(this, parent);
        if (cloned != null)
        {
            _ = Changes.OpenRepoAsync(cloned);
        }
    }

    private void OnCloseRepository(object sender, RoutedEventArgs e)
    {
        _browser?.Close();
        _browser = null;
        Changes.CloseRepo();
        Diff.Clear("No Git repository is open. Use File > Open > Repository, or File > Clone Repository.");
    }

    private void OnRecentFilesOpened(object sender, RoutedEventArgs e) =>
        FillRecentMenu(RecentFilesItem, App.Settings.RecentFiles, path => _ = ViewFileAsync(path));

    private void OnRecentReposOpened(object sender, RoutedEventArgs e) =>
        FillRecentMenu(RecentReposItem, App.Settings.RecentRepos, path => _ = OpenRecentRepoAsync(path));

    private static void FillRecentMenu(MenuItem parent, List<string> paths, Action<string> open)
    {
        parent.Items.Clear();
        if (paths.Count == 0)
        {
            parent.Items.Add(new MenuItem { Header = "(none)", IsEnabled = false });
            return;
        }

        var number = 1;
        foreach (var path in paths.ToList())
        {
            // Underscore makes the number an access key; escape underscores in the path itself.
            var item = new MenuItem { Header = $"_{number} {path.Replace("_", "__")}", ToolTip = path };
            var target = path;
            item.Click += (_, _) => open(target);
            parent.Items.Add(item);
            number++;
        }
    }

    private async Task OpenRecentRepoAsync(string path)
    {
        if (!await Changes.OpenRepoAsync(path))
        {
            MessageBox.Show(this, $"{path} is no longer a Git repository.", "vsg - Open repository", MessageBoxButton.OK, MessageBoxImage.Warning);
            App.Settings.RecentRepos.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            App.Settings.Save();
        }
    }

    private void OpenRepoBrowser()
    {
        var repo = Changes.CurrentRepo;
        if (repo == null)
        {
            return;
        }

        if (_browser is { IsLoaded: true } && _browser.Repo == repo)
        {
            _browser.Activate();
            return;
        }

        _browser?.Close();
        _browser = new RepoBrowserWindow(repo) { Owner = this };
        _browser.Closed += (_, _) =>
        {
            _browser = null;
            Changes.RequestRefresh();
        };
        _browser.Show();
    }

    // ================================================================== diff / open

    /// <summary>Unstaged: Index vs Working tree. Staged: HEAD vs Index (Visual Studio behavior).</summary>
    private async Task ShowNodeDiffAsync(TreeNodeVm node)
    {
        var change = node.Change;
        var repo = change == null ? null : Changes.RepoFor(change.RepoRoot);
        if (repo == null || change == null)
        {
            return;
        }

        DiffRequest request;
        if (node.Section == SectionKind.Staged)
        {
            var headPath = change.OriginalPath ?? change.Path;
            request = new DiffRequest
            {
                Key = node.Key,
                FilePath = change.Path,
                LeftLabel = "HEAD",
                RightLabel = "Index",
                LoadLeft = () => change.Kind is ChangeKind.Added or ChangeKind.Copied ? Task.FromResult<byte[]?>(null) : repo.GetBlobAsync("HEAD:" + headPath),
                LoadRight = () => change.Kind == ChangeKind.Deleted ? Task.FromResult<byte[]?>(null) : repo.GetBlobAsync(":" + change.Path),
                Node = node,
            };
        }
        else
        {
            request = new DiffRequest
            {
                Key = node.Key,
                FilePath = change.Path,
                LeftLabel = change.Kind == ChangeKind.Conflicted ? "HEAD" : "Index",
                RightLabel = "Working tree",
                LoadLeft = () => change.Kind switch
                {
                    ChangeKind.Untracked => Task.FromResult<byte[]?>(null),
                    ChangeKind.Conflicted => repo.GetBlobAsync("HEAD:" + change.Path),
                    _ => repo.GetBlobAsync(":" + change.Path),
                },
                LoadRight = () => repo.ReadWorkingFileAsync(change.Path),
                Node = node,
            };
        }

        await Diff.ShowDiffAsync(request);
    }

    /// <summary>Right-click > Open: the file itself, no comparison. Deleted files show their last committed version.</summary>
    private async Task OpenNodeAsync(TreeNodeVm node)
    {
        var change = node.Change;
        var repo = change == null ? null : Changes.RepoFor(change.RepoRoot);
        if (repo == null || change == null)
        {
            return;
        }

        var full = repo.FullPath(change.Path);
        var exists = File.Exists(full);
        if (exists)
        {
            App.Settings.AddRecentFile(full);
        }

        await Diff.ShowFileAsync(
            "open:" + node.Key,
            change.Path,
            exists ? "Working tree" : "HEAD - deleted in working tree",
            () => exists ? repo.ReadWorkingFileAsync(change.Path) : repo.GetBlobAsync("HEAD:" + (change.OriginalPath ?? change.Path)));
    }
}
