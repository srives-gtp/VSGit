using System.Diagnostics;
using System.IO;
using System.Text;

namespace VSGit.Git;

public sealed record GitResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;

    /// <summary>The most useful text to show a person: stderr when present, otherwise stdout.</summary>
    public string Message => string.IsNullOrWhiteSpace(Error) ? Output.Trim() : Error.Trim();

    public static GitResult Fail(string message) => new(1, "", message);
    public static GitResult Success(string message = "") => new(0, message, "");
}

/// <summary>Runs git.exe. Every call is a separate process, so behavior matches the command line exactly.</summary>
public static class GitRunner
{
    public static Task<GitResult> RunAsync(string workDir, params string[] args) =>
        RunAsync(workDir, (IEnumerable<string>)args);

    public static async Task<GitResult> RunAsync(string workDir, IEnumerable<string> args, CancellationToken ct = default)
    {
        var (code, output, error) = await RunRawAsync(workDir, args, ct);
        return new GitResult(code, Encoding.UTF8.GetString(output), error);
    }

    public static async Task<(int ExitCode, byte[] Output, string Error)> RunRawAsync(string workDir, IEnumerable<string> args, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("core.quotepath=false");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("color.ui=false");
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        // Never block waiting for a terminal prompt; credential helpers (GCM) still show their own UI.
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        // Read-only commands (status) must not rewrite .git/index, otherwise the file watcher loops.
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";

        using var process = new Process { StartInfo = psi };
        process.Start();
        process.StandardInput.Close();

        using var stdout = new MemoryStream();
        var outTask = process.StandardOutput.BaseStream.CopyToAsync(stdout, ct);
        var errTask = process.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(outTask, errTask);
        await process.WaitForExitAsync(ct);

        return (process.ExitCode, stdout.ToArray(), errTask.Result);
    }
}
