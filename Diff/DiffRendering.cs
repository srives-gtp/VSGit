using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using ICSharpCode.AvalonEdit.Rendering;

namespace VSGit.Diff;

public enum LineKind : byte
{
    Unchanged,
    Removed,
    Added,
    Imaginary,
}

/// <summary>Line numbers for a padded diff pane: shows the real file line number, blank for padding lines.</summary>
public sealed class MappedLineNumberMargin : AbstractMargin
{
    private static readonly Brush NumberBrush = Frozen(Color.FromRgb(0x85, 0x85, 0x85));
    private int?[] _map = Array.Empty<int?>();
    private int _maxNumber = 1;

    public void SetMap(int?[] map)
    {
        _map = map;
        _maxNumber = Math.Max(1, map.Where(n => n.HasValue).Select(n => n!.Value).DefaultIfEmpty(1).Max());
        InvalidateMeasure();
        InvalidateVisual();
    }

    public int? RealLine(int documentLine) =>
        documentLine >= 1 && documentLine <= _map.Length ? _map[documentLine - 1] : null;

    protected override Size MeasureOverride(Size availableSize)
    {
        var text = MakeText(new string('9', _maxNumber.ToString(CultureInfo.InvariantCulture).Length));
        return new Size(text.Width + 14, 0);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var view = TextView;
        if (view == null || !view.VisualLinesValid)
        {
            return;
        }

        foreach (var line in view.VisualLines)
        {
            var number = RealLine(line.FirstDocumentLine.LineNumber);
            if (number == null)
            {
                continue;
            }

            var text = MakeText(number.Value.ToString(CultureInfo.InvariantCulture));
            var y = line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextTop) - view.VerticalOffset;
            dc.DrawText(text, new Point(RenderSize.Width - text.Width - 8, y));
        }
    }

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView != null)
        {
            oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
        }

        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView != null)
        {
            newTextView.VisualLinesChanged += OnVisualLinesChanged;
        }

        InvalidateVisual();
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e) => InvalidateVisual();

    private FormattedText MakeText(string s)
    {
        var family = (FontFamily)(TextView?.GetValue(TextBlock.FontFamilyProperty) ?? new FontFamily("Consolas"));
        var size = (double)(TextView?.GetValue(TextBlock.FontSizeProperty) ?? 13.0);
        return new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            size, NumberBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    internal static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

/// <summary>Paints removed / added / padding lines and the changed words inside modified lines.</summary>
public sealed class DiffBackgroundRenderer : IBackgroundRenderer
{
    private static readonly Brush RemovedLine = MappedLineNumberMargin.Frozen(Color.FromRgb(0x4B, 0x1D, 0x1D));
    private static readonly Brush AddedLine = MappedLineNumberMargin.Frozen(Color.FromRgb(0x1F, 0x3A, 0x2A));
    private static readonly Brush RemovedWord = MappedLineNumberMargin.Frozen(Color.FromRgb(0x8C, 0x2F, 0x2F));
    private static readonly Brush AddedWord = MappedLineNumberMargin.Frozen(Color.FromRgb(0x2E, 0x6B, 0x47));
    private static readonly Brush Padding = CreateHatch();

    public LineKind[] Kinds { get; set; } = Array.Empty<LineKind>();

    public List<(int Col, int Len)>?[] Words { get; set; } = Array.Empty<List<(int, int)>?>();

    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.VisualLinesValid || textView.Document == null)
        {
            return;
        }

        foreach (var visualLine in textView.VisualLines)
        {
            var docLine = visualLine.FirstDocumentLine;
            var index = docLine.LineNumber - 1;
            if (index < 0 || index >= Kinds.Length)
            {
                continue;
            }

            var kind = Kinds[index];
            var brush = kind switch
            {
                LineKind.Removed => RemovedLine,
                LineKind.Added => AddedLine,
                LineKind.Imaginary => Padding,
                _ => null,
            };
            if (brush == null)
            {
                continue;
            }

            var y = visualLine.VisualTop - textView.ScrollOffset.Y;
            drawingContext.DrawRectangle(brush, null, new Rect(0, y, Math.Max(textView.ActualWidth, 1), visualLine.Height));

            var words = index < Words.Length ? Words[index] : null;
            if (words == null || words.Count == 0)
            {
                continue;
            }

            var wordBrush = kind == LineKind.Removed ? RemovedWord : AddedWord;
            foreach (var (col, len) in words)
            {
                if (col >= docLine.Length)
                {
                    continue;
                }

                var segment = new TextSegment { StartOffset = docLine.Offset + col, Length = Math.Min(len, docLine.Length - col) };
                foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
                {
                    drawingContext.DrawRectangle(wordBrush, null, rect);
                }
            }
        }
    }

    private static Brush CreateHatch()
    {
        var geometry = new GeometryGroup();
        geometry.Children.Add(new LineGeometry(new Point(0, 8), new Point(8, 0)));
        var drawing = new GeometryDrawing(null, new Pen(new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)), 1), geometry);
        var brush = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 8, 8),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 8, 8),
            ViewboxUnits = BrushMappingMode.Absolute,
        };
        brush.Freeze();
        return brush;
    }
}

/// <summary>AvalonEdit's built-in syntax definitions, recolored for a dark background (Visual Studio dark palette).</summary>
public static class DarkHighlighting
{
    private static readonly object Gate = new();
    private static Dictionary<string, IHighlightingDefinition>? _byExtension;

    public static IHighlightingDefinition? ForPath(string path)
    {
        EnsureLoaded();
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        ext = ext switch
        {
            ".csproj" or ".vbproj" or ".vcxproj" or ".props" or ".targets" or ".config" or ".xaml" or ".resx" or ".nuspec" or ".wixproj" or ".wxs" or ".manifest" => ".xml",
            ".jsonc" => ".json",
            ".ts" or ".tsx" or ".jsx" or ".mjs" or ".cjs" => ".js",
            ".scss" or ".less" => ".css",
            ".cshtml" or ".razor" or ".htm" => ".html",
            ".psm1" or ".psd1" => ".ps1",
            ".h" or ".hpp" or ".cc" => ".cpp",
            _ => ext,
        };
        return _byExtension!.TryGetValue(ext, out var def) ? def : null;
    }

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_byExtension != null)
            {
                return;
            }

            var map = new Dictionary<string, IHighlightingDefinition>(StringComparer.OrdinalIgnoreCase);
            var asm = typeof(HighlightingManager).Assembly;
            foreach (var name in asm.GetManifestResourceNames().Where(n => n.EndsWith(".xshd", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    using var stream = asm.GetManifestResourceStream(name);
                    if (stream == null)
                    {
                        continue;
                    }

                    using var reader = XmlReader.Create(stream);
                    var xshd = HighlightingLoader.LoadXshd(reader);
                    foreach (var color in xshd.Elements.OfType<XshdColor>())
                    {
                        Recolor(color);
                    }

                    var definition = HighlightingLoader.Load(xshd, HighlightingManager.Instance);
                    foreach (var ext in xshd.Extensions)
                    {
                        map.TryAdd(ext, definition);
                    }
                }
                catch
                {
                    // A definition that fails to load just means no coloring for that file type.
                }
            }

            _byExtension = map;
        }
    }

    private static void Recolor(XshdColor color)
    {
        if (color.Foreground is not SimpleHighlightingBrush brush || brush.GetColor(null) is not Color c)
        {
            return;
        }

        color.Foreground = new SimpleHighlightingBrush(Adjust(c, color.Name ?? ""));
    }

    private static Color Adjust(Color c, string name)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("comment"))
        {
            return Color.FromRgb(0x57, 0xA6, 0x4A);
        }

        if (n.Contains("string") || n.Contains("char"))
        {
            return Color.FromRgb(0xD6, 0x9D, 0x85);
        }

        if (c.B > 0xC0 && c.R < 0x40 && c.G < 0x40)
        {
            return Color.FromRgb(0x56, 0x9C, 0xD6); // keyword blue
        }

        var luminance = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        if (luminance >= 0.55)
        {
            return c;
        }

        var t = luminance < 0.3 ? 0.55 : 0.4;
        return Color.FromRgb(
            (byte)(c.R + (255 - c.R) * t),
            (byte)(c.G + (255 - c.G) * t),
            (byte)(c.B + (255 - c.B) * t));
    }
}
