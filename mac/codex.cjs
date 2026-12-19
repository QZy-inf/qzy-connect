const fs = require("node:fs/promises");
const {constants} = require("node:fs");
const path = require("node:path");
const {homedir} = require("node:os");
const {randomUUID} = require("node:crypto");
const {spawn,execFile} = require("node:child_process");
const {promisify} = require("node:util");
const readline = require("node:readline");
const delay = require("node:timers/promises").setTimeout;
const {proxyEnvironment} = require("./tunnel.cjs");
const run = promisify(execFile);
const authFile = path.join(process.env.CODEX_HOME || path.join(homedir(),".codex"),"auth.json");

async function findExecutable(candidates) {
  for (const candidate of candidates) {
    try { await fs.access(candidate,constants.X_OK); return candidate; } catch {}
  }
}

async function atomic(file, data) {
  await fs.mkdir(path.dirname(file),{recursive:true,mode:0o700});
  const stage = path.join(path.dirname(file),"." + randomUUID() + ".tmp");
  try { await fs.writeFile(stage,data,{mode:0o600,flag:"wx"}); await fs.rename(stage,file); }
  finally { await fs.rm(stage,{force:true}); }
}

function identity(auth) {
  const tokens = auth?.tokens;
  if (!tokens?.id_token || !tokens.access_token || !tokens.account_id) return null;
  const claims = JSON.parse(Buffer.from(tokens.id_token.split(".")[1],"base64url").toString("utf8"));
  const details = claims["https://api.openai.com/auth"] || {};
  const user = details.chatgpt_user_id || claims.sub;
  if (!user) return null;
  return {id:user + "/" + tokens.account_id,label:claims.email || "Аккаунт ChatGPT",plan:details.chatgpt_plan_type || ""};
}

async function liveAuth() {
  try { return JSON.parse(await fs.readFile(authFile,"utf8")); }
  catch (error) { if (error.code === "ENOENT") return null; throw error; }
}

class Rpc {
  constructor(executable, home, proxy, signal) {
    const env = {...proxyEnvironment(proxy), CODEX_HOME:home};
    for (const key of ["OPENAI_API_KEY","CODEX_API_KEY","CODEX_ACCESS_TOKEN","OPENAI_BASE_URL"]) delete env[key];
    this.child = spawn(executable,["app-server"],{cwd:home,env,stdio:["pipe","pipe","ignore"]});
    this.child.stdin.on("error",()=>{});
    this.id = 0;
    this.events = [];
    this.signal = signal;
    this.reader = readline.createInterface({input:this.child.stdout})[Symbol.asyncIterator]();
    this.child.on("error",()=>{});
  }
  write(value) { this.child.stdin.write(JSON.stringify(value) + "\n"); }
  async read(timeout) {
    const signal = this.signal;
    signal.throwIfAborted();
    let timer, abort;
    try {
      const row = await Promise.race([this.reader.next(),new Promise((_,reject)=>{
        timer = setTimeout(()=>reject(new Error("Codex не ответил вовремя.")),timeout);
        abort = ()=>reject(signal.reason);
        signal.addEventListener("abort",abort,{once:true});
      })]);
      if (row.done) throw new Error("Codex App Server завершился.");
      try { return JSON.parse(row.value); } catch { return {}; }
    } finally { clearTimeout(timer); signal.removeEventListener("abort",abort); }
  }
  async call(method, params, timeout = 25000) {
    const id = ++this.id;
    this.write({id,method,params});
    const deadline = Date.now() + timeout;
    while (true) {
      const remaining = deadline - Date.now();
      if (remaining <= 0) throw new Error("Codex не ответил вовремя.");
      const message = await this.read(remaining);
      if (message.method === "account/chatgptAuthTokens/refresh") throw new Error("Текущая сессия требует повторного входа.");
      if (message.id !== id) { if (message.method === "account/login/completed") this.events.push(message); continue; }
      if (message.error) throw new Error(method.includes("rateLimits") ? "Codex не вернул лимиты. Проверьте вход и маршрут." : "Codex отклонил запрос.");
      return message.result;
    }
  }
  async waitForLogin(id) {
    const deadline = Date.now() + 240000;
    while (true) {
      const remaining = deadline - Date.now();
      if (remaining <= 0) throw new Error("Время ожидания входа истекло.");
      const event = this.events.shift() || await this.read(remaining);
      if (event.method !== "account/login/completed" || event.params?.loginId !== id) continue;
      if (!event.params.success) throw new Error("OpenAI не завершил вход.");
      return;
    }
  }
  async close() {
    const child = this.child;
    child.stdin.end();
    for (let count=0; count<15 && child.exitCode === null && child.signalCode === null; count++) await delay(50);
    if (child.exitCode === null && child.signalCode === null) child.kill();
  }
}

class Codex {
  constructor(folder, tunnel) { this.folder = folder; this.tunnel = tunnel; }

  async desktop() {
    const bundles = ["Codex.app","ChatGPT.app"].flatMap(name => ["/Applications",path.join(homedir(),"Applications")]
      .map(folder => path.join(folder,name)));
    const executables = bundles.flatMap(bundle => ["Codex","ChatGPT","ChatGPT Atlas"].map(name => path.join(bundle,"Contents","MacOS",name)));
    // Proxy arguments are supported only by an Electron build of the desktop app.
    for (const executable of executables) {
      const frameworks = path.join(path.dirname(executable),"..","Frameworks","Electron Framework.framework");
      if (await findExecutable([executable]) && await fs.stat(frameworks).then(()=>true,()=>false)) return executable;
    }
    throw new Error("Установите настольный Codex для macOS с поддержкой параметров прокси.");
  }

  async rpc(signal, action, savedAuth) {
    const binary = await findExecutable([process.env.QZY_CODEX_BIN,
      ...["/opt/homebrew/bin","/usr/local/bin",path.join(homedir(),".local/bin"),
        "/Applications/Codex.app/Contents/Resources","/Applications/ChatGPT.app/Contents/Resources"]
        .map(folder=>path.join(folder,"codex"))].filter(Boolean));
    if (!binary) throw new Error("Установите Codex CLI. Если он установлен отдельно, задайте QZY_CODEX_BIN.");
    const staging = await fs.mkdtemp(path.join(this.folder,"codex-"));
    let rpc;
    try {
      await fs.writeFile(path.join(staging,"config.toml"),'cli_auth_credentials_store = "file"\n[features]\nplugins = false\napps = false\n',{mode:0o600});
      if (savedAuth) await atomic(path.join(staging,"auth.json"),JSON.stringify(savedAuth));
      rpc = new Rpc(binary, staging, this.tunnel.proxy, signal);
      await rpc.call("initialize",{clientInfo:{name:"qzy-connect",version:"0.1.0"},capabilities:{experimentalApi:true}},15000);
      rpc.write({method:"initialized"});
      return await action(rpc, path.join(staging,"auth.json"));
    } finally {
      if (rpc) await rpc.close();
      await fs.rm(staging,{recursive:true,force:true});
    }
  }

  async login(signal) {
    return this.rpc(signal,async (rpc, file) => {
      const login = await rpc.call("account/login/start",{type:"chatgpt",useHostedLoginSuccessPage:true,appBrand:"chatgpt"});
      const url = new URL(login.authUrl);
      if (url.protocol !== "https:" || !["auth.openai.com","chatgpt.com"].includes(url.hostname))
        throw new Error("Получен неизвестный адрес входа.");
      const browser = await findExecutable(["/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
        "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"]);
      if (!browser) throw new Error("Для входа через прокси установите Chrome или Edge.");
      const browserFolder = path.join(this.folder,"browser-" + new URL(this.tunnel.proxy).port);
      const child = spawn(browser,[`--user-data-dir=${browserFolder}`,"--incognito","--no-first-run",
        `--proxy-server=${this.tunnel.proxy}`,"--proxy-bypass-list=localhost;127.0.0.1;[::1]",url.href],
        {detached:true,stdio:"ignore"});
      child.on("error",()=>{});
      child.unref();
      await rpc.waitForLogin(login.loginId);
      return JSON.parse(await fs.readFile(file,"utf8"));
    });
  }

  async limits(account, signal, save) {
    const live = await liveAuth();
    const active = identity(live)?.id === account.id;
    return this.rpc(signal,async (rpc,file) => {
      if (active) await rpc.call("account/login/start",{type:"chatgptAuthTokens",
        accessToken:live.tokens.access_token,chatgptAccountId:live.tokens.account_id,chatgptPlanType:account.plan});
      try {
        const value = await rpc.call("account/rateLimits/read",{});
        const main = value.rateLimitsByLimitId?.codex ?? value.rateLimits;
        if (!main || main.limitId && main.limitId !== "codex") throw new Error("Не получены основные лимиты Codex.");
        const result = {};
        for (const window of [main.primary,main.secondary]) {
          const key = window?.windowDurationMins === 300 ? "five" : window?.windowDurationMins === 10080 ? "week" : "";
          if (!key || !Number.isFinite(window.usedPercent)) continue;
          result[key] = Math.max(0,100-window.usedPercent);
          if (window.resetsAt) result[key+"Reset"] = new Date(window.resetsAt*1000).toLocaleString("ru-RU",
            {hour:"2-digit",minute:"2-digit",...(key === "week" ? {weekday:"short"} : {})});
        }
        return result;
      } finally {
        if (!active) {
          const updated = JSON.parse(await fs.readFile(file,"utf8"));
          if (identity(updated)?.id === account.id && JSON.stringify(updated) !== JSON.stringify(account.auth)) {
            account.auth = updated;
            await save();
          }
        }
      }
    },active ? null : account.auth);
  }

  async restart(beforeLaunch = async()=>{}) {
    const desktop = await this.desktop();
    const instancePids = async () => {
      const {stdout} = await run("/bin/ps",["-axo","pid=,command="]);
      return stdout.split("\n").map(line=>line.trim().match(/^(\d+) (.+)$/))
        .filter(row=>row && (row[2]===desktop || row[2].startsWith(desktop+" "))).map(row=>Number(row[1]));
    };
    for (const pid of await instancePids()) {
      try { process.kill(pid,"SIGTERM"); } catch (error) { if(error.code!=="ESRCH") throw error; }
    }
    for (let i=0; i<30 && (await instancePids()).length; i++) await delay(250);
    if ((await instancePids()).length) throw new Error("Завершите приложение Codex и повторите перезапуск.");
    await beforeLaunch();
    const child = spawn(desktop,[`--proxy-server=${this.tunnel.proxy}`,"--disable-quic"],
      {env:proxyEnvironment(this.tunnel.proxy),stdio:"ignore",detached:true});
    await new Promise((resolve,reject)=>{child.once("spawn",resolve);child.once("error",reject);});
    child.unref();
    await delay(600);
    if (child.exitCode !== null || child.signalCode) throw new Error("Настольный Codex не запустился.");
  }
}

module.exports = {Codex,identity,liveAuth,atomic,authFile};
