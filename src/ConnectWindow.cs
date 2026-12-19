using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace QZyRoute
{
    internal sealed class ConnectWindow : Form
    {
        private const string AppPage = "https://qzy-connect.local/";
        private readonly WebView2 web = new WebView2();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly System.Windows.Forms.Timer monitor = new System.Windows.Forms.Timer { Interval = 2500 };
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly CodexAccounts store = new CodexAccounts();
        private readonly Tunnel tunnel = new Tunnel();
        private readonly Dictionary<string, CheckResult> checkedAccounts = new Dictionary<string, CheckResult>();
        private List<RouteProfile> profiles = new List<RouteProfile>();
        private List<CodexAccount> accounts = new List<CodexAccount>();
        private string activeIdentity, routeName = "", selectedRoute = "", selectedAdapter = "";
        private string status = "", target = "accounts", desktop = "Запуск через QZy";
        private bool error, connected, quitting, webLoaded, autostart, canCancel;
        private CancellationTokenSource operation;
        private readonly string launchMode, previewFile;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

        internal ConnectWindow(string launchMode, string previewFile)
        {
            this.launchMode = launchMode;
            this.previewFile = previewFile;
            Text = "QZy Connect";
            Icon = Program.AppIcon;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(950, 510);
            MinimumSize = new Size(760, 455);
            BackColor = Color.FromArgb(20, 26, 36);
            web.DefaultBackgroundColor = BackColor;
            web.Dock = DockStyle.Fill;
            Controls.Add(web);
            HandleCreated += delegate {
                int enabled = 1;
                DwmSetWindowAttribute(Handle, 20, ref enabled, sizeof(int));
                int round = 2;
                DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
            };
            if (previewFile != null)
            {
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                Location = new Point(40, 40);
                Opacity = 0.01;
                LoadSample();
            }
            else
            {
                try { profiles = Profiles.Load(); } catch { status = "Не удалось прочитать подписку QZy."; error = true; }
                autostart = Chat.Autostart;
                selectedRoute = Chat.Preference;
                selectedAdapter = Chat.PreferredAdapter;
                ReloadAccounts();
            }
            tray.Icon = Icon;
            tray.Text = "QZy Connect";
            tray.ContextMenuStrip = new ContextMenuStrip();
            tray.ContextMenuStrip.Items.Add("Открыть", null, delegate { Reveal(); });
            tray.ContextMenuStrip.Items.Add("Выйти", null, delegate {
                if (operation != null) return;
                quitting = true; Close();
            });
            tray.DoubleClick += delegate { Reveal(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (e.CloseReason != CloseReason.UserClosing || quitting || previewFile != null) return;
                e.Cancel = true;
                if (operation == null) { Hide(); tray.Visible = true; }
            };
            FormClosed += delegate {
                monitor.Dispose();
                if (operation != null) operation.Cancel();
                tray.Dispose();
                tunnel.Dispose();
            };
            monitor.Tick += delegate {
                if (connected && !tunnel.Active && operation == null)
                {
                    connected = false;
                    desktop = "Прокси отключён";
                    Say("Подключение прервано. Откройте раздел «Подключение».", true);
                }
            };
            Shown += async delegate { await Initialize(); };
        }

        private async Task Initialize()
        {
            try
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "QZyConnectPublic", "webview");
                var environment = await CoreWebView2Environment.CreateAsync(null, folder);
                await web.EnsureCoreWebView2Async(environment);
                var core = web.CoreWebView2;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsZoomControlEnabled = false;
                core.NavigationStarting += delegate(object sender, CoreWebView2NavigationStartingEventArgs e) {
                    if (e.Uri != AppPage) e.Cancel = true;
                };
                core.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs e) { e.Handled = true; };
                core.WebMessageReceived += Receive;
                string document = Resource("Connect.html").Replace("/* QZy styles */", Resource("Connect.css"))
                    .Replace("/* QZy app */", Resource("Connect.js"));
                byte[] html = Encoding.UTF8.GetBytes(document);
                core.AddWebResourceRequestedFilter(AppPage + "*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += delegate(object sender, CoreWebView2WebResourceRequestedEventArgs e) {
                    if (e.Request.Uri == AppPage && e.Request.Method == "GET")
                        e.Response = environment.CreateWebResourceResponse(new MemoryStream(html, false),
                            200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
                    else e.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                };
                if (previewFile != null)
                {
                    core.NavigationCompleted += delegate(object sender, CoreWebView2NavigationCompletedEventArgs e) {
                        PreviewNote("Navigation: " + e.IsSuccess + " " + e.WebErrorStatus);
                    };
                    PreviewNote("WebView initialized.");
                }
                core.Navigate(AppPage);
                monitor.Start();
            }
            catch (Exception failure)
            {
                PreviewNote("Initialize: " + failure.GetType().Name);
                if (previewFile == null) MessageBox.Show(this, "Не удалось открыть интерфейс. Проверьте наличие Microsoft Edge WebView2 Runtime.",
                    "QZy Connect", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Environment.ExitCode = 1;
                quitting = true;
                Close();
            }
        }

        private void PreviewNote(string text)
        {
            if (previewFile != null) File.AppendAllText(previewFile + ".log", text + Environment.NewLine);
        }

        private static string Resource(string name)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("QZy." + name))
            using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
        }

        private void Reveal()
        {
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        private void Send()
        {
            if (!webLoaded || IsDisposed) return;
            var routes = profiles.Select(p => new { key = p.Key, label = p.ToString() });
            web.CoreWebView2.PostWebMessageAsJson(json.Serialize(new {
                accounts = accounts.Select(account => {
                    CheckResult check;
                    checkedAccounts.TryGetValue(account.Identity, out check);
                    CodexQuota quota = check == null ? null : check.Quota;
                    return new { id = account.Identity, label = account.Label, active = account.Identity == activeIdentity,
                        plan = CultureInfo.CurrentCulture.TextInfo.ToTitleCase(account.Plan ?? ""),
                        productUrl = account.ProductUrl,
                        purchasePriceRub = account.PurchasePriceRub,
                        five = quota != null ? quota.FiveHours : null, week = quota != null ? quota.Week : null,
                        fiveReset = FormatReset(quota == null ? null : quota.FiveHoursReset, "HH:mm"),
                        weekReset = FormatReset(quota == null ? null : quota.WeekReset, "ddd HH:mm"),
                        time = check == null ? "Не проверен" : check.Error != null ? "Ошибка" : check.Time.ToString("HH:mm"),
                        error = check == null ? null : check.Error };
                }),
                routes, adapters = Adapters(), selectedRoute, selectedAdapter, connected,
                routeName, status, statusTarget = target, error, desktop, autostart,
                busy = operation != null, canCancel
            }));
        }

        private static string FormatReset(DateTimeOffset? time, string format)
        {
            return time.HasValue ? time.Value.ToLocalTime().ToString(format, CultureInfo.GetCultureInfo("ru-RU")) : "";
        }

        private static string[] Adapters()
        {
            return NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                n.OperationalStatus == OperationalStatus.Up && (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)).OrderByDescending(n => n.Name == "Ethernet")
                .Select(n => n.Name).ToArray();
        }

        private void ReloadAccounts()
        {
            try
            {
                accounts = store.Load();
                activeIdentity = store.ActiveIdentity();
            }
            catch { status = "Не удалось прочитать локальные профили QZy."; error = true; }
        }

        private void Say(string message, bool failed = false)
        {
            status = message;
            error = failed;
            Send();
        }

        private async void Receive(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            PreviewNote("Web message from local document: " + (e.Source == AppPage));
            if (e.Source != AppPage) return;
            Dictionary<string, object> data;
            try { data = json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson); }
            catch (ArgumentException) { return; }
            string action = TextValue(data, "action");
            if (action == "ready")
            {
                if (webLoaded) return;
                webLoaded = true;
                Send();
                if (previewFile != null)
                {
                    try
                    {
                        await Task.Delay(350);
                        using (FileStream image = File.Create(previewFile))
                            await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
                    }
                    catch { Environment.ExitCode = 1; }
                    quitting = true; Close();
                }
                else if (launchMode != "")
                {
                    await Run("route", "Подключаю прокси…", false, async token =>
                    {
                        await ApplyRoute(selectedRoute, selectedAdapter);
                        if (launchMode == "restart") await Task.Run((Action)Chat.Restart);
                        if (launchMode == "autostart") await Task.Run((Action)Chat.Open);
                        desktop = await Task.Run((Func<bool>)Chat.ManagedLaunch) ? "Открыто через прокси" : "Запуск через QZy";
                        Say(RouteStatus());
                    });
                }
                return;
            }
            if (previewFile != null) return;
            if (action == "cancel") { if (canCancel && operation != null) operation.Cancel(); return; }
            if (operation != null) return;
            string key = TextValue(data, "route"), adapter = TextValue(data, "adapter"), value = TextValue(data, "value");
            string id = TextValue(data, "id");
            var account = accounts.FirstOrDefault(entry => entry.Identity == id);
            if (new[] { "switch", "check", "rename", "reauth", "productLink", "openProduct" }.Contains(action) && account == null) return;
            switch (action)
            {
                case "connect":
                case "restart":
                    await Run("route", "Проверяю выбранный маршрут…", false, async token =>
                    {
                        await ApplyRoute(key, adapter);
                        if (action == "restart")
                        {
                            Say("Перезапускаю ChatGPT…");
                            await Task.Run((Action)Chat.Restart);
                            desktop = "Открыто через прокси";
                        }
                        Say(RouteStatus());
                    });
                    return;
                case "fullRestart":
                    await Run("route", "Перезапускаю QZy и ChatGPT…", false, token =>
                    {
                        string name;
                        var profile = FindRoute(key, adapter, out name);
                        Chat.Preference = profile.Key;
                        Chat.PreferredAdapter = name;
                        LaunchReplacement();
                        quitting = true;
                        Close();
                        return Task.FromResult(0);
                    });
                    return;
                case "importFile":
                case "subscription":
                    await Run("route", "Обновляю подписку…", false, async token =>
                    {
                        string input = value;
                        if (action == "importFile")
                        {
                            using (var dialog = new OpenFileDialog { Filter = "Файлы профилей|*.json;*.txt|Все файлы|*.*" })
                            {
                                if (dialog.ShowDialog(this) != DialogResult.OK) { Say(""); return; }
                                if (new FileInfo(dialog.FileName).Length > 4000000) throw new RouteException("Файл профилей слишком большой.");
                                input = File.ReadAllText(dialog.FileName);
                            }
                        }
                        profiles = await Task.Run(() => {
                            string fetched = action == "subscription" ? Profiles.Import(input) : input;
                            var result = Profiles.Parse(fetched);
                            if (result.Count == 0) throw new RouteException("В источнике нет поддерживаемых профилей. Для сложных маршрутов используйте JSON Xray.");
                            var merged = profiles.Concat(result).GroupBy(p => p.Key).Select(group => group.Last()).ToList();
                            Profiles.SaveProfiles(merged);
                            return merged;
                        });
                        Say("Доступно маршрутов: " + profiles.Count + ".");
                    });
                    return;
                case "startup":
                    try { Chat.Autostart = object.Equals(CodexRpc.Value(data, "enabled"), true); autostart = Chat.Autostart; target = "route"; Say(""); }
                    catch { target = "route"; Say("Windows не сохранила настройку автозапуска.", true); }
                    return;
                case "saveCurrent":
                    await Run("accounts", "Сохраняю текущий вход…", false, async token =>
                    {
                        var saved = await Task.Run(() => store.AddCurrent(value));
                        ReloadAccounts();
                        Say("Сохранён аккаунт «" + saved.Label + "».");
                    });
                    return;
                case "rename":
                    await Run("accounts", "Сохраняю название…", false, async token =>
                    {
                        await Task.Run(() => store.Rename(account, value));
                        ReloadAccounts();
                        Say("Название сохранено.");
                    });
                    return;
                case "productLink":
                    await Run("accounts", "Сохраняю ссылку…", false, async token =>
                    {
                        string price = TextValue(data, "price");
                        await Task.Run(() => store.SaveProduct(account, value, price));
                        ReloadAccounts();
                        Say("Данные покупки сохранены.");
                    });
                    return;
                case "feedback":
                    try
                    {
                        using (var browser = Process.Start(new ProcessStartInfo("https://t.me/qzyssh") { UseShellExecute = true })) { }
                    }
                    catch (System.ComponentModel.Win32Exception) { Say("Откройте Telegram и найдите @qzyssh.", true); }
                    return;
                case "openProduct":
                    target = "accounts";
                    try
                    {
                        var url = CodexAccounts.ParseProductUrl(account.ProductUrl);
                        if (url != null)
                            using (var browser = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })) { }
                    }
                    catch (RouteException failure) { Say(failure.Message, true); }
                    catch (System.ComponentModel.Win32Exception) { Say("Не удалось открыть ссылку в браузере.", true); }
                    return;
                case "add":
                case "reauth":
                    await Run("accounts", "Подключаю маршрут для входа OpenAI…", true, async token =>
                    {
                        await EnsureRoute(key, adapter);
                        token.ThrowIfCancellationRequested();
                        Say("Завершите вход OpenAI в открывшемся окне браузера.");
                        var saved = await Task.Run(() => store.SignIn(value, account, token), token);
                        ReloadAccounts();
                        Say("Сохранён аккаунт «" + saved.Label + "».");
                    });
                    return;
                case "refresh":
                case "check":
                    await Run("accounts", "Подключаю прокси для проверки…", true, async token =>
                    {
                        await EnsureRoute(key, adapter);
                        await Check(action == "refresh" ? accounts.ToArray() : new[] { account }, token);
                    });
                    return;
                case "switch":
                    await Run("accounts", "Проверяю маршрут и выбранный аккаунт…", false, async token =>
                    {
                        await EnsureRoute(key, adapter);
                        var quota = await Task.Run(() => store.Switch(account, token), token);
                        if (quota != null) checkedAccounts[account.Identity] = new CheckResult { Quota = quota, Time = DateTime.Now };
                        ReloadAccounts();
                        desktop = "Открыто через прокси";
                        Say("Активный аккаунт — «" + account.Label + "».");
                    });
                    return;
            }
        }

        private async Task Run(string page, string message, bool cancellable, Func<CancellationToken, Task> action)
        {
            using (var source = new CancellationTokenSource())
            {
                operation = source;
                canCancel = cancellable;
                target = page;
                Say(message);
                try { await action(source.Token); }
                catch (OperationCanceledException) { Say("Действие отменено."); }
                catch (RouteException failure) { Say(failure.Message, true); }
                catch { Say("Локальная ошибка. Повторите действие.", true); }
                finally { operation = null; canCancel = false; Send(); }
            }
        }

        private async Task Check(CodexAccount[] selected, CancellationToken token)
        {
            int successes = 0;
            string firstError = null;
            foreach (var account in selected)
            {
                token.ThrowIfCancellationRequested();
                Say("Проверяю «" + account.Label + "»…");
                var result = new CheckResult { Time = DateTime.Now };
                try
                {
                    result.Quota = await Task.Run(() => store.Check(account, token), token);
                    successes++;
                }
                catch (OperationCanceledException) { throw; }
                catch (RouteException failure) { result.Error = failure.Message; }
                catch { result.Error = "Локальная ошибка проверки."; }
                if (result.Error != null && firstError == null) firstError = result.Error;
                checkedAccounts[account.Identity] = result;
                Send();
            }
            if (selected.Length == 1) Say(firstError ?? "Лимиты «" + selected[0].Label + "» обновлены.", firstError != null);
            else Say("Проверено " + successes + " из " + selected.Length + ".", firstError != null);
        }

        private Task EnsureRoute(string key, string adapter)
        {
            return connected && tunnel.Active ? Task.FromResult(0) : ApplyRoute(key, adapter);
        }

        private RouteProfile FindRoute(string key, string adapter, out string name)
        {
            var profile = profiles.FirstOrDefault(p => p.Key == key);
            if (profile == null && String.IsNullOrEmpty(key)) profile = profiles.FirstOrDefault();
            if (profile == null) throw new RouteException("Выберите маршрут QZy в разделе «Подключение».");
            name = String.IsNullOrEmpty(adapter) ? Adapters().FirstOrDefault() : adapter;
            if (name == null) throw new RouteException("Подключите Ethernet или Wi-Fi.");
            return profile;
        }

        private async Task ApplyRoute(string key, string adapter)
        {
            string name;
            var profile = FindRoute(key, adapter, out name);
            await Task.Run(() => tunnel.Apply(profile, name));
            connected = true;
            routeName = profile.ToString();
            Chat.Preference = selectedRoute = profile.Key;
            Chat.PreferredAdapter = selectedAdapter = name;
        }

        private string RouteStatus()
        {
            return Tunnel.ProxyPort != Tunnel.Port
                ? "Порт " + Tunnel.Port + " занят. QZy подключён через локальный порт " + Tunnel.ProxyPort + "."
                : "Через прокси · " + routeName;
        }

        private static string TextValue(Dictionary<string, object> data, string key)
        {
            return Convert.ToString(CodexRpc.Value(data, key));
        }

        private static void LaunchReplacement()
        {
            using (var current = Process.GetCurrentProcess())
            using (var child = Process.Start(new ProcessStartInfo(Application.ExecutablePath,
                "--wait-for " + current.Id + " restart") { UseShellExecute = false })) { }
        }

        private void LoadSample()
        {
            profiles = new List<RouteProfile> { new RouteProfile { Key = "sample-1", Label = "Германия", Protocol = "VLESS" },
                new RouteProfile { Key = "sample-2", Label = "Нидерланды", Protocol = "Hysteria2" } };
            accounts = new List<CodexAccount> { new CodexAccount { Label = "Основной", Identity = "first", Plan = "plus" },
                new CodexAccount { Label = "Резервный", Identity = "second", Plan = "plus" },
                new CodexAccount { Label = "Рабочий", Identity = "third", Plan = "pro" } };
            activeIdentity = "first";
            connected = true;
            routeName = "Германия · VLESS";
            desktop = "Открыто через прокси";
            DateTimeOffset today = DateTimeOffset.Now.Date;
            for (int i = 0; i < accounts.Count; i++)
                checkedAccounts[accounts[i].Identity] = new CheckResult { Time = today.Date.AddHours(14).AddMinutes(32),
                    Quota = new CodexQuota { FiveHours = new[] { 12, 91, 64 }[i], Week = new[] { 48, 77, 83 }[i],
                        FiveHoursReset = today.AddHours(new[] { 16d, 19d, 17d }[i]).AddMinutes(10 + i * 10),
                        WeekReset = today.AddDays(3 + i).AddHours(9) } };
        }

        private sealed class CheckResult
        {
            internal CodexQuota Quota;
            internal string Error;
            internal DateTime Time;
        }
    }
}
