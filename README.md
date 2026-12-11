# plain backend

Minimal, self-contained **reference backends for the [plain](https://github.com/plain-cms/plain) CMS**.
plain is a static, database-free CMS — but a few opt-in plugins (analytics, contact, feedback) need
somewhere to send data. This repo gives you a tiny backend that implements exactly what those plugins
expect, storing everything in one **SQLite** file. Deploy one, point your site at it, done.

Two interchangeable implementations — pick whichever stack you like; they expose the **same API**:

| | Stack | Storage | Migrations |
| --- | ----- | ------- | ---------- |
| [`dotnet/`](dotnet/) | .NET 10 minimal API | SQLite (`Microsoft.Data.Sqlite`) | **DbUp** (SQL scripts) |
| [`node/`](node/) | Node (vanilla `http`) | SQLite (`better-sqlite3`) | SQL files, run once each |

## The contract

Every backend here implements the same routes. plugins call them via your site's configured
`services` endpoint.

### Implemented

**`POST /events`** — one analytics beacon (the `sales-analytics` plugin). Public; accepts
`application/json` **or** `text/plain` (so `navigator.sendBeacon` works). Server-stamps the time.
Returns `204`.

```jsonc
{ "type": "view",  "page": "/plain/", "ref": "https://news.ycombinator.com/" }
{ "type": "click", "page": "/plain/", "cta": "hero" }
```

**`GET /reports`** — aggregated counts for the admin's **Insights** tab. `?days=N` (default 30).
Owner-gated — see [Admin auth](#admin-auth) below.

```json
{ "range": "30d",
  "pages": [ { "page": "/plain/", "views": 1280, "clicks": 143,
               "ctas": [ { "cta": "hero", "clicks": 96 }, { "cta": "footer", "clicks": 47 } ] } ] }
```

**`POST /contact`** — a contact-form submission (the `contact-form` plugin). Accepts `name` / `email` /
`message` as form data — `application/x-www-form-urlencoded` (no-JS form post) or `multipart/form-data`
(the plugin's inline `fetch`). Returns a small thank-you page, or `{ "ok": true }` when the request
sends `Accept: application/json`. Point the plugin's `endpoint` option straight at it:
`"pluginOptions": { "contact-form": { "endpoint": "https://api.example.com/contact" } }`.

**`POST /feedback`** — one message from the **feedback widget** (a popup where visitors send a short
note). JSON `{ message, email?, page?, website, elapsedMs }`; returns `204`. Public, with a spam guard:
a message is silently dropped (still `204`, so bots can't tell) when the hidden honeypot `website` is
filled, `elapsedMs` (time since the widget opened) is missing or under 3 s, it holds 2+ links, it repeats
a message from the last 24 h, or the sender's IP already sent 3 in 10 minutes / 20 in a day. Set
`FEEDBACK_ORIGINS` (Node) / `Feedback__Origins` (.NET) to a comma-separated list of your site's hosts
(e.g. `example.com`) to also require a matching `Origin`. Dropped messages are logged with the reason.
Needs the `feedback` plugin ≥ 1.3.0, which sends `website` and `elapsedMs`.

**`GET /feedback`** — recent messages for the owner (newest first, `?limit=N`). Owner-gated the same
way as `/reports` — see [Admin auth](#admin-auth).

**`GET /health`** — `{ "status": "ok" }`.

## Connect it to your plain site

1. Deploy one backend (see its folder's README) — you get a URL like `https://api.example.com`.
2. In your site's `site.config.json`, point a service at it and enable the plugin:

   ```json
   "services": { "backend": "https://api.example.com" },
   "plugins":  ["sales-analytics"]
   ```

3. Publish. The plugin beacons views + CTA clicks to `POST /events`, and the admin's **Insights** tab
   reads `GET /reports`. (This is the [sales-analytics](https://github.com/plain-cms/plain/tree/main/plugins/sales-analytics)
   contract — its README documents every field.)

## Config (both backends)

| | .NET (`appsettings.json` / env) | Node (env) | Default |
| --- | --- | --- | --- |
| SQLite file | `Database:Path` / `Database__Path` | `DATABASE_PATH` | `plain-backend.db` |
| GitHub-auth repo | `Admin:Repo` / `Admin__Repo` | `ADMIN_REPO` | _(empty)_ |
| Admin token (fallback) | `Admin:Token` / `Admin__Token` | `ADMIN_TOKEN` | _(empty)_ |
| Port | `ASPNETCORE_URLS` | `PORT` | :5610 |

### Admin auth

`GET /reports` and `GET /feedback` expose the owner's data, so they're gated one of three ways
(checked in this order):

1. **GitHub login (recommended).** Set `Admin:Repo` to your site's repo (`owner/name`). The endpoints
   then require `Authorization: Bearer <a GitHub token>` and authorize the caller only if that token has
   **push access** to the repo — verified live against the GitHub API (cached ~60s). No shared secret:
   plain's admin sends the GitHub token you're already signed in with, so the **Feedback** and
   **Insights** tabs authenticate with no extra prompt. Anyone with push access to the repo can read;
   revoke their repo access and they lose this too.
2. **Static token.** Leave `Admin:Repo` empty and set `Admin:Token` to a secret; the endpoints require
   `Authorization: Bearer <that secret>`. A separate credential you paste into the admin once.
3. **Open.** Both empty → the endpoints are public. Fine for local dev; **don't** ship it — your
   feedback and analytics would be world-readable.

**Security note (GitHub mode):** the admin sends your GitHub token to *your own* backend, which uses it
only for the one `GET /repos/{repo}` check and never stores it — so run it behind HTTPS. That's a
broader trust than a scoped `Admin:Token` (the token can act as you on GitHub), which is fine for a
backend you operate yourself but not one run by a third party. GitHub mode makes an outbound call to
`api.github.com` (needs egress + a `User-Agent`, both handled).

CORS is wide open (`*`) on purpose — beacons are cross-origin and carry no cookies. Put the backend
behind HTTPS (a reverse proxy is fine); never send secrets in a beacon.
