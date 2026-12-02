namespace VSGit.Git;

public enum ChangeKind
{
    Modified,
    Added,
    Deleted,
    Renamed,
    Copied,
    TypeChanged,
    Untracked,
    Conflicted,
}

public sealed class FileChange
{
    /// <summary>Repository-relative path with forward slashes.</summary>
    public required string Path { get; init; }

    /// <summary>Previous path for renames and copies.</summary>
    public string? OriginalPath { get; init; }

    public ChangeKind Kind { get; init; }

    public bool Staged { get; init; }

    /// <summary>Root folder of the repository this change belongs to (several repositories can be open at once).</summary>
    public string RepoRoot { get; init; } = "";

    public string Letter => Kind switch
    {
        ChangeKind.Modified => "M",
        ChangeKind.Added => "A",
        ChangeKind.Untracked => "A",
        ChangeKind.Deleted => "D",
        ChangeKind.Renamed => "R",
        ChangeKind.Copied => "C",
        ChangeKind.TypeChanged => "T",
        ChangeKind.Conflicted => "!",
        _ => "?",
    };

    public string Description => Kind switch
    {
        ChangeKind.Modified => "Modified",
        ChangeKind.Added => "Added",
        ChangeKind.Untracked => "New (untracked)",
        ChangeKind.Deleted => "Deleted",
        ChangeKind.Renamed => $"Renamed from {OriginalPath}",
        ChangeKind.Copied => $"Copied from {OriginalPath}",
        ChangeKind.TypeChanged => "Type changed",
        ChangeKind.Conflicted => "Merge conflict",
        _ => "",
    };
}

public sealed class StatusInfo
{
    public string? Branch { get; set; }
    public bool Detached { get; set; }
    public string? Upstream { get; set; }
    public int Ahead { get; set; }
    public int Behind { get; set; }
    public List<FileChange> Unstaged { get; } = new();
    public List<FileChange> Staged { get; } = new();
}

public sealed record StashInfo(string Ref, string Message, string RepoRoot = "");

public sealed record RefInfo(string FullName, string ShortName, bool IsHead, string Sha)
{
    public bool IsLocal => FullName.StartsWith("refs/heads/", StringComparison.Ordinal);
    public bool IsRemote => FullName.StartsWith("refs/remotes/", StringComparison.Ordinal);
    public bool IsTag => FullName.StartsWith("refs/tags/", StringComparison.Ordinal);
}

public sealed class CommitInfo
{
    public required string Sha { get; init; }
    public required string ShortSha { get; init; }
    public required string Author { get; init; }
    public required string Date { get; init; }
    public required string Subject { get; init; }
}

public sealed class GitException(string message) : Exception(message);
