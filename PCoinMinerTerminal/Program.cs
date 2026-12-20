using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PCoinMinerTerminal;

static class Program
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appID);

    [STAThread]
    static void Main(string[] args)
    {
        bool minerHost = args.Length > 0 && string.Equals(args[0], "--miner-host", StringComparison.OrdinalIgnoreCase);
        try { SetCurrentProcessExplicitAppUserModelID(minerHost ? "Apoc.PCoin.MinerHost" : "Apoc.PCoin.MinerTerminal"); } catch { }
        ApplicationConfiguration.Initialize();
        Application.Run(new Form1(args));
    }
}
