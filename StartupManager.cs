using System.Diagnostics;
using System.Windows.Forms;

namespace KeypressDisabler
{
    /// <summary>
    /// Manages Windows startup via Task Scheduler so the app launches elevated at logon.
    /// Simple Registry run keys cannot request UAC elevation, so we use schtasks.exe instead.
    /// </summary>
    public static class StartupManager
    {
        const string TaskName = "KeypressDisabler_Autostart";

        public static bool IsEnabled()
        {
            return RunSchtasks(string.Format("/query /tn \"{0}\" /fo LIST", TaskName)) == 0;
        }

        public static bool SetEnabled(bool enable)
        {
            if (enable)
            {
                string exe = Application.ExecutablePath;
                // /rl highest ensures the task runs with administrator privileges at logon
                string args = string.Format(
                    "/create /f /tn \"{0}\" /tr \"\\\"{1}\\\"\" /sc onlogon /rl highest",
                    TaskName, exe);
                return RunSchtasks(args) == 0;
            }
            else
            {
                return RunSchtasks(string.Format("/delete /f /tn \"{0}\"", TaskName)) == 0;
            }
        }

        static int RunSchtasks(string args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using (var proc = Process.Start(psi))
            {
                proc?.WaitForExit();
                return proc?.ExitCode ?? -1;
            }
        }
    }
}
