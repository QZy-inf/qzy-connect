const {app,BrowserWindow,dialog,ipcMain,protocol,safeStorage,shell} = require("electron");
const fs = require("node:fs/promises");
const path = require("node:path");
const {Tunnel} = require("./tunnel.cjs");
const {Codex,identity,liveAuth,atomic,authFile} = require("./codex.cjs");
const {parseRoutes,loadSource,limit} = require("./routes.cjs");

const page = "qzy://app/";
protocol.registerSchemesAsPrivileged([{scheme:"qzy", privileges:{standard:true,secure:true}}]);
const folder = app.getPath("userData");
const vault = path.join(folder,"profiles.dat");
const tunnel = new Tunnel(path.join(app.isPackaged ? process.resourcesPath : path.join(__dirname,".."),"core","xray"));
const codex = new Codex(folder,tunnel);
const checked = new Map();
let window, operation, status = "", error = false, target = "accounts", canCancel = false;
let data = {accounts:[],routes:[],selectedRoute:""}, active = "", desktop = "Запуск через QZy";

async function save() {
  if (!safeStorage.isEncryptionAvailable()) throw new Error("Связка ключей macOS недоступна.");
  await atomic(vault,safeStorage.encryptString(JSON.stringify(data)));
}

function report() {
  if (!window || window.isDestroyed()) return;
  window.webContents.send("qzy:state",{
    platform:"mac", status, error, statusTarget:target, canCancel, busy:Boolean(operation),
    desktop, connected:tunnel.active, routeName:tunnel.profile?.label || "",
    selectedRoute:data.selectedRoute, selectedAdapter:"Автоматически", adapters:["Автоматически"],
    routes:data.routes.map(({key,label})=>({key,label})),
    accounts:data.accounts.map(({id,label,plan,productUrl,purchasePriceRub})=>({id,label,plan,
      productUrl,purchasePriceRub,active:id===active,time:"Не проверен",...checked.get(id)}))
  });
}

function say(text, failed=false) { status=text;error=failed;report(); }
function targetRoute(key) {
  const profile = data.routes.find(route=>route.key===(key || data.selectedRoute)) || data.routes[0];
  if (!profile) throw new Error("Добавьте профиль в разделе «Подключение».");
  return profile;
}

async function connect(key) {
  const profile = targetRoute(key);
  if (!tunnel.active || tunnel.profile?.key !== profile.key) await tunnel.apply(profile);
  if (data.selectedRoute !== profile.key) {
    data.selectedRoute = profile.key;
    await save();
  }
}

function register(auth,label, expected) {
  const next = identity(auth);
  if (!next) throw new Error("Вход ChatGPT не найден.");
  if (expected && next.id !== expected.id) throw new Error("В браузере был выбран другой аккаунт.");
  const current = data.accounts.find(account=>account.id===next.id);
  if (current) { current.auth=auth; current.plan=next.plan; if (label) current.label=label; }
  else data.accounts.push({...next,label:label || next.label,auth});
}

function productUrl(input) {
  if (!input) return "";
  let url;
  try { url = new URL(input); } catch { throw new Error("Введите полный адрес товара."); }
  if (!["https:","http:"].includes(url.protocol) || url.username || url.password)
    throw new Error("Введите адрес товара с https:// или http://.");
  return url.href;
}

async function check(accounts,signal) {
  let successes = 0;
  for (const account of accounts) {
    signal.throwIfAborted();
    say(`Проверяю «${account.label}»…`);
    try {
      const quota = await codex.limits(account,signal,save);
      checked.set(account.id,{...quota,time:new Date().toLocaleTimeString("ru-RU",{hour:"2-digit",minute:"2-digit"})});
      successes++;
    } catch (failure) {
      signal.throwIfAborted();
      checked.set(account.id,{time:"Ошибка",error:failure.message});
    }
    report();
  }
  say(accounts.length === 1 && successes === 0 ? checked.get(accounts[0].id).error :
    `Проверено ${successes} из ${accounts.length}.`,successes !== accounts.length);
}

async function action(message, signal) {
  const {action:key} = message;
  if (key === "feedback") return shell.openExternal("https://t.me/qzyssh");
  const value = typeof message.value === "string" ? message.value.trim() : "";
  const account = data.accounts.find(entry=>entry.id===message.id);
  if (["rename","productLink","openProduct","reauth","switch","check"].includes(key) && !account) return;
  if (key === "subscription" || key === "importFile") {
    let text;
    if (key === "importFile") {
      const result = await dialog.showOpenDialog(window,{properties:["openFile"],filters:[{name:"Профили",extensions:["json","txt"]}]});
      if (result.canceled) { say(""); return; }
      if ((await fs.stat(result.filePaths[0])).size > limit) throw new Error("Файл профилей слишком большой.");
      text = await fs.readFile(result.filePaths[0],"utf8");
    } else text = await loadSource(value,signal);
    const profiles = parseRoutes(text);
    if (!profiles.length) throw new Error("В источнике нет поддерживаемых профилей.");
    data.routes = [...new Map([...data.routes,...profiles].map(profile=>[profile.key,profile])).values()];
    await save();
    say("Доступно маршрутов: " + data.routes.length);
  } else if (["connect","restart","fullRestart"].includes(key)) {
    await connect(message.route);
    if (key === "fullRestart") {
      app.relaunch({args:[...process.argv.slice(1).filter(arg=>arg!=="--restore-chat"),"--restore-chat"]});
      app.quit();
      return;
    }
    if (key === "restart") { await codex.restart(); desktop="Открыто через прокси"; }
    say("Через прокси · " + tunnel.profile.label);
  } else if (key === "saveCurrent") {
    if (value.length > 100) throw new Error("Название должно содержать до 100 символов.");
    register(await liveAuth(),value);
    await save();
    say("Текущий аккаунт сохранён.");
  } else if (key === "add" || key === "reauth") {
    if (value.length > 100) throw new Error("Название должно содержать до 100 символов.");
    if (!tunnel.active) await connect(message.route);
    say("Завершите вход OpenAI в открывшемся окне браузера.");
    register(await codex.login(signal),value,account);
    await save();
    say("Аккаунт сохранён.");
  } else if (key === "rename") {
    if (!value || value.length > 100 || /[\u0000-\u001F]/.test(value)) throw new Error("Введите название до 100 символов.");
    account.label=value;
    await save();
    say("Название сохранено.");
  } else if (key === "productLink") {
    const url = productUrl(value);
    const price = String(message.price ?? "").trim().replace(",",".");
    if (price && !/^\d{1,9}(?:\.\d{1,2})?$/.test(price)) throw new Error("Введите стоимость в рублях.");
    account.productUrl=url;
    account.purchasePriceRub=price ? Number(price) : null;
    await save();
    say("Данные покупки сохранены.");
  } else if (key === "openProduct") {
    if (account.productUrl) await shell.openExternal(productUrl(account.productUrl));
    say("");
  } else if (key === "check" || key === "refresh" || key === "switch") {
    if (!tunnel.active) await connect(message.route);
    if (key === "switch") {
      const quota = await codex.limits(account,signal,save);
      let previous, changed = false;
      try {
        await codex.restart(async()=>{
          previous = await liveAuth();
          const outgoing = data.accounts.find(entry=>entry.id===identity(previous)?.id);
          if (outgoing) { outgoing.auth=previous; await save(); }
          await atomic(authFile,JSON.stringify(account.auth));
          changed = true;
        });
      } catch (failure) {
        if (changed) {
          if (previous) await atomic(authFile,JSON.stringify(previous));
          else await fs.rm(authFile,{force:true});
        }
        throw failure;
      }
      desktop = "Открыто через прокси";
      checked.set(account.id,{...quota,time:new Date().toLocaleTimeString("ru-RU")});
      say("Активный аккаунт — «" + account.label + "».");
    } else await check(key === "check" ? [account] : data.accounts,signal);
  }
}

async function initialize() {
  await fs.mkdir(folder,{recursive:true,mode:0o700});
  try { data = JSON.parse(safeStorage.decryptString(await fs.readFile(vault))); }
  catch (failure) { if (failure.code !== "ENOENT") throw new Error("Не удалось открыть хранилище QZy в связке ключей."); }
  active = identity(await liveAuth())?.id;
  const src = path.join(__dirname,"..","src");
  const [html,css,js] = await Promise.all(["Connect.html","Connect.css","Connect.js"].map(name=>fs.readFile(path.join(src,name),"utf8")));
  const document = html.replace("/* QZy styles */",()=>css).replace("/* QZy app */",()=>js);
  protocol.handle("qzy",request=>new Response(request.url===page ? document : "",{
    status:request.url===page ? 200 : 404,headers:{"Content-Type":"text/html; charset=utf-8"}
  }));
  window = new BrowserWindow({width:960,height:540,minWidth:760,minHeight:455,backgroundColor:"#141a24",
    webPreferences:{preload:path.join(__dirname,"preload.cjs"),contextIsolation:true,sandbox:true,nodeIntegration:false}});
  window.webContents.setWindowOpenHandler(()=>({action:"deny"}));
  window.webContents.on("will-navigate",event=>event.preventDefault());
  ipcMain.on("qzy:action",async (event,message)=>{
    if (event.sender!==window.webContents || event.senderFrame?.url!==page || typeof message?.action!=="string") return;
    const key=message.action;
    if (key==="ready") {
      report();
      if (process.argv.includes("--restore-chat") && !operation) {
        operation = new AbortController();
        try { await connect(""); await codex.restart(); desktop="Открыто через прокси"; }
        catch (failure) { say(failure.message,true); }
        finally { operation=null; report(); }
      }
      return;
    }
    if (key==="cancel") { if (canCancel) operation?.abort(); return; }
    if (operation) return;
    operation = new AbortController();
    canCancel = ["add","reauth","check","refresh","subscription"].includes(key);
    target = ["connect","restart","fullRestart","subscription","importFile"].includes(key) ? "route" : "accounts";
    say("Выполняю…");
    try { await action(message,operation.signal); }
    catch (failure) {
      say(operation.signal.aborted ? "Действие отменено." : failure.message,!operation.signal.aborted);
    } finally {
      try { active=identity(await liveAuth())?.id; } catch {}
      operation=null;canCancel=false;report();
    }
  });
  await window.loadURL(page);
}

if (!app.requestSingleInstanceLock()) app.quit();
else {
  app.on("second-instance",()=>{window?.show();window?.focus();});
  app.whenReady().then(initialize).catch(failure=>{dialog.showErrorBox("QZy Connect",failure.message);app.quit();});
  app.on("window-all-closed",()=>app.quit());
  app.on("before-quit",()=>{operation?.abort();tunnel.close();});
}
