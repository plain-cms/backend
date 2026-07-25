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

**`GET /reports`** — aggregated counts for the `/insights/` dashboard. `?days=N` (default 30). Open by
default; set an admin token to require `Authorization: Bearer <token>`.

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
note). JSON `{ message, email?, page? }`; returns `204`. Public.

**`GET /feedback`** — recent messages for the owner (newest first, `?limit=N`). Open by default;
bearer-gated when an admin token is set — same as `/reports`.

**`GET /health`** — `{ "status": "ok" }`.

## Connect it to your plain site

1. Deploy one backend (see its folder's README) — you get a URL like `https://api.example.com`.
2. In your site's `site.config.json`, point a service at it and enable the plugin:

   ```json
   "services": { "backend": "https://api.example.com" },
   "plugins":  ["sales-analytics"]
   ```

3. Publish. The plugin beacons views + CTA clicks to `POST /events`, and the admin's `/insights/`
   dashboard reads `GET /reports`. (This is the [sales-analytics](https://github.com/plain-cms/plain/tree/main/plugins/sales-analytics)
   contract — its README documents every field.)

## Config (both backends)

| | .NET (`appsettings.json` / env) | Node (env) | Default |
| --- | --- | --- | --- |
| SQLite file | `Database:Path` / `Database__Path` | `DATABASE_PATH` | `plain-backend.db` |
| Admin token for `/reports` | `Admin:Token` / `Admin__Token` | `ADMIN_TOKEN` | _(empty = open)_ |
| Port | `ASPNETCORE_URLS` | `PORT` | :5610 |

CORS is wide open (`*`) on purpose — beacons are cross-origin and carry no cookies. Put the backend
behind HTTPS (a reverse proxy is fine); never send secrets in a beacon.
