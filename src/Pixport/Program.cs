using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace Pixport
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            using (var mutex = new Mutex(true, @"Local\Pixport-iPhone-Backup", out bool firstInstance))
            {
                if (!firstInstance)
                {
                    MessageBox.Show(AppSettings.AppName + " is already running.", AppSettings.AppName,
                                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (s, e) => ReportCrash(e.Exception, fatal: false);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => ReportCrash(e.ExceptionObject as Exception, fatal: true);

                bool demo = Array.Exists(args ?? new string[0], a => string.Equals(a, "--demo", StringComparison.OrdinalIgnoreCase));
                Application.Run(new MainForm(demo));
                GC.KeepAlive(mutex);
            }
        }

        private static void ReportCrash(Exception ex, bool fatal)
        {
            string path = null;
            try
            {
                Directory.CreateDirectory(AppSettings.LogFolder);
                path = Path.Combine(AppSettings.LogFolder, "Error " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture) + ".txt");
                File.WriteAllText(path, Environment.OSVersion + Environment.NewLine + ex);
            }
            catch (Exception)
            {
            }

            try
            {
                MessageBox.Show(
                    "Something unexpected went wrong:\r\n\r\n" + (ex?.Message ?? "Unknown error") +
                    (path != null ? "\r\n\r\nDetails were saved to:\r\n" + path : "") +
                    (fatal ? "" : "\r\n\r\nYou can keep using the app."),
                    AppSettings.AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch (Exception)
            {
            }
        }
    }
}
