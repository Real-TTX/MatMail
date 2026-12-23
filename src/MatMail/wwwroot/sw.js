// MatMail service worker – the web client as an app.
//   • Styles, scripts and icons are kept (their addresses carry a version, so a new release brings new ones).
//   • The last mail page and the start-up data of the client are kept: it opens without a connection, and mail can be written
//     (mail-outbox.js holds it on the device until the connection is back). They are of one company: whoever asks for another one
//     (/Mail?company=<id> of a notification, the header of the client) gets the page that says there is no connection.
//   • Push notifications (Web Push): shown here, a tap opens the message.
// Nothing else is touched: mail, attachments and every change go to the server as always. Registered by pwa.js as /sw.js?v=<version>:
// a new release is a new address, so the browser installs it. What the release before kept goes once this one has everything: whoever closes
// the app right after an update can open it without a connection all the same.
"use strict";

const VERSION = new URL(self.location.href).searchParams.get("v") || "dev";
const ASSETS = "matmail-assets-" + VERSION;
const PAGES = "matmail-pages-" + VERSION;
const MAIL_PAGE = "/Mail";

self.addEventListener("install", (event) => {
  event.waitUntil(self.skipWaiting());
});

self.addEventListener("activate", (event) => {
  event.waitUntil(self.clients.claim());
});

// The page tells which files it is made of, so the first visit is enough to open the client offline the next time.
self.addEventListener("message", (event) => {
  const data = event.data || {};
  if (data.type === "cache-assets" && Array.isArray(data.urls)) {
    event.waitUntil((async () => {
      const cache = await caches.open(ASSETS);
      let complete = true;
      for (const address of data.urls) {
        const url = new URL(address, self.location.origin);
        if (url.origin !== self.location.origin || !isAsset(url) || await cache.match(url.href)) { continue; }
        try {
          const response = await fetch(url.href);
          if (response.ok) { await cache.put(url.href, response); } else { complete = false; }
        } catch (error) { complete = false; /* the next visit */ }
      }
      // The first visit and the one after an update were loaded without this worker: it has seen neither the mail page nor its data yet.
      if (event.source && isMailPage(new URL(event.source.url))) { await keepMailPage(); }
      if (complete) { await forgetOlder(); }
    })());
  } else if (data.type === "forget") {
    // Signing out: what the pages cache holds belongs to the person who signed in.
    event.waitUntil((async () => {
      for (const name of await caches.keys()) { if (name.startsWith("matmail-pages-")) { await caches.delete(name); } }
    })());
  }
});

/** The caches of the releases before go, unless one of them has the mail page and this release does not have it yet. */
async function forgetOlder() {
  const older = (await caches.keys()).filter((name) => name.startsWith("matmail-") && name !== ASSETS && name !== PAGES);
  const mine = await caches.open(PAGES);
  const have = await mine.match(MAIL_PAGE) && await mine.match("/api/mail/bootstrap");
  if (!older.length || (!have && await caches.match(MAIL_PAGE))) { return; }
  for (const name of older) { await caches.delete(name); }
}

/** What is kept under the address: by this release, else by one before it. */
async function lastKept(name, address) {
  return await (await caches.open(name)).match(address) || caches.match(address);
}

function isAsset(url) {
  return /^\/(css|js|icons|matui)\//.test(url.pathname);
}

function isMailPage(url) {
  return url.pathname.toLowerCase().replace(/\/$/, "") === MAIL_PAGE.toLowerCase();
}

/** What the mail page needs to open without a connection, as far as it is missing. */
async function keepMailPage() {
  const cache = await caches.open(PAGES);
  const address = new URL(MAIL_PAGE, self.location.origin);
  const data = new URL("/api/mail/bootstrap", self.location.origin).href;
  if (!await cache.match(address.href)) { await page(new Request(address.href), address); }
  if (!await cache.match(data)) {
    try { await startupData(new Request(data)); } catch (error) { /* the next visit */ }
  }
}

self.addEventListener("fetch", (event) => {
  const request = event.request;
  if (request.method !== "GET") { return; }
  const url = new URL(request.url);
  if (url.origin !== self.location.origin) { return; }

  if (isAsset(url)) { event.respondWith(fromCacheFirst(request)); }
  else if (request.mode === "navigate") { event.respondWith(page(request, url)); }
  else if (url.pathname === "/api/mail/bootstrap") { event.respondWith(startupData(request)); }
});

async function fromCacheFirst(request) {
  const cache = await caches.open(ASSETS);
  const hit = await cache.match(request);
  if (hit) { return hit; }
  try {
    const response = await fetch(request);
    if (response.ok) { await cache.put(request, response.clone()); }
    return response;
  } catch (error) {
    const older = await caches.match(request);
    if (!older) { throw error; }
    return older;
  }
}

/** A page: from the network; the mail page also from the last visit when there is no connection. */
async function page(request, url) {
  const isMail = isMailPage(url);
  try {
    const response = await fetch(request);
    // Kept: the page itself – not a redirect to the sign-in page and not an error.
    if (isMail && response.ok && !response.redirected && (response.headers.get("content-type") || "").includes("text/html")) {
      await (await caches.open(PAGES)).put(MAIL_PAGE, response.clone());
    }
    return response;
  } catch (error) {
    if (isMail) {
      const hit = await lastKept(PAGES, MAIL_PAGE);
      const wanted = url.searchParams.get("company");
      if (hit && (!wanted || (await hit.clone().text()).includes('data-company="' + wanted + '"'))) { return hit; }
    }
    return offlinePage();
  }
}

/** The start-up data of the client (folders, addresses, signatures): the last ones when there is no connection. */
async function startupData(request) {
  const cache = await caches.open(PAGES);
  try {
    const response = await fetch(request);
    if (response.ok) { await cache.put(request.url, response.clone()); }
    return response;
  } catch (error) {
    const hit = await lastKept(PAGES, request.url);
    if (!hit) { throw error; }
    const wanted = request.headers.get("X-MatMail-Company");
    const kept = (await hit.clone().json()).company;
    if (wanted && kept && String(kept.id) !== wanted) { throw error; }
    const headers = new Headers(hit.headers);
    headers.set("X-MatMail-Offline", "1");   // the client knows these are the last ones, not the current ones
    return new Response(await hit.blob(), { status: 200, headers });
  }
}

function offlinePage() {
  const german = (self.navigator.language || "").toLowerCase().startsWith("de");
  const title = german ? "Keine Verbindung" : "No connection";
  const text = german ? "Der Server ist gerade nicht erreichbar. Sobald die Verbindung wieder da ist, geht es hier weiter." : "The server cannot be reached right now. As soon as the connection is back, you can carry on here.";
  const retry = german ? "Erneut versuchen" : "Try again";
  const html = "<!doctype html><html lang=\"" + (german ? "de" : "en") + "\"><head><meta charset=\"utf-8\">"
    + "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover\">"
    + "<meta name=\"color-scheme\" content=\"light dark\"><title>" + title + "</title>"
    + "<style>body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;padding:24px;box-sizing:border-box;font:16px/1.5 system-ui,-apple-system,sans-serif;background:#f5f4f1;color:#1f1e1b;text-align:center}"
    + "@media (prefers-color-scheme:dark){body{background:#151514;color:#ecebe6}}"
    + "main{max-width:26rem}h1{font-size:1.3rem;margin:0 0 .5rem}p{margin:0 0 1.2rem;opacity:.8}"
    + "button{font:inherit;padding:.6rem 1.4rem;border:0;border-radius:6px;background:#475569;color:#fff;cursor:pointer}</style></head>"
    + "<body><main><h1>" + title + "</h1><p>" + text + "</p><button onclick=\"location.reload()\">" + retry + "</button></main></body></html>";
  return new Response(html, { status: 503, headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" } });
}

// ---- Notifications -------------------------------------------------------------------------------------------------------
self.addEventListener("push", (event) => {
  let data = {};
  try { data = event.data ? event.data.json() : {}; } catch (error) { data = { body: event.data ? event.data.text() : "" }; }
  event.waitUntil(self.registration.showNotification(data.title || "MatMail", {
    body: data.body || "",
    icon: "/icons/icon-192.png",
    badge: "/icons/badge-96.png",
    tag: data.tag || "mail",
    renotify: true,
    data: { url: data.url || MAIL_PAGE }
  }));
});

self.addEventListener("notificationclick", (event) => {
  event.notification.close();
  const target = new URL((event.notification.data && event.notification.data.url) || MAIL_PAGE, self.location.origin).href;
  event.waitUntil((async () => {
    const windows = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
    const open = windows.find((w) => new URL(w.url).pathname.toLowerCase().startsWith(MAIL_PAGE.toLowerCase()));
    if (open) {
      await open.focus();
      open.postMessage({ type: "open", url: target });   // the page changes its view, it is not loaded again
    } else {
      await self.clients.openWindow(target);
    }
  })());
});

// The browser dropped the subscription (or the key changed): a new one is made and the server is told.
self.addEventListener("pushsubscriptionchange", (event) => {
  event.waitUntil((async () => {
    try {
      const old = event.oldSubscription;
      const key = old && old.options ? old.options.applicationServerKey : null;
      if (!key) { return; }
      const subscription = await self.registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
      const token = (await (await fetch("/api/mail/csrf", { credentials: "same-origin" })).json()).token;
      await fetch("/api/mail/push/subscribe", {
        method: "POST",
        credentials: "same-origin",
        headers: { "Content-Type": "application/json", "X-CSRF-TOKEN": token },
        body: JSON.stringify(Object.assign(subscription.toJSON(), { replaces: old.endpoint }))
      });
    } catch (error) { /* the page asks again the next time it is opened */ }
  })());
});
