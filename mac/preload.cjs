const { contextBridge,ipcRenderer } = require("electron");
contextBridge.exposeInMainWorld("qzyBridge", {
  postMessage: (value) => ipcRenderer.send("qzy:action", value),
  addEventListener: (name, callback) => {
    if (name === "message") ipcRenderer.on("qzy:state", (_, data) => callback({data}));
  }
});
