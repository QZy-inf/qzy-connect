using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace QZyRoute
{
    internal sealed class RouteException : Exception
    {
        internal RouteException(string message) : base(message) {}
    }

    internal sealed class RouteProfile
    {
        internal string Label;
        internal string Protocol;
        internal Dictionary<string, object> Outbound;
        internal string Key;
        public override string ToString()
        {
            return Label + " · " + Protocol;
        }
    }

    internal static class Profiles
    {
        private static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QZyConnectPublic", "routes");
        private static readonly string Cache = Path.Combine(Folder, "profiles.dat");
        private static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength = 4000000 }; }

        private static object Get(Dictionary<string, object> map, string name)
        {
            object value;
            return map != null && map.TryGetValue(name, out value) ? value : null;
        }

        private static string Text(Dictionary<string, object> map, string name)
        {
            return Get(map, name) as string ?? "";
        }

        private static readonly Dictionary<string, string> Supported = new Dictionary<string, string> {
            { "vless", "VLESS" }, { "vmess", "VMess" }, { "trojan", "Trojan" },
            { "shadowsocks", "Shadowsocks" }, { "hysteria", "Hysteria2" }, { "hysteria2", "Hysteria2" },
            { "socks", "SOCKS" }, { "http", "HTTP" }
        };

        internal static string Import(string input)
        {
            input = (input ?? "").Trim();
            Uri uri;
            if (Uri.TryCreate(input, UriKind.Absolute, out uri) &&
                (uri.Scheme == "https" || uri.Scheme == "http"))
                return Fetch(input);
            return input;
        }

        internal static List<RouteProfile> Parse(string data)
        {
            data = (data ?? "").Trim().TrimStart('\ufeff').TrimStart();
            var result = new List<RouteProfile>();
            if (data.Length == 0 || data.Length > 4000000) return result;
            if (data.StartsWith("{") || data.StartsWith("["))
            {
                object parsed;
                try { parsed = Json().DeserializeObject(data); }
                catch (ArgumentException) { throw new RouteException("Не удалось прочитать JSON Xray."); }
                var records = parsed as IList ?? new object[] { parsed };
                foreach (var record in records.OfType<Dictionary<string, object>>())
                {
                    var entries = Get(record, "outbounds") as IList ?? new object[] { record };
                    string label = Text(record, "remarks");
                    foreach (var entry in entries.OfType<Dictionary<string, object>>())
                        Add(result, label.Length == 0 ? Text(entry, "tag") : label, entry);
                }
            }
            else
            {
                if (!data.Contains("://"))
                {
                    try
                    {
                        string encoded = String.Concat(data.Where(c => !Char.IsWhiteSpace(c))).Replace('-', '+').Replace('_', '/');
                        data = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
                    }
                    catch (FormatException) { return result; }
                    catch (DecoderFallbackException) { return result; }
                }
                foreach (string line in data.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    Uri uri;
                    if (!Uri.TryCreate(line.Trim().TrimStart('\ufeff'), UriKind.Absolute, out uri)) continue;
                    var outbound = ParseLink(uri);
                    if (outbound != null) Add(result, Uri.UnescapeDataString(uri.Fragment.TrimStart('#')), outbound);
                }
            }
            return result;
        }

        private static void Add(List<RouteProfile> result, string label, Dictionary<string, object> outbound)
        {
            string protocol;
            if (!Supported.TryGetValue(Text(outbound, "protocol"), out protocol) ||
                !(Get(outbound, "settings") is Dictionary<string, object>)) return;
            label = new string((label ?? "").Where(c => !Char.IsControl(c)).Take(128).ToArray()).Trim();
            string key;
            using (var hash = SHA256.Create())
                key = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(Json().Serialize(outbound))));
            if (!result.Any(p => p.Key == key))
                result.Add(new RouteProfile { Label = label.Length > 0 ? label : "Сервер " + (result.Count + 1),
                    Key = key, Protocol = protocol, Outbound = outbound });
        }

        private static Dictionary<string, object> ParseLink(Uri uri)
        {
            string scheme = uri.Scheme;
            bool hysteria = scheme == "hy2" || scheme == "hysteria2";
            if (!hysteria && scheme != "vless" && scheme != "trojan") return null;
            if (uri.Host.Length == 0 || uri.UserInfo.Length == 0 || uri.Port == 0) return null;
            string address = uri.DnsSafeHost;
            int port = uri.Port < 0 ? 443 : uri.Port;
            string secret = Uri.UnescapeDataString(uri.UserInfo);
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var stream = new Dictionary<string, object>();
            object settings;
            string protocol = scheme;
            if (hysteria)
            {
                if (query.AllKeys.Any(k => k != "sni" && k != "insecure" && k != "alpn") ||
                    (query["insecure"] != null && query["insecure"] != "0")) return null;
                protocol = "hysteria";
                settings = new { version = 2, address, port };
                stream["network"] = "hysteria";
                stream["hysteriaSettings"] = new { version = 2, auth = secret };
                stream["security"] = "tls";
                stream["tlsSettings"] = new { serverName = query["sni"] ?? address, alpn = (query["alpn"] ?? "h3").Split(',') };
            }
            else
            {
                string network = query["type"] ?? "tcp";
                string security = query["security"] ?? (scheme == "trojan" ? "tls" : "none");
                if (!new[] { "tcp", "raw", "ws", "grpc", "xhttp" }.Contains(network) ||
                    !new[] { "tls", "reality" }.Contains(security) ||
                    (query["headerType"] != null && query["headerType"] != "none") ||
                    (query["allowInsecure"] != null && query["allowInsecure"] != "0") ||
                    (query["insecure"] != null && query["insecure"] != "0") ||
                    query.AllKeys.Any(k => !new[] { "type", "security", "headerType", "allowInsecure", "insecure",
                        "sni", "fp", "alpn", "pbk", "sid", "spx", "flow", "encryption", "host", "path",
                        "serviceName", "mode", "authority" }.Contains(k))) return null;
                if (security == "reality" && String.IsNullOrEmpty(query["pbk"])) return null;
                stream["network"] = network;
                stream["security"] = security;
                stream[security + "Settings"] = security == "reality" ?
                    (object)new { serverName = query["sni"] ?? address, fingerprint = query["fp"] ?? "chrome",
                        publicKey = query["pbk"], shortId = query["sid"] ?? "", spiderX = query["spx"] ?? "/" } :
                    new { serverName = query["sni"] ?? address, fingerprint = query["fp"] ?? "", alpn =
                        String.IsNullOrEmpty(query["alpn"]) ? new string[0] : query["alpn"].Split(',') };
                if (network == "ws") stream["wsSettings"] = new { path = query["path"] ?? "/", host = query["host"] ?? "" };
                if (network == "grpc") stream["grpcSettings"] = new { serviceName = query["serviceName"] ?? "",
                    authority = query["authority"] ?? "", multiMode = query["mode"] == "multi" };
                if (network == "xhttp") stream["xhttpSettings"] = new { path = query["path"] ?? "/",
                    host = query["host"] ?? "", mode = query["mode"] ?? "auto" };
                settings = scheme == "vless" ? (object)new { vnext = new[] { new { address, port, users = new[] {
                    new { id = secret, encryption = query["encryption"] ?? "none", flow = query["flow"] ?? "" } } } } } :
                    new { servers = new[] { new { address, port, password = secret } } };
            }
            return Json().Deserialize<Dictionary<string, object>>(Json().Serialize(new { protocol, settings, streamSettings = stream }));
        }

        internal static string Fetch(string address)
        {
            Uri uri;
            if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out uri) || uri.Scheme != "https"
                || String.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length > 0)
                throw new RouteException("Введите HTTPS-ссылку на подписку.");
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create(uri);
                req.UserAgent = "Happ";
                req.AllowAutoRedirect = false;
                req.Timeout = 12000;
                req.ReadWriteTimeout = 10000;
                using (var response = (HttpWebResponse)req.GetResponse())
                {
                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new RouteException("Сервис подписки не вернул список профилей.");
                    using (var input = response.GetResponseStream())
                    using (var data = new MemoryStream())
                    {
                        var buffer = new byte[8192];
                        for (int count; (count = input.Read(buffer, 0, buffer.Length)) != 0;)
                        {
                            if (data.Length + count > 4000000)
                                throw new RouteException("Ответ сервиса подписки слишком большой.");
                            data.Write(buffer, 0, count);
                        }
                        return Encoding.UTF8.GetString(data.ToArray());
                    }
                }
            }
            catch (WebException) { throw new RouteException("Не получилось получить профиль. Проверьте ссылку и подключение к интернету."); }
        }

        internal static List<RouteProfile> Load()
        {
            if (!File.Exists(Cache)) return new List<RouteProfile>();
            return Parse(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(Cache), null, DataProtectionScope.CurrentUser)));
        }

        internal static void Save(string data)
        {
            Directory.CreateDirectory(Folder);
            string staging = Path.Combine(Folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(staging, ProtectedData.Protect(Encoding.UTF8.GetBytes(data), null, DataProtectionScope.CurrentUser));
                if (File.Exists(Cache)) File.Replace(staging, Cache, null); else File.Move(staging, Cache);
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }

        internal static void SaveProfiles(IEnumerable<RouteProfile> profiles)
        {
            Save(Json().Serialize(profiles.Select(p => new { remarks = p.Label, outbounds = new[] { p.Outbound } })));
        }

        internal static string BuildConfig(RouteProfile profile, string adapter, int port)
        {
            var json = Json();
            var outbound = json.Deserialize<Dictionary<string, object>>(json.Serialize(profile.Outbound));
            outbound.Remove("proxySettings");
            var stream = Get(outbound, "streamSettings") as Dictionary<string, object> ?? new Dictionary<string, object>();
            var options = Get(stream, "sockopt") as Dictionary<string, object> ?? new Dictionary<string, object>();
            options.Remove("dialerProxy");
            options["interface"] = adapter;
            stream["sockopt"] = options;
            outbound["streamSettings"] = stream;
            return json.Serialize(new {
                log = new { loglevel = "none" },
                inbounds = new[] { new { listen = "127.0.0.1", port = port, protocol = "http" } },
                outbounds = new[] { outbound }
            });
        }
    }
}
