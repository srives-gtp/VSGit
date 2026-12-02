using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using VSGit.Git;

namespace VSGit.Views;

public sealed class CommitFileVm
{
    public required FileChange Change { get; init; }
    public string FileName => System.IO.Path.GetFileName(Change.Path);
    public string Folder => System.IO.Path.GetDirectoryName(Change.Path.Replace('/', '\\')) ?? "";
    public string Letter => Change.Letter;
    public Brush LetterBrush => new TreeNodeVm { Change = Change }.StatusBrush;
    public string ToolTip => $"{Change.Path}\n{Change.Description}";
}

/// <summary>Files changed by one commit (or one stash), with the diff shown inline.</summary>
public partial class CommitWindow : Window
{
    private readonly GitRepo _repo;
    private readonly string? _sha;
    private readonly StashInfo? _stash;
    private string? _parent;

    public CommitWindow(GitRepo repo, string sha)
    {
        InitializeComponent();
        _repo = repo;
        _sha = sha;
        Title = $"Commit {sha[..Math.Min(8, sha.Length)]} - {repo.Name}";
        Loaded += async (_, _) => await LoadAsync();
    }

    public CommitWindow(GitRepo repo, StashInfo stash)
    {
        InitializeComponent();
        _repo = repo;
        _stash = stash;
        Title = $"{stash.Ref} - {repo.Name}";
        Loaded += async (_, _) => await LoadAsync();
    }

    private async Task LoadAsync()
    {
        List<FileChange> files;
        if (_stash != null)
        {
            HeaderText.Text = $"{_stash.Ref}\n{_stash.Message}";
            files = await _repo.GetStashFilesAsync(_stash.Ref);
        }
        else
        {
            var headerTask = _repo.GetCommitHeaderAsync(_sha!);
            var parentTask = _repo.GetFirstParentAsync(_sha!);
            var filesTask = _repo.GetCommitFilesAsync(_sha!);
            await Task.WhenAll(headerTask, parentTask, filesTask);
            HeaderText.Text = headerTask.Result;
            _parent = parentTask.Result;
            files = filesTask.Result;
        }

        FilesTitle.Text = files.Count == 1 ? "1 changed file" : $"{files.Count} changed files";
        FileList.ItemsSource = files.Select(f => new CommitFileVm { Change = f }).ToList();
        if (files.Count > 0)
        {
            FileList.SelectedIndex = 0;
        }
        else
        {
            Diff.Clear("No file changes.");
        }
    }

    private Task<byte[]?> LoadBefore(FileChange c)
    {
        if (c.Kind is ChangeKind.Added or ChangeKind.Untracked)
        {
            return Task.FromResult<byte[]?>(null);
        }

        var path = c.OriginalPath ?? c.Path;
        if (_stash != null)
        {
            return _repo.GetBlobAsync($"{_stash.Ref}^1:{path}");
        }

        return _parent == null ? Task.FromResult<byte[]?>(null) : _repo.GetBlobAsync($"{_parent}:{path}");
    }

    private async Task<byte[]?> LoadAfter(FileChange c)
    {
        if (c.Kind == ChangeKind.Deleted)
        {
            return null;
        }

        if (_stash != null)
        {
            // Untracked files of a stash live in its third parent.
            return await _repo.GetBlobAsync($"{_stash.Ref}:{c.Path}") ?? await _repo.GetBlobAsync($"{_stash.Ref}^3:{c.Path}");
        }

        return await _repo.GetBlobAsync($"{_sha}:{c.Path}");
    }

    private string BeforeLabel => _stash != null ? "before stash" : _parent != null ? _parent[..8] : "none";

    private string AfterLabel => _stash != null ? _stash.Ref : _sha![..Math.Min(8, _sha!.Length)];

    private void ShowDiff(CommitFileVm vm)
    {
        var c = vm.Change;
        _ = Diff.ShowDiffAsync(new DiffRequest
        {
            Key = "c:" + c.Path,
            FilePath = c.Path,
            LeftLabel = BeforeLabel,
            RightLabel = AfterLabel,
            LoadLeft = () => LoadBefore(c),
            LoadRight = () => LoadAfter(c),
        });
    }

    private void OnFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is CommitFileVm vm)
        {
            ShowDiff(vm);
        }
    }

    private void OnFileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FileList.SelectedItem is CommitFileVm vm)
        {
            ShowDiff(vm);
        }
    }

    private void OnFileContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var menu = FileList.ContextMenu!;
        menu.Items.Clear();
        if (FileList.SelectedItem is not CommitFileVm vm)
        {
            e.Handled = true;
            return;
        }

        var c = vm.Change;
        menu.Items.Add(GitChangesPanel.Item("Open", () =>
            _ = Diff.ShowFileAsync("o:" + c.Path, c.Path, c.Kind == ChangeKind.Deleted ? BeforeLabel : AfterLabel,
                () => c.Kind == ChangeKind.Deleted ? LoadBefore(c) : LoadAfter(c)), glyph: ""));
        menu.Items.Add(GitChangesPanel.Item("Compare with Previous", () => ShowDiff(vm), glyph: ""));
        menu.Items.Add(new Separator());
        menu.Items.Add(GitChangesPanel.Item("Copy Path", () => Clipboard.SetText(c.Path.Replace('/', '\\')), glyph: ""));
    }
}
