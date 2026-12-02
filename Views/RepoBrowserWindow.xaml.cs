using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VSGit.Git;

namespace VSGit.Views;

public enum RefNodeKind
{
    Root,
    Folder,
    Local,
    Remote,
    Tag,
}

public sealed class RefNode : INotifyPropertyChanged
{
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly Brush FolderBrush = Freeze(Color.FromRgb(0xDC, 0xB6, 0x7A));
    private static readonly Brush BranchBrush = Freeze(Color.FromRgb(0xC8, 0xC8, 0xC8));
    private static readonly Brush CurrentBrush = Freeze(Color.FromRgb(0xF0, 0x71, 0x58));
    private static readonly Brush RemoteBrush = Freeze(Color.FromRgb(0x4D, 0xAA, 0xFC));

    private bool _isExpanded;
    private bool _isSelected;

    public RefNodeKind Kind { get; init; }
    public string Name { get; init; } = "";
    public RefInfo? Ref { get; init; }
    public bool IsCurrent { get; init; }
    public int Depth { get; set; }
    public ObservableCollection<RefNode> Children { get; } = new();

    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded != value) { _isExpanded = value; OnChanged(); } }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnChanged(); } }
    }

    public bool IsBranch => Kind is RefNodeKind.Local or RefNodeKind.Remote;

    public bool ShowGlyphText => !IsBranch;

    public string GlyphText => Kind switch
    {
        RefNodeKind.Root => "",
        RefNodeKind.Folder => "",
        RefNodeKind.Tag => "",
        _ => "",
    };

    public FontFamily GlyphFont => IconFont;

    public Brush GlyphBrush => Kind switch
    {
        RefNodeKind.Folder => FolderBrush,
        RefNodeKind.Remote => RemoteBrush,
        _ when IsCurrent => CurrentBrush,
        _ => BranchBrush,
    };

    public FontWeight Weight => IsCurrent ? FontWeights.SemiBold : FontWeights.Normal;

    public string? ToolTipText => Ref?.FullName;

    public RefNode GetOrAddFolder(string name)
    {
        var existing = Children.FirstOrDefault(c => c.Kind == RefNodeKind.Folder && c.Name == name);
        if (existing != null)
        {
            return existing;
        }

        var folder = new RefNode { Kind = RefNodeKind.Folder, Name = name };
        Children.Add(folder);
        return folder;
    }

    public IEnumerable<RefNode> SelfAndDescendants()
    {
        yield return this;
        foreach (var c in Children)
        {
            foreach (var d in c.SelfAndDescendants())
            {
                yield return d;
            }
        }
    }

    private static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class CommitRow
{
    private static readonly Brush Filled = new SolidColorBrush(Color.FromRgb(0x4D, 0xAA, 0xFC));
    private static readonly Brush Hollow = new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x1F));

    public required CommitInfo Commit { get; init; }
    public bool IsFirst { get; init; }
    public bool IsLast { get; init; }
    public bool IsOutgoing { get; init; }
    public string Refs { get; init; } = "";
    public bool HasRefs => Refs.Length > 0;
    public string Subject => Commit.Subject;
    public string Author => Commit.Author;
    public string Date => Commit.Date;
    public string ShortSha => Commit.ShortSha;
    public FontWeight Weight => IsOutgoing ? FontWeights.SemiBold : FontWeights.Normal;
    public Thickness LineMargin => new(0, IsFirst ? 12 : 0, 0, IsLast ? 12 : 0);
    public Brush DotFill => IsOutgoing ? Filled : Hollow;
}

/// <summary>Branches and tags on the left, the selected branch's history on the right.</summary>
public partial class RepoBrowserWindow : Window
{
    private const int MaxCommits = 2000;
    private readonly GitRepo _repo;
    private readonly ObservableCollection<RefNode> _roots = new();
    private List<RefInfo> _refs = new();
    private List<CommitRow> _rows = new();
    private StatusInfo? _status;
    private string? _selectedRef;
    private int _historyVersion;
    private bool _busy;

    public GitRepo Repo => _repo;

    public RepoBrowserWindow(GitRepo repo)
    {
        InitializeComponent();
        _repo = repo;
        RefTree.ItemsSource = _roots;
        Title = $"Git Repository - {repo.Name}";
        Loaded += async (_, _) => await ReloadAsync();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F5)
            {
                _ = ReloadAsync();
                e.Handled = true;
            }
        };
    }

    // ------------------------------------------------------------------ loading

    private async Task ReloadAsync()
    {
        var refsTask = _repo.GetRefsAsync();
        var statusTask = _repo.GetStatusAsync();
        try
        {
            await Task.WhenAll(refsTask, statusTask);
        }
        catch (Exception ex)
        {
            HistoryStatus.Text = ex.Message;
            return;
        }

        _refs = refsTask.Result;
        _status = statusTask.Result;
        var current = _status.Detached ? "detached HEAD" : _status.Branch ?? "";
        RepoTitle.Text = $"{_repo.Name} ({current})";
        BuildTree();

        _selectedRef ??= _status.Branch != null ? "refs/heads/" + _status.Branch : "HEAD";
        var node = _roots.SelectMany(r => r.SelfAndDescendants()).FirstOrDefault(n => n.Ref?.FullName == _selectedRef);
        if (node != null)
        {
            node.IsSelected = true;
        }

        await LoadHistoryAsync(_selectedRef);
    }

    private void BuildTree()
    {
        var filter = BranchFilter.Text.Trim();
        var filtering = filter.Length > 0;
        var currentBranch = _status?.Branch;
        var root = new RefNode
        {
            Kind = RefNodeKind.Root,
            Name = $"{_repo.Name} ({(_status?.Detached == true ? "detached HEAD" : currentBranch)})",
            IsExpanded = true,
        };

        foreach (var r in _refs.Where(r => !filtering || r.ShortName.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        {
            RefNode parent;
            string[] segments;
            RefNodeKind kind;
            if (r.IsLocal)
            {
                parent = root;
                segments = r.ShortName.Split('/');
                kind = RefNodeKind.Local;
            }
            else if (r.IsRemote)
            {
                var parts = r.ShortName.Split('/');
                parent = root.GetOrAddFolder("remotes/" + parts[0]);
                segments = parts.Skip(1).ToArray();
                kind = RefNodeKind.Remote;
            }
            else
            {
                parent = root.GetOrAddFolder("tags");
                segments = r.ShortName.Split('/');
                kind = RefNodeKind.Tag;
            }

            for (var i = 0; i < segments.Length - 1; i++)
            {
                parent = parent.GetOrAddFolder(segments[i]);
            }

            parent.Children.Add(new RefNode
            {
                Kind = kind,
                Name = segments.Length > 0 ? segments[^1] : r.ShortName,
                Ref = r,
                IsCurrent = r.IsLocal && r.ShortName == currentBranch,
            });
        }

        SortAndFinish(root, 0, filtering);
        _roots.Clear();
        _roots.Add(root);
    }

    private static bool SortAndFinish(RefNode node, int depth, bool expandAll)
    {
        node.Depth = depth;
        var ordered = node.Children
            .OrderBy(c => c.Name.StartsWith("remotes/", StringComparison.Ordinal) ? 2 : c.Name == "tags" && c.Kind == RefNodeKind.Folder ? 3 : 0)
            .ThenBy(c => c.Kind == RefNodeKind.Folder ? 0 : 1)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        node.Children.Clear();
        var containsCurrent = node.IsCurrent;
        foreach (var child in ordered)
        {
            node.Children.Add(child);
            containsCurrent |= SortAndFinish(child, depth + 1, expandAll);
        }

        if (node.Kind == RefNodeKind.Folder)
        {
            node.IsExpanded = expandAll || containsCurrent;
        }

        return containsCurrent;
    }

    private async Task LoadHistoryAsync(string revision)
    {
        var version = ++_historyVersion;
        HistoryStatus.Text = "Loading history...";
        var isCurrent = _status?.Branch != null && revision == "refs/heads/" + _status.Branch;
        var logTask = _repo.GetLogAsync(revision, MaxCommits);
        var outgoingTask = isCurrent && _status?.Upstream != null ? _repo.GetRevListAsync("@{u}..HEAD") : Task.FromResult(new HashSet<string>());
        await Task.WhenAll(logTask, outgoingTask);
        if (version != _historyVersion)
        {
            return;
        }

        var log = logTask.Result;
        var outgoing = outgoingTask.Result;
        var refsBySha = new Dictionary<string, List<string>>();
        foreach (var r in _refs.Where(r => r.IsLocal && r.Sha.Length > 0))
        {
            if (!refsBySha.TryGetValue(r.Sha, out var names))
            {
                refsBySha[r.Sha] = names = new List<string>();
            }

            names.Add(r.ShortName);
        }

        _rows = log.Select((c, i) => new CommitRow
        {
            Commit = c,
            IsFirst = i == 0,
            IsLast = i == log.Count - 1,
            IsOutgoing = outgoing.Contains(c.Sha),
            Refs = refsBySha.TryGetValue(c.Sha, out var names) ? string.Join(", ", names) : "",
        }).ToList();
        ApplyHistoryFilter();

        RefNameRun.Text = revision == "HEAD" ? "HEAD" : GitRepo.ShortRefName(revision);
        TrackingPanel.Visibility = isCurrent && _status?.Upstream != null ? Visibility.Visible : Visibility.Collapsed;
        IncomingText.Text = $"Incoming ({_status?.Behind ?? 0})";
        OutgoingText.Text = $"Outgoing ({_status?.Ahead ?? 0})";
        HistoryStatus.Text = _rows.Count >= MaxCommits ? $"Showing the most recent {MaxCommits} commits" : $"{_rows.Count} commits";
    }

    private void ApplyHistoryFilter()
    {
        var filter = HistoryFilter.Text.Trim();
        CommitList.ItemsSource = filter.Length == 0
            ? _rows
            : _rows.Where(r => r.Subject.Contains(filter, StringComparison.OrdinalIgnoreCase)
                               || r.Author.Contains(filter, StringComparison.OrdinalIgnoreCase)
                               || r.Commit.Sha.StartsWith(filter, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    // ------------------------------------------------------------------ events

    private void OnBranchFilterChanged(object sender, TextChangedEventArgs e)
    {
        BranchFilterHint.Visibility = BranchFilter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        BuildTree();
    }

    private void OnHistoryFilterChanged(object sender, TextChangedEventArgs e)
    {
        HistoryFilterHint.Visibility = HistoryFilter.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyHistoryFilter();
    }

    private void OnRefSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not RefNode node)
        {
            return;
        }

        var revision = node.Kind == RefNodeKind.Root ? "HEAD" : node.Ref?.FullName;
        if (revision == null || revision == _selectedRef && _rows.Count > 0)
        {
            return;
        }

        _selectedRef = revision;
        _ = LoadHistoryAsync(revision);
    }

    private void OnRefRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var d = e.OriginalSource as DependencyObject;
        while (d != null && d is not TreeViewItem)
        {
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }

        if ((d as TreeViewItem)?.DataContext is RefNode node)
        {
            node.IsSelected = true;
        }
    }

    private void OnRefDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RefTree.SelectedItem is RefNode { Ref: not null } node && node.Kind is RefNodeKind.Local or RefNodeKind.Remote)
        {
            e.Handled = true;
            _ = CheckoutAsync(node.Ref);
        }
    }

    private void OnRefContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = RefTree.ContextMenu!;
        menu.Items.Clear();
        if (RefTree.SelectedItem is not RefNode { Ref: not null } node)
        {
            e.Handled = true;
            return;
        }

        var r = node.Ref;
        menu.Items.Add(GitChangesPanel.Item("Checkout", () => _ = CheckoutAsync(r), enabled: !node.IsCurrent, glyph: ""));
        menu.Items.Add(GitChangesPanel.Item("New Branch From Here...", () => _ = NewBranchAsync(r.ShortName), glyph: ""));
        menu.Items.Add(new Separator());
        menu.Items.Add(GitChangesPanel.Item("Copy Name", () => Clipboard.SetText(r.ShortName), glyph: ""));
    }

    private void OnCommitDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CommitList.SelectedItem is CommitRow row)
        {
            new CommitWindow(_repo, row.Commit.Sha) { Owner = this }.Show();
        }
    }

    private void OnCommitContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = CommitList.ContextMenu!;
        menu.Items.Clear();
        if (CommitList.SelectedItem is not CommitRow row)
        {
            e.Handled = true;
            return;
        }

        menu.Items.Add(GitChangesPanel.Item("View Commit Details", () => new CommitWindow(_repo, row.Commit.Sha) { Owner = this }.Show(), glyph: ""));
        menu.Items.Add(GitChangesPanel.Item("New Branch From Here...", () => _ = NewBranchAsync(row.Commit.Sha), glyph: ""));
        menu.Items.Add(new Separator());
        menu.Items.Add(GitChangesPanel.Item("Copy Commit ID", () => Clipboard.SetText(row.Commit.Sha), glyph: ""));
        menu.Items.Add(GitChangesPanel.Item("Copy Message", () => Clipboard.SetText(row.Subject)));
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => _ = ReloadAsync();

    private void OnFetch(object sender, RoutedEventArgs e) => _ = RunAsync("Fetch", () => _repo.FetchAsync());

    private void OnPull(object sender, RoutedEventArgs e) => _ = RunAsync("Pull", () => _repo.PullAsync());

    private void OnPush(object sender, RoutedEventArgs e) => _ = RunAsync("Push", () => _repo.PushAsync());

    private void OnSync(object sender, RoutedEventArgs e) => _ = RunAsync("Sync", () => _repo.SyncAsync());

    // ------------------------------------------------------------------ operations

    private async Task CheckoutAsync(RefInfo r)
    {
        var answer = MessageBox.Show(this, $"Switch to {r.ShortName}?", "vsg - Checkout", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Yes && await RunAsync($"Checkout {r.ShortName}", () => _repo.SwitchToRefAsync(r)))
        {
            _selectedRef = null;
            await ReloadAsync();
        }
    }

    private async Task NewBranchAsync(string startPoint)
    {
        var name = InputDialog.Ask(this, "New branch", $"Create a branch from {startPoint} and switch to it:");
        if (!string.IsNullOrWhiteSpace(name) && await RunAsync("Create branch", () => _repo.CreateBranchAsync(name.Trim(), startPoint)))
        {
            _selectedRef = null;
            await ReloadAsync();
        }
    }

    private async Task<bool> RunAsync(string label, Func<Task<GitResult>> operation)
    {
        if (_busy)
        {
            return false;
        }

        _busy = true;
        FetchBtn.IsEnabled = PullBtn.IsEnabled = PushBtn.IsEnabled = false;
        HistoryStatus.Text = label + "...";
        Cursor = Cursors.AppStarting;
        var ok = false;
        try
        {
            var result = await operation();
            ok = result.Ok;
            if (!ok)
            {
                MessageBox.Show(this, string.IsNullOrWhiteSpace(result.Message) ? "The operation failed." : result.Message,
                    $"vsg - {label}", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, $"vsg - {label}", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _busy = false;
            FetchBtn.IsEnabled = PullBtn.IsEnabled = PushBtn.IsEnabled = true;
            Cursor = null;
            await ReloadAsync();
        }

        return ok;
    }
}
