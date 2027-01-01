# The API for apps

MatMail for the desktop and the phone works with the server through this API. It is the same mail as in the web client: the same mailboxes, rights,
drafts and signatures. Everything lies under `/api/apps/v1`, speaks JSON (camelCase, times in UTC) and knows no cookies.

Within version 1 fields and calls are only added; an app ignores what it does not know. `api` in `/me` is the version.

## Signing in

The app never sees a password. The person signs in in the browser as always (second factor and MatIdentity included) and allows the app there.

| Call | Body | Answer |
|---|---|---|
| `POST /device/start` | `{ "client": "matmail-desktop", "deviceName": "Laptop of Anna" }` | `{ deviceCode, userCode, verificationUrl, interval, expiresIn }` |
| `POST /device/poll` | `{ "deviceCode": "…" }` | 202 while it waits; 200 `{ token, accountName, email }` once; 403 refused; 410 expired |
| `POST /device/logout` | – | 204, the key is worth nothing any more |

The app shows `userCode`, opens `verificationUrl` and polls every `interval` seconds. `client` is `matmail-desktop`, `matmail-ios` or `matmail-android`.

Every other call carries `Authorization: Bearer mdk_…`. The key works until the person disconnects the app under *My account → Connected apps*, a password is set
anew, the second factor changes, or the account ends. It opens nothing but this API. Keep it in the key store of the system.

## Company

Somebody can belong to several companies. A request names the one it is about in the header `X-MatMail-Company: <id>`; without it, it is the home company. An app
that shows several asks once per company.

`GET /me` → `{ api, version, user, company, companies: [{ id, name, isHome, address }], canUseMail, blocked, maxUploadMb }`. It answers in every state of the account:
`blocked` is `password` (a new password has to be set) or `twoFactor` (it has to be turned on), both in the browser; else null.

## Answers that are no success

`{ message, error, code? }`: `message` is a sentence for the person, in the language of `Accept-Language`.

| Status | Meaning |
|---|---|
| 400 | refused, `message` says why (the recipient, a full mailbox, …) |
| 401 | the app is not connected any more: sign in again, and keep what waits to be sent |
| 403 | `code` = `password` / `twoFactor`: see `blocked`; without a code the right to use mail is missing |
| 404 | it is not there, or not for this person |
| 409 | `code` = `company`: the person does not belong to this company (any more). Read `/me` again |

No answer at all is a lost connection: try again later with the same body.

## Keeping a copy

An app keeps folders and messages on the device. Every folder has a **cursor**, an opaque text.

| Call | Answer |
|---|---|
| `GET /sync/state` | `{ folders: [{ id, mailboxId, cursor, total, unread }] }` for every mailbox of the person in this company |
| `GET /sync/folders/{id}/changes?since=&from=&size=` | `{ reset, messages, cursor, more, total }` |
| `GET /sync/folders/{id}/messages?before=&from=&size=` | `{ messages, next }`, the newest first |
| `GET /sync/folders/{id}/ids?from=` | `{ ids }`, every message that is in the folder |

`size` is 200 unless it is given, 500 at most. `from` is a time (ISO 8601): only messages that arrived then or later, for an app that keeps the last weeks; use the
same one in all three calls.

**The first time.** Ask `changes` without `since` and keep the cursor. Then load `messages`, following `next` as `before` until it is null. Then ask `changes` with
the cursor: that is what happened meanwhile.

**Afterwards.** Ask `state`. A folder whose `cursor` and `total` are the known ones needs nothing (without `from`; with it, compare the cursor and ask). For the others ask
`changes` with the known cursor and store the messages under their `id`, until `more` is false. Keep the cursor of every piece.

**What is gone.** Messages that were deleted or moved away are not listed. When the own number of messages in the folder is not `total`, ask `ids` and drop what is
not among them. A message that moved keeps its `id` and shows up as a change of the other folder: work through all folders before throwing a text away.

**Reset.** `reset: true` says that the cursor is worth nothing (the server was restored from a backup): forget the folder and load it anew.

**Names of attachments.** `attachmentNames` came later than the rest. `state` says `hasAttachmentNames: true` once the server has read them out of its older messages as
well. An app that stored messages without them forgets its cursors once then and loads the folders anew; the texts it has stay.

A message: `id, mailboxId, folderId, messageId, threadKey, subject, fromName, fromAddress, toSummary, preview, receivedDate, sentDate, sizeBytes, isRead, isStarred,
isAnswered, isForwarded, isDraft, isDeleted, hasAttachments, keywords, attachmentNames`. Messages with the same `threadKey` in a mailbox are a conversation. `isDeleted` was set by a mail
program that has not removed the message yet; the web client does not count it as unread.

`GET /mail/events` is a stream (`text/event-stream`) that says when something happened, so an open app does not have to ask all the time. The server ends it after ten
minutes; connect again. It says that something changed, `state` says what.

## Mail

The calls of the web client, under `/mail`:

| Call | What |
|---|---|
| `GET /mail/bootstrap` | mailboxes with their folders and rights, addresses to send from, signatures, settings |
| `GET /mail/messages?mailboxId=&folderId=&q=&page=&pageSize=&conversations=` | a list or a search on the server, with the search language of the web client |
| `GET /mail/messages/{id}` | recipients, attachments and the addresses of its parts |
| `GET /mail/messages/{id}/body?embed=true&images=false` | the text as a safe HTML document that stands on its own: scripts are gone, the pictures of the message are in it, and its `Content-Security-Policy` loads nothing from outside. `images=true` allows pictures from the internet, only when the person asks for them |
| `GET /mail/messages/{id}/raw` | the message as `.eml` |
| `GET /mail/messages/{id}/attachment/{index}` | an attachment |
| `GET /mail/messages/{id}/thread` | the conversation |
| `POST /mail/messages/flags` | `{ ids, isRead?, isStarred? }` |
| `POST /mail/messages/move` | `{ ids, folderId }`, within a mailbox or into another one |
| `POST /mail/messages/delete` | `{ ids, permanent }`; without `permanent` into the trash |
| `POST /mail/messages/spam` | `{ ids, notSpam }` |
| `POST /mail/folders`, `PATCH`/`DELETE /mail/folders/{id}`, `POST …/move`, `…/markread`, `…/empty` | folders |
| `GET /mail/compose/reply?messageId=&mode=reply\|replyAll\|forward`, `GET /mail/compose/draft/{id}` | a message to write, prepared |
| `POST /mail/attachments` | a file as a form; its `id` goes into `attachmentIds` |
| `POST /mail/drafts`, `DELETE /mail/drafts/{id}` | drafts |
| `POST /mail/send` | sends |
| `GET /mail/contacts?q=` | addresses to suggest |
| `POST /mail/sync` | fetch the external accounts now |

At most 1000 ids per call. Ids of messages the person may not change are left out silently.

**Nothing goes out twice.** The app gives every message it writes a `key` (32 hexadecimal digits) and sends the same one with every try, for drafts as well. When only
the answer got lost, the next try finds the message in *Sent* and sends nothing. A message that is written on after a try gets a new key.

Show the document of `body` in a view without scripts and open its links in the browser of the system.

## Not there yet

Notifications for phones (Apple, Google), rules and settings of the account: they are in the browser.
