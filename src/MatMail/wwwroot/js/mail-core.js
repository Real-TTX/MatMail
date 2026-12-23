// MatMail web client – core: API access, formatting helpers, shared state and small UI utilities (toasts, menus).
// The other mail-*.js files build on window.MailApp.
(function () {
  "use strict";

  var doc = document;

  var App = (window.MailApp = {
    boot: null,                 // /api/mail/bootstrap
    companyId: parseInt(doc.documentElement.getAttribute("data-company"), 10) || 0,   // the company this page shows
    companyName: "",
    other: null,                // the company the session has open instead: { id, name, text } (mail-company.js)
    state: {
      mailboxId: 0, folderId: 0, query: "", page: 1, messageId: 0, previewId: "", preview: null,
      items: [], total: 0, pageSize: 50, selected: new Set(), allMatching: false, cursor: -1, loading: false
    },
    handlers: {}                // filled by mail-ui.js / mail-compose.js
  });

  // ---- Texts (handed over by the page as JSON) ----------------------------------------------
  var i18n = {};
  try { i18n = JSON.parse(doc.getElementById("mail-i18n").textContent); } catch (e) { /* keys are shown instead */ }
  App.T = function (key) { return i18n[key] !== undefined ? i18n[key] : key; };
  /** A text with values for its placeholders: text("switchTo", "Example Ltd"). */
  App.text = function (key) {
    var values = Array.prototype.slice.call(arguments, 1);
    return App.T(key).replace(/\{(\d)\}/g, function (all, index) { return values[index] !== undefined ? String(values[index]) : all; });
  };
  /** One text for one, another one for several: count("attachments", 2). The page hands over both; the one for a single thing is called "attachmentsOne". */
  App.count = function (key, number) { return number === 1 ? App.T(key + "One") : App.text(key, App.number(number)); };
  App.labels = { Inbox: App.T("inbox"), Drafts: App.T("drafts"), Sent: App.T("sent"), Archive: App.T("archive"), Junk: App.T("spam"), Trash: App.T("trash") };

  // ---- API -----------------------------------------------------------------------------------
  function csrf() {
    var meta = doc.querySelector('meta[name="csrf-token"]');
    return meta ? meta.getAttribute("content") : "";
  }

  /**
   * The headers of every request. The number says which company this page shows: a session has one open for all windows, and when it is another one by now
   * the server refuses (409) instead of reading or writing in the wrong company.
   */
  App.headers = function () {
    var headers = { "Accept": "application/json", "X-CSRF-TOKEN": csrf() };
    if (App.companyId) { headers["X-MatMail-Company"] = String(App.companyId); }
    return headers;
  };

  /** What a refused request says, whether the server refused it or it was not sent at all because the answer is known. */
  App.wrongCompany = function (text) {
    var error = new Error(text);
    error.status = 409;
    error.wrongCompany = true;
    return error;
  };

  /** The session has ended: what is being written is kept on this device, then the sign-in page opens. When it cannot be kept the page stays, and says so. */
  var leaving = null;
  App.signIn = function () {
    leaving = leaving || App.company.leaveTo("/Account/Login?returnUrl=" + encodeURIComponent("/Mail")).then(function (left) { if (!left) { leaving = null; } });
  };

  /** Somebody else signed in in another window: this page still shows the mail of the one before, and nothing of it may go out under the new name. */
  App.sameUser = function (userId) {
    if (!App.boot || App.boot.user.id === userId) { return; }
    App.signIn();
    throw new Error(App.T("signInAgain"));
  };

  /** options.probe: asks although another company is open (to find out whether it still is) and never leads to the sign-in page. */
  App.api = function (method, url, body, options) {
    options = options || {};
    if (App.other && !options.probe) { return Promise.reject(App.wrongCompany(App.other.text)); }
    var headers = App.headers();
    var init = { method: method, headers: headers, credentials: "same-origin" };
    if (body instanceof FormData) {
      init.body = body;
    } else if (body instanceof Blob) {
      // A file as it is (the raw body of the request): its name travels in a header.
      init.body = body;
      headers["Content-Type"] = "application/octet-stream";
      Object.keys(options.headers || {}).forEach(function (name) { headers[name] = options.headers[name]; });
    } else if (body !== undefined && body !== null) {
      headers["Content-Type"] = "application/json";
      init.body = JSON.stringify(body);
      // The server hangs up on more than that (WebServerSetup): it would look like a lost connection, and be tried again for ever.
      if (App.boot && new Blob([init.body]).size > (App.boot.settings.maxUploadMb + 4) * 1024 * 1024) {
        var tooLarge = new Error(App.T("messageTooLarge"));
        tooLarge.status = 413;
        return Promise.reject(tooLarge);
      }
    }
    // Neither of these two errors has a status: nothing is refused, it goes on with the connection, or after signing in.
    return fetch(url, init).catch(function () { throw new Error(App.T("noAnswer")); }).then(function (response) {
      if (response.status === 401 && !options.probe) { App.signIn(); throw new Error(App.T("signInAgain")); }
      var type = response.headers.get("content-type") || "";
      var parse = type.indexOf("json") >= 0 ? response.json() : Promise.resolve(null);
      return parse.then(function (data) {
        if (response.status === 409 && data && data.company) { App.company.changed(data); throw App.wrongCompany(data.error); }
        if (data && data.outdated) { App.signIn(); throw new Error(App.T("signInAgain")); }   // the page is of an earlier sign-in, maybe of somebody else
        if (!response.ok) {
          var error = new Error((data && data.error) || App.T("somethingWrong"));
          error.status = response.status;
          error.data = data;
          throw error;
        }
        return data;
      });
    });
  };
  App.get = function (url) { return App.api("GET", url); };
  App.post = function (url, body) { return App.api("POST", url, body === undefined ? {} : body); };

  // ---- Helpers -------------------------------------------------------------------------------
  App.el = function (tag, attrs, children) {
    var node = doc.createElement(tag);
    if (attrs) {
      Object.keys(attrs).forEach(function (key) {
        var value = attrs[key];
        if (value === false || value === null || value === undefined) { return; }
        if (key === "class") { node.className = value; }
        else if (key === "text") { node.textContent = value; }
        else if (key === "html") { node.innerHTML = value; }
        else if (key.indexOf("on") === 0 && typeof value === "function") { node.addEventListener(key.slice(2), value); }
        else if (value === true) { node.setAttribute(key, ""); }
        else { node.setAttribute(key, value); }
      });
    }
    (children || []).forEach(function (child) {
      if (child === null || child === undefined || child === false) { return; }
      node.appendChild(typeof child === "string" ? doc.createTextNode(child) : child);
    });
    return node;
  };

  // The two sprites of the page (matui-icons.svg: mat-i-NAME, the icons of MatMail's own library: mat-il-NAME).
  var symbols = {};
  App.symbol = function (name) {
    if (!symbols[name]) { symbols[name] = doc.getElementById("mat-i-" + name) ? "#mat-i-" + name : "#mat-il-" + name; }
    return symbols[name];
  };

  /** The icon itself, an svg of the toolkit (for places where the toolkit styles the svg as a direct child, like alerts and toasts). */
  App.svg = function (name, extraClass) {
    var holder = doc.createElement("span");
    holder.innerHTML = '<svg class="mat-icon' + (extraClass ? " " + extraClass : "") + '" aria-hidden="true" focusable="false"><use href="' + App.symbol(name) + '"/></svg>';
    return holder.firstChild;
  };

  /** The icon in a small wrapper (the style sheet of the client aligns it); extraClass goes to the wrapper. */
  App.icon = function (name, extraClass) {
    var span = doc.createElement("span");
    span.className = "ico" + (extraClass ? " " + extraClass : "");
    span.appendChild(App.svg(name));
    return span;
  };

  /** An icon that is a button: the label is its name and, on a pointer device, its tooltip (BUTTON-04). */
  App.iconButton = function (name, label, onClick, extraClass) {
    var button = App.el("button", { type: "button", class: "mat-btn mat-btn--ghost mat-btn--icon mat-btn--sm" + (extraClass ? " " + extraClass : ""), "data-tip": label, "aria-label": label });
    button.appendChild(App.icon(name));
    if (onClick) { button.addEventListener("click", onClick); }
    return button;
  };

  App.debounce = function (fn, wait) {
    var timer;
    return function () {
      var args = arguments, self = this;
      clearTimeout(timer);
      timer = setTimeout(function () { fn.apply(self, args); }, wait);
    };
  };

  App.number = function (value) { return Number(value).toLocaleString(locale); };

  App.formatSize = function (bytes) {
    var units = ["B", "KB", "MB", "GB"], value = bytes, unit = 0;
    while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
    var digits = unit === 0 || value >= 100 ? 0 : 1;
    return value.toLocaleString(locale, { minimumFractionDigits: digits, maximumFractionDigits: digits, useGrouping: false }) + " " + units[unit];
  };

  var locale = (doc.documentElement.lang || "en");
  // The time zone the user chose in their appearance settings; without one the browser's own is used.
  var zone = doc.documentElement.getAttribute("data-time-zone") || undefined;
  try { new Intl.DateTimeFormat(locale, { timeZone: zone }); } catch (e) { zone = undefined; }   // a zone this browser does not know: use its own
  var hour = /^en/.test(locale) ? "numeric" : "2-digit";   // 3:31 PM, but 08:31: like the pages write it
  function dayOf(date) { return date.toLocaleDateString("en-CA", { timeZone: zone }); }   // yyyy-mm-dd in that zone
  App.formatListDate = function (iso) {
    var d = new Date(iso), now = new Date();
    if (dayOf(d) === dayOf(now)) { return d.toLocaleTimeString(locale, { hour: hour, minute: "2-digit", timeZone: zone }); }
    if (dayOf(d).slice(0, 4) === dayOf(now).slice(0, 4)) { return d.toLocaleDateString(locale, { day: "numeric", month: "short", timeZone: zone }); }
    return d.toLocaleDateString(locale, { year: "numeric", month: "numeric", day: "numeric", timeZone: zone });
  };
  App.formatFullDate = function (iso) {
    return new Date(iso).toLocaleString(locale, { weekday: "short", year: "numeric", month: "short", day: "numeric", hour: hour, minute: "2-digit", timeZone: zone });
  };

  App.displayName = function (name, address) { return name && name.trim() ? name : (address || ""); };

  /**
   * The initials in a flat accent circle (the avatar of the toolkit): no colour per sender, no inline style. The first letters of the first two parts of the
   * name, as in the menu (Ui.Initials) – only that a sender may be called anything: a part without a letter or a digit does not count.
   */
  App.avatar = function (name, address) {
    var parts = App.displayName(name, address).split(/[ \-_.@]+/).map(function (part) { return (part.match(/[\p{L}\p{N}]/u) || [""])[0]; }).filter(Boolean);
    return App.el("span", { class: "mat-avatar mail-avatar", "aria-hidden": "true", text: parts.slice(0, 2).join("").toUpperCase() || "?" });
  };

  // ---- Toasts (the host and the look are the toolkit's; one with a button, like "Undo", is built here) ----------------------------
  App.toast = function (message, options) {
    options = options || {};
    var host = doc.querySelector(".mat-toasts");
    if (!host) { host = App.el("div", { class: "mat-toasts", role: "status", "aria-live": "polite" }); doc.body.appendChild(host); }
    var toast = App.el("div", { class: "mat-toast mat-toast--" + (options.error ? "danger" : "info") });
    toast.appendChild(App.svg(options.error ? "x-circle" : "info"));
    toast.appendChild(App.el("div", { class: "mat-alert__body", text: message }));
    var close = function () { toast.remove(); };
    if (options.action) {
      var action = App.el("button", { type: "button", class: "mat-btn mat-btn--ghost mat-btn--sm", text: options.action.label });
      action.addEventListener("click", function () { options.action.run(); close(); });
      toast.appendChild(action);
    }

    var x = App.el("button", { type: "button", class: "mat-alert__close", "aria-label": App.T("close") });
    x.appendChild(App.svg("x"));
    x.addEventListener("click", close);
    toast.appendChild(x);
    host.appendChild(toast);
    setTimeout(close, options.duration || (options.error ? 9000 : 6000));
  };

  /** Says why a request failed. That another company is open is no error: the bar offers what to do. */
  App.fail = function (error) { App.toast(error.message, { error: !error.wrongCompany }); };

  // ---- Menus (dropdowns; full-screen sheets on phones) ---------------------------------------
  var openMenu = null;
  /** back: the focus returns to where it was when the menu opened (Escape, the cross, a choice); not after a click somewhere else. */
  App.closeMenu = function (back) {
    var closing = openMenu;
    openMenu = null;
    var layer = doc.getElementById("mail-menu-layer");
    if (layer) { layer.hidden = true; layer.innerHTML = ""; }
    if (closing && back === true) { App.focus(closing.from); }
  };

  /** Puts the focus on a control that is still there and can be seen; false when it cannot be. */
  App.focus = function (node) {
    if (!node || !node.isConnected || !node.getClientRects().length) { return false; }
    node.focus({ preventScroll: true });
    return doc.activeElement === node;
  };

  /** Draws a part of the page again: the control that had the focus there has it afterwards, too. It is found by its row (data-key) and its name; otherwise() says where to go when it is gone. */
  App.redraw = function (area, draw, otherwise) {
    var held = doc.activeElement, row = null, control = "";
    if (held && held !== area && area.contains(held)) {
      row = held.closest("[data-key]");
      control = held === row ? "" : held.classList.contains("fold-toggle") ? ".fold-toggle" : '[aria-label="' + CSS.escape(held.getAttribute("aria-label") || "") + '"]';
    }
    draw();
    if (!row && !control) { return; }
    var place = row ? area.querySelector('[data-key="' + row.getAttribute("data-key") + '"]') : area;
    if (!App.focus(place && control ? place.querySelector(control) : place) && otherwise) { otherwise(); }
  };

  // items: [{ label, icon, onClick, danger, disabled, divider, checked, indent }]
  App.showMenu = function (anchor, items, options) {
    options = options || {};
    App.closeMenu();
    var layer = doc.getElementById("mail-menu-layer");
    var menu = App.el("div", { class: "mat-menu mail-menu", role: "menu" });
    var header = App.el("div", { class: "mail-menu__header" }, [App.el("span", { class: "mail-menu__title", text: options.title || "" }), App.iconButton("x", App.T("close"), function () { App.closeMenu(true); })]);
    menu.appendChild(header);
    items.forEach(function (item) {
      if (item.divider) { menu.appendChild(App.el("div", { class: "mat-menu__sep", role: "separator" })); return; }
      var entry = App.el("button", { type: "button", class: "mat-menu__item" + (item.danger ? " mat-menu__item--danger" : ""), role: item.checked !== undefined ? "menuitemradio" : "menuitem", "aria-checked": item.checked !== undefined ? String(!!item.checked) : null, disabled: !!item.disabled });
      entry.appendChild(item.icon ? App.icon(item.icon) : App.el("span", { class: "ico" }));
      var label = App.el("span", { class: "mail-menu__label", text: item.label });
      if (item.indent) { label.style.setProperty("--mm-indent", String(item.indent)); }
      entry.appendChild(label);
      if (item.checked) { entry.appendChild(App.icon("check", "mat-menu__check")); }
      // The focus is back before the choice does its work: a dialog that it opens returns there, too.
      entry.addEventListener("click", function () { App.closeMenu(true); if (item.onClick) { item.onClick(); } });
      menu.appendChild(entry);
    });
    layer.appendChild(menu);
    layer.hidden = false;
    openMenu = { node: menu, from: anchor && anchor.matches("button, a[href]") ? anchor : doc.activeElement };

    // Desktop: place under the anchor (flip when there is no room); phones: the style sheet makes it a full-screen sheet (DIALOG-07).
    if (window.matchMedia("(min-width: 721px)").matches && anchor) {
      var rect = anchor.getBoundingClientRect();
      var width = menu.offsetWidth, height = menu.offsetHeight;
      var left = options.alignRight ? rect.right - width : rect.left;
      left = Math.max(8, Math.min(left, window.innerWidth - width - 8));
      var top = rect.bottom + 4;
      if (top + height > window.innerHeight - 8) { top = Math.max(8, rect.top - height - 4); }
      menu.style.left = left + "px";
      menu.style.top = top + "px";
    }
    var first = menuItems().filter(function (entry) { return entry.getAttribute("aria-checked") === "true"; })[0] || menuItems()[0];
    if (first) { first.focus(); }
  };

  function menuItems() { return Array.prototype.slice.call(openMenu.node.querySelectorAll(".mat-menu__item:not(:disabled)")); }

  /** The keys of a menu: up and down go around, Home and End jump, Tab leaves it. */
  function menuKey(e) {
    if (e.key === "Escape" || e.key === "Tab") { e.preventDefault(); e.stopPropagation(); App.closeMenu(true); return; }
    var all = menuItems(), at = all.indexOf(doc.activeElement);
    var to = { ArrowDown: at + 1, ArrowUp: at < 0 ? all.length - 1 : at - 1, Home: 0, End: all.length - 1 }[e.key];
    if (to === undefined || !all.length) { return; }
    e.preventDefault();
    e.stopPropagation();
    all[(to + all.length) % all.length].focus();
  }

  doc.addEventListener("mousedown", function (e) {
    if (openMenu && !e.target.closest(".mail-menu")) { App.closeMenu(); }
  }, true);
  doc.addEventListener("keydown", function (e) { if (openMenu) { menuKey(e); } }, true);
  window.addEventListener("resize", function () { App.closeMenu(); });

  /** Where the folders are a drawer: it goes as soon as something in it opens a window or another list. */
  App.closeDrawer = function () { if (window.MatMail && window.MatMail.setSidebarOpen) { window.MatMail.setSidebarOpen(false); } };

  // ---- Lookups -------------------------------------------------------------------------------
  App.mailbox = function (id) { return (App.boot.mailboxes || []).filter(function (m) { return m.id === id; })[0]; };
  App.folder = function (id) {
    var found = null;
    (App.boot.mailboxes || []).forEach(function (m) { m.folders.forEach(function (f) { if (f.id === id) { found = { mailbox: m, folder: f }; } }); });
    return found;
  };
  App.folderByKind = function (mailboxId, kind) {
    var box = App.mailbox(mailboxId);
    return box ? box.folders.filter(function (f) { return f.kind === kind; })[0] : null;
  };

  App.applyCounts = function (counts) {
    if (!counts) { return; }
    var changed = false;
    Object.keys(counts).forEach(function (id) {
      var hit = App.folder(parseInt(id, 10));
      if (!hit || (hit.folder.unread === counts[id].unread && hit.folder.total === counts[id].total)) { return; }
      hit.folder.unread = counts[id].unread;
      hit.folder.total = counts[id].total;
      changed = true;
    });
    // Drawn again only for something new: the counts are asked when the window gets the focus, often by the click that is just being made on a folder.
    if (changed && App.handlers.renderFolders) { App.handlers.renderFolders(); }
  };

  // ---- What this browser remembers about the view (folded folders, the size of the reading pane) ------------------------------------
  // A store that is full or switched off must not stop the client: then it is remembered until the page goes.
  var remembered = {};
  App.remember = function (key, value) {
    delete remembered[key];
    try { if (value === null) { localStorage.removeItem(key); } else { localStorage.setItem(key, value); } } catch (e) { remembered[key] = value; }
  };
  App.recall = function (key) {
    if (key in remembered) { return remembered[key]; }
    try { return localStorage.getItem(key); } catch (e) { return null; }
  };

  App.folderLabel = function (folder) { return App.labels[folder.kind] || folder.name; };

  // ---- Dialogs: the ones of the toolkit (MatUi), full screen on phones ----------------------------------------------------------
  /** Asks first; resolves with true when the person agrees. danger: the confirming button is the red one, Cancel comes first (DIALOG-06). */
  App.confirm = function (message, options) {
    options = options || {};
    return window.MatUi.confirm(message, { danger: !!options.danger, ok: options.ok });
  };

  /** A dialog that only shows something: the Close button, Escape and a click outside close it. body: a node. link: { href, text } beside the button. */
  App.infoDialog = function (title, subtitle, body, link) {
    var dialog = App.el("dialog", { class: "mat-dialog mat-dialog--sm", "aria-label": title }, [
      App.el("div", { class: "mat-dialog__form" }, [
        App.el("div", { class: "mat-dialog__head" }, [
          App.el("div", { class: "mail-dialog__title" }, [App.el("h2", { class: "mat-dialog__title", text: title }), subtitle ? App.el("small", { class: "mat-muted", text: subtitle }) : null]),
          App.el("button", { type: "button", class: "mat-btn mat-btn--ghost mat-btn--icon mat-dialog__close", "data-dialog-close": "", "aria-label": App.T("close") }, [App.icon("x")])
        ]),
        App.el("div", { class: "mat-dialog__body" }, [body]),
        App.el("div", { class: "mat-dialog__foot" }, [App.el("div", { class: "mat-btn-row mat-btn-row--plain" }, [
          App.el("button", { type: "button", class: "mat-btn mat-btn--secondary", "data-dialog-close": "", text: App.T("close") }),
          link ? App.el("a", { class: "mat-btn mat-btn--ghost", href: link.href, text: link.text }) : null
        ])])
      ])
    ]);
    doc.body.appendChild(dialog);
    dialog.addEventListener("close", function () { dialog.remove(); });
    window.MatUi.dialog.open(dialog);
    return dialog;
  };

  /** Asks for one line of text; resolves with the trimmed text, or null when the person cancels. */
  /** ok: what the button does, as a verb. */
  App.promptDialog = function (title, value, label, ok) {
    return window.MatUi.prompt(label || title, { title: title, value: value || "", ok: ok || App.T("ok"), cancel: App.T("cancel") }).then(function (text) {
      return text === null || text === undefined ? null : String(text).trim();
    });
  };
})();
