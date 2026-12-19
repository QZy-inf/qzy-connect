using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace QZyRoute
{
    internal sealed class Tunnel : IDisposable
    {
        internal const int Port = 19276;
        private static int proxyPort = Port;
        internal static int ProxyPort { get { return Volatile.Read(ref proxyPort); } }
        internal static string ProxyUrl { get { return "http://127.0.0.1:" + ProxyPort; } }
        internal static readonly string CorePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "core", "xray.exe");
        private TcpListener frontend;
        private Process engine;
        private int backendPort;
        internal bool Active { get { return engine != null && !engine.HasExited; } }

        private static Process StartCore(string config, bool validateOnly)
        {
            if (!File.Exists(CorePath)) throw new RouteException("Рядом с программой должна быть папка core с xray.exe.");
            var start = new ProcessStartInfo(CorePath, (validateOnly ? "run -test" : "run") + " -c stdin: -format json") {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(CorePath)
            };
            var process = Process.Start(start);
            try
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                byte[] bytes = Encoding.UTF8.GetBytes(config);
                process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                process.StandardInput.Close();
                return process;
            }
            catch { StopCore(process); throw; }
        }

        internal static bool Validate(string config)
        {
            var test = StartCore(config, true);
            try { return test.WaitForExit(6000) && test.ExitCode == 0; }
            finally { StopCore(test); }
        }

        private static void StopCore(Process process)
        {
            if (process == null) return;
            using (process)
            {
                try { if (!process.HasExited) { process.Kill(); process.WaitForExit(2500); } }
                catch (InvalidOperationException) {}
            }
        }

        internal string Apply(RouteProfile profile, string adapter)
        {
            if (!NetworkInterface.GetAllNetworkInterfaces().Any(n =>
                n.Name == adapter && n.OperationalStatus == OperationalStatus.Up))
                throw new RouteException("Выбранный сетевой интерфейс недоступен.");
            var reserve = new TcpListener(IPAddress.Loopback, 0);
            reserve.Start();
            int port = ((IPEndPoint)reserve.LocalEndpoint).Port;
            reserve.Stop();
            string config = Profiles.BuildConfig(profile, adapter, port);
            if (!Validate(config)) throw new RouteException("Ядро Xray отклонило выбранный профиль.");
            Process candidate = StartCore(config, false);
            try
            {
                bool ready = false;
                for (int i = 0; i < 32 && !candidate.HasExited && !ready; i++)
                {
                    using (var socket = new TcpClient())
                    {
                        try { socket.Connect(IPAddress.Loopback, port); ready = true; }
                        catch (SocketException) { Thread.Sleep(125); }
                    }
                }
                if (!ready) throw new RouteException("Локальный прокси Xray не запустился.");

                string result = Probe(port);
                if (frontend == null)
                {
                    var listener = BindFrontend();
                    Volatile.Write(ref proxyPort, ((IPEndPoint)listener.LocalEndpoint).Port);
                    frontend = listener;
                }
                var previous = engine;
                engine = candidate;
                candidate = null;
                Interlocked.Exchange(ref backendPort, port);
                if (previous == null)
                {
                    var listener = frontend;
                    Task.Run(() => Serve(listener));
                }
                StopCore(previous);
                return result;
            }
            finally { StopCore(candidate); }
        }

        internal static TcpListener BindFrontend()
        {
            try { return StartListener(Port); }
            catch (SocketException error)
            {
                if (error.SocketErrorCode != SocketError.AddressAlreadyInUse &&
                    error.SocketErrorCode != SocketError.AccessDenied) throw;
                return StartListener(0);
            }
        }

        private static TcpListener StartListener(int port)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                listener.Server.ExclusiveAddressUse = true;
                listener.Start();
                return listener;
            }
            catch { listener.Stop(); throw; }
        }

        internal static string Probe(int port)
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe"),
                "--silent --max-time 10 --noproxy \"\" --http1.1 --proxy http://127.0.0.1:" + port +
                " -H \"Connection: Upgrade\" -H \"Upgrade: websocket\" -H \"Sec-WebSocket-Version: 13\"" +
                " -H \"Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\"" +
                " --output NUL --write-out \"%{http_connect}/%{http_code}\" https://chatgpt.com/backend-api/codex/responses") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            using (var process = Process.Start(info))
            {
                string statuses = process.StandardOutput.ReadToEnd().Trim();
                process.WaitForExit();
                switch (statuses)
                {
                    case "200/101": case "200/200": case "200/400": case "200/401": case "200/405":
                        return statuses.Substring(4);
                    case "200/403":
                        throw new RouteException("ChatGPT вернул HTTP 403 через этот узел.");
                    default:
                        throw new RouteException("Проверка HTTPS через этот узел не прошла.");
                }
            }
        }

        private async Task Serve(TcpListener front)
        {
            try
            {
                while (true)
                {
                    var client = await front.AcceptTcpClientAsync().ConfigureAwait(false);
                    int port = Volatile.Read(ref backendPort);
                    QueueRelay(client, port);
                }
            }
            catch (ObjectDisposedException) {}
            catch (SocketException) {}
        }

        private static void QueueRelay(TcpClient client, int port)
        {
            Task.Run(() => Relay(client, port));
        }

        private static async Task Relay(TcpClient client, int port)
        {
            using (client)
            using (var server = new TcpClient())
            {
                if (port == 0) return;
                try
                {
                    await server.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                    var local = client.GetStream();
                    var remote = server.GetStream();
                    var first = await Task.WhenAny(local.CopyToAsync(remote), remote.CopyToAsync(local)).ConfigureAwait(false);
                    await first.ConfigureAwait(false);
                }
                catch (SocketException) {}
                catch (IOException) {}
                catch (ObjectDisposedException) {}
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref backendPort, 0);
            if (frontend != null) { frontend.Stop(); frontend = null; }
            Volatile.Write(ref proxyPort, Port);
            var previous = engine;
            engine = null;
            StopCore(previous);
        }
    }
}
