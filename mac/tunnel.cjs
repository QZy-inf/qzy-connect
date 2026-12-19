const net = require("node:net");
const { spawn, execFile } = require("node:child_process");
const { promisify } = require("node:util");
const delay = require("node:timers/promises").setTimeout;
const run = promisify(execFile);
const localhost = "127.0.0.1";

function bind(server, port) {
  return new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(port, localhost, () => {
      server.off("error", reject);
      resolve(server.address().port);
    });
  });
}

class Tunnel {
  constructor(xray) {
    this.xray = xray;
    this.clients = new Set();
  }

  get proxy() { return this.front?.listening ? "http://" + localhost + ":" + this.front.address().port : ""; }
  get active() { return Boolean(this.proxy && this.engine?.exitCode === null && !this.engine.signalCode); }

  async apply(profile) {
    const reservation = net.createServer();
    const port = await bind(reservation, 0);
    await new Promise(resolve => reservation.close(resolve));
    const outbound = structuredClone(profile.outbound);
    delete outbound.proxySettings;
    if (outbound.streamSettings?.sockopt) {
      delete outbound.streamSettings.sockopt.dialerProxy;
      delete outbound.streamSettings.sockopt.interface;
    }
    const config = JSON.stringify({log:{loglevel:"none"},inbounds:[{listen:localhost,port,protocol:"http"}],outbounds:[outbound]});
    const engine = spawn(this.xray, ["run","-c","stdin:","-format","json"], {stdio:["pipe","ignore","ignore"]});
    let failed = false;
    engine.on("error", () => { failed = true; });
    engine.stdin.on("error", () => { failed = true; });
    engine.stdin.end(config);
    try {
      let ready = false;
      for (let attempt = 0; attempt < 30 && !failed && engine.exitCode === null; attempt++) {
        ready = await new Promise(resolve => {
          const connection = net.connect(port, localhost, () => { connection.destroy(); resolve(true); });
          connection.once("error", () => resolve(false));
        });
        if (ready) break;
        await delay(120);
      }
      if (!ready) throw new Error("Ядро Xray не запустилось. Проверьте конфигурацию и наличие Xray.");
      const {stdout} = await run("/usr/bin/curl", ["-sS","--max-time","12","--noproxy","","--proxy",`http://${localhost}:${port}`,
        "-o","/dev/null","-w","%{http_connect}/%{http_code}","https://chatgpt.com/backend-api/codex/responses"]);
      if (!/^200\/(200|400|401|405)$/.test(stdout.trim()))
        throw new Error("Маршрут не прошёл проверку связи с ChatGPT.");
      if (!this.front) {
        const front = net.createServer(client => this.relay(client));
        try { await bind(front, 19276); }
        catch (error) {
          if (!["EADDRINUSE","EACCES"].includes(error.code)) throw error;
          await bind(front, 0);
        }
        this.front = front;
      }
      const previous = this.engine;
      this.port = port;
      this.engine = engine;
      this.profile = profile;
      previous?.kill();
    } finally { if (this.engine !== engine) engine.kill(); }
  }

  relay(client) {
    this.clients.add(client);
    const upstream = net.connect(this.port, localhost);
    const close = () => { client.destroy(); upstream.destroy(); this.clients.delete(client); };
    client.on("error", close).on("close", close);
    upstream.on("error", close).on("close", close);
    client.pipe(upstream).pipe(client);
  }

  close() {
    for (const client of this.clients) client.destroy();
    this.front?.close();
    this.engine?.kill();
    this.front = this.engine = null;
  }
}

function proxyEnvironment(proxy) {
  return {...process.env, HTTPS_PROXY:proxy, HTTP_PROXY:proxy, ALL_PROXY:proxy, NO_PROXY:"localhost,127.0.0.1,::1",
    https_proxy:proxy,http_proxy:proxy,all_proxy:proxy,no_proxy:"localhost,127.0.0.1,::1"};
}

module.exports = {Tunnel,proxyEnvironment};
