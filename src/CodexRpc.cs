using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace QZyRoute
{
    internal sealed class CodexRpc : IDisposable
    {
        private readonly Process process;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly CancellationToken cancellation;
        private int id;

        internal CodexRpc(string home, CancellationToken cancellation)
        {
            this.cancellation = cancellation;
            var start = new ProcessStartInfo(FindExecutable(), "app-server") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = home
            };
            Chat.SetProxyEnvironment(start);
            start.EnvironmentVariables["CODEX_HOME"] = home;
            foreach (string key in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN",
                "CODEX_EXTERNAL_AUTH", "CODEX_HOME_OVERRIDE", "OPENAI_BASE_URL", "CODEX_BASE_URL", "CODEX_APP_SERVER_URL" })
                start.EnvironmentVariables.Remove(key);
            process = Process.Start(start);
            try
            {
                process.BeginErrorReadLine();
                Call("initialize", new { clientInfo = new { name = "qzy-accounts", version = "1" },
                    capabilities = new { experimentalApi = true } }, 15000);
                Send(new { method = "initialized" });
            }
            catch { Dispose(); throw; }
        }

        private static string FindExecutable()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"OpenAI\Codex\bin");
            string cli = Directory.Exists(root)
                ? Directory.GetDirectories(root).Select(p => Path.Combine(p, "codex.exe"))
                    .Concat(new[] { Path.Combine(root, "codex.exe") }).Where(File.Exists)
                    .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                : null;
            if (cli == null) throw new RouteException("Codex CLI не найден. Откройте установленное приложение ChatGPT с Codex.");
            return cli;
        }

        internal Dictionary<string, object> Call(string method, object args, int milliseconds)
        {
            int current = ++id;
            Send(new { id = current, method = method, @params = args });
            var timer = Stopwatch.StartNew();
            while (true)
            {
                var message = Read(timer, milliseconds);
                if (Convert.ToString(Value(message, "id")) != current.ToString()) continue;
                var error = Object(message, "error");
                if (error != null)
                {
                    string detail = Convert.ToString(Value(error, "message"));
                    if (detail.IndexOf("401", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        detail.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        detail.IndexOf("refresh token", StringComparison.OrdinalIgnoreCase) >= 0)
                        throw new RouteException("OpenAI отклонил сессию. Обновите вход этого аккаунта.");
                    throw new RouteException(method == "account/rateLimits/read"
                        ? "Codex не вернул квоты. Проверьте маршрут и повторите."
                        : "Codex отклонил запрос " + method + ".");
                }
                var result = Object(message, "result");
                if (result == null) throw new RouteException("Некорректный ответ Codex.");
                return result;
            }
        }

        internal void WaitForLogin(string loginId)
        {
            var timer = Stopwatch.StartNew();
            while (true)
            {
                var message = Read(timer, 240000);
                var parameters = Object(message, "params");
                if (Convert.ToString(Value(message, "method")) != "account/login/completed" ||
                    Convert.ToString(Value(parameters, "loginId")) != loginId) continue;
                if (!object.Equals(Value(parameters, "success"), true))
                    throw new RouteException("OpenAI не завершил вход. Повторите авторизацию.");
                return;
            }
        }

        internal Uri BeginBrowserLogin(out string loginId)
        {
            var result = Call("account/login/start", new { type = "chatgpt", useHostedLoginSuccessPage = true,
                appBrand = "chatgpt" }, 20000);
            loginId = Convert.ToString(Value(result, "loginId"));
            string url = Convert.ToString(Value(result, "authUrl"));
            Uri uri;
            if (String.IsNullOrEmpty(loginId) || !Uri.TryCreate(url, UriKind.Absolute, out uri) || uri.Scheme != "https" ||
                !(uri.Host == "auth.openai.com" || uri.Host == "chatgpt.com"))
                throw new RouteException("Codex не предоставил ссылку на вход OpenAI.");
            return uri;
        }

        private void Send(object message)
        {
            cancellation.ThrowIfCancellationRequested();
            process.StandardInput.WriteLine(json.Serialize(message));
            process.StandardInput.Flush();
        }

        private Dictionary<string, object> Read(Stopwatch timer, int deadline)
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int remaining = deadline - (int)timer.ElapsedMilliseconds;
                if (remaining <= 0) throw new RouteException("Истекло время ожидания ответа Codex.");
                Task<string> line = process.StandardOutput.ReadLineAsync();
                if (!line.Wait(remaining, cancellation)) throw new RouteException("Истекло время ожидания ответа Codex.");
                if (line.Result == null) throw new RouteException("Codex App Server завершился во время запроса.");
                Dictionary<string, object> message;
                try { message = json.Deserialize<Dictionary<string, object>>(line.Result); }
                catch (ArgumentException) { continue; }
                if (message == null) continue;
                if (Convert.ToString(Value(message, "method")) == "account/chatgptAuthTokens/refresh")
                {
                    Send(new { id = Value(message, "id"), error = new { code = -32000, message = "External refresh unavailable" } });
                    throw new RouteException("Текущая сессия требует обновления. Откройте Codex и повторите проверку.");
                }
                return message;
            }
        }

        internal static object Value(Dictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value : null;
        }

        internal static Dictionary<string, object> Object(Dictionary<string, object> data, string key)
        {
            return Value(data, key) as Dictionary<string, object>;
        }

        public void Dispose()
        {
            try
            {
                process.StandardInput.Close();
                if (!process.WaitForExit(1500)) { process.Kill(); process.WaitForExit(3000); }
            }
            finally { process.Dispose(); }
        }
    }
}
