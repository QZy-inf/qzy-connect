using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace QZyRoute
{
    internal static class Program
    {
        internal static readonly Icon AppIcon = LoadIcon();

        private static Icon LoadIcon()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("QZy.RouteIcon.ico"))
            {
                if (stream == null) return SystemIcons.Application;
                using (var icon = new Icon(stream)) return (Icon)icon.Clone();
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length != 0 && (args[0] == "--seed" || args[0] == "--validate" ||
                args[0] == "--probe")) return Diagnostics(args);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length == 2 && args[0] == "--preview")
            {
                Application.Run(new ConnectWindow("", args[1]));
                return Environment.ExitCode;
            }

            string launch = args.Contains("--autostart") ? "autostart" : args.Contains("--restore-proxy") ? "proxy" : "";
            if (args.Length == 3 && args[0] == "--wait-for" && args[2] == "restart")
            {
                if (!WaitForPrevious(args[1])) return 1;
                launch = "restart";
            }
            bool owner;
            using (var mutex = new Mutex(true, @"Local\QZyConnectPublic", out owner))
            {
                if (!owner)
                {
                    MessageBox.Show("QZy Connect уже запущен. Откройте его окно или значок в трее.", "QZy Connect");
                    return 0;
                }
                Application.Run(new ConnectWindow(launch, null));
                return Environment.ExitCode;
            }
        }

        private static bool WaitForPrevious(string text)
        {
            int pid;
            if (!Int32.TryParse(text, out pid) || pid <= 0) return false;
            try { using (var process = Process.GetProcessById(pid)) return process.WaitForExit(20000); }
            catch (ArgumentException) { return true; }
        }

        private static int Diagnostics(string[] args)
        {
            try
            {
                if (args[0] == "--seed")
                {
                    string json = Profiles.Import(Console.ReadLine() ?? "");
                    if (Profiles.Parse(json).Count == 0) return 1;
                    Profiles.Save(json);
                }
                var records = Profiles.Load();
                if (args[0] == "--probe" && args.Length == 2)
                {
                    using (var test = new Tunnel())
                    {
                        test.Apply(records.Single(p => p.Key == args[1]), "Ethernet");
                        Console.WriteLine("Proxy: HTTP {0}", Tunnel.Probe(Tunnel.ProxyPort));
                    }
                    return 0;
                }
                foreach (var item in records)
                {
                    bool valid = Tunnel.Validate(Profiles.BuildConfig(item, "Ethernet", Tunnel.Port));
                    Console.WriteLine("{0}: {1}", item.Key, valid ? "OK" : "FAIL");
                    if (!valid) return 1;
                }
                return records.Count == 0 ? 1 : 0;
            }
            catch (RouteException error) { Console.WriteLine(error.Message); return 1; }
            catch (Exception error) { Console.WriteLine(error.GetType().Name); return 1; }
        }
    }
}
