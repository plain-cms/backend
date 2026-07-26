# plain backend — Node

Vanilla `node:http` + SQLite (`better-sqlite3`), no framework. Implements the
[plain backend contract](../README.md): `POST /events`, `GET /reports`, `GET /health`.

## Run

```sh
npm install
npm start                                    # :5610
PORT=5610 DATABASE_PATH=./plain-backend.db ADMIN_REPO=owner/name npm start
```

On startup it runs every `migrations/*.sql` once (tracked in a `schema_versions` table), so the SQLite
file is created and up to date automatically. Config is env: `PORT`, `DATABASE_PATH`, `ADMIN_REPO`,
`ADMIN_TOKEN` (see [Admin auth](../README.md#admin-auth)).

## Deploy (systemd + reverse proxy)

```ini
# /etc/systemd/system/plain-backend.service
[Service]
WorkingDirectory=/opt/plain-backend
Environment=PORT=5610
Environment=DATABASE_PATH=/opt/plain-backend/plain-backend.db
Environment=ADMIN_REPO=owner/name   # GitHub-login auth (recommended); or ADMIN_TOKEN=<secret>
ExecStart=/usr/bin/node server.js
Restart=on-failure
[Install]
WantedBy=multi-user.target
```

Run it behind an HTTPS reverse proxy. Run `npm install --omit=dev` on the server (compiles
`better-sqlite3`). Back up the `.db` file; exclude it from any deploy rsync.

## Add a migration

Drop a new file in `migrations/` (e.g. `0002-create-contacts.sql`). Higher numbers run later; each
runs exactly once. Never edit an already-applied script — add a new one.
