using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using VSGit.Diff;
using VSGit.Util;

namespace VSGit.Views;

/// <summary>What to compare. Loaders return null when that side does not exist (new or deleted file).</summary>
public sealed class DiffRequest
{
    public required string Key { get; init; }
    public required string FilePath { get; init; }
    public required string LeftLabel { get; init; }
    public required string RightLabel { get; init; }
    public required Func<Task<byte[]?>> LoadLeft { get; init; }
    public required Func<Task<byte[]?>> LoadRight { get; init; }

    /// <summary>The Git Changes node this diff belongs to, when Stage/Undo should be offered.</summary>
    public TreeNodeVm? Node { get; init; }
}

public partial class DiffView : UserControl
{
    private readonly MappedLineNumberMargin _leftMargin = new();
    private readonly MappedLineNumberMargin _rightMargin = new();
    private readonly DiffBackgroundRenderer _leftRenderer = new();
    private readonly DiffBackgroundRenderer _rightRenderer = new();
    private readonly List<int> _blocks = new();
    private int _version;
    private string? _currentKey;
    private DiffRequest? _current;
    private string _leftInfo = "";
    private string _rightInfo = "";

    public DiffView()
    {
        InitializeComponent();
        SetupEditor(LeftEditor, _leftMargin, _leftRenderer);
        SetupEditor(RightEditor, _rightMargin, _rightRenderer);
        SetupEditor(ViewEditor, null, null);

        LeftEditor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) => SyncScroll(e, RightEditor)));
        RightEditor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) => SyncScroll(e, LeftEditor)));
        LeftEditor.TextArea.Caret.PositionChanged += (_, _) => UpdateCaretStatus(LeftEditor, _leftMargin, LeftStatus, _leftInfo);
        RightEditor.TextArea.Caret.PositionChanged += (_, _) => UpdateCaretStatus(RightEditor, _rightMargin, RightStatus, _rightInfo);
        PreviewKeyDown += OnPreviewKeyDown;
        SetToolbar(null, 0, 0, 0);
    }

    public event Action<TreeNodeVm>? StageRequested;
    public event Action<TreeNodeVm>? UnstageRequested;
    public event Action<TreeNodeVm>? UndoRequested;

    public string? CurrentKey => _currentKey;

    private static void SetupEditor(TextEditor editor, MappedLineNumberMargin? margin, DiffBackgroundRenderer? renderer)
    {
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        editor.Options.HighlightCurrentLine = true;
        editor.TextArea.TextView.CurrentLineBackground = MappedLineNumberMargin.Frozen(Color.FromArgb(0x30, 0x46, 0x46, 0x46));
        editor.TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        editor.TextArea.SelectionBrush = MappedLineNumberMargin.Frozen(Color.FromArgb(0x80, 0x26, 0x4F, 0x78));
        editor.TextArea.SelectionForeground = null;
        editor.TextArea.Caret.CaretBrush = Brushes.White;
        if (margin != null)
        {
            editor.TextArea.LeftMargins.Insert(0, margin);
        }

        if (renderer != null)
        {
            editor.TextArea.TextView.BackgroundRenderers.Add(renderer);
        }
    }

    // ------------------------------------------------------------------ public API

    public void Clear(string? message = null)
    {
        _version++;
        _currentKey = null;
        _current = null;
        DiffGrid.Visibility = Visibility.Collapsed;
        ViewGrid.Visibility = Visibility.Collapsed;
        Placeholder.Text = message ?? "Select a file in Git Changes to see its changes.";
        Placeholder.Visibility = Visibility.Visible;
        SetToolbar(null, 0, 0, 0);
        NoteText.Text = "";
    }

    public async Task ShowDiffAsync(DiffRequest request)
    {
        var version = ++_version;
        byte[]? leftBytes;
        byte[]? rightBytes;
        try
        {
            var lt = request.LoadLeft();
            var rt = request.LoadRight();
            await Task.WhenAll(lt, rt);
            leftBytes = lt.Result;
            rightBytes = rt.Result;
        }
        catch (Exception ex)
        {
            if (version == _version)
            {
                Clear("Could not load the file: " + ex.Message);
            }

            return;
        }

        if (version != _version)
        {
            return;
        }

        var sameFile = request.Key == _currentKey && DiffGrid.Visibility == Visibility.Visible;
        var keepVertical = LeftEditor.VerticalOffset;
        var keepHorizontal = LeftEditor.HorizontalOffset;
        _currentKey = request.Key;
        _current = request;

        if (TextUtil.LooksBinary(leftBytes) || TextUtil.LooksBinary(rightBytes))
        {
            ShowMessage("Binary file - no text comparison.", request);
            return;
        }

        var (leftText, leftEncoding) = TextUtil.Decode(leftBytes);
        var (rightText, rightEncoding) = TextUtil.Decode(rightBytes);
        // A final newline would otherwise show up as an extra empty line ("+2" for a one-line file).
        var leftBody = TrimFinalNewline(leftText);
        var rightBody = TrimFinalNewline(rightText);
        var model = await Task.Run(() => new SideBySideDiffBuilder(new Differ()).BuildDiffModel(leftBody, rightBody, false));
        if (version != _version)
        {
            return;
        }

        var left = BuildSide(model.OldText.Lines, isLeft: true);
        var right = BuildSide(model.NewText.Lines, isLeft: false);

        var highlighting = DarkHighlighting.ForPath(request.FilePath);
        LeftEditor.Document = new TextDocument(left.Text);
        RightEditor.Document = new TextDocument(right.Text);
        LeftEditor.SyntaxHighlighting = highlighting;
        RightEditor.SyntaxHighlighting = highlighting;
        _leftMargin.SetMap(left.Map);
        _rightMargin.SetMap(right.Map);
        _leftRenderer.Kinds = left.Kinds;
        _leftRenderer.Words = left.Words;
        _rightRenderer.Kinds = right.Kinds;
        _rightRenderer.Words = right.Words;

        var fileName = System.IO.Path.GetFileName(request.FilePath);
        LeftTitle.Text = $"{fileName} ({request.LeftLabel})" + (leftBytes == null ? " - does not exist" : "");
        RightTitle.Text = $"{fileName} ({request.RightLabel})" + (rightBytes == null ? " - does not exist" : "");
        _leftInfo = Info(leftText, leftEncoding, leftBytes != null);
        _rightInfo = Info(rightText, rightEncoding, rightBytes != null);

        ComputeBlocks(left.Kinds, right.Kinds);
        var removed = left.Kinds.Count(k => k == LineKind.Removed);
        var added = right.Kinds.Count(k => k == LineKind.Added);
        SetToolbar(request.Node, _blocks.Count, removed, added);
        NoteText.Text = _blocks.Count == 0
            ? (leftText == rightText && leftEncoding == rightEncoding ? "No differences" : "No line differences (line endings, encoding or whitespace at end of file only)")
            : "";

        Placeholder.Visibility = Visibility.Collapsed;
        ViewGrid.Visibility = Visibility.Collapsed;
        DiffGrid.Visibility = Visibility.Visible;
        LeftEditor.TextArea.TextView.Redraw();
        RightEditor.TextArea.TextView.Redraw();

        UpdateCaretStatus(LeftEditor, _leftMargin, LeftStatus, _leftInfo);
        UpdateCaretStatus(RightEditor, _rightMargin, RightStatus, _rightInfo);

        // Both panes must have laid out their new documents before scrolling, or the offset is clamped to 0.
        LeftEditor.UpdateLayout();
        RightEditor.UpdateLayout();
        await Dispatcher.InvokeAsync(() =>
        {
            if (version != _version)
            {
                return;
            }

            if (sameFile)
            {
                ScrollBoth(keepVertical, keepHorizontal);
            }
            else if (_blocks.Count > 0)
            {
                GoToBlock(_blocks[0]);
            }
            else
            {
                ScrollBoth(0, 0);
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void ScrollBoth(double vertical, double horizontal)
    {
        LeftEditor.ScrollToVerticalOffset(vertical);
        RightEditor.ScrollToVerticalOffset(vertical);
        LeftEditor.ScrollToHorizontalOffset(horizontal);
        RightEditor.ScrollToHorizontalOffset(horizontal);
    }

    /// <summary>Plain read-only view of one file (no comparison).</summary>
    public async Task ShowFileAsync(string key, string filePath, string label, Func<Task<byte[]?>> load)
    {
        var version = ++_version;
        byte[]? bytes;
        try
        {
            bytes = await load();
        }
        catch (Exception ex)
        {
            if (version == _version)
            {
                Clear("Could not load the file: " + ex.Message);
            }

            return;
        }

        if (version != _version)
        {
            return;
        }

        _currentKey = key;
        _current = null;
        if (bytes == null)
        {
            Clear("The file does not exist.");
            return;
        }

        if (TextUtil.LooksBinary(bytes))
        {
            Clear("Binary file - cannot display.");
            return;
        }

        var (text, encoding) = TextUtil.Decode(bytes);
        ViewEditor.Document = new TextDocument(text);
        ViewEditor.SyntaxHighlighting = DarkHighlighting.ForPath(filePath);
        ViewTitle.Text = $"{System.IO.Path.GetFileName(filePath)} ({label})";
        ViewStatus.Text = Info(text, encoding, true);
        SetToolbar(null, 0, 0, 0);
        ChangeCountText.Text = "";
        NoteText.Text = "Viewing file (no comparison)";
        Placeholder.Visibility = Visibility.Collapsed;
        DiffGrid.Visibility = Visibility.Collapsed;
        ViewGrid.Visibility = Visibility.Visible;
        ViewEditor.ScrollToHome();
    }

    private void ShowMessage(string message, DiffRequest request)
    {
        DiffGrid.Visibility = Visibility.Collapsed;
        ViewGrid.Visibility = Visibility.Collapsed;
        Placeholder.Text = message;
        Placeholder.Visibility = Visibility.Visible;
        _blocks.Clear();
        SetToolbar(request.Node, 0, 0, 0);
    }

    // ------------------------------------------------------------------ building

    private static (string Text, int?[] Map, LineKind[] Kinds, List<(int, int)>?[] Words) BuildSide(List<DiffPiece> lines, bool isLeft)
    {
        var sb = new StringBuilder();
        var map = new int?[lines.Count];
        var kinds = new LineKind[lines.Count];
        var words = new List<(int, int)>?[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            var piece = lines[i];
            if (i > 0)
            {
                sb.Append('\n');
            }

            if (piece.Type == ChangeType.Imaginary)
            {
                kinds[i] = LineKind.Imaginary;
                continue;
            }

            sb.Append(piece.Text);
            map[i] = piece.Position;
            kinds[i] = piece.Type switch
            {
                ChangeType.Deleted => LineKind.Removed,
                ChangeType.Inserted => LineKind.Added,
                ChangeType.Modified => isLeft ? LineKind.Removed : LineKind.Added,
                _ => LineKind.Unchanged,
            };

            if (piece.Type == ChangeType.Modified && piece.SubPieces.Count > 0)
            {
                var spans = new List<(int, int)>();
                var col = 0;
                foreach (var sub in piece.SubPieces)
                {
                    if (sub.Type == ChangeType.Imaginary)
                    {
                        continue;
                    }

                    var len = sub.Text?.Length ?? 0;
                    if (sub.Type != ChangeType.Unchanged && len > 0)
                    {
                        spans.Add((col, len));
                    }

                    col += len;
                }

                words[i] = spans;
            }
        }

        return (sb.ToString(), map, kinds, words);
    }

    private static string TrimFinalNewline(string text) =>
        text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text.EndsWith('\n') ? text[..^1] : text;

    private void ComputeBlocks(LineKind[] left, LineKind[] right)
    {
        _blocks.Clear();
        var n = Math.Min(left.Length, right.Length);
        var inBlock = false;
        for (var i = 0; i < n; i++)
        {
            var changed = left[i] != LineKind.Unchanged || right[i] != LineKind.Unchanged;
            if (changed && !inBlock)
            {
                _blocks.Add(i + 1);
            }

            inBlock = changed;
        }
    }

    private static string Info(string text, string encoding, bool exists) =>
        exists ? string.Join("   ", new[] { TextUtil.LineEnding(text), encoding }.Where(s => s.Length > 0)) : "";

    // ------------------------------------------------------------------ toolbar / navigation

    private void SetToolbar(TreeNodeVm? node, int changes, int removed, int added)
    {
        ChangeCountText.Text = changes == 1 ? "1 change" : $"{changes} changes";
        ChangeCountText.Visibility = _current != null ? Visibility.Visible : Visibility.Collapsed;
        RemovedText.Text = $"-{removed}";
        AddedText.Text = $"+{added}";
        RemovedBadge.Visibility = _current != null ? Visibility.Visible : Visibility.Collapsed;
        AddedBadge.Visibility = _current != null ? Visibility.Visible : Visibility.Collapsed;
        PrevBtn.IsEnabled = NextBtn.IsEnabled = changes > 0;

        var canAct = node?.Change != null;
        StageBtn.Visibility = canAct ? Visibility.Visible : Visibility.Collapsed;
        UndoBtn.Visibility = canAct ? Visibility.Visible : Visibility.Collapsed;
        if (canAct)
        {
            var staged = node!.Section == SectionKind.Staged;
            StageLabel.Text = staged ? "Unstage" : "Stage";
            StageGlyph.Text = staged ? "" : "";
        }
    }

    private void OnStageClick(object sender, RoutedEventArgs e)
    {
        var node = _current?.Node;
        if (node == null)
        {
            return;
        }

        if (node.Section == SectionKind.Staged)
        {
            UnstageRequested?.Invoke(node);
        }
        else
        {
            StageRequested?.Invoke(node);
        }
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        if (_current?.Node is { } node)
        {
            UndoRequested?.Invoke(node);
        }
    }

    private void OnPrevChange(object sender, RoutedEventArgs e) => MoveToChange(-1);

    private void OnNextChange(object sender, RoutedEventArgs e) => MoveToChange(+1);

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F8)
        {
            MoveToChange(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : +1);
            e.Handled = true;
        }
    }

    private void MoveToChange(int direction)
    {
        if (_blocks.Count == 0 || DiffGrid.Visibility != Visibility.Visible)
        {
            return;
        }

        var editor = RightEditor.IsKeyboardFocusWithin ? RightEditor : LeftEditor;
        var line = editor.TextArea.Caret.Line;
        int target;
        if (direction > 0)
        {
            target = _blocks.FirstOrDefault(b => b > line, _blocks[0]);
        }
        else
        {
            target = _blocks.LastOrDefault(b => b < line, _blocks[^1]);
        }

        GoToBlock(target);
    }

    private void GoToBlock(int line)
    {
        foreach (var editor in new[] { LeftEditor, RightEditor })
        {
            if (line <= editor.Document.LineCount)
            {
                editor.TextArea.Caret.Line = line;
                editor.TextArea.Caret.Column = 1;
            }
        }

        var top = Math.Min(Math.Max(1, line - 5), Math.Max(1, LeftEditor.Document.LineCount));
        var visualTop = LeftEditor.TextArea.TextView.GetVisualTopByDocumentLine(top);
        ScrollBoth(visualTop, 0);
    }

    /// <summary>
    /// Keeps the other pane at the same offset. Uses the scroll viewer's actual offsets (reported after layout) and only
    /// moves the other pane when they differ, so the two panes converge instead of echoing stale values back and forth.
    /// </summary>
    private static void SyncScroll(ScrollChangedEventArgs e, TextEditor to)
    {
        if (e.VerticalChange == 0 && e.HorizontalChange == 0)
        {
            return;
        }

        if (Math.Abs(to.VerticalOffset - e.VerticalOffset) > 0.5)
        {
            to.ScrollToVerticalOffset(e.VerticalOffset);
        }

        if (Math.Abs(to.HorizontalOffset - e.HorizontalOffset) > 0.5)
        {
            to.ScrollToHorizontalOffset(e.HorizontalOffset);
        }
    }

    private static void UpdateCaretStatus(TextEditor editor, MappedLineNumberMargin margin, TextBlock status, string info)
    {
        var caret = editor.TextArea.Caret;
        var real = margin.RealLine(caret.Line);
        var ln = real?.ToString() ?? "-";
        status.Text = $"Ln: {ln}, Ch: {caret.Column}" + (info.Length > 0 ? "   " + info : "");
    }
}
