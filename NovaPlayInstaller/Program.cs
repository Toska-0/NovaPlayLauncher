using System;
using System.Windows.Forms;

namespace NovaPlayInstaller;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        bool uninstall = args.Length > 0 && args[0].Equals("--uninstall", StringComparison.OrdinalIgnoreCase);
        Application.Run(new InstallerForm(uninstall));
    }
}
