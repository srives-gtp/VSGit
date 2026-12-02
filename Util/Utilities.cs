using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;

namespace VSGit.Util;

public static class TextUtil
{
    public static bool LooksBinary(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0)
        {
            return false;
        }

        if (HasUtf16Bom(bytes))
        {
            return false;
        }

        var n = Math.Min(bytes.Length, 8000);
        for (var i = 0; i < n; i++)
        {
            if (bytes[i] == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUtf16Bom(byte[] b) =>
        b.Length >= 2 && ((b[0] == 0xFF && b[1] == 0xFE) || (b[0] == 0xFE && b[1] == 0xFF));

    public static (string Text, string Encoding) Decode(byte[]? b)
    {
        if (b == null)
        {
            return ("", "");
        }

        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
        {
            return (Encoding.UTF8.GetString(b, 3, b.Length - 3), "UTF-8 BOM");
        }

        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE)
        {
            return (Encoding.Unicode.GetString(b, 2, b.Length - 2), "UTF-16 LE");
        }

        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
        {
            return (Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2), "UTF-16 BE");
        }

        return (Encoding.UTF8.GetString(b), "UTF-8");
    }

    public static string LineEnding(string text) =>
        text.Contains("\r\n", StringComparison.Ordinal) ? "CRLF" : text.Contains('\n') ? "LF" : "";
}

/// <summary>Moves files to the Recycle Bin (used by Undo for new files, so nothing is permanently lost).</summary>
public static class RecycleBin
{
    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x4;
    private const ushort FOF_NOCONFIRMATION = 0x10;
    private const ushort FOF_ALLOWUNDO = 0x40;
    private const ushort FOF_NOERRORUI = 0x400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    public static bool Send(IEnumerable<string> fullPaths)
    {
        var list = fullPaths.ToList();
        if (list.Count == 0)
        {
            return true;
        }

        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = string.Join("\0", list) + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
    }
}

public sealed class AppSettings
{
    public List<string> RecentRepos { get; set; } = new();
    public List<string> RecentFiles { get; set; } = new();
    public double ChangesPanelWidth { get; set; } = 430;

    private static string FilePath =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VSGit", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            }
        }
        catch
        {
            // A damaged settings file just resets to defaults.
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Settings are a convenience only.
        }
    }

    public void AddRecent(string root) => AddTo(RecentRepos, root);

    public void AddRecentFile(string fullPath) => AddTo(RecentFiles, fullPath);

    private void AddTo(List<string> list, string item)
    {
        list.RemoveAll(p => string.Equals(p, item, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, item);
        if (list.Count > 15)
        {
            list.RemoveRange(15, list.Count - 15);
        }

        Save();
    }
}

public sealed class DepthToIndentConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        new Thickness((value is int d ? d : 0) * 14 + 4, 0, 0, 0);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
