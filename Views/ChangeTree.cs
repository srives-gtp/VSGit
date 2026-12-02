using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using VSGit.Git;

namespace VSGit.Views;

public enum NodeKind
{
    Section,
    Root,
    Folder,
    File,
    Stash,
}

public enum SectionKind
{
    Unstaged,
    Staged,
    Stashes,
}

/// <summary>One row in the Git Changes tree.</summary>
public sealed class TreeNodeVm : INotifyPropertyChanged
{
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly FontFamily TextFont = new("Segoe UI");
    private static readonly Brush FolderBrush = Freeze(Color.FromRgb(0xDC, 0xB6, 0x7A));
    private static readonly Brush FileBrush = Freeze(Color.FromRgb(0xB0, 0xB0, 0xB0));
    private static readonly Brush CsBrush = Freeze(Color.FromRgb(0x6A, 0xD0, 0x8A));
    private static readonly Brush JsonBrush = Freeze(Color.FromRgb(0xE8, 0xC0, 0x6A));
    private static readonly Brush ModifiedBrush = Freeze(Color.FromRgb(0x8F, 0xD6, 0x94));
    private static readonly Brush AddedBrush = Freeze(Color.FromRgb(0x73, 0xC9, 0x91));
    private static readonly Brush DeletedBrush = Freeze(Color.FromRgb(0xF0, 0x71, 0x78));
    private static readonly Brush ConflictBrush = Freeze(Color.FromRgb(0xFF, 0xB8, 0x6C));
    private static readonly Brush OtherBrush = Freeze(Color.FromRgb(0x9C, 0xC2, 0xE8));

    private bool _isExpanded = true;
    private bool _isSelected;

    public NodeKind Kind { get; init; }
    public SectionKind Section { get; init; }
    public string Name { get; set; } = "";
    public string Key { get; set; } = "";
    public string RelPath { get; set; } = "";
    public FileChange? Change { get; init; }
    public StashInfo? Stash { get; init; }

    /// <summary>Repository this row belongs to (empty for section headers).</summary>
    public string RepoRoot { get; init; } = "";

    public int Depth { get; set; }
    public ObservableCollection<TreeNodeVm> Children { get; } = new();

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

    // --- display -------------------------------------------------------------

    public bool HasGlyph => Kind != NodeKind.Section;

    public string GlyphText => Kind switch
    {
        NodeKind.Root => "",
        NodeKind.Folder => "",
        NodeKind.Stash => "",
        NodeKind.File => FileGlyph(Name).Text,
        _ => "",
    };

    public FontFamily GlyphFont => Kind == NodeKind.File && FileGlyph(Name).IsText ? TextFont : IconFont;

    public Brush GlyphBrush => Kind switch
    {
        NodeKind.Folder => FolderBrush,
        NodeKind.Root => FileBrush,
        NodeKind.File => FileGlyph(Name).Brush,
        _ => FileBrush,
    };

    public FontWeight Weight => Kind == NodeKind.Section ? FontWeights.SemiBold : FontWeights.Normal;

    public string StatusLetter => Change?.Letter ?? "";

    public Brush StatusBrush => Change?.Kind switch
    {
        ChangeKind.Modified => ModifiedBrush,
        ChangeKind.Added or ChangeKind.Untracked or ChangeKind.Copied => AddedBrush,
        ChangeKind.Deleted => DeletedBrush,
        ChangeKind.Conflicted => ConflictBrush,
        _ => OtherBrush,
    };

    public string? ToolTipText => Kind switch
    {
        NodeKind.File => $"{Change!.Path}\n{Change.Description}",
        NodeKind.Folder or NodeKind.Root => RelPath.Length == 0 ? Name : RelPath,
        NodeKind.Stash => Stash?.Message,
        _ => null,
    };

    private bool IsWorkSection => Section is SectionKind.Unstaged or SectionKind.Staged;

    private bool IsChangeRow => Kind is NodeKind.File or NodeKind.Folder or NodeKind.Root or NodeKind.Section;

    public bool ShowUndo => IsWorkSection && IsChangeRow && Children.Count + (Change != null ? 1 : 0) > 0;

    public bool ShowStage => Section == SectionKind.Unstaged && IsChangeRow && (Kind != NodeKind.Section || Children.Count > 0);

    public bool ShowUnstage => Section == SectionKind.Staged && IsChangeRow && (Kind != NodeKind.Section || Children.Count > 0);

    /// <summary>All file changes at or below this node.</summary>
    public List<FileChange> CollectChanges()
    {
        var list = new List<FileChange>();
        Collect(this, list);
        return list;

        static void Collect(TreeNodeVm n, List<FileChange> acc)
        {
            if (n.Change != null)
            {
                acc.Add(n.Change);
            }

            foreach (var c in n.Children)
            {
                Collect(c, acc);
            }
        }
    }

    public IEnumerable<TreeNodeVm> SelfAndDescendants()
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

    private static (string Text, bool IsText, Brush Brush) FileGlyph(string name)
    {
        var ext = System.IO.Path.GetExtension(name).ToLowerInvariant();
        return ext switch
        {
            ".cs" => ("C#", true, CsBrush),
            ".json" => ("{}", true, JsonBrush),
            ".js" or ".ts" => ("JS", true, JsonBrush),
            ".xml" or ".csproj" or ".xaml" or ".config" or ".props" or ".targets" => ("", false, OtherBrush),
            _ => ("", false, FileBrush),
        };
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

public static class ChangeTreeBuilder
{
    /// <summary>One section ("Changes", "Staged Changes") with one root row per repository that has files in it.</summary>
    public static TreeNodeVm BuildChangesSection(SectionKind section, string title, IReadOnlyList<(string RepoRoot, IReadOnlyList<FileChange> Files)> groups, ISet<string> collapsed)
    {
        var sectionNode = new TreeNodeVm
        {
            Kind = NodeKind.Section,
            Section = section,
            Name = $"{title} ({groups.Sum(g => g.Files.Count)})",
            Key = "S:" + section,
            Depth = 0,
        };

        foreach (var (repoRoot, files) in groups.Where(g => g.Files.Count > 0))
        {
            var root = new TreeNodeVm { Kind = NodeKind.Root, Section = section, Name = repoRoot, RelPath = "", RepoRoot = repoRoot };
            var folders = new Dictionary<string, TreeNodeVm>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                var segments = file.Path.Split('/');
                var parent = root;
                var acc = "";
                for (var i = 0; i < segments.Length - 1; i++)
                {
                    acc = acc.Length == 0 ? segments[i] : acc + "/" + segments[i];
                    if (!folders.TryGetValue(acc, out var folder))
                    {
                        folder = new TreeNodeVm { Kind = NodeKind.Folder, Section = section, Name = segments[i], RelPath = acc, RepoRoot = repoRoot };
                        folders[acc] = folder;
                        parent.Children.Add(folder);
                    }

                    parent = folder;
                }

                parent.Children.Add(new TreeNodeVm { Kind = NodeKind.File, Section = section, Name = segments[^1], RelPath = file.Path, Change = file, RepoRoot = repoRoot });
            }

            Compress(root);
            Sort(root);
            Finish(root, section, repoRoot, 1);
            sectionNode.Children.Add(root);
        }

        ApplyExpansion(sectionNode, collapsed);
        return sectionNode;
    }

    /// <param name="showRepoName">Prefix each stash with its repository name (several repositories shown).</param>
    public static TreeNodeVm BuildStashSection(IReadOnlyList<StashInfo> stashes, bool expanded, bool showRepoName)
    {
        var sectionNode = new TreeNodeVm
        {
            Kind = NodeKind.Section,
            Section = SectionKind.Stashes,
            Name = $"Stashes ({stashes.Count})",
            Key = "S:" + SectionKind.Stashes,
            Depth = 0,
        };
        foreach (var s in stashes)
        {
            sectionNode.Children.Add(new TreeNodeVm
            {
                Kind = NodeKind.Stash,
                Section = SectionKind.Stashes,
                Name = (showRepoName ? $"[{System.IO.Path.GetFileName(s.RepoRoot)}] " : "") + $"{s.Ref}: {s.Message}",
                Key = "T:" + s.RepoRoot + "|" + s.Ref + ":" + s.Message,
                Stash = s,
                RepoRoot = s.RepoRoot,
                Depth = 1,
            });
        }

        sectionNode.IsExpanded = expanded;
        return sectionNode;
    }

    private static void ApplyExpansion(TreeNodeVm section, ISet<string> collapsed)
    {
        foreach (var node in section.SelfAndDescendants())
        {
            node.IsExpanded = !collapsed.Contains(node.Key);
        }
    }

    /// <summary>Merges single-child folder chains into one row ("Gtpx.Cloud.Services\Publish").</summary>
    private static void Compress(TreeNodeVm node)
    {
        foreach (var child in node.Children.Where(c => c.Kind == NodeKind.Folder))
        {
            while (child.Children.Count == 1 && child.Children[0].Kind == NodeKind.Folder)
            {
                var only = child.Children[0];
                child.Name = child.Name + "\\" + only.Name;
                child.RelPath = only.RelPath;
                child.Children.Clear();
                foreach (var grandChild in only.Children)
                {
                    child.Children.Add(grandChild);
                }
            }

            Compress(child);
        }
    }

    private static void Sort(TreeNodeVm node)
    {
        var ordered = node.Children
            .OrderBy(c => c.Kind == NodeKind.File ? 1 : 0)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        node.Children.Clear();
        foreach (var c in ordered)
        {
            node.Children.Add(c);
            Sort(c);
        }
    }

    private static void Finish(TreeNodeVm node, SectionKind section, string repoRoot, int depth)
    {
        node.Depth = depth;
        node.Key = node.Kind == NodeKind.File ? $"{section}:{repoRoot}|{node.RelPath}" : $"{section}:{repoRoot}|{node.RelPath}/";
        foreach (var c in node.Children)
        {
            Finish(c, section, repoRoot, depth + 1);
        }
    }
}
