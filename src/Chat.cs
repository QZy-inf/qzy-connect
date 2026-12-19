using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading;
using Microsoft.Win32;

namespace QZyRoute
{
    internal static class Chat
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Entry = "QZyConnectPublic";
        private static readonly int SessionId = CurrentSession();

        private static int CurrentSession()
        {
            using (var process = Process.GetCurrentProcess()) return process.SessionId;
        }

        internal static string Preference
        {
            get { using (var key = Registry.CurrentUser.OpenSubKey(@"Software\QZyConnectPublic")) return key == null ? "" : key.GetValue("Profile", "") as string; }
            set { using (var key = Registry.CurrentUser.CreateSubKey(@"Software\QZyConnectPublic")) key.SetValue("Profile", value); }
        }

        internal static string PreferredAdapter
        {
            get { using (var key = Registry.CurrentUser.OpenSubKey(@"Software\QZyConnectPublic")) return key == null ? "" : key.GetValue("Adapter", "") as string; }
            set { using (var key = Registry.CurrentUser.CreateSubKey(@"Software\QZyConnectPublic")) key.SetValue("Adapter", value); }
        }

        internal static bool Autostart
        {
            get { using (var key = Registry.CurrentUser.OpenSubKey(RunKey)) return key != null && key.GetValue(Entry) != null; }
            set
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) key.SetValue(Entry, "\"" + System.Windows.Forms.Application.ExecutablePath + "\" --autostart");
                    else key.DeleteValue(Entry, false);
                }
            }
        }

        internal static bool ManagedLaunch()
        {
            using (var query = new ManagementObjectSearcher(
                "SELECT CommandLine, ExecutablePath FROM Win32_Process WHERE Name='ChatGPT.exe' AND SessionId=" + SessionId))
            using (var rows = query.Get())
                foreach (ManagementObject row in rows)
                using (row)
                {
                    string path = row["ExecutablePath"] as string ?? "";
                    string cmd = row["CommandLine"] as string ?? "";
                    if (path.IndexOf(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0
                        && !cmd.Contains("--type=") && HasProxyArgument(cmd, Tunnel.ProxyUrl))
                        return true;
                }
            return false;
        }

        private static bool HasProxyArgument(string commandLine, string proxy)
        {
            string value = "--proxy-server=" + proxy;
            return commandLine.Split(' ').Any(argument => argument.Trim('"') == value);
        }

        internal static bool IsOpen()
        {
            bool running = false;
            foreach (var process in Process.GetProcessesByName("ChatGPT"))
                using (process)
                    try { running |= process.SessionId == SessionId; } catch (InvalidOperationException) {}
            return running;
        }

        internal static ProcessStartInfo Options(string executable)
        {
            string proxy = Tunnel.ProxyUrl;
            var start = new ProcessStartInfo(executable, "--proxy-server=" + proxy + " --disable-quic") {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)
            };
            SetProxyEnvironment(start);
            return start;
        }

        internal static void SetProxyEnvironment(ProcessStartInfo start)
        {
            string proxy = Tunnel.ProxyUrl;
            start.EnvironmentVariables["HTTP_PROXY"] = proxy;
            start.EnvironmentVariables["HTTPS_PROXY"] = proxy;
            start.EnvironmentVariables["ALL_PROXY"] = proxy;
            start.EnvironmentVariables["NO_PROXY"] = "localhost,127.0.0.1,::1";
        }

        internal static void Open()
        {
            if (ManagedLaunch()) return;
            if (IsOpen())
                throw new RouteException("ChatGPT уже открыт обычным способом. Нажмите «Перезапустить ChatGPT» в главном окне.");
            string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string command = "(Get-AppxPackage OpenAI.Codex | Sort-Object Version -Descending | Select-Object -First 1).InstallLocation";
            string location;
            using (var lookup = Process.Start(new ProcessStartInfo(powershell,
                "-NoProfile -NonInteractive -Command \"" + command + "\"") {
                UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
            }))
            {
                location = lookup.StandardOutput.ReadToEnd().Trim();
                lookup.WaitForExit();
            }
            if (!Path.IsPathRooted(location)) throw new RouteException("Установленный ChatGPT для Windows не найден.");
            string executable = Path.Combine(location, @"app\ChatGPT.exe");
            try { using (var process = Process.Start(Options(executable))) {} }
            catch (System.ComponentModel.Win32Exception) { throw new RouteException("Windows не открыла пакет ChatGPT с отдельными параметрами."); }
            for (int i = 0; i < 18; i++)
            {
                if (ManagedLaunch()) return;
                Thread.Sleep(400);
            }
            throw new RouteException("Запуск ChatGPT с отдельным прокси пока не подтверждён.");
        }

        private static List<Process> PackageProcesses()
        {
            var processes = new List<Process>();
            using (var query = new ManagementObjectSearcher(
                "SELECT ProcessId, Name, ExecutablePath FROM Win32_Process WHERE SessionId=" + SessionId))
            using (var rows = query.Get())
                foreach (ManagementObject row in rows)
                using (row)
                {
                    string path = row["ExecutablePath"] as string ?? "";
                    string name = row["Name"] as string ?? "";
                    if (path.IndexOf(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) < 0 ||
                        name.Equals("codex-windows-sandbox-service.exe", StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        var process = Process.GetProcessById(Convert.ToInt32(row["ProcessId"]));
                        // Keep a handle while the process is still identified by its package path.
                        try
                        {
                            if (process.Handle != IntPtr.Zero &&
                                String.Equals(process.MainModule.FileName, path, StringComparison.OrdinalIgnoreCase))
                            {
                                processes.Add(process);
                                process = null;
                            }
                        }
                        finally { if (process != null) process.Dispose(); }
                    }
                    catch (ArgumentException) {}
                    catch (InvalidOperationException) {}
                    catch (System.ComponentModel.Win32Exception) {}
                }
            return processes;
        }

        internal static void Restart()
        {
            Close();
            Open();
        }

        internal static void Close()
        {
            var initial = PackageProcesses();
            try
            {
                foreach (var process in initial)
                    try { if (process.MainWindowHandle != IntPtr.Zero) process.CloseMainWindow(); }
                    catch (InvalidOperationException) {}
                if (initial.Count > 0) Thread.Sleep(1200);
            }
            finally { foreach (var process in initial) process.Dispose(); }

            var deadline = Stopwatch.StartNew();
            int empty = 0;
            while (deadline.Elapsed < TimeSpan.FromSeconds(10) && empty < 2)
            {
                var remaining = PackageProcesses();
                empty = remaining.Count == 0 ? empty + 1 : 0;
                try
                {
                    foreach (var process in remaining)
                        try { if (!process.HasExited) process.Kill(); }
                        catch (InvalidOperationException) {}
                }
                finally { foreach (var process in remaining) process.Dispose(); }
                Thread.Sleep(350);
            }
            if (empty < 2 || IsOpen())
                throw new RouteException("Не удалось завершить процессы ChatGPT. Проверьте приложение в трее.");
        }
    }
}
