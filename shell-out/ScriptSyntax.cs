using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace shell_out;

/// <param name="Line">Where the problem is.</param>
public sealed record SyntaxProblem(int Line, string Message);

/// <summary>Finds mistakes in a script without running it.</summary>
public static class ScriptSyntax
{
    // Only parses the file. Windows PowerShell is what runs scripts on the PCs, so its opinion is the one that counts.
    private const string Command = """
        [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
        $errors = $null
        $text = Get-Content -LiteralPath $env:SHELLOUT_SCRIPT -Raw -Encoding UTF8
        [void][Management.Automation.Language.Parser]::ParseInput($text, [ref]$null, [ref]$errors)
        if ($errors) { [string]$errors[0].Extent.StartLineNumber + ' ' + $errors[0].Message }
        'checked'
        """;

    /// <returns>The first problem, or null if there are none.</returns>
    /// <exception cref="IOException">The check couldn't run.</exception>
    public static async Task<SyntaxProblem?> CheckAsync(string script, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(script)) return null;
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, script, cancel);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                Environment = { ["SHELLOUT_SCRIPT"] = path }
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", Command }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(cancel);
                if (!output.TrimEnd().EndsWith("checked")) throw new IOException("PowerShell didn't answer.");
                var first = output.Split('\n')[0].Trim();
                return first == "checked" ? null : new(int.Parse(first[..first.IndexOf(' ')]), first[(first.IndexOf(' ') + 1)..]);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or FormatException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new IOException(ex.Message, ex);
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows clears its temporary files eventually.
            }
        }
    }
}
