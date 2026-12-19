const {createHash} = require("node:crypto");

const protocols = {
  vless: "VLESS", vmess: "VMess", trojan: "Trojan", shadowsocks: "Shadowsocks",
  hysteria: "Hysteria2", hysteria2: "Hysteria2", socks: "SOCKS", http: "HTTP"
};
const limit = 4_000_000;

function parseRoutes(input) {
  let text = input.trim();
  if (!text || text.length > limit) return [];
  const entries = [];
  if (/^[{[]/.test(text)) {
    let data;
    try { data = JSON.parse(text); }
    catch { throw new Error("Не удалось прочитать JSON Xray."); }
    for (const profile of [].concat(data)) {
      if (!profile || typeof profile !== "object") continue;
      for (const outbound of profile.outbounds ?? [profile])
        entries.push([profile.remarks || outbound?.tag, outbound]);
    }
  } else {
    if (!text.includes("://")) {
      try { text = Buffer.from(text, "base64").toString("utf8"); }
      catch { return []; }
    }
    for (const line of text.split(/\r?\n/)) {
      try {
        const url = new URL(line.trim());
        entries.push([decodeURIComponent(url.hash.slice(1)), linkToOutbound(url)]);
      } catch { /* Invalid links do not prevent importing other entries. */ }
    }
  }
  const records = new Map();
  for (const [label, outbound] of entries) {
    if (!outbound || !Object.hasOwn(protocols, outbound.protocol) || !outbound.settings ||
        typeof outbound.settings !== "object" || Array.isArray(outbound.settings)) continue;
    const protocol = protocols[outbound.protocol];
    const name = typeof label === "string" && label.replace(/[\u0000-\u001F]/g, "").trim().slice(0,128);
    const key = createHash("sha256").update(JSON.stringify(outbound)).digest("base64");
    if (!records.has(key)) records.set(key, {key, label: `${name || "Сервер " + (records.size + 1)} · ${protocol}`, outbound});
  }
  return [...records.values()];
}

function linkToOutbound(url) {
  const address = url.hostname.replace(/^\[|\]$/g, "");
  const port = Number(url.port || 443);
  const secret = decodeURIComponent(url.username + (url.password ? ":" + url.password : ""));
  if (!address || !secret || !Number.isInteger(port) || port < 1 || port > 65535) return null;
  const parameters = url.searchParams;
  const value = (key, fallback = "") => parameters.get(key) ?? fallback;
  if (["hy2:", "hysteria2:"].includes(url.protocol)) {
    if ([...parameters.keys()].some(key => !["sni","insecure","alpn"].includes(key)) || value("insecure","0") !== "0") return null;
    return {protocol:"hysteria", settings:{version:2,address,port}, streamSettings:{network:"hysteria",security:"tls",
      hysteriaSettings:{version:2,auth:secret},tlsSettings:{serverName:value("sni",address),alpn:value("alpn","h3").split(",")}}};
  }
  const protocol = url.protocol.slice(0,-1);
  if (!["vless","trojan"].includes(protocol)) return null;
  const known = ["type","security","headerType","allowInsecure","insecure","sni","fp","alpn","pbk","sid","spx",
    "flow","encryption","host","path","serviceName","mode","authority"];
  const network = value("type","tcp"), security = value("security",protocol === "trojan" ? "tls" : "none");
  if ([...parameters.keys()].some(key => !known.includes(key)) ||
      !["tcp","raw","ws","grpc","xhttp"].includes(network) || !["tls","reality"].includes(security) ||
      value("insecure","0") !== "0" || value("allowInsecure","0") !== "0" || value("headerType","none") !== "none" ||
      (security === "reality" && !value("pbk"))) return null;
  const streamSettings = {network,security};
  const serverName = value("sni",address);
  if (security === "reality") streamSettings.realitySettings = {serverName,fingerprint:value("fp","chrome"),
    publicKey:value("pbk"),shortId:value("sid"),spiderX:value("spx","/")};
  else streamSettings.tlsSettings = {serverName,fingerprint:value("fp"),alpn:value("alpn").split(",").filter(Boolean)};
  if (network === "ws") streamSettings.wsSettings = {path:value("path","/"),host:value("host")};
  if (network === "grpc") streamSettings.grpcSettings = {serviceName:value("serviceName"),authority:value("authority"),
    multiMode:value("mode") === "multi"};
  if (network === "xhttp") streamSettings.xhttpSettings = {path:value("path","/"),host:value("host"),mode:value("mode","auto")};
  const settings = protocol === "vless" ? {vnext:[{address,port,users:[{id:secret,encryption:value("encryption","none"),flow:value("flow")}]}]} :
    {servers:[{address,port,password:secret}]};
  return {protocol,settings,streamSettings};
}

async function loadSource(input, signal) {
  const text = input.trim();
  if (!/^https?:\/\//i.test(text)) return text;
  const url = new URL(text);
  if (url.protocol !== "https:" || url.username || url.password) throw new Error("Введите HTTPS-ссылку на подписку.");
  const response = await fetch(url,{headers:{"User-Agent":"Happ"},redirect:"error",signal});
  if (!response.ok || !response.body) throw new Error("Не удалось загрузить подписку.");
  let total = 0;
  const chunks = [];
  for await (const chunk of response.body) {
    total += chunk.byteLength;
    if (total > limit) throw new Error("Ответ подписки слишком большой.");
    chunks.push(chunk);
  }
  return Buffer.concat(chunks).toString("utf8");
}

module.exports = {parseRoutes,loadSource,limit};
