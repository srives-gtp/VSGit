using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VSGit.Git;

namespace VSGit.Views;

/// <summary>File > Clone Repository: repository URL + local folder, runs "git clone".</summary>
public static class CloneDialog
{
    /// <returns>The folder that was cloned into, or null when cancelled or failed.</returns>
    public static string? Show(Window owner, string defaultParent)
    {
        var url = new TextBox { MinWidth = 520, Margin = new Thickness(0, 4, 0, 12) };
        var path = new TextBox { Text = defaultParent, Margin = new Thickness(0, 0, 8, 0) };
        var browse = new Button { Content = "Browse...", MinWidth = 80 };
        var status = new TextBlock { Foreground = (System.Windows.Media.Brush)Application.Current.Resources["DimFgBrush"], Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
        var clone = new Button { Content = "Clone", IsDefault = true, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };

        var pathRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        pathRow.Children.Add(browse);
        pathRow.Children.Add(path);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        buttons.Children.Add(clone);
        buttons.Children.Add(cancel);

        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Repository location (URL)", FontWeight = FontWeights.SemiBold });
        panel.Children.Add(url);
        panel.Children.Add(new TextBlock { Text = "Path", FontWeight = FontWeights.SemiBold });
        panel.Children.Add(pathRow);
        panel.Children.Add(status);
        panel.Children.Add(buttons);

        var window = new Window
        {
            Title = "Clone a repository",
            Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ShowInTaskbar = false,
            Background = (System.Windows.Media.Brush)Application.Current.Resources["PanelBrush"],
        };

        // Suggest <parent>\<repo name> as soon as a URL is typed, unless the path was edited by hand.
        var pathEdited = false;
        path.TextChanged += (_, _) => pathEdited |= path.IsKeyboardFocused;
        url.TextChanged += (_, _) =>
        {
            if (pathEdited)
            {
                return;
            }

            var name = RepoNameFromUrl(url.Text);
            path.Text = name.Length > 0 ? System.IO.Path.Combine(defaultParent, name) : defaultParent;
        };

        browse.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "Clone into folder", InitialDirectory = Directory.Exists(defaultParent) ? defaultParent : "" };
            if (dialog.ShowDialog(window) == true)
            {
                pathEdited = true;
                var name = RepoNameFromUrl(url.Text);
                path.Text = name.Length > 0 ? System.IO.Path.Combine(dialog.FolderName, name) : dialog.FolderName;
            }
        };

        string? result = null;
        clone.Click += async (_, _) =>
        {
            var source = url.Text.Trim();
            var target = path.Text.Trim();
            if (source.Length == 0 || target.Length == 0)
            {
                status.Text = "Enter both the repository URL and the local path.";
                return;
            }

            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            {
                status.Text = $"{target} already exists and is not empty.";
                return;
            }

            var parent = System.IO.Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(parent))
            {
                status.Text = "Choose a full local path.";
                return;
            }

            Directory.CreateDirectory(parent);
            clone.IsEnabled = url.IsEnabled = path.IsEnabled = browse.IsEnabled = false;
            status.Text = "Cloning... (a sign-in window may appear)";
            var r = await GitRunner.RunAsync(parent, "clone", "--progress", source, target);
            if (r.Ok)
            {
                result = target;
                window.DialogResult = true;
            }
            else
            {
                status.Text = r.Message;
                clone.IsEnabled = url.IsEnabled = path.IsEnabled = browse.IsEnabled = true;
            }
        };

        window.Loaded += (_, _) => url.Focus();
        window.ShowDialog();
        return result;
    }

    private static string RepoNameFromUrl(string url)
    {
        var u = url.Trim().TrimEnd('/', '\\');
        if (u.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            u = u[..^4];
        }

        var cut = u.LastIndexOfAny(new[] { '/', '\\', ':' });
        return cut >= 0 ? u[(cut + 1)..] : "";
    }
}
