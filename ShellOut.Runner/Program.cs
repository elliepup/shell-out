using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using ShellOut.Core;

namespace ShellOut.Runner
{
    /// <summary>
    /// Temporary service that is copied to a target PC. It is started once with "check" to see whether
    /// the package is needed, then with "install". Or once with "script", to run a script. Each writes a JobOutput, ending in a newline once complete.
    /// </summary>
    internal sealed class RunnerService : ServiceBase
    {
        private static readonly string Folder = AppDomain.CurrentDomain.BaseDirectory;

        private RunnerService() => AutoLog = false;

        private static void Main(string[] args)
        {
            // "--console check" runs a step directly, for testing without installing a service.
            if (args.Length == 2 && args[0] == "--console")
                RunStep(args[1], ReadJob());
            else
                Run(new RunnerService());
        }

        protected override void OnStart(string[] args)
        {
            // Return promptly so Windows sees the service as started, then work in the background.
            new Thread(() =>
            {
                try
                {
                    var job = ReadJob();
                    // Stopping before Windows has marked the service as running would leave it stuck.
                    using (var self = new ServiceController(job.ServiceName))
                        self.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                    RunStep(args.Length > 0 ? args[0] : "", job);
                }
                finally
                {
                    Stop();
                }
            }).Start();
        }

        private static Job ReadJob() => JobJson.Read<Job>(File.ReadAllText(Path.Combine(Folder, "job.json")));

        private static void RunStep(string step, Job job)
        {
            JobOutput output;
            try
            {
                output = step switch
                {
                    "check" => new JobOutput
                    {
                        InstalledVersion = job.ProductCode == null
                            ? null
                            : InstalledProducts.FindVersion(job.ProductCode, job.UpgradeCode),
                        InstalledChecksMet = job.Checks.Any(c => c.Phase == CheckPhase.Installed)
                            && CheckEvaluator.GetFailures(job.Checks, CheckPhase.Installed).Length == 0,
                        FailedChecks = CheckEvaluator.GetFailures(job.Checks, CheckPhase.Before)
                    },
                    "install" => Install(job),
                    "script" => ScriptRunner.Run(Folder, job.TimeLimitSeconds, job.StartIn),
                    _ => throw new ArgumentException($"Unknown step \"{step}\".")
                };
            }
            catch (Exception ex)
            {
                output = new JobOutput { Error = ex.Message };
            }

            // The deploying PC may be reading this file, so allow shared access.
            using var stream = new FileStream(Path.Combine(Folder, step + "-output.json"),
                FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var bytes = Encoding.UTF8.GetBytes(JobJson.Write(output) + "\n");
            stream.Write(bytes, 0, bytes.Length);
        }

        private static JobOutput Install(Job job)
        {
            var installer = Path.Combine(Folder, job.InstallerName);
            var appsBefore = InstalledApps.Read();
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = job.ProductCode == null
                    ? installer
                    : Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                Arguments = job.ProductCode == null
                    ? job.ExtraArguments
                    : GetMsiArguments(job, installer, job.ProductCode),
                WorkingDirectory = Folder,
                UseShellExecute = false
            });
            process!.WaitForExit();

            var installed = job.SuccessCodes.Contains(process.ExitCode);
            var changedApps = InstalledApps.GetChanges(appsBefore, InstalledApps.Read());
            // Some EXEs exit while another process finishes the job, so give that a chance.
            for (var i = 0; i < 15 && installed && job.ProductCode == null && changedApps.Length == 0; i++)
            {
                Thread.Sleep(1000);
                changedApps = InstalledApps.GetChanges(appsBefore, InstalledApps.Read());
            }

            return new JobOutput
            {
                ExitCode = process.ExitCode,
                ChangedApps = changedApps,
                FailedChecks = installed ? CheckEvaluator.GetFailures(job.Checks, CheckPhase.After) : new string[0]
            };
        }

        private static string GetMsiArguments(Job job, string installer, string productCode)
        {
            var log = Path.Combine(Folder, "install.log");
            var arguments = $"/i \"{installer}\" /qn /norestart /L*v \"{log}\" {job.ExtraArguments}";
            // Windows Installer ignores or rejects a product it already has unless told to reinstall it.
            // Forcing replaces every file. Otherwise only missing or older files are replaced.
            if (InstalledProducts.IsInstalled(productCode))
                arguments += " REINSTALL=ALL REINSTALLMODE=" + (job.Force ? "vamus" : "vomus");
            return arguments;
        }
    }
}
