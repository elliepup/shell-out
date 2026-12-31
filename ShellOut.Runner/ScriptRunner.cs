using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using ShellOut.Core;

namespace ShellOut.Runner
{
    /// <summary>Runs script.ps1 and saves everything it writes to script.log.</summary>
    internal static class ScriptRunner
    {
        private const int MaxLogLength = 5_000_000;

        /// <summary>
        /// Windows PowerShell carries on after most errors and then reports success, so this stops at the first one.
        /// It avoids .NET methods where a failure would matter, because some PCs restrict PowerShell to its own commands.
        /// </summary>
        private const string Wrapper = @"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try {
    [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
    $size = $Host.UI.RawUI.BufferSize
    $size.Width = 250
    $Host.UI.RawUI.BufferSize = $size
} catch { }
$global:LASTEXITCODE = 0
try {
    & ""$PSScriptRoot\script.ps1""
    if ($?) { exit 0 }
    if ($LASTEXITCODE -eq 0) { exit 1 }
    exit $LASTEXITCODE
} catch {
    $line = 0
    $message = $_.Exception.Message
    if ($_.Exception.Errors) {
        $message = $_.Exception.Errors[0].Message
        $line = $_.Exception.Errors[0].Extent.StartLineNumber
    } elseif ($_.InvocationInfo.ScriptName -eq ""$PSScriptRoot\script.ps1"") {
        $line = $_.InvocationInfo.ScriptLineNumber
    }
    if ($line) { $message = ""Line ${line}: $message"" }
    Set-Content -LiteralPath ""$PSScriptRoot\error.txt"" -Value $message -Encoding UTF8
    ""ERROR: $message""
    exit 1
}
";

        public static JobOutput Run(string folder, int timeLimitSeconds, string startIn)
        {
            startIn = string.IsNullOrEmpty(startIn) ? folder : Environment.ExpandEnvironmentVariables(startIn);
            if (!Directory.Exists(startIn))
            {
                File.WriteAllText(Path.Combine(folder, "script.log"), "");
                return new JobOutput { ExitCode = 1, ScriptError = $"The folder to start in isn't on this PC: {startIn}" };
            }
            var errorPath = Path.Combine(folder, "error.txt");
            File.WriteAllText(Path.Combine(folder, "run.ps1"), Wrapper, new UTF8Encoding(true));
            using var log = new Log(Path.Combine(folder, "script.log"));
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                    Arguments = $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{Path.Combine(folder, "run.ps1")}\"",
                    WorkingDirectory = startIn,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };
            using var outputEnded = new ManualResetEvent(false);
            using var errorsEnded = new ManualResetEvent(false);
            process.OutputDataReceived += (_, e) => Receive(e.Data, outputEnded);
            process.ErrorDataReceived += (_, e) => Receive(e.Data, errorsEnded);
            process.Start();
            process.StandardInput.Close(); // Nobody can answer, so anything that asks fails instead of waiting.
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var elapsed = Stopwatch.StartNew();
            bool timedOut = false, stopped = false;
            while (!process.WaitForExit(250))
            {
                timedOut = elapsed.Elapsed.TotalSeconds > timeLimitSeconds;
                stopped = File.Exists(Path.Combine(folder, "stop"));
                if (!timedOut && !stopped) continue;
                Kill(process);
                process.WaitForExit(10_000);
                break;
            }
            // Something the script left running can hold these open, so don't wait for long.
            WaitHandle.WaitAll(new WaitHandle[] { outputEnded, errorsEnded }, 3000);
            process.CancelOutputRead();
            process.CancelErrorRead();

            return new JobOutput
            {
                ExitCode = process.HasExited ? process.ExitCode : -1,
                ScriptError = File.Exists(errorPath) ? File.ReadAllText(errorPath).Trim() : null,
                TimedOut = timedOut,
                WasStopped = stopped && !timedOut
            };

            void Receive(string? line, ManualResetEvent ended)
            {
                try
                {
                    if (line == null) ended.Set();
                    else log.Write(line);
                }
                catch (ObjectDisposedException)
                {
                    // Written by something the script left running, after we stopped waiting.
                }
            }
        }

        /// <summary>Also ends anything the script started and is waiting for.</summary>
        private static void Kill(Process process)
        {
            using var kill = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                Arguments = $"/PID {process.Id} /T /F",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            kill!.WaitForExit(10_000);
        }

        private sealed class Log : IDisposable
        {
            private readonly object _lock = new();
            private readonly StreamWriter _writer;
            private int _length;

            // The server may read this while it's being written.
            public Log(string path) => _writer = new StreamWriter(
                new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true };

            public void Write(string line)
            {
                lock (_lock)
                {
                    if (_length > MaxLogLength) return;
                    _length += line.Length + 2;
                    _writer.WriteLine(_length > MaxLogLength ? "The rest was left out, because there is too much." : line);
                }
            }

            public void Dispose()
            {
                lock (_lock) _writer.Dispose();
            }
        }
    }
}
