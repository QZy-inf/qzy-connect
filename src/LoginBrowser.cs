using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace QZyRoute
{
    internal static class LoginBrowser
    {
        internal static void Open(Uri uri)
        {
            using (var browser = Process.Start(Options(uri))) { }
        }

        internal static ProcessStartInfo Options(Uri uri)
        {
            if (uri == null || uri.Scheme != "https" ||
                !(uri.Host == "auth.openai.com" || uri.Host == "chatgpt.com"))
                throw new RouteException("Адрес страницы входа OpenAI не прошёл проверку.");

            var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) };
            const string edge = @"Microsoft\Edge\Application\msedge.exe";
            const string chrome = @"Google\Chrome\Application\chrome.exe";
            string executable = roots.Select(root => Path.Combine(root, edge))
                .Concat(roots.Select(root => Path.Combine(root, chrome))).FirstOrDefault(File.Exists);
            if (executable == null) throw new RouteException("Для входа через прокси QZy нужен установленный Edge или Chrome.");
            bool isEdge = Path.GetFileName(executable).Equals("msedge.exe", StringComparison.OrdinalIgnoreCase);
            string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "QZyConnectPublic", "login-browser", (isEdge ? "edge-" : "chrome-") + Tunnel.ProxyPort);
            string arguments = "--user-data-dir=\"" + profile + "\" --new-window --no-first-run --no-default-browser-check " +
                (isEdge ? "--inprivate " : "--incognito ") + "--disable-quic --proxy-server=" + Tunnel.ProxyUrl +
                " --proxy-bypass-list=\"localhost;127.0.0.1;[::1]\" \"" + uri.AbsoluteUri + "\"";
            var start = new ProcessStartInfo(executable, arguments) { UseShellExecute = false };
            Chat.SetProxyEnvironment(start);
            return start;
        }
    }
}
