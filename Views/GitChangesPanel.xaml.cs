using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using VSGit.Git;

namespace VSGit.Views;

public sealed class RepoItem
{
    public string Path { get; init; } = "";
    public string Display { get; init; } = "";
    public bool IsOpenAction { get; init; }
}

/// <summary>The Visual Studio style "Git Changes" tool window.</summary>
public partial class GitChangesPanel : UserControl
{
    private readonly ObservableCollection<TreeNodeVm> _roots = new();
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _refreshTimer;
    private GitRepo? _repo;
    private StatusInfo? _status;
    private List<StashInfo> _stashes = new();
    private FileSystemWatcher? _watcher;
    private string? _selectedKey;
    private bool _stashesExpanded;
    private bool _updatingCombos;
    private bool _busy;
    private bool _refreshing;
    private bool _refreshPending;
    private bool _skipNextSelection;
    private int _rebuildStamp;
    private (string Key, int Stamp) _lastRaised;

    public GitChangesPanel()
    {
        InitializeComponent();
        Tree.ItemsSource = _roots;
        Tree.PreviewMouseLeftButtonUp += OnTreeLeftButtonUp;
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            _ = RefreshAsync();
        };
        Unloaded += (_, _) => _watcher?.Dispose();
    }

    /// <summary>A file row was clicked or double-clicked: show its diff.</summary>
    public event Action<TreeNodeVm>? DiffRequested;

    /// <summary>Right-click > Open: show the file without a comparison.</summary>
    public event Action<TreeNodeVm>? OpenRequested;

    /// <summary>The selected file is gone after a refresh (committed, undone...).</summary>
    public event Action? SelectionCleared;

    public event Action<GitRepo>? RepoOpened;
    public event Action? RepoBrowserRequested;
    public event Action<StashInfo>? StashViewRequested;

    public GitRepo? Repo => _repo;

    // ================================================================== repository

    public async Task<bool> OpenRepoAsync(string path)
    {
        var root = await GitRepo.FindRootAsync(path);
        if (root == null)
        {
            return false;
        }

        _repo = new GitRepo(root);
        _selectedKey = null;
        _collapsed.Clear();
        App.Settings.AddRecent(root);
        StartWatcher();
        RepoOpened?.Invoke(_repo);
        UpdateRepoCombo();
        MessageInput.Clear();
        AmendBox.IsChecked = false;
        await RefreshAsync();
        return true;
    }

    public async Task PromptOpenRepoAsync()
    {
        var dialog = new OpenFolderDialog { Title = "Open a Git repository", InitialDirectory = _repo?.Root ?? "" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            if (!await OpenRepoAsync(dialog.FolderName))
            {
                ShowError("Open repository", $"{dialog.FolderName} is not inside a Git repository.");
            }
        }
    }

    public void RequestRefresh() => _ = RefreshAsync();

    public async Task RefreshAsync()
    {
        if (_repo == null)
        {
            return;
        }

        if (_refreshing)
        {
            _refreshPending = true;
            return;
        }

        _refreshing = true;
        try
        {
            var repo = _repo;
            var statusTask = repo.GetStatusAsync();
            var branchesTask = repo.GetLocalBranchesAsync();
            var stashTask = repo.GetStashesAsync();
            await Task.WhenAll(statusTask, branchesTask, stashTask);
            if (repo != _repo)
            {
                return;
            }

            _status = statusTask.Result;
            _stashes = stashTask.Result;
            UpdateHeader(branchesTask.Result);
            RebuildTree();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Refresh failed: " + ex.Message;
        }
        finally
        {
            _refreshing = false;
            if (_refreshPending)
            {
                _refreshPending = false;
                _ = RefreshAsync();
            }
        }
    }

    private void StartWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
        if (_repo == null)
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(_repo.Root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += (_, e) => OnFileSystemEvent(e.FullPath);
            watcher.Created += (_, e) => OnFileSystemEvent(e.FullPath);
            watcher.Deleted += (_, e) => OnFileSystemEvent(e.FullPath);
            watcher.Renamed += (_, e) => OnFileSystemEvent(e.FullPath);
            watcher.Error += (_, _) => ScheduleRefresh();
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch
        {
            // Without a watcher the panel still refreshes after every action and on F5.
        }
    }

    private void OnFileSystemEvent(string fullPath)
    {
        var root = _repo?.Root;
        if (root == null || fullPath.Length <= root.Length)
        {
            return;
        }

        var rel = fullPath[(root.Length + 1)..];
        if (rel.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (rel.Equals(".git", StringComparison.OrdinalIgnoreCase) || rel.StartsWith(".git\\", StringComparison.OrdinalIgnoreCase))
        {
            var interesting = rel.Equals(".git\\index", StringComparison.OrdinalIgnoreCase)
                || rel.Equals(".git\\HEAD", StringComparison.OrdinalIgnoreCase)
                || rel.StartsWith(".git\\refs", StringComparison.OrdinalIgnoreCase);
            if (!interesting)
            {
                return;
            }
        }

        ScheduleRefresh();
    }

    private void ScheduleRefresh() => Dispatcher.BeginInvoke(() =>
    {
        _refreshTimer.Stop();
        _refreshTimer.Start();
    });

    // ================================================================== header

    private void UpdateHeader(List<string> branches)
    {
        if (_repo == null || _status == null)
        {
            return;
        }

        TitleText.Text = $"Git Changes - {_repo.Name}";
        _updatingCombos = true;
        try
        {
            var current = _status.Detached ? "(detached HEAD)" : _status.Branch ?? "";
            var items = new List<string>(branches);
            if (current.Length > 0 && !items.Contains(current))
            {
                items.Insert(0, current);
            }

            BranchCombo.ItemsSource = items;
            BranchCombo.SelectedItem = current;
        }
        finally
        {
            _updatingCombos = false;
        }

        AheadBehindText.Text = _status.Upstream == null
            ? (_status.Detached ? "Detached HEAD" : "No upstream - Push to publish this branch")
            : $"↓ {_status.Behind}   ↑ {_status.Ahead}";
        CommitBtn.Content = HasStaged ? "Commit Staged" : "Commit All";
    }

    private void UpdateRepoCombo()
    {
        _updatingCombos = true;
        try
        {
            var paths = App.Settings.RecentRepos.Where(Directory.Exists).ToList();
            var duplicateNames = paths.GroupBy(p => System.IO.Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var items = paths.Select(p =>
            {
                var name = System.IO.Path.GetFileName(p);
                return new RepoItem { Path = p, Display = duplicateNames.Contains(name) ? p : name };
            }).ToList();
            items.Add(new RepoItem { IsOpenAction = true, Display = "Open repository..." });
            RepoCombo.ItemsSource = items;
            RepoCombo.SelectedItem = items.FirstOrDefault(i => _repo != null && string.Equals(i.Path, _repo.Root, StringComparison.OrdinalIgnoreCase));
            RepoCombo.ToolTip = _repo?.Root;
        }
        finally
        {
            _updatingCombos = false;
        }
    }

    private async void OnRepoComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingCombos || RepoCombo.SelectedItem is not RepoItem item)
        {
            return;
        }

        if (item.IsOpenAction)
        {
            await PromptOpenRepoAsync();
            UpdateRepoCombo();
            return;
        }

        if (_repo == null || !string.Equals(item.Path, _repo.Root, StringComparison.OrdinalIgnoreCase))
        {
            if (!await OpenRepoAsync(item.Path))
            {
                ShowError("Open repository", $"{item.Path} is no longer a Git repository.");
                UpdateRepoCombo();
            }
        }
    }

    private async void OnBranchComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingCombos || _repo == null || BranchCombo.SelectedItem is not string branch)
        {
            return;
        }

        if (branch == _status?.Branch || branch.StartsWith('('))
        {
            return;
        }

        await RunAsync($"Switch to {branch}", r => r.SwitchAsync(branch));
    }

    // ================================================================== tree

    private bool HasStaged => (_status?.Staged.Count ?? 0) > 0;

    private void RebuildTree()
    {
        if (_repo == null || _status == null)
        {
            return;
        }

        CaptureExpansion();
        var nodes = new List<TreeNodeVm>();
        if (_status.Staged.Count > 0)
        {
            nodes.Add(ChangeTreeBuilder.BuildChangesSection(SectionKind.Staged, "Staged Changes", _status.Staged, _repo.Root, _collapsed));
        }

        nodes.Add(ChangeTreeBuilder.BuildChangesSection(SectionKind.Unstaged, "Changes", _status.Unstaged, _repo.Root, _collapsed));
        nodes.Add(ChangeTreeBuilder.BuildStashSection(_stashes, _stashesExpanded));

        _rebuildStamp++;
        _roots.Clear();
        foreach (var n in nodes)
        {
            _roots.Add(n);
        }

        if (_selectedKey == null)
        {
            return;
        }

        var selected = nodes.SelectMany(n => n.SelfAndDescendants()).FirstOrDefault(n => n.Key == _selectedKey);
        if (selected == null)
        {
            _selectedKey = null;
            SelectionCleared?.Invoke();
            return;
        }

        selected.IsSelected = true;
        if (selected.Kind == NodeKind.File)
        {
            RaiseDiff(selected);
        }
    }

    private void CaptureExpansion()
    {
        foreach (var node in _roots.SelectMany(r => r.SelfAndDescendants()))
        {
            if (node.Kind == NodeKind.Section && node.Section == SectionKind.Stashes)
            {
                _stashesExpanded = node.IsExpanded;
                continue;
            }

            if (node.Kind is NodeKind.File or NodeKind.Stash)
            {
                continue;
            }

            if (node.IsExpanded)
            {
                _collapsed.Remove(node.Key);
            }
            else
            {
                _collapsed.Add(node.Key);
            }
        }
    }

    private void RaiseDiff(TreeNodeVm node)
    {
        _lastRaised = (node.Key, _rebuildStamp);
        DiffRequested?.Invoke(node);
    }

    private void OnTreeSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeNodeVm node)
        {
            return;
        }

        _selectedKey = node.Key;
        if (_skipNextSelection)
        {
            _skipNextSelection = false;
            return;
        }

        // Mouse clicks are handled on button-up so that clicking the already-selected row also works.
        if (Mouse.LeftButton == MouseButtonState.Pressed)
        {
            return;
        }

        if (node.Kind == NodeKind.File && _lastRaised != (node.Key, _rebuildStamp))
        {
            RaiseDiff(node);
        }
    }

    private void OnTreeLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var node = NodeFrom(e.OriginalSource);
        if (node?.Kind == NodeKind.File && IsOnRowHeader(e.OriginalSource))
        {
            _selectedKey = node.Key;
            RaiseDiff(node);
        }
    }

    private void OnTreeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var node = NodeFrom(e.OriginalSource);
        if (node == null || !IsOnRowHeader(e.OriginalSource))
        {
            return;
        }

        if (node.Kind == NodeKind.File)
        {
            RaiseDiff(node);
            e.Handled = true;
        }
        else if (node.Kind == NodeKind.Stash && node.Stash != null)
        {
            StashViewRequested?.Invoke(node.Stash);
            e.Handled = true;
        }
    }

    private void OnTreeRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var node = NodeFrom(e.OriginalSource);
        if (node != null && !node.IsSelected)
        {
            _skipNextSelection = true;
            node.IsSelected = true;
        }
    }

    private void OnTreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Tree.SelectedItem is TreeNodeVm { Kind: NodeKind.File } node)
        {
            RaiseDiff(node);
            e.Handled = true;
        }
    }

    private static TreeNodeVm? NodeFrom(object source)
    {
        var d = source as DependencyObject;
        while (d != null && d is not TreeViewItem)
        {
            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }

        return (d as TreeViewItem)?.DataContext as TreeNodeVm;
    }

    /// <summary>True when the click landed on the row itself, not on a child row's area or a row button.</summary>
    private static bool IsOnRowHeader(object source)
    {
        var d = source as DependencyObject;
        while (d != null && d is not TreeViewItem)
        {
            if (d is ButtonBase)
            {
                return false;
            }

            if (d is ItemsPresenter)
            {
                return false;
            }

            d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }

        return d != null;
    }

    // ================================================================== row buttons

    private void OnRowUndo(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TreeNodeVm node)
        {
            _ = UndoNodeAsync(node);
        }
    }

    private void OnRowStage(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TreeNodeVm node)
        {
            _ = StageNodeAsync(node);
        }
    }

    private void OnRowUnstage(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TreeNodeVm node)
        {
            _ = UnstageNodeAsync(node);
        }
    }

    public async Task StageNodeAsync(TreeNodeVm node)
    {
        if (node.Kind == NodeKind.Section)
        {
            await RunAsync("Stage all", r => r.StageAllAsync());
            return;
        }

        var paths = node.CollectChanges().Select(c => c.Path).Distinct().ToList();
        if (paths.Count > 0)
        {
            await RunAsync("Stage", r => r.StageAsync(paths));
        }
    }

    public async Task UnstageNodeAsync(TreeNodeVm node)
    {
        if (node.Kind == NodeKind.Section)
        {
            await RunAsync("Unstage all", r => r.UnstageAllAsync());
            return;
        }

        var changes = node.CollectChanges();
        var paths = changes.Select(c => c.Path)
            .Concat(changes.Where(c => c.OriginalPath != null).Select(c => c.OriginalPath!))
            .Distinct().ToList();
        if (paths.Count > 0)
        {
            await RunAsync("Unstage", r => r.UnstageAsync(paths));
        }
    }

    public async Task UndoNodeAsync(TreeNodeVm node)
    {
        var changes = node.CollectChanges();
        if (changes.Count == 0)
        {
            return;
        }

        var newFiles = changes.Count(c => c.Kind == ChangeKind.Untracked || (c.Staged && c.Kind is ChangeKind.Added or ChangeKind.Copied));
        var names = string.Join("\n", changes.Take(10).Select(c => "    " + c.Path));
        if (changes.Count > 10)
        {
            names += $"\n    ... and {changes.Count - 10} more";
        }

        var existingFiles = changes.Count - newFiles;
        var text = $"Undo changes to {changes.Count} file(s)?\n\n{names}";
        if (existingFiles > 0)
        {
            text += node.Section == SectionKind.Staged
                ? $"\n\n{existingFiles} file(s) go back to their last committed version. Your edits to them are lost."
                : $"\n\n{existingFiles} file(s) go back to their staged (or last committed) version. Your edits to them are lost.";
        }

        if (newFiles > 0)
        {
            text += $"\n\n{newFiles} new file(s) will be moved to the Recycle Bin.";
        }

        var answer = MessageBox.Show(Window.GetWindow(this), text, "vsg - Undo changes", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
            await RunAsync("Undo changes", r => r.DiscardAsync(changes));
        }
    }

    // ================================================================== context menu

    private void OnTreeContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = Tree.ContextMenu!;
        menu.Items.Clear();
        if (Tree.SelectedItem is not TreeNodeVm node || _repo == null)
        {
            e.Handled = true;
            return;
        }

        switch (node.Kind)
        {
            case NodeKind.File:
                var full = _repo.FullPath(node.Change!.Path);
                var exists = File.Exists(full);
                menu.Items.Add(Item("Open", () => OpenRequested?.Invoke(node), glyph: ""));
                menu.Items.Add(Item("Compare with Unmodified", () => RaiseDiff(node), glyph: ""));
                menu.Items.Add(Item("Open in Default Editor", () => OpenWithShell(full), enabled: exists));
                menu.Items.Add(new Separator());
                AddStageItems(menu, node);
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Copy Full Path", () => Clipboard.SetText(full), glyph: ""));
                menu.Items.Add(Item("Copy Relative Path", () => Clipboard.SetText(node.Change.Path.Replace('/', '\\'))));
                menu.Items.Add(Item("Open Containing Folder", () => ShowInExplorer(full, exists)));
                break;

            case NodeKind.Folder:
            case NodeKind.Root:
                AddStageItems(menu, node);
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Open Folder in File Explorer", () => OpenWithShell(_repo.FullPath(node.RelPath)), glyph: ""));
                break;

            case NodeKind.Section when node.Section != SectionKind.Stashes:
                AddStageItems(menu, node);
                break;

            case NodeKind.Section:
                menu.Items.Add(Item("Stash All (--include-untracked)", () => _ = StashAsync(keepIndex: false), glyph: ""));
                menu.Items.Add(Item("Stash All and Keep Staged (--keep-index)", () => _ = StashAsync(keepIndex: true)));
                break;

            case NodeKind.Stash when node.Stash != null:
                var stash = node.Stash;
                menu.Items.Add(Item("View Changes", () => StashViewRequested?.Invoke(stash), glyph: ""));
                menu.Items.Add(Item("Apply", () => _ = RunAsync("Apply stash", r => r.StashApplyAsync(stash.Ref))));
                menu.Items.Add(Item("Pop", () => _ = RunAsync("Pop stash", r => r.StashPopAsync(stash.Ref))));
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Drop...", () => _ = DropStashAsync(stash), glyph: ""));
                break;
        }

        if (menu.Items.Count == 0)
        {
            e.Handled = true;
        }
    }

    private void AddStageItems(ContextMenu menu, TreeNodeVm node)
    {
        if (node.Section == SectionKind.Unstaged)
        {
            menu.Items.Add(Item(node.Kind == NodeKind.Section ? "Stage All" : "Stage", () => _ = StageNodeAsync(node), glyph: ""));
        }
        else
        {
            menu.Items.Add(Item(node.Kind == NodeKind.Section ? "Unstage All" : "Unstage", () => _ = UnstageNodeAsync(node), glyph: ""));
        }

        menu.Items.Add(Item(node.Kind == NodeKind.Section ? "Undo All Changes..." : "Undo Changes...", () => _ = UndoNodeAsync(node), glyph: ""));
    }

    private async Task DropStashAsync(StashInfo stash)
    {
        var answer = MessageBox.Show(Window.GetWindow(this), $"Drop {stash.Ref}?\n\n{stash.Message}\n\nThe stashed changes will be deleted.",
            "vsg - Drop stash", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
            await RunAsync("Drop stash", r => r.StashDropAsync(stash.Ref));
        }
    }

    internal static MenuItem Item(string header, Action action, string? gesture = null, bool enabled = true, string? glyph = null)
    {
        var item = new MenuItem { Header = header, InputGestureText = gesture ?? "", IsEnabled = enabled };
        if (glyph != null)
        {
            item.Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 13 };
        }

        item.Click += (_, _) => action();
        return item;
    }

    private static void OpenWithShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "vsg", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static void ShowInExplorer(string fullPath, bool exists)
    {
        var target = exists ? $"/select,\"{fullPath}\"" : $"\"{System.IO.Path.GetDirectoryName(fullPath)}\"";
        Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
    }

    // ================================================================== commit / stash / sync

    private void OnMessageChanged(object sender, TextChangedEventArgs e) =>
        MessageWatermark.Visibility = MessageInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnMessageKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            _ = CommitAsync(push: false, sync: false);
        }
    }

    private async void OnAmendChecked(object sender, RoutedEventArgs e)
    {
        if (_repo != null && string.IsNullOrWhiteSpace(MessageInput.Text))
        {
            MessageInput.Text = await _repo.GetLastCommitMessageAsync();
        }
    }

    private void OnCommitClick(object sender, RoutedEventArgs e) => _ = CommitAsync(push: false, sync: false);

    private void OnCommitDropClick(object sender, RoutedEventArgs e)
    {
        var label = HasStaged ? "Commit Staged" : "Commit All";
        var menu = new ContextMenu { PlacementTarget = CommitBtn, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item(label, () => _ = CommitAsync(false, false), "Ctrl+Enter", glyph: ""));
        menu.Items.Add(Item(label + " and Push", () => _ = CommitAsync(true, false), glyph: ""));
        menu.Items.Add(Item(label + " and Sync", () => _ = CommitAsync(false, true), glyph: ""));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Stash All (--include-untracked)", () => _ = StashAsync(keepIndex: false), glyph: ""));
        menu.Items.Add(Item("Stash All and Keep Staged (--keep-index)", () => _ = StashAsync(keepIndex: true), glyph: ""));
        menu.IsOpen = true;
    }

    private async Task CommitAsync(bool push, bool sync)
    {
        if (_repo == null)
        {
            return;
        }

        var message = MessageInput.Text;
        var amend = AmendBox.IsChecked == true;
        if (string.IsNullOrWhiteSpace(message) && !amend)
        {
            ShowError("Commit", "Enter a commit message.");
            MessageInput.Focus();
            return;
        }

        var status = _status;
        var stageAll = status == null || status.Staged.Count == 0;
        if (!amend && status != null && status.Staged.Count == 0 && status.Unstaged.Count == 0)
        {
            ShowError("Commit", "There are no changes to commit.");
            return;
        }

        var committed = false;
        var label = push ? "Commit and push" : sync ? "Commit and sync" : "Commit";
        await RunAsync(label, async r =>
        {
            var commit = await r.CommitAsync(message, amend, stageAll);
            if (!commit.Ok)
            {
                return commit;
            }

            committed = true;
            if (push)
            {
                var p = await r.PushAsync();
                if (!p.Ok)
                {
                    return GitResult.Fail("The commit succeeded, but the push failed:\n\n" + p.Message);
                }
            }

            if (sync)
            {
                var s = await r.SyncAsync();
                if (!s.Ok)
                {
                    return GitResult.Fail("The commit succeeded, but the sync failed:\n\n" + s.Message);
                }
            }

            return commit;
        });

        if (committed)
        {
            MessageInput.Clear();
            AmendBox.IsChecked = false;
        }
    }

    private async Task StashAsync(bool keepIndex)
    {
        var message = MessageInput.Text;
        var ok = await RunAsync(keepIndex ? "Stash (keep staged)" : "Stash all",
            r => r.StashPushAsync(includeUntracked: !keepIndex, keepIndex: keepIndex, message));
        if (ok)
        {
            MessageInput.Clear();
        }
    }

    private void OnFetch(object sender, RoutedEventArgs e) => _ = RunAsync("Fetch", r => r.FetchAsync());

    private void OnPull(object sender, RoutedEventArgs e) => _ = RunAsync("Pull", r => r.PullAsync());

    private void OnPush(object sender, RoutedEventArgs e) => _ = RunAsync("Push", r => r.PushAsync());

    private void OnSync(object sender, RoutedEventArgs e) => _ = RunAsync("Sync", r => r.SyncAsync());

    private void OnViewAllCommits(object sender, RoutedEventArgs e) => RepoBrowserRequested?.Invoke();

    private void OnMore(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreBtn, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("Refresh", RequestRefresh, "F5", glyph: ""));
        menu.Items.Add(Item("Repository Browser (branches and history)", () => RepoBrowserRequested?.Invoke(), glyph: ""));
        menu.Items.Add(Item("New Branch...", () => _ = NewBranchAsync(), glyph: ""));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Fetch", () => _ = RunAsync("Fetch", r => r.FetchAsync()), glyph: ""));
        menu.Items.Add(Item("Pull", () => _ = RunAsync("Pull", r => r.PullAsync()), glyph: ""));
        menu.Items.Add(Item("Push", () => _ = RunAsync("Push", r => r.PushAsync()), glyph: ""));
        menu.Items.Add(Item("Sync (Pull then Push)", () => _ = RunAsync("Sync", r => r.SyncAsync()), glyph: ""));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Open in File Explorer", () => { if (_repo != null) OpenWithShell(_repo.Root); }, glyph: ""));
        menu.Items.Add(Item("Open Command Prompt Here", OpenTerminal, glyph: ""));
        menu.Items.Add(Item("Open Repository...", () => _ = PromptOpenRepoAsync(), glyph: ""));
        menu.IsOpen = true;
    }

    private void OpenTerminal()
    {
        if (_repo != null)
        {
            Process.Start(new ProcessStartInfo("cmd.exe") { WorkingDirectory = _repo.Root, UseShellExecute = true });
        }
    }

    private async Task NewBranchAsync()
    {
        var name = InputDialog.Ask(Window.GetWindow(this), "New branch", $"Create a branch from {_status?.Branch ?? "HEAD"} and switch to it:");
        if (!string.IsNullOrWhiteSpace(name))
        {
            await RunAsync("Create branch", r => r.CreateBranchAsync(name.Trim()));
        }
    }

    // ================================================================== plumbing

    private async Task<bool> RunAsync(string label, Func<GitRepo, Task<GitResult>> operation)
    {
        if (_repo == null)
        {
            return false;
        }

        if (_busy)
        {
            StatusText.Text = "Busy - wait for the current operation to finish.";
            return false;
        }

        SetBusy(true, label + "...");
        var ok = false;
        try
        {
            var result = await operation(_repo);
            ok = result.Ok;
            if (ok)
            {
                var first = result.Output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                StatusText.Text = $"{label}: done" + (first != null ? " - " + first : "");
            }
            else
            {
                StatusText.Text = $"{label} failed";
                ShowError(label, result.Message);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"{label} failed";
            ShowError(label, ex.Message);
        }
        finally
        {
            SetBusy(false, null);
            await RefreshAsync();
        }

        return ok;
    }

    private void SetBusy(bool busy, string? text)
    {
        _busy = busy;
        foreach (var control in new Control[] { CommitBtn, CommitDropBtn, FetchBtn, PullBtn, PushBtn, SyncBtn, BranchCombo, RepoCombo })
        {
            control.IsEnabled = !busy;
        }

        if (text != null)
        {
            StatusText.Text = text;
        }

        Cursor = busy ? Cursors.AppStarting : null;
    }

    private void ShowError(string title, string message) =>
        MessageBox.Show(Window.GetWindow(this), string.IsNullOrWhiteSpace(message) ? "The operation failed." : message,
            $"vsg - {title}", MessageBoxButton.OK, MessageBoxImage.Warning);
}
