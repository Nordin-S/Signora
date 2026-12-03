using System.Diagnostics;
using System.Text;

namespace Signora.Core.Media;

/// <summary>What an external run printed; <see cref="Stderr"/> keeps only its tail.</summary>
internal sealed record ToolResult(int ExitCode, string Stdout, string Stderr);

/// <summary>An external run outlived its timeout and was killed (infrastructure.md §4.1: <c>processing_timeout</c>).</summary>
internal sealed class ToolTimeoutException(string tool, TimeSpan timeout)
    : Exception($"{tool} did not finish within {timeout}.");

/// <summary>
/// Runs <c>ffprobe</c>, <c>ffmpeg</c>, <c>vipsheader</c> and <c>vips</c> on untrusted input
/// (security.md MEDIA-1): arguments as a list (no shell), a timeout on every run, the process
/// tree killed when it expires, and <c>VIPS_BLOCK_UNTRUSTED=1</c> in every child's environment,
/// so libvips never opens a loader it marks untrusted.
/// </summary>
internal static class ExternalTool
{
    private const int MaxStdoutChars = 4 * 1024 * 1024;
    private const int StderrTailChars = 8 * 1024;

    public static async Task<ToolResult> RunAsync(
        string tool,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(tool)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["VIPS_BLOCK_UNTRUSTED"] = "1";

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} did not start.");
        process.StandardInput.Close();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timer.CancelAfter(timeout);
        var stdout = ReadAsync(process.StandardOutput, keepTail: false, MaxStdoutChars);
        var stderr = ReadAsync(process.StandardError, keepTail: true, StderrTailChars);
        try
        {
            await process.WaitForExitAsync(timer.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            cancellationToken.ThrowIfCancellationRequested();
            throw new ToolTimeoutException(tool, timeout);
        }

        return new ToolResult(process.ExitCode, await stdout, await stderr);
    }

    /// <summary>Reads the whole stream, keeping at most <paramref name="limit"/> characters (the head, or the tail).</summary>
    private static async Task<string> ReadAsync(StreamReader reader, bool keepTail, int limit)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer)) > 0)
        {
            if (keepTail)
            {
                text.Append(buffer, 0, read);
                if (text.Length > limit)
                {
                    text.Remove(0, text.Length - limit);
                }
            }
            else if (text.Length < limit)
            {
                text.Append(buffer, 0, Math.Min(read, limit - text.Length));
            }
        }

        return text.ToString();
    }
}
