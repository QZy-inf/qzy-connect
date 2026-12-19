const test = require("node:test");
const assert = require("node:assert/strict");
const {parseRoutes} = require("../mac/routes.cjs");
const key = "12345678-1234-1234-1234-123456789012";
const links = [
  `vless://${key}@one.example.invalid:443?security=tls&type=ws&path=%2Fstream#Server%201`,
  "hysteria2://example-password@two.example.invalid:443?sni=two.example.invalid#Server%202",
  "trojan://example-password@three.example.invalid:443?security=tls#Server%203"
];
test("imports independent servers, mixed protocols and Base64",()=>{
  const parsed = parseRoutes(Buffer.from(links.concat(links[0]).join("\n")).toString("base64"));
  assert.deepEqual(parsed.map(route=>route.label),["Server 1 · VLESS","Server 2 · Hysteria2","Server 3 · Trojan"]);
  assert.equal(parsed[0].outbound.streamSettings.wsSettings.path,"/stream");
  assert.equal(parsed[1].outbound.settings.version,2);
});
test("reads standalone proxy outbounds and skips routing helpers",()=>{
  const parsed=parseRoutes(JSON.stringify({remarks:"Personal",outbounds:[
    {protocol:"freedom",settings:{}},{protocol:"socks",settings:{servers:[{address:"proxy.example.invalid",port:1080}]}}
  ]}));
  assert.equal(parsed.length,1);
  assert.equal(parsed[0].label,"Personal · SOCKS");
});
test("does not turn unsupported options into a downgraded route",()=>{
  assert.deepEqual(parseRoutes("hysteria2://p@example.invalid:443?insecure=1"),[]);
  assert.deepEqual(parseRoutes(`vless://${key}@example.invalid:443?type=ws`),[]);
});
