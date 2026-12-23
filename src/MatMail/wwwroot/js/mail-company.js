// MatMail web client – the company. A session has one company open, for all windows of the browser. When it is changed in one of them, the others still show
// what belongs to the old one: they notice it at their next request (the server answers 409, mail-core.js), say so in a bar and ask nothing more until the
// person decides. Whatever is being written is kept on the device before a window leaves its company.
(function () {
  "use strict";

  var App = window.MailApp;
  var doc = document;
  var bar = doc.getElementById("mail-company");
  var checking = null;
  var checked = 0;

  App.companyName = doc.getElementById("mail-app").getAttribute("data-company-name") || "";
  App.company = { changed: changed, check: check, open: open, leaveTo: leaveTo, belongs: belongs, isForeign: isForeign, hasSeveral: hasSeveral };

  // ---- Which companies there are ---------------------------------------------------------------------------------------------
  /** The numbers of the companies the person belongs to; null: the kept start-up data of an earlier version does not say. */
  function mine() { return App.boot && App.boot.user && App.boot.user.companyIds ? App.boot.user.companyIds : null; }
  function belongs(id) { return !mine() || id === App.companyId || mine().indexOf(id) >= 0; }
  /** A platform administrator looks into a company they do not belong to. */
  function isForeign() { return !!mine() && mine().indexOf(App.companyId) < 0; }
  function hasSeveral() { return !!mine() && (mine().length > 1 || isForeign()); }

  // ---- Another one is open now -----------------------------------------------------------------------------------------------
  /** data: the answer 409 of the server ({ error, company: { id, name } }). */
  function changed(data) {
    // Said already: the bar stays as it is. The answer often comes because the window got the focus, by the click that is just being made on a button of the bar.
    if (App.other && App.other.id === data.company.id) { return; }
    App.other = { id: data.company.id, name: data.company.name, text: data.error };
    if (App.handlers.companyLeft) { App.handlers.companyLeft(); }
    var back = App.el("button", { type: "button", class: "mat-btn mat-btn--secondary mat-btn--sm", text: App.text("switchTo", App.companyName) });
    var go = App.el("button", { type: "button", class: "mat-btn mat-btn--secondary mat-btn--sm", text: App.text("openCompany", App.other.name) });
    var busy = function (on) { back.disabled = on; go.disabled = on; };
    back.addEventListener("click", function () {
      busy(true);
      enter(App.companyId).then(function (entered) {
        busy(false);
        if (entered) { returned(); }
      });
    });
    go.addEventListener("click", function () { busy(true); leaveTo("/Mail").then(function (left) { if (!left) { busy(false); } }); });

    bar.innerHTML = "";
    bar.appendChild(App.icon("building"));
    bar.appendChild(App.el("p", { text: App.text("companyChanged", App.other.name, App.companyName) }));
    bar.appendChild(App.el("div", { class: "mail-company__actions" }, [back, go]));
    bar.hidden = false;
  }

  /** The company of this page is open again: the client goes on where it stopped. */
  function returned() {
    App.other = null;
    bar.hidden = true;
    if (App.handlers.companyBack) { App.handlers.companyBack(); }
    setTimeout(check, 3000);   // an answer that was on its way meanwhile may still say the other company
  }

  /** Opens a company for the session. Resolves with false when that did not work, and says why. */
  function enter(id) {
    var form = new FormData();
    form.append("tenantId", String(id));
    return fetch("/Account/SwitchTenant", { method: "POST", credentials: "same-origin", headers: App.headers(), body: form })
      .then(function (response) {
        if (response.status === 204) { return true; }
        if (response.redirected) { App.signIn(); } else { App.toast(App.T("cannotOpenCompany"), { error: true }); }   // redirected: the session has ended
        return false;
      }, function () { App.toast(App.T("offlineNotice"), { error: true }); return false; });
  }

  /** One small question to the server tells whether the page is still in its company: after coming back to the window, or when the live updates have ended. */
  function check() {
    if (checking) { return checking; }
    if (App.outbox.isOffline() || Date.now() - checked < 2000) { return Promise.resolve(); }
    checked = Date.now();
    var mailboxId = App.boot ? App.state.mailboxId : 0;
    var done = function () { checking = null; };
    checking = App.api("GET", mailboxId ? "/api/mail/counts?mailboxId=" + mailboxId : "/api/mail/csrf", null, { probe: true }).then(function (counts) {
      if (App.other) { returned(); } else if (mailboxId) { App.applyCounts(counts); }
    }, function (error) {
      if (App.other && error.status === 404) { returned(); }   // the company is right, only this mailbox is gone
    }).then(done, done);
    return checking;
  }

  window.addEventListener("focus", function () { check(); });
  doc.addEventListener("visibilitychange", function () { if (!doc.hidden) { check(); } });

  // ---- Leaving the company with something half written ------------------------------------------------------------------------
  /** Goes to another page when everything that is being written is kept on this device; else the page stays. Resolves with false then. */
  function leaveTo(url) {
    return App.compose.keepAll().then(function (kept) {
      if (kept) { window.location.href = url; } else { sayNotKept(); }
      return kept;
    });
  }

  function sayNotKept() { App.toast(App.other ? App.text("draftNotKept", App.companyName) : App.T("queueFailed"), { error: true }); }

  /** Opens another company in this window. */
  function open(id) {
    return App.compose.keepAll().then(function (kept) {
      if (!kept) { sayNotKept(); return; }
      return enter(id).then(function (entered) {
        if (entered) { window.location.href = "/Mail"; } else { App.outbox.flush(); }
      });
    });
  }

  // The popup of the switcher changes the company with a form: what is being written is kept first.
  doc.addEventListener("submit", function (e) {
    var form = e.target;
    var action = new URL(form.getAttribute("action") || "", window.location.href).pathname;
    if (action.toLowerCase() !== "/account/switchtenant" || !App.compose.isOpen()) { return; }
    e.preventDefault();
    App.compose.keepAll().then(function (kept) { if (kept) { form.submit(); } else { sayNotKept(); } });
  }, true);
})();
