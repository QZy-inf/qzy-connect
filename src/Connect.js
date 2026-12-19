(() => {
  const root = document.getElementById("qzy-connect");
  const find = (selector) => root.querySelector(selector);
  const rows = find("[data-rows]");
  const dialog = find(".q-dialog");
  const field = find("[data-name]");
  const price = find("[data-price]");
  const status = find("[data-status]");
  const server = find("[data-server]");
  const adapter = find("[data-adapter]");
  const bridge = window.qzyBridge || window.chrome.webview;
  const icons = {
    route: '<circle cx="6" cy="18" r="2"/><path d="M9 18h6a3 3 0 0 0 0-6H9a3 3 0 0 1 0-6h6"/><circle cx="18" cy="6" r="2"/>',
    users: '<path d="M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2m20 0v-2a4 4 0 0 0-3-3.87M16 3.13a4 4 0 0 1 0 7.75"/><circle cx="9" cy="7" r="4"/>',
    network: '<rect x="9" y="2" width="6" height="6" rx="1"/><rect x="2" y="16" width="6" height="6" rx="1"/><rect x="16" y="16" width="6" height="6" rx="1"/><path d="M5 16v-4h14v4M12 12V8"/>',
    plus: '<path d="M12 5v14M5 12h14"/>',
    refresh: '<path d="M3 12a9 9 0 0 1 15-6.7L21 8m0-5v5h-5m5 4a9 9 0 0 1-15 6.7L3 16m0 5v-5h5"/>',
    ellipsis: '<circle cx="5" cy="12" r="1"/><circle cx="12" cy="12" r="1"/><circle cx="19" cy="12" r="1"/>'
  };
  const icon = (name) => '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' + icons[name] + '</svg>';
  root.querySelectorAll("[data-icon]").forEach(node => { node.innerHTML = icon(node.dataset.icon); });
  let state = { accounts: [], routes: [], adapters: [], busy: false };
  let menu = "", pending = null, routeSet = false;
  const safe = (value) => String(value ?? "").replace(/[&<>"']/g, char => ({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[char]));
  const route = () => ({ route: server.value, adapter: adapter.value });
  const send = (action, data = {}) => bridge.postMessage({ action, ...route(), ...data });
  const rubles = new Intl.NumberFormat("ru-RU", { style:"currency", currency:"RUB", minimumFractionDigits:0 });
  function isLzt(url) {
    try { return /(^|\.)lzt\.market$/i.test(new URL(url).hostname); }
    catch { return false; }
  }

  function optionList(control, options, choice) {
    const previous = choice || control.value;
    control.replaceChildren(...options.map(option => new Option(option.label, option.value)));
    if (options.some(option => option.value === previous)) control.value = previous;
  }
  function syncRoute() {
    optionList(server, state.routes.map(item => ({ label:item.label, value:item.key })), !routeSet ? state.selectedRoute : "");
    optionList(adapter, state.adapters.map(name => ({ label: name, value: name })), !routeSet ? state.selectedAdapter : "");
    routeSet = state.routes.length > 0;
  }
  function quota(value, reset, label) {
    if (value == null) return '<div class="q-metric" role="cell"><span class="q-meta" aria-label="Данные отсутствуют">—</span></div>';
    return `<div class="q-metric" role="cell"><span class="q-value">${safe(value)}%</span><div class="q-bar ${value < 20 ? "q-low" : ""}" role="progressbar" aria-label="${label}, осталось" aria-valuenow="${value}" aria-valuemin="0" aria-valuemax="100"><b style="width:${value}%"></b></div><small class="q-reset" title="Следующий сброс">${safe(reset)}</small></div>`;
  }
  function renderRows() {
    const focused = document.activeElement?.dataset.menu;
    if (!state.accounts.some(account => account.id === menu) || state.busy) menu = "";
    rows.innerHTML = state.accounts.map(account => `<div class="q-row" role="row" data-row="${safe(account.id)}">
      <div role="cell"><span class="q-name">${safe(account.label)}</span><small class="q-meta ${account.active ? "q-active" : ""}">${safe([account.active ? "Активный" : "",account.plan].filter(Boolean).join(" · "))}</small>
        <div class="q-purchase">${account.productUrl ? `<button type="button" class="q-product-link" data-row-action="openProduct" ${state.busy ? "disabled" : ""}>${isLzt(account.productUrl) ? "LZT Market" : "Открыть товар"}</button>` : ""}
        ${account.purchasePriceRub == null ? "" : `<span class="q-meta" aria-label="Стоимость покупки">${rubles.format(account.purchasePriceRub)}</span>`}</div></div>
      ${quota(account.five,account.fiveReset,"Пятичасовой лимит")}${quota(account.week,account.weekReset,"Недельный лимит")}
      <div role="cell" class="q-meta ${account.error ? "q-error" : ""}" title="${safe(account.error)}">${safe(account.time)}</div>
      <div role="cell"><button type="button" class="q-button q-menu-trigger" data-menu="${safe(account.id)}" ${state.busy ? "disabled" : ""} aria-expanded="${menu === account.id}" aria-label="Действия с аккаунтом ${safe(account.label)}">${icon("ellipsis")}</button></div>
      ${menu === account.id ? `<div class="q-menu"><button type="button" data-row-action="check">Проверить лимиты</button><button type="button" data-row-action="switch" ${account.active ? "disabled" : ""}>Переключиться</button><button type="button" data-row-action="rename">Переименовать</button><button type="button" data-row-action="productLink">Данные покупки</button><button type="button" data-row-action="reauth" ${account.active ? "disabled" : ""}>Обновить вход</button></div>` : ""}
    </div>`).join("") || '<div class="q-empty" role="row"><span role="cell">Добавьте аккаунт OpenAI или сохраните текущий вход Codex.</span></div>';
    if (focused && !state.busy) find('[data-menu="' + CSS.escape(focused) + '"]')?.focus();
  }
  function render() {
    const count = state.accounts.length;
    const last = count % 10, teens = count % 100 >= 11 && count % 100 <= 14;
    find("[data-count]").textContent = count + (!teens && last === 1 ? " сохранённый аккаунт" :
      !teens && last >= 2 && last <= 4 ? " сохранённых аккаунта" : " сохранённых аккаунтов");
    renderRows();
    find("[data-route-label]").textContent = state.connected ? "Прокси подключён" : "Прокси выключен";
    find("[data-route-name]").textContent = state.connected ? state.routeName : "";
    find("[data-dot]").classList.toggle("q-offline", !state.connected);
    find("[data-desktop]").textContent = state.desktop || "Запуск через QZy";
    const action = state.statusTarget === "route" ? find("[data-route-status]") : status;
    action.textContent = state.status || "";
    action.classList.toggle("q-error", Boolean(state.error));
    if (state.canCancel) {
      const cancel = document.createElement("button");
      cancel.className = "q-button";
      cancel.dataset.action = "cancel";
      cancel.textContent = "Отмена";
      action.append(cancel);
    }
    root.querySelectorAll("[data-action]:not([data-action=cancel])").forEach(button => { button.disabled = state.busy; });
    find("[data-action=refresh]").disabled ||= count === 0;
    ["connect","restart","fullRestart"].forEach(name => { find('[data-action="' + name + '"]').disabled ||= !route().adapter || state.routes.length === 0; });
    [server,adapter].forEach(control => { control.disabled = state.busy; });
    find("[data-adapter]").closest("label").hidden = state.platform === "mac";
    find("[data-startup]").closest("label").hidden = state.platform === "mac";
    find("[data-startup]").disabled = state.busy;
    find("[data-startup]").checked = state.autostart;
  }
  function showDialog(mode, account) {
    menu = "";
    renderRows();
    dialog.returnValue = "";
    const names = { add: "Добавить аккаунт", rename:"Переименовать аккаунт", reauth:"Обновить вход",
      switch:"Переключиться на «" + (account?.label || "") + "»?", restart:"Перезапустить ChatGPT?",
      fullRestart:"Перезапустить QZy и ChatGPT?", subscription:"Добавить профили",
      productLink:"Данные покупки · " + (account?.label || "") };
    const body = { add:"Сохраните текущий вход Codex или авторизуйте другой аккаунт в окне браузера.",
      reauth:"В окне OpenAI выберите эту же учётную запись.",
      switch:"ChatGPT перезапустится через текущий прокси. Активные задачи в ChatGPT и Codex прервутся.",
      restart:"ChatGPT перезапустится через выбранный прокси. Активные задачи прервутся.",
      fullRestart:"QZy освободит свой порт и запустится заново, затем откроет ChatGPT через прокси. Активные задачи прервутся.",
      subscription:"Вставьте HTTPS-ссылку на подписку или ссылку на сервер.",
      productLink:"Оставьте поле пустым, чтобы очистить его." };
    const confirm = {add:"Войти через OpenAI",rename:"Сохранить",reauth:"Войти через OpenAI",
      switch:"Переключиться",restart:"Перезапустить",fullRestart:"Перезапустить",subscription:"Загрузить",
      productLink:"Сохранить"};
    find("#qzy-dialog-title").textContent = names[mode];
    find("[data-dialog-body]").textContent = body[mode] || "";
    find("[data-dialog-body]").hidden = !body[mode];
    const showField = ["add","rename","subscription","productLink"].includes(mode);
    find("[data-field]").hidden = !showField;
    find("[data-field-label]").textContent = mode === "subscription" ? "Подписка или ссылка на сервер" :
      mode === "productLink" ? "Ссылка на товар" : "Название аккаунта";
    field.maxLength = ["subscription","productLink"].includes(mode) ? 4096 : 100;
    field.type = mode === "subscription" ? "password" : mode === "productLink" ? "url" : "text";
    field.placeholder = mode === "add" ? "По желанию" : mode === "productLink" ? "https://…" : "";
    field.value = mode === "rename" ? account.label : mode === "productLink" ? account.productUrl || "" : "";
    find("[data-price-field]").hidden = mode !== "productLink";
    price.value = mode === "productLink" && account.purchasePriceRub != null ? String(account.purchasePriceRub).replace(".", ",") : "";
    find("[data-dialog-value=saveCurrent]").hidden = mode !== "add";
    find("[data-dialog-value=confirm]").textContent = confirm[mode];
    pending = { mode, id: account?.id };
    dialog.showModal();
    if (showField) { field.focus(); if (mode === "rename") field.select(); }
    else find("[data-dialog-value=cancel]").focus();
  }
  dialog.addEventListener("close", () => {
    const operation = pending;
    pending = null;
    if (!operation) return;
    const value = field.value.trim();
    const purchasePrice = price.value.trim();
    field.value = "";
    const opener = operation.id ? '[data-menu="' + CSS.escape(operation.id) + '"]' :
      '[data-action="' + operation.mode + '"]';
    find(opener)?.focus();
    if (dialog.returnValue === "cancel" || dialog.returnValue === "") return;
    send(dialog.returnValue === "saveCurrent" ? "saveCurrent" : operation.mode,
      operation.mode === "productLink" ? { id: operation.id, value, price: purchasePrice } : { id: operation.id || "", value });
  });
  root.addEventListener("contextmenu", event => {
    const row = event.target.closest("[data-row]");
    if (!row || state.busy) return;
    event.preventDefault();
    menu = row.dataset.row;
    renderRows();
    find("[data-row-action=check]")?.focus();
  });
  root.addEventListener("keydown", event => {
    if (event.key === "Enter" && (event.target === field || event.target === price) && dialog.open) {
      event.preventDefault();
      dialog.close("confirm");
    }
    if (event.key === "Escape" && menu) {
      const previous = menu;
      menu = "";
      renderRows();
      find('[data-menu="' + CSS.escape(previous) + '"]')?.focus();
    }
  });
  root.addEventListener("click", event => {
    const button = event.target.closest("button");
    if (!button) { if (menu) { menu = ""; renderRows(); } return; }
    const data = button.dataset;
    if (data.tab) {
      root.querySelectorAll("[data-tab]").forEach(tab => tab.setAttribute("aria-pressed", tab === button));
      root.querySelectorAll("[data-panel]").forEach(panel => { panel.hidden = panel.dataset.panel !== data.tab; });
      menu = "";
      renderRows();
    } else if (data.dialogValue) dialog.close(data.dialogValue);
    else if (data.menu) {
      menu = menu === data.menu ? "" : data.menu;
      renderRows();
      if (menu) find("[data-row-action=check]")?.focus();
    } else if (data.rowAction) {
      const account = state.accounts.find(item => item.id === button.closest("[data-row]").dataset.row);
      if (!account) return;
      if (["check","openProduct"].includes(data.rowAction)) {
        if (menu) { menu = ""; renderRows(); }
        send(data.rowAction, {id:account.id});
      }
      else showDialog(data.rowAction, account);
    } else if (["add","restart","fullRestart","subscription"].includes(data.action)) showDialog(data.action);
    else if (data.action) send(data.action);
  });
  find("[data-startup]").addEventListener("change", event => send("startup", {enabled:event.target.checked}));
  bridge.addEventListener("message", event => {
    state = event.data;
    syncRoute();
    render();
  });
  send("ready");
})();
