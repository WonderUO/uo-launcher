using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UOLauncher
{
    static class Program
    {
        private static Mutex mutex;

        private static void SetBrowserEmulation()
        {
            try
            {
                string app = AppDomain.CurrentDomain.FriendlyName;
                string keyPath = @"SOFTWARE\Microsoft\Internet Explorer\Main\FeatureControl\FEATURE_BROWSER_EMULATION";
                using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
                {
                    if (key != null)
                    {
                        key.SetValue(app, 11001, RegistryValueKind.DWord);
                    }
                }
            }
            catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--generate-manifest")
            {
                string dir = args.Length > 1 ? args[1] : Directory.GetCurrentDirectory();
                ManifestGenerator.Run(new[] { dir });
                return;
            }

            bool createdNew;
            mutex = new Mutex(true, "UOLauncher_Instance", out createdNew);

            if (!createdNew)
            {
                MessageBox.Show("El launcher ya está en ejecución.", "UO Launcher",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                SetBrowserEmulation();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
            catch (Exception ex)
            {
                MessageBox.Show("Error fatal: " + ex.Message, "UO Launcher",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
    }
}
