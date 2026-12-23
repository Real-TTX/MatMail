// MatMail web client – the compose windows (docked bottom right; full screen on phones): recipients with suggestions,
// rich text editor, attachments, signatures, draft auto-save, send.
(function () {
  "use strict";

  var App = window.MailApp;
  var doc = document;
  var T = App.T;
  var windows = [];
  // The rule of the server (MailAddresses.IsValid): an address it would refuse is marked while it is written, not when the message goes out.
  var EMAIL = (function () {
    var atom = "[\\p{L}\\p{Nd}!#$%&'*+\\-/=?^_`{|}~]+", label = "[\\p{L}\\p{Nd}](?:[\\p{L}\\p{Nd}\\-]{0,61}[\\p{L}\\p{Nd}])?";
    return new RegExp("^(?=[^@]{1,64}@.{1,253}$)" + atom + "(?:\\." + atom + ")*@(?:localhost|" + label + "(?:\\." + label + ")+)$", "iu");
  })();

  App.compose = { setup: setup, open: open, openDraft: openDraft, reply: reply, openFromOutbox: openFromOutbox, isOpen: function () { return windows.length > 0; }, keepAll: keepAll, resume: resume };

  function setup() { /* identities and signatures come with the bootstrap data */ }

  // ---------------------------------------------------------------------------------------------
  // Opening
  // ---------------------------------------------------------------------------------------------
  function open(options) {
    var model = options.model || {};
    if (windows.length >= 3 && !window.matchMedia("(max-width: 720px)").matches) { App.toast(T("tooManyWindows"), { error: true }); return null; }
    App.closeDrawer();   // the button may be in the menu of a phone: the window would stand in front of it
    return createWindow(model, options);
  }

  function openDraft(id) {
    var shown = windows.filter(function (w) { return w.draftId === id; })[0];
    if (shown) { bringUp(shown); return Promise.resolve(); }   // two windows for one draft would save over each other
    return prepare("/api/mail/compose/draft/" + id, { isDraft: true });
  }

  /** Asks the server for what stands in a window that opens, once: on a slow line one clicks a second time. */
  var asked = {};
  function prepare(url, options) {
    if (asked[url]) { return asked[url]; }
    App.handlers.showLoading(true);
    asked[url] = App.get(url).then(function (model) { open(Object.assign({ model: model }, options)); }).catch(App.fail)
      .then(function () { delete asked[url]; App.handlers.showLoading(false); });
    return asked[url];
  }

  function bringUp(win) {
    if (win.root.classList.contains("is-minimized")) { win.shape("is-minimized"); }
    App.closeDrawer();
    win.editor.focus();
  }

  /**
   * Writes a message again that waits in the outbox of the device (see mail-outbox.js): its files come back as files, the uploaded ones by their ids. The
   * item becomes the copy of the window (keepCopy): it is never nowhere.
   */
  function openFromOutbox(item) {
    var model = Object.assign({}, item.model, { attachments: item.uploaded || [] });
    var win = open({ model: model, isDraft: true });
    if (win) {
      if (item.files && item.files.length) { addFiles(win, item.files.map(function (f) { return new File([f.blob], f.name, { type: f.type }); })); }
      if (item.kind === "send") { win.tried = written(win); }   // it may have gone out, without an answer
      win.copy = item.id;
      markDirty(win);
    }
    return win ? keepCopy(win) : Promise.resolve();
  }

  function reply(messageId, mode) {
    return prepare("/api/mail/compose/reply?messageId=" + messageId + "&mode=" + mode, { isReply: true });
  }

  // ---------------------------------------------------------------------------------------------
  // Window
  // ---------------------------------------------------------------------------------------------
  function createWindow(model, options) {
    var identities = App.boot.identities;
    if (!identities.length) { App.toast(T("noIdentity"), { error: true }); return null; }

    var win = {
      opener: doc.activeElement, model: model, key: model.key || newKey(), tried: null, draftId: model.draftId || null, attachments: [], dirty: false, sending: false, saving: null, timer: null, uploading: 0,
      name: "matmail-window-" + newKey(), changes: 0, copy: null, copied: 0, copying: Promise.resolve()   // what is on this device: see keepCopy
    };
    win.letGo = App.outbox.hold(win.name);
    // A new mail starts with the address of the mailbox that is open, when one may send from it.
    var first = function (test) { return identities.filter(test)[0]; };
    var ofMailbox = function (i) { return i.mailboxId === App.state.mailboxId; };
    var wanted = first(function (i) { return i.address.toLowerCase() === String(model.from || "").toLowerCase(); });
    var defaultIdentity = wanted || first(function (i) { return ofMailbox(i) && i.isPrimary; }) || first(ofMailbox)
      || first(function (i) { return i.isOwn && i.isPrimary; }) || identities[0];

    var title = App.el("span", { class: "compose__title", text: model.subject ? model.subject : T("newMessage") });
    var minimize = App.iconButton("minus", T("minimize"), function () { shape("is-minimized"); });
    var maximize = App.iconButton("maximize", T("fullScreen"), function () { shape("is-maximized"); });

    /** Small, full or as it opens: one of them at a time, and the buttons say what the next click does. */
    function shape(wanted) {
      var next = root.classList.contains(wanted) ? "" : wanted;
      ["is-minimized", "is-maximized"].forEach(function (name) { root.classList.toggle(name, name === next); });
      relabel(minimize, next === "is-minimized" ? T("open") : T("minimize"));
      relabel(maximize, next === "is-maximized" ? T("leaveFullScreen") : T("fullScreen"));
      if (next !== "is-minimized") { makeRoom(win); }
    }
    function relabel(button, label) { button.setAttribute("aria-label", label); button.setAttribute("data-tip", label); }

    var close = App.iconButton("x", T("saveAndClose"), function () { closeWindow(win, true); });
    [minimize, maximize, close].forEach(function (button) { button.setAttribute("data-tip-place", "below"); });   // the window cuts off what stands over its edge
    close.setAttribute("data-tip-align", "end");
    var header = App.el("header", { class: "compose__header" }, [title, App.el("span", { class: "compose__header-actions" }, [minimize, maximize, close])]);
    header.addEventListener("click", function (e) { if (e.target === header || e.target === title) { shape("is-minimized"); } });

    var from = App.el("select", { class: "compose__from", "aria-label": T("from") });
    identities.forEach(function (i) { from.appendChild(App.el("option", { value: i.address, text: i.label, selected: i.address === defaultIdentity.address })); });
    var fromRow = App.el("div", { class: "compose__row compose__row--from" }, [App.el("label", { text: T("from") }), from]);

    var to = chips(win, model.to || [], T("to"));
    var cc = chips(win, model.cc || [], T("cc"));
    var bcc = chips(win, model.bcc || [], T("bcc"));
    var ccToggle = App.el("button", { type: "button", class: "compose__link", text: T("cc") });
    var bccToggle = App.el("button", { type: "button", class: "compose__link", text: T("bcc") });
    var toRow = App.el("div", { class: "compose__row" }, [App.el("label", { text: T("to") }), to.node, App.el("span", { class: "compose__links" }, [ccToggle, bccToggle])]);
    var ccRow = App.el("div", { class: "compose__row", hidden: !(model.cc && model.cc.length) }, [App.el("label", { text: T("cc") }), cc.node]);
    var bccRow = App.el("div", { class: "compose__row", hidden: !(model.bcc && model.bcc.length) }, [App.el("label", { text: T("bcc") }), bcc.node]);
    ccToggle.addEventListener("click", function () { ccRow.hidden = false; ccToggle.hidden = true; cc.input.focus(); });
    bccToggle.addEventListener("click", function () { bccRow.hidden = false; bccToggle.hidden = true; bcc.input.focus(); });
    ccToggle.hidden = !ccRow.hidden;
    bccToggle.hidden = !bccRow.hidden;

    var subject = App.el("input", { class: "compose__subject", type: "text", placeholder: T("subject"), "aria-label": T("subject"), value: model.subject || "" });
    subject.addEventListener("input", function () { title.textContent = subject.value || T("newMessage"); markDirty(win); });
    var subjectRow = App.el("div", { class: "compose__row compose__row--subject" }, [subject]);

    var editor = App.el("div", { class: "compose__editor", contenteditable: "true", role: "textbox", "aria-multiline": "true", "aria-label": T("messageBody") });
    editor.innerHTML = model.html || "<div><br></div>";
    editor.addEventListener("input", function () { markDirty(win); });
    themeLater(editor);
    editor.addEventListener("paste", function (e) { pasteImages(win, e); });

    var attachmentsBox = App.el("div", { class: "compose__attachments" });
    var fileInput = App.el("input", { type: "file", multiple: true, hidden: true });
    fileInput.addEventListener("change", function () { addFiles(win, Array.from(fileInput.files)); fileInput.value = ""; });

    var signatureSelect = App.el("select", { class: "compose__signature", "aria-label": T("signature"), title: T("signature") });
    signatureSelect.addEventListener("change", function () { applySignature(win); markDirty(win); });

    var toolbar = App.el("div", { class: "compose__toolbar" }, [
      toolButton("bold", T("bold"), function () { format("bold"); }),
      toolButton("italic", T("italic"), function () { format("italic"); }),
      toolButton("underline", T("underline"), function () { format("underline"); }),
      App.el("span", { class: "mail-toolbar__sep" }),
      toolButton("list", T("bulletList"), function () { format("insertUnorderedList"); }),
      toolButton("list-ordered", T("numberedList"), function () { format("insertOrderedList"); }),
      toolButton("link", T("link"), function () {
        var selection = saveSelection();
        App.promptDialog(T("link"), "https://", T("linkAddress"), T("insert")).then(function (url) { restoreSelection(selection); if (url) { format("createLink", url); } });
      }),
      toolButton("clear-format", T("clearFormatting"), function () { format("removeFormat"); })
    ]);

    var send = App.el("button", { type: "button", class: "mat-btn mat-btn--primary compose__send" }, [App.el("span", { text: T("send") })]);
    var attach = App.iconButton("paperclip", T("attachFiles"), function () { fileInput.click(); }, "compose__attach");
    var discard = App.iconButton("trash", T("discardDraft"), function () { discardWindow(win); }, "compose__discard");
    discard.setAttribute("data-tip-align", "end");
    var status = App.el("span", { class: "compose__status", role: "status" });
    var footer = App.el("footer", { class: "compose__footer" }, [send, attach, signatureSelect, App.el("span", { class: "compose__spacer" }), status, discard]);

    var body = App.el("div", { class: "compose__body" }, [fromRow, toRow, ccRow, bccRow, subjectRow, toolbar, editor, attachmentsBox, fileInput]);
    var root = App.el("section", { class: "compose", role: "dialog", "aria-label": T("newMessage") }, [header, body, footer]);

    root.addEventListener("dragover", function (e) { if (e.dataTransfer && Array.from(e.dataTransfer.types).indexOf("Files") >= 0) { e.preventDefault(); root.classList.add("is-dropping"); } });
    root.addEventListener("dragleave", function () { root.classList.remove("is-dropping"); });
    root.addEventListener("drop", function (e) { root.classList.remove("is-dropping"); if (e.dataTransfer && e.dataTransfer.files.length) { e.preventDefault(); addFiles(win, Array.from(e.dataTransfer.files)); } });
    root.addEventListener("keydown", function (e) {
      if ((e.ctrlKey || e.metaKey) && e.key === "Enter") { e.preventDefault(); sendWindow(win); }
      if (e.key === "Escape" && !e.defaultPrevented && root.classList.contains("is-maximized")) { shape("is-maximized"); }
    });
    send.addEventListener("click", function () { sendWindow(win); });
    from.addEventListener("change", function () { win.warning = ""; fillSignatures(win); applySignature(win); markDirty(win); });

    win.root = root; win.title = title; win.from = from; win.to = to; win.cc = cc; win.bcc = bcc; win.subject = subject; win.editor = editor;
    win.attachmentsBox = attachmentsBox; win.signature = signatureSelect; win.status = status; win.send = send; win.body = body; win.controls = [send, attach, signatureSelect, discard];

    win.shape = shape;
    doc.getElementById("compose-dock").appendChild(root);
    windows.push(win);
    makeRoom(win);

    fillSignatures(win, model.signatureId);
    if (options.isDraft) { showSignatureOf(win); } else { applySignature(win, true); }

    // Attachments that come with a draft or a forward.
    (model.attachments || []).forEach(function (a) { win.attachments.push({ id: a.id, name: a.fileName, size: a.size, done: true }); });
    renderAttachments(win);

    win.timer = setInterval(function () { autosave(win); }, 20000);
    setTimeout(function () { (model.to && model.to.length ? win.editor : win.to.input).focus(); if (model.to && model.to.length) { placeCaretAtStart(win.editor); } }, 50);
    if (options.isReply) { win.dirty = false; }
    // A draft of a shared mailbox, or a right that is gone: another address is never put in its place without a word.
    if (model.from && !wanted) { win.warning = App.text("notYourAddress", model.from); say(win, win.warning, true); }
    return win;
  }

  /** The windows stand beside each other: when they do not fit, the oldest ones are put aside, never pushed off the screen. */
  function makeRoom(win) {
    var dock = doc.getElementById("compose-dock");
    windows.forEach(function (other) {
      if (other !== win && !other.root.classList.contains("is-minimized") && dock.getBoundingClientRect().left < 0) { other.shape("is-minimized"); }
    });
  }

  function toolButton(icon, label, onClick) {
    var button = App.iconButton(icon, label, null, "compose__tool");
    button.addEventListener("mousedown", function (e) { e.preventDefault(); });
    button.addEventListener("click", onClick);
    return button;
  }

  function format(command, value) { doc.execCommand(command, false, value || null); }

  function saveSelection() {
    var sel = window.getSelection();
    return sel.rangeCount ? sel.getRangeAt(0).cloneRange() : null;
  }

  function restoreSelection(range) {
    if (!range) { return; }
    var sel = window.getSelection();
    sel.removeAllRanges();
    sel.addRange(range);
  }

  function placeCaretAtStart(node) {
    var range = doc.createRange();
    range.setStart(node, 0);
    range.collapse(true);
    var sel = window.getSelection();
    sel.removeAllRanges();
    sel.addRange(range);
  }

  // ---------------------------------------------------------------------------------------------
  // Recipients (chips with suggestions)
  // ---------------------------------------------------------------------------------------------
  var lists = 0;
  function chips(win, initial, label) {
    var values = [];
    var input = App.el("input", { type: "text", class: "chips__input", "aria-label": label, autocomplete: "off", spellcheck: "false" });
    var node = App.el("div", { class: "chips" }, [input]);
    var list = App.el("div", { class: "suggest", hidden: true, role: "listbox", id: "suggest-" + (++lists), "aria-label": label });
    node.appendChild(list);
    [["role", "combobox"], ["aria-autocomplete", "list"], ["aria-controls", list.id], ["aria-expanded", "false"]].forEach(function (a) { input.setAttribute(a[0], a[1]); });
    var suggestions = [], active = -1;
    var api = {
      node: node, input: input,
      values: function () { commit(); return values.slice(); },
      /** The same while somebody is typing: what stands in the field stays there and is no recipient yet. */
      peek: function () { return input.value.trim() ? values.concat(input.value.trim()) : values.slice(); }
    };

    function render() {
      Array.from(node.querySelectorAll(".chip-item")).forEach(function (c) { c.remove(); });
      values.forEach(function (value, index) {
        var parsed = parse(value);
        var chip = App.el("span", { class: "chip-item" + (EMAIL.test(parsed.address) ? "" : " is-invalid"), title: parsed.address }, [
          App.el("span", { text: /@/.test(parsed.name) ? parsed.address : parsed.name || parsed.address })   // a name that looks like an address hides the real one
        ]);
        var remove = App.el("button", { type: "button", class: "chip-item__remove", "aria-label": T("remove") + ": " + (parsed.name || parsed.address) }, [App.icon("x")]);
        remove.addEventListener("click", function () { values.splice(index, 1); render(); markDirty(win); input.focus(); });
        chip.appendChild(remove);
        node.insertBefore(chip, input);
      });
    }

    function add(value) {
      var text = value.replace(/[\u00AD\u200B-\u200F\u202A-\u202E\u2060-\u2069\uFEFF]/g, "").trim().replace(/[;,]+$/, "");   // copied along from a page, and seen by nobody
      if (!text) { return; }
      if (!values.some(function (v) { return parse(v).address.toLowerCase() === parse(text).address.toLowerCase(); })) { values.push(text); }
      render(); markDirty(win);
    }

    function commit() {
      var text = input.value;
      if (text.trim()) { split(text).forEach(add); input.value = ""; }
      suggestions = [];
      hide();
    }

    function hide() { list.hidden = true; active = -1; announce(); }

    /** For a screen reader: whether there are suggestions, and which one Enter takes. */
    function announce() {
      input.setAttribute("aria-expanded", String(!list.hidden));
      if (list.hidden || active < 0) { input.removeAttribute("aria-activedescendant"); } else { input.setAttribute("aria-activedescendant", list.id + "-" + active); }
    }

    function show() {
      list.innerHTML = "";
      suggestions.forEach(function (s, index) {
        var item = App.el("div", { class: "suggest__item" + (index === active ? " is-active" : ""), role: "option", id: list.id + "-" + index, "aria-selected": String(index === active) }, [
          App.avatar(s.name, s.address),
          App.el("span", { class: "suggest__text" }, [App.el("b", { text: s.name || s.address }), s.name ? App.el("span", { class: "mat-muted", text: s.address }) : null])
        ]);
        item.addEventListener("mousedown", function (e) { e.preventDefault(); pick(s); });
        list.appendChild(item);
      });
      list.hidden = !suggestions.length;
      announce();
    }

    function pick(s) { input.value = ""; add(s.name ? quoted(s.name) + " <" + s.address + ">" : s.address); suggestions = []; hide(); input.focus(); }

    function offer(list) {
      var typed = input.value.trim().toLowerCase();
      suggestions = list;
      // The first one is marked, but a whole address is meant as it is typed: "jana@…" is not "maria-jana@…".
      active = EMAIL.test(typed) ? list.map(function (s) { return s.address.toLowerCase(); }).indexOf(typed) : list.length ? 0 : -1;
      show();
    }

    /** What is offered fits what is typed, at every letter: Enter takes the marked one, and the answer for the last letters may still be on its way. */
    function narrow() {
      var typed = input.value.trim().toLowerCase();
      offer(suggestions.filter(function (s) { return typed && ((s.name || "") + " " + s.address).toLowerCase().indexOf(typed) >= 0; }));
    }

    var lookup = App.debounce(function () {
      var q = input.value.trim();
      if (!q) { return; }
      var isAsked = function () { return input.value.trim() === q; };   // written on or taken over meanwhile: the answer is about something else
      App.get("/api/mail/contacts?q=" + encodeURIComponent(q)).then(function (result) { if (isAsked()) { offer(result || []); } }).catch(function () { if (isAsked()) { hide(); } });
    }, 180);

    input.addEventListener("input", function () {
      markDirty(win);
      if (/[;,]\s*$/.test(input.value)) { commit(); } else { narrow(); lookup(); }
    });
    input.addEventListener("keydown", function (e) {
      if (e.key === "ArrowDown" && suggestions.length) { e.preventDefault(); active = (active + 1) % suggestions.length; show(); }
      else if (e.key === "ArrowUp" && suggestions.length) { e.preventDefault(); active = (active - 1 + suggestions.length) % suggestions.length; show(); }
      else if ((e.key === "Enter" || e.key === "Tab") && !list.hidden && active >= 0) { e.preventDefault(); pick(suggestions[active]); }
      else if (e.key === "Enter" || (e.key === "Tab" && input.value.trim())) { if (input.value.trim()) { e.preventDefault(); commit(); } }
      else if (e.key === "Backspace" && !input.value && values.length) { values.pop(); render(); markDirty(win); }
      else if (e.key === "Escape" && !list.hidden) { e.preventDefault(); hide(); }
    });
    // Out of the field: what is typed is a recipient. Not when only the window lost the focus, to look the address up somewhere else.
    input.addEventListener("blur", function () { setTimeout(function () { if (doc.activeElement !== input) { commit(); } }, 120); });
    input.addEventListener("paste", function (e) {
      var pasted = (e.clipboardData || window.clipboardData).getData("text");
      if (/[;,\n]/.test(pasted)) { e.preventDefault(); split(pasted).forEach(add); }
    });
    node.addEventListener("click", function (e) { if (e.target === node) { input.focus(); } });

    (initial || []).forEach(function (v) { values.push(v); });
    render();
    return api;
  }

  /** Name and address of a recipient, read as the server reads them (ComposeService.ParseAddress): the address is what stands in the last angle brackets. */
  function parse(value) {
    var text = value.trim(), open = text.slice(-1) === ">" ? text.lastIndexOf("<") : -1;
    var name = text.slice(0, Math.max(0, open)).trim();
    var address = (open < 0 ? text : text.slice(open + 1, -1)).trim().replace(/^mailto:/i, "");
    return { name: /^"[^]*"$/.test(name) ? name.slice(1, -1).replace(/\\([^])/g, "$1") : name, address: address };
  }

  /** A name as it stands in front of an address: in quotation marks when it has signs of its own meaning there. */
  function quoted(name) { return /["\\<>()[\]:;@,]/.test(name) ? '"' + name.replace(/["\\]/g, "\\$&") + '"' : name; }

  /** The recipients of a list: "Doe, John" <john@example.com> is one of them. */
  function split(text) { return text.match(/(?:"(?:\\[^]|[^"\\])*"|[^;,\n])+/g) || []; }

  // ---------------------------------------------------------------------------------------------
  // Signature
  // ---------------------------------------------------------------------------------------------
  function identityOf(win) {
    return App.boot.identities.filter(function (i) { return i.address === win.from.value; })[0];
  }

  function signaturesFor(win) {
    var identity = identityOf(win);
    return App.boot.signatures.filter(function (s) { return s.scope !== "Mailbox" || s.mailboxId === (identity && identity.mailboxId); });
  }

  function fillSignatures(win, selectedId) {
    var list = signaturesFor(win);
    win.signature.innerHTML = "";
    win.signature.appendChild(App.el("option", { value: "", text: T("noSignature") }));
    list.forEach(function (s) { win.signature.appendChild(App.el("option", { value: s.id, text: App.text("signatureIs", s.name) })); });
    var wanted = selectedId || (list.filter(function (s) { return s.isDefault; })[0] || {}).id || "";
    win.signature.value = String(wanted);
    win.signature.hidden = list.length === 0;
  }

  /** A draft says itself which signature it has: the choice shows that one, not the usual one. */
  function showSignatureOf(win) {
    var kept = win.editor.querySelector(".mm-signature");
    win.signature.value = kept ? kept.getAttribute("data-signature-id") : "";
    if (win.signature.selectedIndex < 0) { win.signature.value = ""; }
  }

  // ---------------------------------------------------------------------------------------------
  // The dark theme
  // ---------------------------------------------------------------------------------------------

  /**
   * A signature, a quoted original or pasted text may bring colours meant for a white page. In the dark theme what is too dark is shown
   * lighter (mail-colours.js); what is sent and saved stays as written (buildModel takes App.colours.clean).
   */
  function adaptEditor(editor) {
    if (!App.colours.darkTheme()) { return; }
    App.colours.adapt(editor, App.colours.backgroundOf(editor) || App.colours.backgroundOf(doc.body) || { r: 32, g: 33, b: 36, a: 1 });
  }

  function themeEditor(editor) {
    App.colours.restore(editor);
    adaptEditor(editor);
  }

  /** Looks after an editor: now, whenever something is put into it, and when the theme changes. */
  function themeLater(editor) {
    var pending = false;
    if (window.MutationObserver) {
      new MutationObserver(function () {
        if (pending) { return; }
        pending = true;
        requestAnimationFrame(function () { pending = false; adaptEditor(editor); });
      }).observe(editor, { childList: true, subtree: true });
    }
    requestAnimationFrame(function () { themeEditor(editor); });
  }

  App.colours.onThemeChange(function () { doc.querySelectorAll(".compose__editor").forEach(themeEditor); });

  function applySignature(win, initial) {
    var existing = win.editor.querySelector(".mm-signature");
    if (existing && existing.getAttribute("data-signature-id") === win.signature.value) { return; }   // the same for this sender: it stays, with what was written into it
    if (existing && isUntouched(existing)) { existing.remove(); } else if (existing) { existing.removeAttribute("class"); }   // written into: it belongs to the message now
    var chosen = App.boot.signatures.filter(function (s) { return String(s.id) === win.signature.value; })[0];
    if (!chosen) { return; }
    var block = doc.createElement("div");
    block.className = "mm-signature";
    block.setAttribute("data-signature-id", chosen.id);
    block.innerHTML = "-- <br>" + chosen.html;
    var anchor = win.editor.querySelector(".mm-quote-header, .mm-forward-header");
    if (anchor) { win.editor.insertBefore(block, anchor); } else { win.editor.appendChild(block); }
    if (!initial) { markDirty(win); }
  }

  /** Whether a signature is still as it was put in. A click into an empty message lands in it, and what is written there is as good as any other text. */
  function isUntouched(block) {
    var signature = App.boot.signatures.filter(function (s) { return String(s.id) === block.getAttribute("data-signature-id"); })[0];
    if (!signature) { return false; }
    var plain = function (text) { return text.replace(/\s+/g, " ").trim(); };
    var original = new DOMParser().parseFromString("-- <br>" + signature.html, "text/html").body;   // a document of its own: nothing in it loads or runs
    return plain(block.textContent) === plain(original.textContent);
  }

  // ---------------------------------------------------------------------------------------------
  // Attachments
  // ---------------------------------------------------------------------------------------------
  function addFiles(win, files) {
    if (win.sending) { return; }
    files.forEach(function (file) {
      if (file.size > App.boot.settings.maxUploadMb * 1024 * 1024) { App.toast(T("fileTooLarge").replace("{0}", file.name).replace("{1}", App.boot.settings.maxUploadMb), { error: true }); return; }
      var entry = { id: null, name: file.name, size: file.size, done: false, progress: 0, file: file, pending: false };
      win.attachments.push(entry);
      if (App.outbox.isOffline() || App.other) { keepForLater(entry); renderAttachments(win); markDirty(win); return; }
      win.uploading++;
      renderAttachments(win);
      entry.finished = uploadEntry(win, entry).then(function () { markDirty(win); }, function (error) { notUploaded(win, entry, error); })
        .then(function () { win.uploading--; renderAttachments(win); });
    });
  }

  /**
   * Only when the server says no to this file it is taken off the message, and that is said. No connection, a session that has ended, another company that is
   * open by now, a server that starts again or has too much to do: the file is kept and goes up with the message.
   */
  function notUploaded(win, entry, error) {
    var refused = error.status >= 400 && error.status < 500 && error.status !== 408 && error.status !== 429 && !error.wrongCompany;
    if (!refused) { keepForLater(entry); }
    else { win.attachments = win.attachments.filter(function (a) { return a !== entry; }); App.toast(entry.name + ": " + error.message, { error: true }); }
    markDirty(win);
  }

  /** A file that is not on the server yet but stays with the message. */
  function keepForLater(entry) { entry.pending = true; entry.done = true; }

  function pendingEntries(win) { return win.attachments.filter(function (a) { return a.pending && a.file; }); }

  /** Rejects with an error that has a status when the server refused, and without one when the connection is gone. */
  function uploadEntry(win, entry) {
    return new Promise(function (resolve, reject) {
      var form = new FormData();
      form.append("file", entry.file, entry.name);
      var xhr = entry.request = new XMLHttpRequest();
      var headers = App.headers();
      xhr.open("POST", "/api/mail/attachments");
      Object.keys(headers).forEach(function (name) { xhr.setRequestHeader(name, headers[name]); });
      xhr.upload.onprogress = function (e) { if (e.lengthComputable) { entry.progress = e.loaded / e.total; renderAttachments(win); } };
      xhr.onload = function () {
        if (xhr.status === 200) {
          var data = JSON.parse(xhr.responseText);
          // The file itself stays with the entry: the server throws an upload away after a day, a message in the outbox may wait longer.
          entry.id = data.id; entry.uploadedDate = Date.now(); entry.done = true; entry.pending = false; entry.size = data.size;
          resolve();
        } else {
          var message = T("uploadFailed"), answer = null;
          try { answer = JSON.parse(xhr.responseText); message = answer.error || message; } catch (e) { /* default */ }
          if (xhr.status === 409 && answer && answer.company) { App.company.changed(answer); reject(App.wrongCompany(message)); return; }
          var error = new Error(message);
          if (xhr.status === 401 || (answer && answer.outdated)) { App.signIn(); reject(error); return; }   // no status: the file is not refused, it waits
          error.status = xhr.status;
          reject(error);
        }
      };
      xhr.onerror = xhr.onabort = function () { reject(new Error(T("uploadFailed"))); };
      xhr.send(form);
    });
  }

  /** Uploads what was kept for later, and again what the server has thrown away by now, one file after the other; on a failure the files that are left stay kept. */
  function uploadPending(win) {
    return win.attachments.filter(function (a) { return a.file && (a.pending || !App.outbox.isStillThere(a.id, a.uploadedDate)); }).reduce(function (chain, entry) {
      return chain.then(function () {
        entry.pending = false; entry.done = false; entry.progress = 0;
        renderAttachments(win);
        return uploadEntry(win, entry).then(function () { renderAttachments(win); }, function (error) { notUploaded(win, entry, error); renderAttachments(win); throw error; });
      });
    }, Promise.resolve());
  }

  function renderAttachments(win) {
    win.attachmentsBox.innerHTML = "";
    win.attachments.forEach(function (entry) {
      var waitsFor = App.other ? App.text("sentWhenIn", App.companyName) : T("attachmentWaiting");
      var chip = App.el("span", { class: "attachment" + (entry.done ? "" : " is-uploading") + (entry.pending ? " is-pending" : ""), title: entry.pending ? waitsFor : null }, [
        App.icon("paperclip"),
        App.el("span", { class: "attachment__name", text: entry.name }),
        App.el("span", { class: "attachment__size", text: entry.done ? App.formatSize(entry.size) : Math.round((entry.progress || 0) * 100) + " %" })
      ]);
      var remove = App.iconButton("x", T("remove"), function () {
        win.attachments.splice(win.attachments.indexOf(entry), 1);
        if (entry.id) { App.api("DELETE", "/api/mail/attachments/" + entry.id).catch(function () { /* cleaned up later */ }); }
        renderAttachments(win); markDirty(win);
      }, "attachment__remove");
      chip.appendChild(remove);
      win.attachmentsBox.appendChild(chip);
    });
    win.send.disabled = win.uploading > 0 || win.sending;
  }

  function pasteImages(win, e) {
    var items = (e.clipboardData && e.clipboardData.items) || [];
    var images = Array.from(items).filter(function (i) { return i.kind === "file" && i.type.indexOf("image/") === 0; });
    if (!images.length) { return; }
    e.preventDefault();
    images.forEach(function (item) {
      var reader = new FileReader();
      reader.onload = function () { doc.execCommand("insertImage", false, reader.result); markDirty(win); };
      reader.readAsDataURL(item.getAsFile());
    });
  }

  // ---------------------------------------------------------------------------------------------
  // Model, drafts, sending
  // ---------------------------------------------------------------------------------------------
  function markDirty(win) { win.dirty = true; win.changes++; say(win, win.warning || "", !!win.warning); }

  /** The line at the foot of a window; why something did not go stands on a line of its own above the buttons, on every screen. */
  function say(win, text, isError) {
    win.status.textContent = text;
    win.status.classList.toggle("is-error", !!isError);
  }

  /** The three fields one after the other. typing: only looked at (chips: peek), for what happens by itself while somebody writes. */
  function recipients(win, typing) {
    return [win.to, win.cc, win.bcc].map(function (field) { return typing ? field.peek() : field.values(); });
  }

  function hasContent(win, typing) {
    if (recipients(win, typing).some(function (list) { return list.length; })) { return true; }
    if (win.subject.value.trim() || win.attachments.length) { return true; }
    // The body counts when there is more than the signature as it is and the quoted original.
    var clone = win.editor.cloneNode(true);
    clone.querySelectorAll(".mm-signature, .mm-quote, .mm-quote-header, .mm-forward-header").forEach(function (n) { if (!n.matches(".mm-signature") || isUntouched(n)) { n.remove(); } });
    return clone.innerText.trim().length > 0 || !!clone.querySelector("img");
  }

  function buildModel(win, typing) {
    var people = recipients(win, typing);
    return {
      key: win.key,
      draftId: win.draftId,
      from: win.from.value,
      to: people[0], cc: people[1], bcc: people[2],
      subject: win.subject.value,
      html: App.colours.clean(win.editor),   // as written: without what the dark theme lightened
      inReplyTo: win.model.inReplyTo || null,
      references: win.model.references || null,
      replyToMessageId: win.model.replyToMessageId || null,
      forwardOfMessageId: win.model.forwardOfMessageId || null,
      includeOriginalAttachments: !!win.model.includeOriginalAttachments,
      attachmentIds: win.attachments.filter(function (a) { return a.id; }).map(function (a) { return a.id; })
    };
  }

  /**
   * The name of a message, the same at every try to save or to send it: the server knows it again when only its answer got lost, and the message is not sent
   * twice. Written on after a try, it is another message and gets another name.
   */
  function newKey() {
    return Array.from(window.crypto.getRandomValues(new Uint8Array(16)), function (byte) { return (byte + 256).toString(16).slice(1); }).join("");
  }
  function written(win) {
    return JSON.stringify([win.from.value, recipients(win), win.subject.value, App.colours.clean(win.editor), win.attachments.map(function (a) { return [a.name, a.size]; })]);
  }
  function nameTry(win) {
    var text = written(win);
    if (win.tried && win.tried !== text) { win.key = newKey(); }
    win.tried = text;
  }

  /** What the server does not have, or not for certain: a word, a file that waits or is on its way, a draft without an answer. */
  function isUnsaved(win) { return win.dirty || !!win.saving || win.uploading > 0 || pendingEntries(win).length > 0; }

  function autosave(win) {
    if (!isUnsaved(win) || win.sending || win.uploading || win.saving || win.leaving) { return Promise.resolve(); }
    if (!hasContent(win, true)) { return dropCopy(win); }
    if (App.other) { return keepCopy(win); }
    if (App.outbox.isOffline()) { say(win, T("offlineDraftStatus")); return keepCopy(win); }
    win.dirty = false;
    say(win, T("saving"));
    win.saving = uploadPending(win).then(function () { return App.post("/api/mail/drafts", buildModel(win, true)); }).then(function (result) {
      win.draftId = result.draftId;
      say(win, T("draftSaved"));
      if (!win.dirty) { dropCopy(win); }
      if (App.handlers.reloadList && App.state.query === "" && App.folder(App.state.folderId) && App.folder(App.state.folderId).folder.kind === "Drafts") { App.handlers.reloadList(); }
    }).catch(function (e) {
      win.dirty = true;
      if (App.outbox.isNetworkError(e)) { say(win, T("offlineDraftStatus")); } else { say(win, e.message, true); }
      return keepCopy(win);
    }).then(function () { win.saving = null; });
    return win.saving;
  }

  // ---------------------------------------------------------------------------------------------
  // On this device
  // ---------------------------------------------------------------------------------------------
  /** A message as the outbox keeps it. The ids of the files that are here come from the outbox, when it has uploaded them. */
  function parcel(win, typing) {
    var uploaded = win.attachments.filter(function (a) { return a.id && !a.file; }).map(function (a) { return { id: a.id, fileName: a.name, size: a.size }; });
    return {
      model: Object.assign(buildModel(win, typing), { attachmentIds: uploaded.map(function (a) { return a.id; }) }),
      files: win.attachments.filter(function (a) { return a.file; }).map(function (a) { return { name: a.name, type: a.file.type, blob: a.file, uploadedId: a.id, uploadedDate: a.uploadedDate }; }),
      uploaded: uploaded
    };
  }

  /**
   * A copy on this device of what the server does not have yet: a browser can close without asking, above all on a phone. It belongs to the window as long as
   * that is open; after that it is a draft in the outbox like any other. Written only when there is something new.
   */
  function keepCopy(win) {
    if (win.copied === win.changes) { return win.copying; }
    var changes = win.copied = win.changes, item = parcel(win, true);
    win.copying = win.copying.then(function () { return App.outbox.add("draft", item.model, item.files, item.uploaded, win.copy, win.name); }).then(function (id) { win.copy = id; }, function () {
      if (win.copied === changes) { win.copied = 0; }
      if (App.outbox.isOffline()) { say(win, T("queueFailed"), true); }
    });
    return win.copying;
  }

  /** The server has it, or nobody wants it any more. */
  function dropCopy(win) {
    win.copying = win.copying.then(function () {
      var id = win.copy;
      win.copy = null;
      win.copied = 0;
      return id ? App.outbox.remove(id) : null;
    }).catch(function () { /* it is saved as a draft at the next start: too much, not too little */ });
    return win.copying;
  }

  /** The page is out of sight, or the connection is gone: from here on the browser may end at any moment. */
  function keepCopies() {
    windows.forEach(function (win) { if (isUnsaved(win) && !win.sending && !win.leaving && hasContent(win, true)) { keepCopy(win); } });
  }
  doc.addEventListener("visibilitychange", function () { if (doc.visibilityState === "hidden") { keepCopies(); } });
  window.addEventListener("offline", keepCopies);

  /** While a message goes out nothing can be written into it (it would be lost) and it cannot be thrown away. When it did not go, the focus is where it was. */
  function hold(win, on) {
    if (on) { win.focus = doc.activeElement; }
    win.sending = on;
    win.body.inert = on;
    win.controls.forEach(function (control) { control.disabled = on; });
    if (on) { return; }
    renderAttachments(win);
    if (win.root.contains(win.focus) && doc.activeElement === doc.body) { win.focus.focus(); }
  }

  function sendWindow(win) {
    if (win.sending || win.uploading) { return; }
    var everybody = [].concat.apply([], recipients(win));
    if (!everybody.length) { say(win, T("addRecipient"), true); win.to.input.focus(); return; }
    var invalid = everybody.filter(function (r) { return !EMAIL.test(parse(r).address); });
    if (invalid.length) { say(win, App.text("invalidRecipient", invalid[0]), true); return; }

    var proceed = function () {
      nameTry(win);
      hold(win, true);
      say(win, T("sending"));
      win.sent = Promise.resolve(win.saving).then(function () {
        if (App.outbox.isOffline()) { throw new Error("offline"); }   // no status: the connection is gone
        if (App.other) { throw App.wrongCompany(App.other.text); }
        return uploadPending(win);
      }).then(function () {
        return App.post("/api/mail/send", buildModel(win));
      }).then(function () {
        closeWindow(win, false);
        App.toast(T("messageSent"));
        if (App.handlers.reloadList) { App.handlers.reloadList(); }
      }).catch(function (e) {
        if (App.outbox.isNetworkError(e)) { return queueWindow(win, "send"); }   // kept on the device, sent as soon as the connection is back
        hold(win, false);
        say(win, e.message === T("somethingWrong") ? T("notSent") : e.message, true);   // the server gave no reason: then at least what did not happen
        if (e.wrongCompany) { App.fail(e); }   // on a phone the window covers the bar that says so
      });
    };

    if (!win.subject.value.trim()) { App.confirm(T("sendWithoutSubject"), { ok: T("send") }).then(function (ok) { if (ok) { proceed(); } }); } else { proceed(); }
  }

  /**
   * Keeps the message on the device (the outbox) instead of on the server: it is sent, or saved as a draft, when the connection is back and its company is
   * open. Resolves with false when it cannot be kept; the window stays then.
   */
  function queueWindow(win, kind, quiet) {
    if (win.queueing) { return win.queueing; }   // closed, and the page leaves at the same moment: kept once
    var item = parcel(win);
    win.queueing = win.copying.then(function () { return App.outbox.add(kind, item.model, item.files, item.uploaded, win.copy); }).then(function () {
      win.copy = null;   // it is no copy any more, and stays when the window goes
      closeWindow(win, false);
      if (!quiet) { App.toast(App.other ? App.text(kind === "send" ? "sentWhenIn" : "savedWhenIn", App.companyName) : kind === "send" ? T("queuedToSend") : T("savedOnDevice")); }
      return true;
    }, function () {
      hold(win, false);
      say(win, T("queueFailed"), true);
      win.queueing = null;
      return false;
    });
    return win.queueing;
  }

  /**
   * Before the page leaves its company: every open message goes to the outbox of the device, with the files that are still on their way. What the server
   * has as a draft already is safe there, and an answer nobody has written in is none. Resolves with false when one of them could not be kept.
   */
  function keepAll() {
    return windows.slice().reduce(function (previous, win) {
      return previous.then(function (kept) { return kept && keepWindow(win); });
    }, Promise.resolve(true));
  }

  function keepWindow(win) {
    win.leaving = true;   // no draft goes to the server any more
    win.attachments.forEach(function (a) { if (!a.done && a.request) { a.request.abort(); } });
    return settled(win).then(function () {
      if (windows.indexOf(win) < 0 || !hasContent(win) || !isUnsaved(win)) { return dropCopy(win).then(function () { return true; }); }   // hasContent first: it takes over an address that is only typed
      return queueWindow(win, "draft", true);
    }).then(function (kept) { win.leaving = false; return kept; });
  }

  /** When everything that is on its way for a message has an answer: its files, a draft that is being saved, the message that is being sent. */
  function settled(win) {
    return Promise.all(win.attachments.map(function (a) { return a.finished; }).concat(win.saving, win.sent));
  }

  /** The company of the page is open again: files that wait go up, drafts are saved. */
  function resume() {
    windows.slice().forEach(function (win) {
      say(win, "");
      renderAttachments(win);
      autosave(win);
    });
  }

  /** The window goes; the focus returns to where it was opened from, unless the person is somewhere else by now. */
  function takeAway(win) {
    var held = !doc.activeElement || doc.activeElement === doc.body || win.root.contains(doc.activeElement);
    clearInterval(win.timer);
    win.root.remove();
    windows = windows.filter(function (w) { return w !== win; });
    dropCopy(win).then(win.letGo);
    if (held && !App.focus(win.opener)) { App.handlers.focusBack(); }
  }

  function closeWindow(win, saveFirst) {
    if (!saveFirst) { Promise.resolve(win.saving).then(function () { takeAway(win); }); return; }
    if (win.sending || win.closing) { return; }   // a message that is being sent closes its window itself, or stays with the reason why not
    if (!hasContent(win) || !isUnsaved(win)) { closeWindow(win, false); return; }
    win.closing = true;
    say(win, T("saving"));
    // A file that is on its way arrives first, and a draft that is being saved: else it would be saved without the file, or twice.
    settled(win).then(function () { return autosave(win); }).then(function () {
      if (win.sending || windows.indexOf(win) < 0) { return; }   // sent after all, or kept because the page leaves
      if (isUnsaved(win)) { return queueWindow(win, "draft"); }   // the server could not be reached: the draft stays on this device
      takeAway(win); App.toast(T("draftSaved")); if (App.handlers.reloadList) { App.handlers.reloadList(); }
    }).then(function () { win.closing = false; });
  }

  function discardWindow(win) {
    var run = function () {
      win.attachments.forEach(function (a) { if (a.id) { App.api("DELETE", "/api/mail/attachments/" + a.id).catch(function () { /* later */ }); } });
      var after = function () { takeAway(win); if (App.handlers.reloadList) { App.handlers.reloadList(); } };
      Promise.resolve(win.saving).then(function () {
        if (win.draftId) { return App.api("DELETE", "/api/mail/drafts/" + win.draftId).catch(function () { /* gone already */ }); }
      }).then(after);
    };
    if (hasContent(win)) { App.confirm(T("confirmDiscard"), { danger: true, ok: T("discard") }).then(function (ok) { if (ok) { run(); } }); } else { run(); }
  }

  window.addEventListener("beforeunload", function (e) {
    var unsaved = windows.some(function (w) { return hasContent(w) && (isUnsaved(w) || w.sending); });
    if (unsaved) { e.preventDefault(); e.returnValue = ""; }
  });
})();
