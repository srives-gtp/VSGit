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

    /// <summary>"All Repositories (N)".</summary>
    public bool IsAll { get; init; }

    /// <summary>One of the repositories currently open (the opened one or a related one).</summary>
    public bool IsMember { get; init; }
}

/// <summary>What the status bar shows about the open repositories.</summary>
public sealed record RepoSummary(string Root, string Name, string Branch, int RepoCount, string Details);

/// <summary>
/// The Visual Studio style "Git Changes" tool window. Like Visual Studio, it can show several repositories at once:
/// the one that was opened plus related repositories found through its solution files (e.g. Stratus + Gtp.Common).
/// </summary>
public partial class GitChangesPanel : UserControl
{
    private readonly ObservableCollection<TreeNodeVm> _roots = new();
    private readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _refreshTimer;
    private readonly List<GitRepo> _repos = new();
    private readonly Dictionary<string, StatusInfo> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<StashInfo>> _stashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> _watchers = new();
    private GitRepo? _repo;
    private GitRepo? _focus;
    private string? _selectedKey;
    private bool _stashesExpanded;
    private bool _updatingCombos;
    private bool _busy;
    private bool _refreshing;
    private bool _refreshPending;
    private bool _skipNextSelection;
    private bool _branchSwitchAllowed = true;
    private int _rebuildStamp;
    private int _openGeneration;
    private (string Key, int Stamp) _lastRaised;
    private string _filter = "";

    public GitChangesPanel()
    {
        InitializeComponent();
        Tree.ItemsSource = _roots;
        Tree.PreviewMouseLeftButtonUp += OnTreeLeftButtonUp;
        ToolTipService.SetShowOnDisabled(BranchCombo, true);
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _refreshTimer.Tick += (_, _) =>
        {
            _refreshTimer.Stop();
            _ = RefreshAsync();
        };
        Unloaded += (_, _) => StopWatchers();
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

    /// <summary>Repositories or branches changed (null when nothing is open).</summary>
    public event Action<RepoSummary?>? StateChanged;

    /// <summary>The repository that was opened.</summary>
    public GitRepo? Repo => _repo;

    /// <summary>The repository single-repository actions apply to: the one picked in the list, else the opened one.</summary>
    public GitRepo? CurrentRepo => _focus ?? _repo;

    public GitRepo? RepoFor(string root) =>
        _repos.FirstOrDefault(r => string.Equals(r.Root, root, StringComparison.OrdinalIgnoreCase));

    private IReadOnlyList<GitRepo> ActiveRepos => _focus != null ? new[] { _focus } : _repos;

    private StatusInfo? StatusOf(GitRepo repo) => _statuses.TryGetValue(repo.Root, out var s) ? s : null;

    private bool AnyStaged => ActiveRepos.Any(r => (StatusOf(r)?.Staged.Count ?? 0) > 0);

    private List<GitRepo> ReposWithChanges => ActiveRepos.Where(r => StatusOf(r) is { } s && s.Staged.Count + s.Unstaged.Count > 0).ToList();

    private string CommitLabel => AnyStaged ? "Commit Staged" : ReposWithChanges.Count > 1 ? "Commit All Repos" : "Commit All";

    /// <summary>Shows only changed files whose path contains the text (the title bar search box).</summary>
    public void SetFilter(string text)
    {
        _filter = text.Trim();
        RebuildTree();
    }

    public void CloseRepo()
    {
        _openGeneration++;
        StopWatchers();
        _repo = null;
        _focus = null;
        _repos.Clear();
        _statuses.Clear();
        _stashes.Clear();
        _selectedKey = null;
        _roots.Clear();
        TitleText.Text = "Git Changes";
        _updatingCombos = true;
        BranchCombo.ItemsSource = null;
        _updatingCombos = false;
        AheadBehindText.Text = "";
        AheadBehindText.ToolTip = null;
        CommitBtn.Content = "Commit All";
        MessageInput.Clear();
        AmendBox.IsChecked = false;
        UpdateRepoCombo();
        StatusText.Text = "No repository open.";
        StateChanged?.Invoke(null);
    }

    // ================================================================== repositories

    public async Task<bool> OpenRepoAsync(string path)
    {
        var root = await GitRepo.FindRootAsync(path);
        if (root == null)
        {
            return false;
        }

        var generation = ++_openGeneration;
        var related = await GitRepo.FindRelatedRepoRootsAsync(root);
        if (generation != _openGeneration)
        {
            return true;
        }

        _repo = new GitRepo(root);
        _focus = null;
        _repos.Clear();
        _repos.Add(_repo);
        _repos.AddRange(related.Select(r => new GitRepo(r)));
        _statuses.Clear();
        _stashes.Clear();
        _selectedKey = null;
        _collapsed.Clear();
        App.Settings.AddRecent(root);
        StartWatchers();
        RepoOpened?.Invoke(_repo);
        UpdateRepoCombo();
        MessageInput.Clear();
        AmendBox.IsChecked = false;
        StatusText.Text = related.Count > 0
            ? $"Also showing {string.Join(", ", related.Select(System.IO.Path.GetFileName))} (projects in its solution files live there)"
            : "";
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
            var generation = _openGeneration;
            var repos = _repos.ToList();
            var statusTasks = repos.Select(r => TryAsync(r.GetStatusAsync())).ToList();
            var stashTasks = repos.Select(r => TryAsync(r.GetStashesAsync())).ToList();
            var branchRepo = ActiveRepos.Count == 1 ? ActiveRepos[0] : null;
            var branchTask = branchRepo?.GetLocalBranchesAsync() ?? Task.FromResult(new List<string>());
            await Task.WhenAll(statusTasks.Cast<Task>().Concat(stashTasks).Append(branchTask));
            if (generation != _openGeneration)
            {
                return;
            }

            var failed = new List<string>();
            for (var i = 0; i < repos.Count; i++)
            {
                var (status, error) = statusTasks[i].Result;
                if (status != null)
                {
                    _statuses[repos[i].Root] = status;
                }
                else
                {
                    _statuses.Remove(repos[i].Root);
                    failed.Add($"{repos[i].Name}: {error}");
                }

                _stashes[repos[i].Root] = stashTasks[i].Result.Value ?? new List<StashInfo>();
            }

            UpdateHeader(branchTask.Result);
            RebuildTree();
            if (failed.Count > 0)
            {
                StatusText.Text = "Refresh failed for " + string.Join("; ", failed);
            }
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

    private static async Task<(T? Value, string Error)> TryAsync<T>(Task<T> task) where T : class
    {
        try
        {
            return (await task, "");
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    private void StartWatchers()
    {
        StopWatchers();
        foreach (var repo in _repos)
        {
            try
            {
                var root = repo.Root;
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                watcher.Changed += (_, e) => OnFileSystemEvent(root, e.FullPath);
                watcher.Created += (_, e) => OnFileSystemEvent(root, e.FullPath);
                watcher.Deleted += (_, e) => OnFileSystemEvent(root, e.FullPath);
                watcher.Renamed += (_, e) => OnFileSystemEvent(root, e.FullPath);
                watcher.Error += (_, _) => ScheduleRefresh();
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch
            {
                // Without a watcher the panel still refreshes after every action and on F5.
            }
        }
    }

    private void StopWatchers()
    {
        foreach (var w in _watchers)
        {
            w.Dispose();
        }

        _watchers.Clear();
    }

    private void OnFileSystemEvent(string root, string fullPath)
    {
        if (fullPath.Length <= root.Length)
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

    private static string BranchLabel(StatusInfo? s) => s == null ? "?" : s.Detached ? "detached HEAD" : s.Branch ?? "";

    private void UpdateHeader(List<string> branches)
    {
        if (_repo == null)
        {
            return;
        }

        var active = ActiveRepos;
        var showingAll = _focus == null && _repos.Count > 1;
        TitleText.Text = showingAll ? $"Git Changes - {_repos.Count} Repositories" : $"Git Changes - {CurrentRepo!.Name}";
        var details = string.Join("\n", active.Select(r => $"{r.Name}: {BranchLabel(StatusOf(r))}   ({r.Root})"));

        _updatingCombos = true;
        try
        {
            if (active.Count == 1)
            {
                var status = StatusOf(active[0]);
                var current = status == null ? "" : status.Detached ? "(detached HEAD)" : status.Branch ?? "";
                var items = new List<string>(branches);
                if (current.Length > 0 && !items.Contains(current))
                {
                    items.Insert(0, current);
                }

                BranchCombo.ItemsSource = items;
                BranchCombo.SelectedItem = current;
                BranchCombo.ToolTip = "Branch";
                _branchSwitchAllowed = true;
            }
            else
            {
                // Like Visual Studio: one label for all repositories; switching branches needs a single repository.
                var names = active.Select(r => BranchLabel(StatusOf(r))).Distinct().ToList();
                var label = names.Count == 1 ? names[0] : "[multiple]";
                BranchCombo.ItemsSource = new List<string> { label };
                BranchCombo.SelectedItem = label;
                BranchCombo.ToolTip = details + "\n\nPick one repository in the repository list to switch its branch.";
                _branchSwitchAllowed = false;
            }

            BranchCombo.IsEnabled = !_busy && _branchSwitchAllowed;
        }
        finally
        {
            _updatingCombos = false;
        }

        var withUpstream = active.Select(StatusOf).Where(s => s?.Upstream != null).ToList();
        if (active.Count == 1 && StatusOf(active[0]) is { } single && single.Upstream == null)
        {
            AheadBehindText.Text = single.Detached ? "Detached HEAD" : "No upstream - Push to publish this branch";
        }
        else if (withUpstream.Count == 0)
        {
            AheadBehindText.Text = "No upstream - Push to publish";
        }
        else
        {
            AheadBehindText.Text = $"↓ {withUpstream.Sum(s => s!.Behind)}   ↑ {withUpstream.Sum(s => s!.Ahead)}";
        }

        AheadBehindText.ToolTip = string.Join("\n", active.Select(r =>
        {
            var s = StatusOf(r);
            return s?.Upstream == null ? $"{r.Name}: no upstream" : $"{r.Name}: ↓ {s.Behind} incoming, ↑ {s.Ahead} outgoing";
        }));

        CommitBtn.Content = CommitLabel;
        AmendBox.IsEnabled = active.Count == 1;
        if (active.Count > 1)
        {
            AmendBox.IsChecked = false;
        }

        AmendBox.ToolTip = active.Count == 1 ? null : "Amend works on one repository at a time. Pick it in the repository list.";
        ToolTipService.SetShowOnDisabled(AmendBox, true);

        var branchSummary = active.Select(r => BranchLabel(StatusOf(r))).Distinct().Count() == 1 ? BranchLabel(StatusOf(active[0])) : "[multiple]";
        StateChanged?.Invoke(new RepoSummary(
            CurrentRepo!.Root,
            showingAll ? $"{_repo.Name} + {_repos.Count - 1} more" : CurrentRepo.Name,
            branchSummary,
            active.Count,
            details));
    }

    private void UpdateRepoCombo()
    {
        _updatingCombos = true;
        try
        {
            var items = new List<RepoItem>();
            if (_repos.Count > 1)
            {
                items.Add(new RepoItem { IsAll = true, Display = $"{_repos.Count} Repositories" });
            }

            // Only the open repositories, as in Visual Studio. Opening other repositories is in the File menu.
            items.AddRange(_repos.Select(r => new RepoItem { Path = r.Root, Display = r.Name, IsMember = true }));

            RepoCombo.ItemsSource = items;
            RepoCombo.SelectedItem = _focus == null && _repos.Count > 1
                ? items[0]
                : items.FirstOrDefault(i => i.IsMember && CurrentRepo != null && string.Equals(i.Path, CurrentRepo.Root, StringComparison.OrdinalIgnoreCase));
            RepoCombo.ToolTip = string.Join("\n", _repos.Select(r => r.Root));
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

        _focus = item.IsAll || _repos.Count <= 1 ? null : RepoFor(item.Path);
        await RefreshAsync();
    }

    private async void OnBranchComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingCombos || ActiveRepos.Count != 1 || BranchCombo.SelectedItem is not string branch)
        {
            return;
        }

        var repo = ActiveRepos[0];
        if (branch == StatusOf(repo)?.Branch || branch.StartsWith('('))
        {
            return;
        }

        await RunAsync($"Switch to {branch}", new[] { repo }, r => r.SwitchAsync(branch));
    }

    // ================================================================== tree

    private void RebuildTree()
    {
        if (_repo == null)
        {
            return;
        }

        CaptureExpansion();
        var active = ActiveRepos;
        var staged = active.Select(r => (r.Root, (IReadOnlyList<FileChange>)ApplyFilter(StatusOf(r)?.Staged))).ToList();
        var unstaged = active.Select(r => (r.Root, (IReadOnlyList<FileChange>)ApplyFilter(StatusOf(r)?.Unstaged))).ToList();
        var stashes = active.SelectMany(r => _stashes.TryGetValue(r.Root, out var list) ? list : new List<StashInfo>()).ToList();

        var nodes = new List<TreeNodeVm>();
        if (staged.Sum(g => g.Item2.Count) > 0)
        {
            nodes.Add(ChangeTreeBuilder.BuildChangesSection(SectionKind.Staged, "Staged Changes", staged, _collapsed));
        }

        nodes.Add(ChangeTreeBuilder.BuildChangesSection(SectionKind.Unstaged, "Changes", unstaged, _collapsed));
        nodes.Add(ChangeTreeBuilder.BuildStashSection(stashes, _stashesExpanded, active.Count > 1));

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

    private List<FileChange> ApplyFilter(List<FileChange>? changes)
    {
        if (changes == null)
        {
            return new List<FileChange>();
        }

        return _filter.Length == 0 ? changes : changes.Where(c => c.Path.Contains(_filter, StringComparison.OrdinalIgnoreCase)).ToList();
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

    /// <summary>Changes grouped by the repository they belong to.</summary>
    private Dictionary<GitRepo, List<FileChange>> ByRepo(IEnumerable<FileChange> changes)
    {
        var map = new Dictionary<GitRepo, List<FileChange>>();
        foreach (var group in changes.GroupBy(c => c.RepoRoot, StringComparer.OrdinalIgnoreCase))
        {
            if (RepoFor(group.Key) is { } repo)
            {
                map[repo] = group.ToList();
            }
        }

        return map;
    }

    public async Task StageNodeAsync(TreeNodeVm node)
    {
        if (node.Kind == NodeKind.Section)
        {
            var repos = ActiveRepos.Where(r => (StatusOf(r)?.Unstaged.Count ?? 0) > 0).ToList();
            await RunAsync("Stage all", repos, r => r.StageAllAsync());
            return;
        }

        var groups = ByRepo(node.CollectChanges());
        await RunAsync("Stage", groups.Keys, r => r.StageAsync(groups[r].Select(c => c.Path).Distinct()));
    }

    public async Task UnstageNodeAsync(TreeNodeVm node)
    {
        if (node.Kind == NodeKind.Section)
        {
            var repos = ActiveRepos.Where(r => (StatusOf(r)?.Staged.Count ?? 0) > 0).ToList();
            await RunAsync("Unstage all", repos, r => r.UnstageAllAsync());
            return;
        }

        var groups = ByRepo(node.CollectChanges());
        await RunAsync("Unstage", groups.Keys, r => r.UnstageAsync(
            groups[r].Select(c => c.Path).Concat(groups[r].Where(c => c.OriginalPath != null).Select(c => c.OriginalPath!)).Distinct()));
    }

    public async Task UndoNodeAsync(TreeNodeVm node)
    {
        var changes = node.CollectChanges();
        if (changes.Count == 0)
        {
            return;
        }

        var groups = ByRepo(changes);
        var multi = groups.Count > 1;
        var newFiles = changes.Count(c => c.Kind == ChangeKind.Untracked || (c.Staged && c.Kind is ChangeKind.Added or ChangeKind.Copied));
        var names = string.Join("\n", changes.Take(10).Select(c => "    " + (multi ? System.IO.Path.GetFileName(c.RepoRoot) + ": " : "") + c.Path));
        if (changes.Count > 10)
        {
            names += $"\n    ... and {changes.Count - 10} more";
        }

        var existingFiles = changes.Count - newFiles;
        var text = $"Undo changes to {changes.Count} file(s)" + (multi ? $" in {groups.Count} repositories" : "") + $"?\n\n{names}";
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
            await RunAsync("Undo changes", groups.Keys, r => r.DiscardAsync(groups[r]));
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

        var repo = RepoFor(node.RepoRoot);
        switch (node.Kind)
        {
            case NodeKind.File when repo != null:
                var full = repo.FullPath(node.Change!.Path);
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

            case NodeKind.Folder when repo != null:
            case NodeKind.Root when repo != null:
                AddStageItems(menu, node);
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Open Folder in File Explorer", () => OpenWithShell(repo.FullPath(node.RelPath)), glyph: ""));
                break;

            case NodeKind.Section when node.Section != SectionKind.Stashes:
                AddStageItems(menu, node);
                break;

            case NodeKind.Section:
                menu.Items.Add(Item("Stash All (--include-untracked)", () => _ = StashAsync(keepIndex: false), glyph: ""));
                menu.Items.Add(Item("Stash All and Keep Staged (--keep-index)", () => _ = StashAsync(keepIndex: true)));
                break;

            case NodeKind.Stash when node.Stash != null && repo != null:
                var stash = node.Stash;
                var target = new[] { repo };
                menu.Items.Add(Item("View Changes", () => StashViewRequested?.Invoke(stash), glyph: ""));
                menu.Items.Add(Item("Apply", () => _ = RunAsync("Apply stash", target, r => r.StashApplyAsync(stash.Ref))));
                menu.Items.Add(Item("Pop", () => _ = RunAsync("Pop stash", target, r => r.StashPopAsync(stash.Ref))));
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Drop...", () => _ = DropStashAsync(repo, stash), glyph: ""));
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

    private async Task DropStashAsync(GitRepo repo, StashInfo stash)
    {
        var where = _repos.Count > 1 ? $" in {repo.Name}" : "";
        var answer = MessageBox.Show(Window.GetWindow(this), $"Drop {stash.Ref}{where}?\n\n{stash.Message}\n\nThe stashed changes will be deleted.",
            "vsg - Drop stash", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
            await RunAsync("Drop stash", new[] { repo }, r => r.StashDropAsync(stash.Ref));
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
        if (ActiveRepos.Count == 1 && string.IsNullOrWhiteSpace(MessageInput.Text))
        {
            MessageInput.Text = await ActiveRepos[0].GetLastCommitMessageAsync();
        }
    }

    private void OnCommitClick(object sender, RoutedEventArgs e) => _ = CommitAsync(push: false, sync: false);

    private void OnCommitDropClick(object sender, RoutedEventArgs e)
    {
        var label = CommitLabel;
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

        if (amend && ActiveRepos.Count != 1)
        {
            ShowError("Commit", "Amend works on one repository at a time. Pick it in the repository list first.");
            return;
        }

        // "Commit Staged" commits the repositories with staged files; "Commit All (Repos)" every repository with changes.
        var anyStaged = AnyStaged;
        var targets = amend
            ? ActiveRepos.ToList()
            : ActiveRepos.Where(r => StatusOf(r) is { } s && (anyStaged ? s.Staged.Count > 0 : s.Staged.Count + s.Unstaged.Count > 0)).ToList();
        if (targets.Count == 0)
        {
            ShowError("Commit", "There are no changes to commit.");
            return;
        }

        var committed = 0;
        var label = push ? "Commit and push" : sync ? "Commit and sync" : "Commit";
        await RunAsync(label, targets, async r =>
        {
            var commit = await r.CommitAsync(message, amend, stageAll: !anyStaged);
            if (!commit.Ok)
            {
                return commit;
            }

            committed++;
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

        // Keep the message if any repository's commit failed, so it can be retried.
        if (committed == targets.Count)
        {
            MessageInput.Clear();
            AmendBox.IsChecked = false;
        }
    }

    private async Task StashAsync(bool keepIndex)
    {
        var message = MessageInput.Text;
        var targets = ReposWithChanges;
        if (targets.Count == 0)
        {
            ShowError("Stash", "There are no changes to stash.");
            return;
        }

        var ok = await RunAsync(keepIndex ? "Stash (keep staged)" : "Stash all", targets,
            r => r.StashPushAsync(includeUntracked: !keepIndex, keepIndex: keepIndex, message));
        if (ok)
        {
            MessageInput.Clear();
        }
    }

    private void OnFetch(object sender, RoutedEventArgs e) => _ = RunAsync("Fetch", ActiveRepos, r => r.FetchAsync());

    private void OnPull(object sender, RoutedEventArgs e) => _ = RunAsync("Pull", ActiveRepos, r => r.PullAsync());

    private void OnPush(object sender, RoutedEventArgs e) => _ = RunAsync("Push", ActiveRepos, r => r.PushAsync());

    private void OnSync(object sender, RoutedEventArgs e) => _ = RunAsync("Sync", ActiveRepos, r => r.SyncAsync());

    private void OnViewAllCommits(object sender, RoutedEventArgs e) => RepoBrowserRequested?.Invoke();

    private void OnMore(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreBtn, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("Refresh", RequestRefresh, "F5", glyph: ""));
        menu.Items.Add(Item("Repository Browser (branches and history)", () => RepoBrowserRequested?.Invoke(), glyph: ""));
        menu.Items.Add(Item("New Branch...", () => _ = NewBranchAsync(), glyph: ""));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Fetch", () => _ = RunAsync("Fetch", ActiveRepos, r => r.FetchAsync()), glyph: ""));
        menu.Items.Add(Item("Pull", () => _ = RunAsync("Pull", ActiveRepos, r => r.PullAsync()), glyph: ""));
        menu.Items.Add(Item("Push", () => _ = RunAsync("Push", ActiveRepos, r => r.PushAsync()), glyph: ""));
        menu.Items.Add(Item("Sync (Pull then Push)", () => _ = RunAsync("Sync", ActiveRepos, r => r.SyncAsync()), glyph: ""));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Open in File Explorer", () => { if (CurrentRepo != null) OpenWithShell(CurrentRepo.Root); }, glyph: ""));
        menu.Items.Add(Item("Open Command Prompt Here", OpenTerminal, glyph: ""));
        menu.Items.Add(Item("Open Repository...", () => _ = PromptOpenRepoAsync(), glyph: ""));
        menu.IsOpen = true;
    }

    private void OpenTerminal()
    {
        if (CurrentRepo != null)
        {
            Process.Start(new ProcessStartInfo("cmd.exe") { WorkingDirectory = CurrentRepo.Root, UseShellExecute = true });
        }
    }

    public void StartNewBranch() => _ = NewBranchAsync();

    private async Task NewBranchAsync()
    {
        if (ActiveRepos.Count != 1)
        {
            ShowError("New branch", "Pick one repository in the repository list first.");
            return;
        }

        var repo = ActiveRepos[0];
        var from = StatusOf(repo)?.Branch ?? "HEAD";
        var name = InputDialog.Ask(Window.GetWindow(this), "New branch", $"Create a branch in {repo.Name} from {from} and switch to it:");
        if (!string.IsNullOrWhiteSpace(name))
        {
            await RunAsync("Create branch", new[] { repo }, r => r.CreateBranchAsync(name.Trim()));
        }
    }

    // ================================================================== plumbing

    /// <summary>
    /// Runs one git operation in each repository, one after another. A failure in one repository does not stop the others;
    /// all failures are reported together, each labeled with its repository when more than one is involved.
    /// </summary>
    private async Task<bool> RunAsync(string label, IEnumerable<GitRepo> repos, Func<GitRepo, Task<GitResult>> operation)
    {
        var list = repos.ToList();
        if (list.Count == 0)
        {
            return false;
        }

        if (_busy)
        {
            StatusText.Text = "Busy - wait for the current operation to finish.";
            return false;
        }

        SetBusy(true, label + "...");
        var failures = new List<string>();
        string? firstLine = null;
        try
        {
            foreach (var repo in list)
            {
                if (list.Count > 1)
                {
                    StatusText.Text = $"{label} ({repo.Name})...";
                }

                var prefix = list.Count > 1 ? repo.Name + ":\n" : "";
                try
                {
                    var result = await operation(repo);
                    if (result.Ok)
                    {
                        firstLine ??= result.Output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                    }
                    else
                    {
                        failures.Add(prefix + (string.IsNullOrWhiteSpace(result.Message) ? "The operation failed." : result.Message));
                    }
                }
                catch (Exception ex)
                {
                    failures.Add(prefix + ex.Message);
                }
            }

            if (failures.Count == 0)
            {
                var where = list.Count > 1 ? $" ({list.Count} repositories)" : "";
                StatusText.Text = $"{label}: done{where}" + (firstLine != null && list.Count == 1 ? " - " + firstLine : "");
            }
            else
            {
                StatusText.Text = $"{label} failed";
                ShowError(label, string.Join("\n\n", failures));
            }
        }
        finally
        {
            SetBusy(false, null);
            await RefreshAsync();
        }

        return failures.Count == 0;
    }

    private void SetBusy(bool busy, string? text)
    {
        _busy = busy;
        foreach (var control in new Control[] { CommitBtn, CommitDropBtn, FetchBtn, PullBtn, PushBtn, SyncBtn, RepoCombo })
        {
            control.IsEnabled = !busy;
        }

        BranchCombo.IsEnabled = !busy && _branchSwitchAllowed;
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
