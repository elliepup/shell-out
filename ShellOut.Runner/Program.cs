using System;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace ShellOut.Runner
{
    /// <summary>
    /// Temporary service that is copied to a target PC, runs one MSI, and records its exit code.
    /// job.txt holds the MSI file name, then any extra msiexec arguments, one per line.
    /// result.txt receives "exit N" or "error message", ending in a newline once complete.
    /// </summary>
    internal sealed class RunnerService : ServiceBase
    {
        private static readonly string Folder = AppDomain.CurrentDomain.BaseDirectory;

        private static void Main(string[] args)
        {
            // "--console" runs the job directly, for testing without installing a service.
            if (args.Length == 1 && args[0] == "--console")
                RunJob();
            else
                Run(new RunnerService());
        }

        protected override void OnStart(string[] args)
        {
            // Return promptly so Windows sees the service as started, then install in the background.
            new Thread(() =>
            {
                RunJob();
                Stop();
            }).Start();
        }

        private static void RunJob()
        {
            string result;
            try
            {
                result = "exit " + Install();
            }
            catch (Exception ex)
            {
                result = "error " + ex.Message.Replace('\r', ' ').Replace('\n', ' ');
            }

            // The deploying PC may be reading this file, so allow shared access.
            using var stream = new FileStream(Path.Combine(Folder, "result.txt"),
                FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var bytes = Encoding.UTF8.GetBytes(result + "\n");
            stream.Write(bytes, 0, bytes.Length);
        }

        private static int Install()
        {
            var job = File.ReadAllLines(Path.Combine(Folder, "job.txt"));
            var msi = Path.Combine(Folder, job[0]);
            var log = Path.Combine(Folder, "install.log");
            var extra = job.Length > 1 ? job[1] : "";

            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                Arguments = $"/i \"{msi}\" /qn /norestart /L*v \"{log}\" {extra}",
                WorkingDirectory = Folder,
                UseShellExecute = false
            });
            process!.WaitForExit();
            return process.ExitCode;
        }
    }
}
