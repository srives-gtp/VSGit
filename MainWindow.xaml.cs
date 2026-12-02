using System.Windows;
using System.Windows.Input;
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

        Changes.DiffRequested += node => _ = ShowNodeDiffAsync(node);
        Changes.OpenRequested += node => _ = OpenNodeAsync(node);
        Changes.SelectionCleared += () => Diff.Clear();
        Changes.RepoOpened += OnRepoOpened;
        Changes.RepoBrowserRequested += OpenRepoBrowser;
        Changes.StashViewRequested += stash =>
        {
            if (Changes.Repo != null)
            {
                new CommitWindow(Changes.Repo, stash) { Owner = this }.Show();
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
        PreviewKeyDown += OnPreviewKeyDown;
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

        Diff.Clear("No Git repository is open. Use \"Open repository...\" in the repository list on the right.");
        await Changes.PromptOpenRepoAsync();
    }

    private void OnRepoOpened(GitRepo repo)
    {
        Title = $"vsg - {repo.Name} - {repo.Root}";
        Diff.Clear();
        _browser?.Close();
        _browser = null;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            Changes.RequestRefresh();
            e.Handled = true;
        }
    }

    private void OpenRepoBrowser()
    {
        if (Changes.Repo == null)
        {
            return;
        }

        if (_browser is { IsLoaded: true })
        {
            _browser.Activate();
            return;
        }

        _browser = new RepoBrowserWindow(Changes.Repo) { Owner = this };
        _browser.Closed += (_, _) =>
        {
            _browser = null;
            Changes.RequestRefresh();
        };
        _browser.Show();
    }

    /// <summary>Unstaged: Index vs Working tree. Staged: HEAD vs Index (Visual Studio behavior).</summary>
    private async Task ShowNodeDiffAsync(TreeNodeVm node)
    {
        var repo = Changes.Repo;
        var change = node.Change;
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
        var repo = Changes.Repo;
        var change = node.Change;
        if (repo == null || change == null)
        {
            return;
        }

        var exists = System.IO.File.Exists(repo.FullPath(change.Path));
        await Diff.ShowFileAsync(
            "open:" + node.Key,
            change.Path,
            exists ? "Working tree" : "HEAD - deleted in working tree",
            () => exists ? repo.ReadWorkingFileAsync(change.Path) : repo.GetBlobAsync("HEAD:" + (change.OriginalPath ?? change.Path)));
    }
}
