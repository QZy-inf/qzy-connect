using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace QZyRoute
{
    internal sealed class CodexAccounts
    {
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "QZyConnectPublic", "accounts");
        private readonly string liveFile = Path.Combine(DefaultHome(), "auth.json");

        private static string DefaultHome()
        {
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            return String.IsNullOrWhiteSpace(home)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
                : Path.GetFullPath(home);
        }

        internal List<CodexAccount> Load()
        {
            if (!Directory.Exists(root)) return new List<CodexAccount>();
            return Directory.GetFiles(root, "*.qzy-account").Select(Read).OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        internal string ActiveIdentity()
        {
            var live = ReadLive();
            return live == null ? null : live.Identity;
        }

        internal CodexAccount AddCurrent(string label)
        {
            var live = ReadLive();
            if (live == null) throw new RouteException("Codex не сохранил вход ChatGPT в локальном auth.json.");
            return Register(live, label);
        }

        internal CodexAccount SignIn(string label, CodexAccount expected, CancellationToken cancellation)
        {
            return WithStaging(home =>
            {
                using (var rpc = new CodexRpc(home, cancellation))
                {
                    string loginId;
                    Uri uri = rpc.BeginBrowserLogin(out loginId);
                    LoginBrowser.Open(uri);
                    rpc.WaitForLogin(loginId);
                    var session = ParseAuth(File.ReadAllText(Path.Combine(home, "auth.json")));
                    if (expected != null && expected.Identity != session.Identity)
                        throw new RouteException("В браузере был выбран другой аккаунт. Повторите вход с нужной учётной записью.");
                    return Register(session, label);
                }
            });
        }

        internal void Rename(CodexAccount account, string label)
        {
            label = (label ?? "").Trim();
            if (label.Length == 0 || label.Length > 100 || label.Any(Char.IsControl))
                throw new RouteException("Укажите название аккаунта, до 100 символов.");
            var saved = Read(account.Path);
            saved.Label = label;
            Save(saved);
        }

        internal CodexQuota Check(CodexAccount account, CancellationToken cancellation)
        {
            var live = ReadLive();
            bool active = live != null && live.Identity == account.Identity;
            var saved = active ? live : ParseAuth(Read(account.Path).Auth);
            return WithStaging(home =>
            {
                string path = Path.Combine(home, "auth.json");
                if (!active) WriteAtomic(path, Encoding.UTF8.GetBytes(saved.Raw));
                try
                {
                    using (var rpc = new CodexRpc(home, cancellation))
                    {
                        if (active)
                            rpc.Call("account/login/start", new { type = "chatgptAuthTokens", accessToken = saved.AccessToken,
                                chatgptAccountId = saved.AccountId, chatgptPlanType = saved.Plan }, 15000);
                        return CodexQuota.Parse(rpc.Call("account/rateLimits/read", new { }, 30000));
                    }
                }
                finally
                {
                    if (!active && File.Exists(path))
                    {
                        string latest = File.ReadAllText(path);
                        if (saved.Raw != latest && ParseAuth(latest).Identity == account.Identity)
                        {
                            account.Auth = latest;
                            Save(account);
                        }
                    }
                }
            });
        }

        internal CodexQuota Switch(CodexAccount account, CancellationToken cancellation)
        {
            if (ActiveIdentity() == account.Identity)
            {
                if (!Chat.ManagedLaunch()) Chat.Restart();
                return null;
            }
            CodexQuota quota = Check(account, cancellation);
            cancellation.ThrowIfCancellationRequested();
            string target = Read(account.Path).Auth;
            bool closed = false;
            try
            {
                if (Chat.IsOpen()) Chat.Close();
                closed = true;
                string previous = File.Exists(liveFile) ? File.ReadAllText(liveFile) : null;
                if (previous != null)
                {
                    WriteProtected(Path.Combine(root, "last-switch.recovery"), previous);
                    var outgoing = TryParseAuth(previous);
                    if (outgoing != null)
                    {
                        var registered = Load().FirstOrDefault(a => a.Identity == outgoing.Identity);
                        if (registered != null)
                        {
                            registered.Auth = previous;
                            Save(registered);
                        }
                    }
                }
                WriteAtomic(liveFile, Encoding.UTF8.GetBytes(target));
                try
                {
                    Chat.Open();
                    if (ActiveIdentity() != account.Identity)
                        throw new RouteException("ChatGPT не подтвердил выбранную сессию.");
                    return quota;
                }
                catch
                {
                    try
                    {
                        if (Chat.IsOpen()) Chat.Close();
                        if (previous == null) File.Delete(liveFile);
                        else WriteAtomic(liveFile, Encoding.UTF8.GetBytes(previous));
                    }
                    catch
                    {
                        throw new RouteException("Не удалось восстановить предыдущую сессию. Зашифрованная копия сохранена в данных QZy.");
                    }
                    throw;
                }
            }
            catch
            {
                if (closed) { try { if (!Chat.IsOpen()) Chat.Open(); } catch { } }
                throw;
            }
        }

        private CodexAccount Register(AuthSession session, string label)
        {
            var account = Load().FirstOrDefault(a => a.Identity == session.Identity);
            if (account == null)
                account = new CodexAccount { Label = session.Label, Identity = session.Identity,
                    Path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".qzy-account") };
            if (!String.IsNullOrWhiteSpace(label)) account.Label = label;
            account.Plan = session.Plan;
            account.Auth = session.Raw;
            Save(account);
            return account;
        }

        private AuthSession ReadLive()
        {
            return File.Exists(liveFile) ? TryParseAuth(File.ReadAllText(liveFile)) : null;
        }

        private AuthSession TryParseAuth(string raw)
        {
            try { return ParseAuth(raw); }
            catch (ArgumentException) { return null; }
            catch (FormatException) { return null; }
            catch (RouteException) { return null; }
        }

        private AuthSession ParseAuth(string raw)
        {
            var document = json.Deserialize<Dictionary<string, object>>(raw);
            var tokens = CodexRpc.Object(document, "tokens");
            string accountId = Convert.ToString(CodexRpc.Value(tokens, "account_id"));
            string access = Convert.ToString(CodexRpc.Value(tokens, "access_token"));
            var idToken = Convert.ToString(CodexRpc.Value(tokens, "id_token")).Split('.');
            if (String.IsNullOrWhiteSpace(accountId) || String.IsNullOrWhiteSpace(access) || idToken.Length != 3)
                throw new RouteException("В сохранённой сессии нет входа ChatGPT.");
            string claimsPart = idToken[1].Replace('-', '+').Replace('_', '/');
            claimsPart = claimsPart.PadRight((claimsPart.Length + 3) / 4 * 4, '=');
            var claims = json.Deserialize<Dictionary<string, object>>(
                Encoding.UTF8.GetString(Convert.FromBase64String(claimsPart)));
            var openAi = CodexRpc.Object(claims, "https://api.openai.com/auth");
            string user = Convert.ToString(CodexRpc.Value(openAi, "chatgpt_user_id"));
            if (String.IsNullOrEmpty(user)) user = Convert.ToString(CodexRpc.Value(claims, "sub"));
            if (String.IsNullOrEmpty(user)) throw new RouteException("В сессии Codex отсутствует идентификатор аккаунта.");
            string plan = Convert.ToString(CodexRpc.Value(openAi, "chatgpt_plan_type"));
            string email = Convert.ToString(CodexRpc.Value(claims, "email"));
            return new AuthSession { Raw = raw, AccessToken = access, AccountId = accountId, Plan = plan,
                Identity = user + "/" + accountId, Label = String.IsNullOrWhiteSpace(email) ? "Аккаунт ChatGPT" : email };
        }

        private CodexAccount Read(string path)
        {
            var content = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                var account = json.Deserialize<CodexAccount>(Encoding.UTF8.GetString(content));
                account.Path = path;
                return account;
            }
            finally { Array.Clear(content, 0, content.Length); }
        }

        internal void SaveProduct(CodexAccount account, string value, string price)
        {
            var url = ParseProductUrl(value);
            var saved = Read(account.Path);
            saved.ProductUrl = url == null ? null : url.AbsoluteUri;
            saved.PurchasePriceRub = ParsePurchasePrice(price);
            Save(saved);
        }

        private static decimal? ParsePurchasePrice(string value)
        {
            value = (value ?? "").Trim().Replace(',', '.');
            if (value.Length == 0) return null;
            decimal amount;
            if (!Decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount) ||
                amount > 999999999M || Decimal.Round(amount, 2) != amount)
                throw new RouteException("Введите стоимость в рублях, например 250,50.");
            return amount;
        }

        internal static Uri ParseProductUrl(string value)
        {
            value = (value ?? "").Trim();
            if (value.Length == 0) return null;
            Uri url;
            if (value.Length > 4096 || value.Any(Char.IsControl) ||
                !Uri.TryCreate(value, UriKind.Absolute, out url) ||
                (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) ||
                String.IsNullOrEmpty(url.Host) || !String.IsNullOrEmpty(url.UserInfo))
                throw new RouteException("Введите полный адрес товара, начинающийся с https:// или http://.");
            return url;
        }

        private void Save(CodexAccount account)
        {
            WriteProtected(account.Path, json.Serialize(new { account.Label, account.Identity, account.Plan,
                account.Auth, account.ProductUrl, account.PurchasePriceRub }));
        }

        private static void WriteProtected(string path, string value)
        {
            byte[] content = Encoding.UTF8.GetBytes(value);
            try { WriteAtomic(path, ProtectedData.Protect(content, null, DataProtectionScope.CurrentUser)); }
            finally { Array.Clear(content, 0, content.Length); }
        }

        private static void WriteAtomic(string path, byte[] value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(staging, value);
                if (File.Exists(path)) File.Replace(staging, path, null);
                else File.Move(staging, path);
            }
            finally { File.Delete(staging); }
        }

        private T WithStaging<T>(Func<string, T> operation)
        {
            string home = Path.Combine(root, "session", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(home);
            try
            {
                File.WriteAllText(Path.Combine(home, "config.toml"),
                    "cli_auth_credentials_store = \"file\"\n[features]\nplugins = false\napps = false\n");
                return operation(home);
            }
            finally { Directory.Delete(home, true); }
        }

        private sealed class AuthSession
        {
            internal string Raw, AccessToken, Identity, Label, AccountId, Plan;
        }
    }

    internal sealed class CodexAccount
    {
        public string Label { get; set; }
        public string Identity { get; set; }
        public string Plan { get; set; }
        public string Auth { get; set; }
        public string ProductUrl { get; set; }
        public decimal? PurchasePriceRub { get; set; }
        internal string Path;
    }

    internal sealed class CodexQuota
    {
        internal double? FiveHours, Week;
        internal DateTimeOffset? FiveHoursReset, WeekReset;

        internal static CodexQuota Parse(Dictionary<string, object> response)
        {
            var buckets = CodexRpc.Object(response, "rateLimitsByLimitId");
            var main = CodexRpc.Object(buckets, "codex") ?? CodexRpc.Object(response, "rateLimits");
            if (main == null || !String.IsNullOrEmpty(Convert.ToString(CodexRpc.Value(main, "limitId"))) &&
                Convert.ToString(CodexRpc.Value(main, "limitId")) != "codex")
                throw new RouteException("Сервис не вернул основной лимит Codex.");
            var quota = new CodexQuota();
            foreach (string key in new[] { "primary", "secondary" })
            {
                var window = CodexRpc.Object(main, key);
                double used;
                if (!Double.TryParse(Convert.ToString(CodexRpc.Value(window, "usedPercent"), CultureInfo.InvariantCulture),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out used) || used < 0 || Double.IsNaN(used) || Double.IsInfinity(used)) continue;
                long timestamp;
                DateTimeOffset? reset = Int64.TryParse(Convert.ToString(CodexRpc.Value(window, "resetsAt")), out timestamp) &&
                    timestamp > 0 && timestamp <= 253402300799L
                    ? (DateTimeOffset?)new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(timestamp) : null;
                switch (Convert.ToString(CodexRpc.Value(window, "windowDurationMins")))
                {
                    case "300": quota.FiveHours = Math.Max(0, 100 - used); quota.FiveHoursReset = reset; break;
                    case "10080": quota.Week = Math.Max(0, 100 - used); quota.WeekReset = reset; break;
                }
            }
            return quota;
        }
    }
}
