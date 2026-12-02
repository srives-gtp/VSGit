using System.IO;
using VSGit.Util;

namespace VSGit.Git;

/// <summary>All git operations for one repository. Each method maps to plain git commands.</summary>
public sealed class GitRepo
{
    private const int PathChunk = 100;
    private const string DateFormat = "--date=format-local:%m/%d/%Y %I:%M:%S %p";

    public GitRepo(string root)
    {
        Root = root;
    }

    public string Root { get; }

    public string Name => System.IO.Path.GetFileName(Root.TrimEnd('\\', '/'));

    public static async Task<string?> FindRootAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return null;
        }

        var r = await GitRunner.RunAsync(path, "rev-parse", "--show-toplevel");
        if (!r.Ok)
        {
            return null;
        }

        var top = r.Output.Trim();
        return top.Length == 0 ? null : System.IO.Path.GetFullPath(top);
    }

    /// <summary>
    /// Other Git repositories this one works with, found the way Visual Studio finds them: projects listed in the
    /// solution files (*.sln, *.slnx) at the repository root that live outside it (e.g. Stratus.sln lists
    /// ..\Gtp.Common\... projects, so Gtp.Common is a related repository). Returns their root folders.
    /// </summary>
    public static async Task<List<string>> FindRelatedRepoRootsAsync(string root)
    {
        var projectDirs = await Task.Run(() => CollectOutsideProjectDirs(root));
        var related = new List<string>();
        foreach (var dir in projectDirs)
        {
            // One git call per repository, not per project: skip folders inside a repository already found.
            if (related.Any(r => IsSameOrUnder(dir, r)))
            {
                continue;
            }

            var top = await FindRootAsync(dir);
            if (top != null && !string.Equals(top, root, StringComparison.OrdinalIgnoreCase) &&
                !related.Contains(top, StringComparer.OrdinalIgnoreCase))
            {
                related.Add(top);
            }
        }

        return related.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> CollectOutsideProjectDirs(string root)
    {
        var dirs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> solutions;
        try
        {
            solutions = Directory.EnumerateFiles(root, "*.sln").Concat(Directory.EnumerateFiles(root, "*.slnx")).ToList();
        }
        catch
        {
            return new List<string>();
        }

        var slnProject = new System.Text.RegularExpressions.Regex("Project\\(\"\\{[^}]+\\}\"\\)\\s*=\\s*\"[^\"]*\",\\s*\"([^\"]+)\"");
        var slnxProject = new System.Text.RegularExpressions.Regex("<Project\\s+Path=\"([^\"]+)\"");
        foreach (var solution in solutions)
        {
            string text;
            try
            {
                text = File.ReadAllText(solution);
            }
            catch
            {
                continue;
            }

            var regex = solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? slnxProject : slnProject;
            foreach (System.Text.RegularExpressions.Match m in regex.Matches(text))
            {
                var relative = m.Groups[1].Value;
                if (System.IO.Path.GetExtension(relative).Length == 0)
                {
                    continue; // solution folder, not a project
                }

                try
                {
                    var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative)));
                    if (dir != null && !IsSameOrUnder(dir, root) && Directory.Exists(dir))
                    {
                        dirs.Add(dir);
                    }
                }
                catch
                {
                    // malformed path in a solution file
                }
            }
        }

        return dirs.ToList();
    }

    private static bool IsSameOrUnder(string path, string folder) =>
        string.Equals(path.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    public string FullPath(string relPath) => System.IO.Path.Combine(Root, relPath.Replace('/', '\\'));

    private Task<GitResult> Git(params string[] args) => GitRunner.RunAsync(Root, args);

    private Task<GitResult> Git(IEnumerable<string> args) => GitRunner.RunAsync(Root, args);

    // ---------------------------------------------------------------- status / refs

    public async Task<StatusInfo> GetStatusAsync()
    {
        var r = await Git("status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all");
        if (!r.Ok)
        {
            throw new GitException(r.Message);
        }

        return ParseStatus(r.Output, Root);
    }

    internal static StatusInfo ParseStatus(string output, string root)
    {
        var info = new StatusInfo();
        var entries = output.Split('\0');
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            if (e.Length == 0)
            {
                continue;
            }

            if (e.StartsWith("# ", StringComparison.Ordinal))
            {
                ParseHeader(info, e);
            }
            else if (e[0] == '1')
            {
                // 1 XY sub mH mI mW hH hI path
                var f = e.Split(' ', 9);
                AddChange(info, f[1], f[8], null, root);
            }
            else if (e[0] == '2')
            {
                // 2 XY sub mH mI mW hH hI Xscore path \0 origPath
                var f = e.Split(' ', 10);
                var orig = i + 1 < entries.Length ? entries[++i] : null;
                AddChange(info, f[1], f[9], orig, root);
            }
            else if (e[0] == 'u')
            {
                // u XY sub m1 m2 m3 mW h1 h2 h3 path
                var f = e.Split(' ', 11);
                info.Unstaged.Add(new FileChange { Path = f[10], Kind = ChangeKind.Conflicted, RepoRoot = root });
            }
            else if (e[0] == '?')
            {
                info.Unstaged.Add(new FileChange { Path = e[2..], Kind = ChangeKind.Untracked, RepoRoot = root });
            }
        }

        return info;
    }

    private static void ParseHeader(StatusInfo info, string e)
    {
        if (e.StartsWith("# branch.head ", StringComparison.Ordinal))
        {
            var head = e["# branch.head ".Length..];
            info.Detached = head == "(detached)";
            info.Branch = info.Detached ? null : head;
        }
        else if (e.StartsWith("# branch.upstream ", StringComparison.Ordinal))
        {
            info.Upstream = e["# branch.upstream ".Length..];
        }
        else if (e.StartsWith("# branch.ab ", StringComparison.Ordinal))
        {
            var parts = e["# branch.ab ".Length..].Split(' ');
            if (parts.Length == 2)
            {
                _ = int.TryParse(parts[0].TrimStart('+'), out var ahead);
                _ = int.TryParse(parts[1].TrimStart('-'), out var behind);
                info.Ahead = ahead;
                info.Behind = behind;
            }
        }
    }

    private static void AddChange(StatusInfo info, string xy, string path, string? orig, string root)
    {
        var x = xy[0];
        var y = xy[1];
        if (x != '.')
        {
            var kind = KindFromCode(x);
            info.Staged.Add(new FileChange
            {
                Path = path,
                Kind = kind,
                Staged = true,
                RepoRoot = root,
                OriginalPath = kind is ChangeKind.Renamed or ChangeKind.Copied ? orig : null,
            });
        }

        if (y != '.')
        {
            info.Unstaged.Add(new FileChange { Path = path, Kind = KindFromCode(y), RepoRoot = root });
        }
    }

    private static ChangeKind KindFromCode(char c) => c switch
    {
        'M' => ChangeKind.Modified,
        'A' => ChangeKind.Added,
        'D' => ChangeKind.Deleted,
        'R' => ChangeKind.Renamed,
        'C' => ChangeKind.Copied,
        'T' => ChangeKind.TypeChanged,
        _ => ChangeKind.Modified,
    };

    public async Task<List<string>> GetLocalBranchesAsync()
    {
        var r = await Git("for-each-ref", "--format=%(refname:short)", "refs/heads");
        return r.Ok ? SplitLines(r.Output).OrderBy(b => b, StringComparer.OrdinalIgnoreCase).ToList() : new List<string>();
    }

    public async Task<List<RefInfo>> GetRefsAsync()
    {
        var r = await Git("for-each-ref", "--format=%(refname)%09%(HEAD)%09%(objectname)", "refs/heads", "refs/remotes", "refs/tags");
        var list = new List<RefInfo>();
        if (!r.Ok)
        {
            return list;
        }

        foreach (var line in SplitLines(r.Output))
        {
            var f = line.Split('\t');
            var full = f[0];
            var isHead = f.Length > 1 && f[1].Trim() == "*";
            var sha = f.Length > 2 ? f[2].Trim() : "";
            if (full.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            list.Add(new RefInfo(full, ShortRefName(full), isHead, sha));
        }

        return list;
    }

    public static string ShortRefName(string full)
    {
        foreach (var prefix in new[] { "refs/heads/", "refs/remotes/", "refs/tags/" })
        {
            if (full.StartsWith(prefix, StringComparison.Ordinal))
            {
                return full[prefix.Length..];
            }
        }

        return full;
    }

    public async Task<List<StashInfo>> GetStashesAsync()
    {
        var r = await Git("stash", "list", "--format=%gd%x1f%s");
        var list = new List<StashInfo>();
        if (!r.Ok)
        {
            return list;
        }

        foreach (var line in SplitLines(r.Output))
        {
            var f = line.Split('\x1f', 2);
            list.Add(new StashInfo(f[0], f.Length > 1 ? f[1] : "", Root));
        }

        return list;
    }

    private async Task<string?> DefaultRemoteAsync()
    {
        var r = await Git("remote");
        if (!r.Ok)
        {
            return null;
        }

        var remotes = SplitLines(r.Output).ToList();
        return remotes.Contains("origin") ? "origin" : remotes.FirstOrDefault();
    }

    // ---------------------------------------------------------------- file content

    /// <summary>Content of a blob, e.g. "HEAD:path", ":path" (index), "sha:path". Null when it does not exist.</summary>
    public async Task<byte[]?> GetBlobAsync(string spec)
    {
        var (code, bytes, _) = await GitRunner.RunRawAsync(Root, new[] { "show", spec });
        return code == 0 ? bytes : null;
    }

    public Task<byte[]?> ReadWorkingFileAsync(string relPath)
    {
        var full = FullPath(relPath);
        return Task.Run(() => File.Exists(full) ? File.ReadAllBytes(full) : null);
    }

    public async Task<string> GetLastCommitMessageAsync()
    {
        var r = await Git("log", "-1", "--format=%B");
        return r.Ok ? r.Output.TrimEnd() : "";
    }

    // ---------------------------------------------------------------- staging

    public Task<GitResult> StageAsync(IEnumerable<string> paths) => RunChunkedAsync(new[] { "add", "-A", "--" }, paths);

    public Task<GitResult> StageAllAsync() => Git("add", "-A");

    public async Task<GitResult> UnstageAsync(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        var r = await RunChunkedAsync(new[] { "restore", "--staged", "--" }, list);
        if (!r.Ok && await IsUnbornAsync())
        {
            // No commit yet: there is no HEAD to restore from.
            r = await RunChunkedAsync(new[] { "rm", "--cached", "-q", "-r", "--" }, list);
        }

        return r;
    }

    public async Task<GitResult> UnstageAllAsync()
    {
        if (await IsUnbornAsync())
        {
            return await Git("rm", "--cached", "-q", "-r", "--", ".");
        }

        return await Git("restore", "--staged", "--", ".");
    }

    private async Task<bool> IsUnbornAsync() => !(await Git("rev-parse", "--verify", "-q", "HEAD")).Ok;

    /// <summary>
    /// Undo changes. Tracked files are restored with git; new (untracked or newly added) files are moved to the
    /// Recycle Bin rather than deleted, so an accidental undo can be recovered.
    /// </summary>
    public async Task<GitResult> DiscardAsync(IReadOnlyCollection<FileChange> changes)
    {
        if (changes.Any(c => c.Kind == ChangeKind.Conflicted))
        {
            return GitResult.Fail("Files with merge conflicts cannot be undone here. Resolve or abort the merge first.");
        }

        var unstagedTracked = changes.Where(c => !c.Staged && c.Kind != ChangeKind.Untracked).Select(c => c.Path).ToList();
        var untracked = changes.Where(c => !c.Staged && c.Kind == ChangeKind.Untracked).Select(c => c.Path).ToList();
        var stagedExisting = changes.Where(c => c.Staged && c.Kind != ChangeKind.Added && c.Kind != ChangeKind.Copied).ToList();
        var stagedNew = changes.Where(c => c.Staged && c.Kind is ChangeKind.Added or ChangeKind.Copied).Select(c => c.Path).ToList();

        if (unstagedTracked.Count > 0)
        {
            var r = await RunChunkedAsync(new[] { "restore", "--" }, unstagedTracked);
            if (!r.Ok)
            {
                return r;
            }
        }

        if (stagedExisting.Count > 0)
        {
            var paths = stagedExisting.Select(c => c.Path)
                .Concat(stagedExisting.Where(c => c.OriginalPath != null).Select(c => c.OriginalPath!))
                .Distinct().ToList();
            var r = await RunChunkedAsync(new[] { "restore", "--source=HEAD", "--staged", "--worktree", "--" }, paths);
            if (!r.Ok)
            {
                return r;
            }
        }

        if (stagedNew.Count > 0)
        {
            var r = await RunChunkedAsync(new[] { "rm", "--cached", "-q", "--" }, stagedNew);
            if (!r.Ok)
            {
                return r;
            }

            untracked.AddRange(stagedNew);
        }

        if (untracked.Count > 0)
        {
            var files = untracked.Select(FullPath).Where(File.Exists).ToList();
            if (files.Count > 0 && !RecycleBin.Send(files))
            {
                return GitResult.Fail("Could not move new files to the Recycle Bin.");
            }
        }

        return GitResult.Success();
    }

    // ---------------------------------------------------------------- commit / sync

    public async Task<GitResult> CommitAsync(string message, bool amend, bool stageAll)
    {
        if (stageAll)
        {
            var add = await Git("add", "-A");
            if (!add.Ok)
            {
                return add;
            }
        }

        var args = new List<string> { "commit" };
        if (amend)
        {
            args.Add("--amend");
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            if (!amend)
            {
                return GitResult.Fail("Enter a commit message.");
            }

            args.Add("--no-edit");
        }
        else
        {
            args.Add("-m");
            args.Add(message.Trim());
        }

        return await Git(args);
    }

    public async Task<GitResult> PushAsync()
    {
        var status = await GetStatusAsync();
        if (status.Detached || status.Branch == null)
        {
            return GitResult.Fail("HEAD is detached; switch to a branch before pushing.");
        }

        if (status.Upstream != null)
        {
            return await Git("push");
        }

        var remote = await DefaultRemoteAsync();
        if (remote == null)
        {
            return GitResult.Fail("This repository has no remote to push to.");
        }

        return await Git("push", "--set-upstream", remote, status.Branch);
    }

    public Task<GitResult> PullAsync() => Git("pull");

    public Task<GitResult> FetchAsync() => Git("fetch", "--all", "--prune");

    public async Task<GitResult> SyncAsync()
    {
        var status = await GetStatusAsync();
        if (status.Upstream != null)
        {
            var pull = await PullAsync();
            if (!pull.Ok)
            {
                return pull;
            }
        }

        return await PushAsync();
    }

    // ---------------------------------------------------------------- branches

    public Task<GitResult> SwitchAsync(string branch) => Git("switch", branch);

    public async Task<GitResult> SwitchToRefAsync(RefInfo r)
    {
        if (r.IsLocal)
        {
            return await SwitchAsync(r.ShortName);
        }

        if (r.IsRemote)
        {
            var slash = r.ShortName.IndexOf('/');
            var local = slash >= 0 ? r.ShortName[(slash + 1)..] : r.ShortName;
            var exists = (await GetLocalBranchesAsync()).Contains(local);
            return exists ? await SwitchAsync(local) : await Git("switch", "--track", r.ShortName);
        }

        return await Git("switch", "--detach", r.ShortName);
    }

    public Task<GitResult> CreateBranchAsync(string name, string? startPoint = null) =>
        startPoint == null ? Git("switch", "-c", name) : Git("switch", "-c", name, startPoint);

    // ---------------------------------------------------------------- stash

    public Task<GitResult> StashPushAsync(bool includeUntracked, bool keepIndex, string? message)
    {
        var args = new List<string> { "stash", "push" };
        if (includeUntracked)
        {
            args.Add("--include-untracked");
        }

        if (keepIndex)
        {
            args.Add("--keep-index");
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            args.Add("-m");
            args.Add(message.Trim());
        }

        return Git(args);
    }

    public Task<GitResult> StashApplyAsync(string stashRef) => Git("stash", "apply", stashRef);

    public Task<GitResult> StashPopAsync(string stashRef) => Git("stash", "pop", stashRef);

    public Task<GitResult> StashDropAsync(string stashRef) => Git("stash", "drop", stashRef);

    public async Task<List<FileChange>> GetStashFilesAsync(string stashRef)
    {
        var r = await Git("stash", "show", "--name-status", "-z", "--include-untracked", stashRef);
        return r.Ok ? ParseNameStatus(r.Output) : new List<FileChange>();
    }

    // ---------------------------------------------------------------- history

    public async Task<List<CommitInfo>> GetLogAsync(string revision, int max)
    {
        var r = await Git("log", revision, "-n", max.ToString(), DateFormat, "--format=%H%x1f%h%x1f%an%x1f%ad%x1f%s%x1e", "--");
        var list = new List<CommitInfo>();
        if (!r.Ok)
        {
            return list;
        }

        foreach (var record in r.Output.Split('\x1e'))
        {
            var rec = record.Trim('\n', '\r');
            if (rec.Length == 0)
            {
                continue;
            }

            var f = rec.Split('\x1f');
            if (f.Length < 5)
            {
                continue;
            }

            list.Add(new CommitInfo { Sha = f[0], ShortSha = f[1], Author = f[2], Date = f[3], Subject = f[4] });
        }

        return list;
    }

    public async Task<HashSet<string>> GetRevListAsync(string range)
    {
        var r = await Git("rev-list", range, "--");
        return r.Ok ? SplitLines(r.Output).ToHashSet() : new HashSet<string>();
    }

    public async Task<string> GetCommitHeaderAsync(string sha)
    {
        var r = await Git("show", "-s", DateFormat, "--format=Commit:  %H%nAuthor:  %an <%ae>%nDate:    %ad%n%n%B", sha);
        return r.Ok ? r.Output.TrimEnd() : r.Message;
    }

    public async Task<string?> GetFirstParentAsync(string sha)
    {
        var r = await Git("rev-list", "--parents", "-n", "1", sha);
        if (!r.Ok)
        {
            return null;
        }

        var parts = r.Output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? parts[1] : null;
    }

    public async Task<List<FileChange>> GetCommitFilesAsync(string sha)
    {
        var parent = await GetFirstParentAsync(sha);
        var r = parent != null
            ? await Git("diff", "--name-status", "-z", "-M", parent, sha)
            : await Git("diff-tree", "--root", "--no-commit-id", "-r", "-M", "--name-status", "-z", sha);
        return r.Ok ? ParseNameStatus(r.Output) : new List<FileChange>();
    }

    private static List<FileChange> ParseNameStatus(string output)
    {
        var list = new List<FileChange>();
        var t = output.Split('\0');
        for (var i = 0; i < t.Length; i++)
        {
            var status = t[i];
            if (status.Length == 0)
            {
                continue;
            }

            var code = status[0];
            if ((code == 'R' || code == 'C') && i + 2 < t.Length)
            {
                list.Add(new FileChange { Kind = KindFromCode(code), OriginalPath = t[i + 1], Path = t[i + 2] });
                i += 2;
            }
            else if (i + 1 < t.Length)
            {
                list.Add(new FileChange { Kind = KindFromCode(code), Path = t[i + 1] });
                i += 1;
            }
        }

        return list;
    }

    // ---------------------------------------------------------------- helpers

    private async Task<GitResult> RunChunkedAsync(string[] prefix, IEnumerable<string> paths)
    {
        var list = paths.ToList();
        var last = GitResult.Success();
        for (var i = 0; i < list.Count; i += PathChunk)
        {
            last = await Git(prefix.Concat(list.Skip(i).Take(PathChunk)));
            if (!last.Ok)
            {
                return last;
            }
        }

        return last;
    }

    private static IEnumerable<string> SplitLines(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);
}
