// MatMail web client – the outbox on the device: mail that is written without a connection is kept here (IndexedDB) and sent as
// soon as the connection is back. A message either waits to be sent ("send") or only to be saved as a draft ("draft", when the window
// was closed offline). Attachments added offline are kept as files and uploaded when the message goes out.
// The items belong to the user who wrote them: another user of the same browser neither sees nor sends them. And they belong to the company they were
// written in: they go out while that one is open, never in another one.
(function () {
  "use strict";

  var App = window.MailApp;
  var DB_NAME = "matmail";
  var STORE = "outbox";
  var database = null;
  var flushing = null;

  /** Items waiting for the signed-in user (kept up to date for the folder list). here: those of the company this page shows. */
  var state = { count: 0, here: 0, failed: 0 };

  App.outbox = { add: add, hold: hold, list: list, edit: edit, remove: remove, flush: flush, state: state, refresh: refresh, say: say, isOffline: isOffline, isNetworkError: isNetworkError, isStillThere: isStillThere, open: openDialog };

  function isOffline() { return navigator.onLine === false; }

  /** A failed fetch (no answer at all) is a lost connection; an answer with a status is the server saying no. */
  function isNetworkError(error) { return !!error && error.status === undefined; }

  function userId() { return App.boot && App.boot.user ? App.boot.user.id : 0; }

  /** The company an item was written in. Items of earlier versions do not say: they are taken for ones of the home company. */
  function companyOf(item) {
    if (item.companyId) { return { id: item.companyId, name: item.companyName || "" }; }
    return { id: App.boot.user.homeCompanyId || App.companyId, name: App.boot.user.homeCompanyName || App.companyName };
  }
  function isHere(item) { return companyOf(item).id === App.companyId; }

  function openDatabase() {
    if (database) { return Promise.resolve(database); }
    return new Promise(function (resolve, reject) {
      if (!window.indexedDB) { reject(new Error("no storage")); return; }
      var request = indexedDB.open(DB_NAME, 1);
      request.onupgradeneeded = function () { request.result.createObjectStore(STORE, { keyPath: "id", autoIncrement: true }); };
      request.onsuccess = function () { database = request.result; resolve(database); };
      request.onerror = function () { reject(request.error); };
    });
  }

  function run(mode, work) {
    return openDatabase().then(function (db) {
      return new Promise(function (resolve, reject) {
        var transaction = db.transaction(STORE, mode);
        var result;
        transaction.oncomplete = function () { resolve(result); };
        transaction.onerror = function () { reject(transaction.error); };
        transaction.onabort = function () { reject(transaction.error); };
        work(transaction.objectStore(STORE), function (value) { result = value; });
      });
    });
  }

  function changed() {
    return refresh().then(function () { window.dispatchEvent(new CustomEvent("matmail:outbox")); });
  }

  /**
   * Keeps a message: kind "send" or "draft", the model of the compose window, the files that are not on the server yet and the attachments that are (their
   * names, for when the message is opened again). id: the item it takes the place of. holder: the window that is still open for it.
   */
  function add(kind, model, files, uploaded, id, holder) {
    var item = {
      userId: userId(), companyId: App.companyId, companyName: App.companyName, kind: kind, created: new Date().toISOString(), error: null,
      model: model, files: files || [], uploaded: uploaded || [], holder: holder || null
    };
    if (id) { item.id = id; }
    return run("readwrite", function (store, done) {
      var request = store.put(item);
      request.onsuccess = function () { done(request.result); };
    }).then(function (saved) { return changed().then(function () { return saved; }); });
  }

  /**
   * The windows in which something is written, in every tab of the browser: what such a window keeps here is its own, and nobody else shows or sends it. The
   * browser gives a lock back by itself when a tab is gone, however that happened. Returns what lets go of the name.
   */
  var held = {};
  function hold(name) {
    var end = null;
    held[name] = true;
    if (navigator.locks) {
      navigator.locks.request(name, function () { return held[name] ? new Promise(function (resolve) { end = resolve; }) : null; }).catch(function () { /* the page is on its way out */ });
    }
    return function () { delete held[name]; if (end) { end(); } };
  }

  function holders() {
    if (!navigator.locks) { return Promise.resolve(held); }
    return navigator.locks.query().then(function (locks) { return locks.held.reduce(function (names, lock) { names[lock.name] = true; return names; }, Object.assign({}, held)); });
  }

  /** What waits for the signed-in user, oldest first. */
  function list() {
    var wanted = userId();
    return Promise.all([run("readonly", function (store, done) {
      var request = store.getAll();
      request.onsuccess = function () { done(request.result); };
    }), holders()]).then(function (results) {
      return results[0].filter(function (item) { return item.userId === wanted && !results[1][item.holder]; }).sort(function (a, b) { return a.id - b.id; });
    });
  }

  function remove(id) {
    return run("readwrite", function (store) { store.delete(id); }).then(changed);
  }

  /** Opens an item in a window to write it again. It belongs to that window from then on; with too many of them open it stays as it is. */
  function edit(id) {
    return exclusively(function () {
      return run("readonly", function (store, done) {
        var request = store.get(id);
        request.onsuccess = function () { done(request.result); };
      }).then(function (item) { return item ? App.compose.openFromOutbox(item) : null; });
    });
  }

  /** One after the other, over all windows of the browser: an item is sent, or opened to be written again, once and never both. */
  var turn = Promise.resolve();
  function exclusively(work) {
    var start = function () { return navigator.locks ? navigator.locks.request("matmail-outbox", work) : work(); };
    var result = turn.then(start);
    turn = result.catch(function () { /* the next one starts all the same */ });
    return result;
  }

  function update(item) {
    return run("readwrite", function (store) { store.put(item); });
  }

  function refresh() {
    return list().then(function (items) {
      state.count = items.length;
      state.here = items.filter(isHere).length;
      state.failed = items.filter(function (i) { return i.error; }).length;
    }, function () { state.count = 0; state.here = 0; state.failed = 0; });
  }

  // ---------------------------------------------------------------------------------------------
  // Sending what is kept
  // ---------------------------------------------------------------------------------------------
  function token() {
    return App.get("/api/mail/csrf").then(function (data) {
      App.sameUser(data.userId);
      var meta = document.querySelector('meta[name="csrf-token"]');
      if (meta) { meta.setAttribute("content", data.token); }   // the page's own token may be old; the calls below use this one
      return data.token;
    });
  }

  function upload(file) {
    var form = new FormData();
    form.append("file", new File([file.blob], file.name, { type: file.type || "application/octet-stream" }));
    return App.api("POST", "/api/mail/attachments", form);
  }

  /** The server throws an upload away after a day: what waited for a night goes up again. */
  function isStillThere(uploadedId, uploadedDate) { return !!uploadedId && Date.now() - (uploadedDate || 0) < 12 * 60 * 60 * 1000; }

  /** Resolves with the id of the file on the server. */
  function uploaded(item, file) {
    if (isStillThere(file.uploadedId, file.uploadedDate)) { return Promise.resolve(file.uploadedId); }
    return upload(file).then(function (data) {
      file.uploadedId = data.id;
      file.uploadedDate = Date.now();
      return update(item).then(function () { return data.id; });
    });
  }

  /**
   * An item without a name (mail-compose.js, newKey) was written by an earlier version, which may still be open in another tab, sends every 30 seconds and
   * knows nothing of this one: both would send it. This page leaves it alone for that long.
   */
  var seen = {};
  function mayGo(item) {
    if (item.model.key) { return true; }
    seen[item.id] = seen[item.id] || Date.now();
    return Date.now() - seen[item.id] > 40000;
  }

  function sendOne(item) {
    var ids = (item.model.attachmentIds || []).slice();
    var chain = Promise.resolve();
    (item.files || []).forEach(function (file) {
      chain = chain.then(function () { return uploaded(item, file); }).then(function (id) { ids.push(id); });
    });
    return chain.then(function () {
      var model = Object.assign({}, item.model, { attachmentIds: ids });
      return item.kind === "send" ? App.post("/api/mail/send", model) : App.post("/api/mail/drafts", model);
    });
  }

  /**
   * Sends everything that waits for the company of this page, oldest first. Stops at the first lost connection and when another company is open by now;
   * what the server refuses stays, with its reason. now: the person asks for it.
   */
  function flush(now) {
    if (flushing) { return flushing; }
    if (isOffline() || !App.boot || App.other) { return Promise.resolve({ sent: 0, saved: 0, remaining: state.count }); }
    var summary = { sent: 0, saved: 0, remaining: 0 };
    flushing = exclusively(function () { return list().then(function (all) {
      var items = all.filter(function (item) { return isHere(item) && (now || mayGo(item)); });
      if (!items.length) { return summary; }
      return token().then(function () {
        return items.reduce(function (previous, item) {
          return previous.then(function (stop) {
            if (stop) { return true; }
            return sendOne(item).then(function () {
              if (item.kind === "send") { summary.sent++; } else { summary.saved++; }
              return remove(item.id).then(function () { return false; });
            }, function (error) {
              if (isNetworkError(error) || error.wrongCompany) { return true; }   // offline again, signed out, or another company is open: the rest stays
              item.error = error.message || String(error.status);            // the server said no: the person decides
              return update(item).then(function () { return false; });
            });
          });
        }, Promise.resolve(false)).then(function () { return summary; });
      });
    }); }).catch(function () { return summary; }).then(function (result) {
      return refresh().then(function () {
        result.remaining = state.count;
        window.dispatchEvent(new CustomEvent("matmail:outbox", { detail: result }));
        flushing = null;
        return result;
      });
    });
    return flushing;
  }

  /** Says what went out by itself, and what only became a draft on the server. */
  function say(result) {
    var parts = [];
    if (result.sent) { parts.push(App.count("outboxSent", result.sent)); }
    if (result.saved) { parts.push(App.count("outboxSaved", result.saved)); }
    if (parts.length) { App.toast(parts.join(" ")); }
  }

  // ---------------------------------------------------------------------------------------------
  // What is waiting: a window to look at it
  // ---------------------------------------------------------------------------------------------
  function openDialog() {
    App.closeDrawer();
    return list().then(function (items) {
      var dialog = App.el("dialog", { class: "mat-dialog mat-dialog--sm", "aria-label": App.T("outbox") });
      var form = App.el("div", { class: "mat-dialog__form" });
      var body = App.el("div", { class: "mat-dialog__body outbox" });
      var send = App.el("button", { type: "button", class: "mat-btn mat-btn--primary", text: App.T("sendNow") });
      var close = App.el("button", { type: "button", class: "mat-btn mat-btn--secondary", text: App.T("close") });
      form.appendChild(App.el("div", { class: "mat-dialog__head" }, [App.icon("clock"), App.el("h2", { class: "mat-dialog__title", text: App.T("outbox") }),
        App.el("button", { type: "button", class: "mat-btn mat-btn--ghost mat-btn--icon mat-dialog__close", "data-dialog-close": "", "aria-label": App.T("close") }, [App.icon("x")])]));

      function render(current) {
        body.innerHTML = "";
        if (!current.length) { body.appendChild(App.el("p", { class: "mat-muted", text: App.T("outboxEmpty") })); }
        current.forEach(function (item) {
          var recipients = (item.model.to || []).concat(item.model.cc || []).join(", ");
          var company = companyOf(item), here = isHere(item);
          var waits = here ? null : App.text(!App.company.belongs(company.id) ? "belongsNoLonger" : item.kind === "draft" ? "savedWhenIn" : "sentWhenIn", company.name);
          var row = App.el("div", { class: "outbox__item" + (here ? "" : " outbox__item--elsewhere") }, [
            App.el("div", { class: "outbox__main" }, [
              App.el("b", { text: item.model.subject || App.T("noSubject") }),
              App.el("span", { class: "mat-muted", text: (item.kind === "draft" ? App.T("outboxDraft") : recipients || App.T("noRecipient")) + " · " + App.formatListDate(item.created) }),
              waits ? App.el("span", { class: "outbox__company", text: waits }) : null,
              item.error ? App.el("span", { class: "outbox__error", text: item.error }) : null
            ])
          ]);
          var actions = App.el("div", { class: "outbox__actions" });
          if (here) {
            actions.appendChild(App.iconButton("edit", App.T("outboxEdit"), function () { dialog.close(); edit(item.id); }));
          } else if (App.company.belongs(company.id)) {
            // Written in another company: it can only be sent there, and its addresses are not known here.
            actions.appendChild(App.el("button", { type: "button", class: "mat-btn mat-btn--secondary mat-btn--sm", text: App.text("switchTo", company.name), onclick: function () { dialog.close(); App.company.open(company.id); } }));
          }
          actions.appendChild(App.iconButton("trash", App.T("discard"), function () { discard(item); }));
          row.appendChild(actions);
          body.appendChild(row);
        });
        send.hidden = !current.length;
        send.disabled = !current.some(isHere) || isOffline() || !!App.other;
      }

      /** It is nowhere else than on this device: gone is gone, so it asks like a window that is discarded. */
      function discard(item) {
        App.confirm(App.T("confirmDiscard"), { danger: true, ok: App.T("discard") }).then(function (ok) {
          if (ok) { remove(item.id).then(list).then(function (rest) { render(rest); close.focus(); }); }
        });
      }

      send.addEventListener("click", function () {
        send.disabled = true;
        flush(true).then(function () {
          return list().then(function (rest) {
            render(rest);
            if (!rest.length) { dialog.close(); if (App.handlers.reloadList) { App.handlers.reloadList(); } }
          });
        });
      });
      close.addEventListener("click", function () { dialog.close(); });
      form.appendChild(body);
      form.appendChild(App.el("div", { class: "mat-dialog__foot" }, [App.el("div", { class: "mat-btn-row mat-btn-row--plain" }, [send, close])]));
      dialog.appendChild(form);
      dialog.addEventListener("close", function () { dialog.remove(); });
      document.body.appendChild(dialog);
      render(items);
      window.MatUi.dialog.open(dialog);
    });
  }

  // ---------------------------------------------------------------------------------------------
  // The connection comes and goes
  // ---------------------------------------------------------------------------------------------
  window.addEventListener("online", function () { flush(); });
  setInterval(function () { if (state.here && !isOffline()) { flush(); } }, 30000);   // a lost connection that the browser did not announce
})();
