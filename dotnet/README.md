# plain backend — .NET 10

Minimal API + SQLite (`Microsoft.Data.Sqlite`) + **DbUp** migrations. Implements the
[plain backend contract](../README.md): `POST /events`, `GET /reports`, `GET /health`.

## Run

```sh
dotnet run                                   # http://localhost:5000 (or ASPNETCORE_URLS)
ASPNETCORE_URLS=http://127.0.0.1:5610 dotnet run
```

On startup DbUp runs every `Scripts/*.sql` once (tracked in a `SchemaVersions` table), so the SQLite
file is created and up to date automatically. Config is `appsettings.json` or env
(`Database__Path`, `Admin__Repo`, `Admin__Token` — see [Admin auth](../README.md#admin-auth)).

## Deploy (self-contained + systemd)

```sh
dotnet publish -c Release -r linux-x64 --self-contained -o ./publish
# copy ./publish to your server, then run it behind a reverse proxy (HTTPS):
```

```ini
# /etc/systemd/system/plain-backend.service
[Service]
WorkingDirectory=/opt/plain-backend
Environment=ASPNETCORE_URLS=http://127.0.0.1:5610
Environment=Database__Path=/opt/plain-backend/plain-backend.db
Environment=Admin__Repo=owner/name   # GitHub-login auth (recommended); or Admin__Token=<secret>
ExecStart=/opt/plain-backend/plain-backend
Restart=on-failure
[Install]
WantedBy=multi-user.target
```

Migrations run on service start — no separate step. Back up the `.db` file; exclude it from any deploy
rsync (`--exclude='*.db'`).

## Add a migration

Drop a new file in `Scripts/` (e.g. `0002-CreateContacts.sql`). Higher numbers run later; each runs
exactly once. Never edit a script that has already been applied — add a new one.
