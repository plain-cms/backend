// plain-backend (.NET 10) — a minimal backend for the plain CMS.
// Implements the sales-analytics contract: POST /events (view/click beacons) and
// GET /reports (aggregated counts). Storage is one SQLite file; schema changes are
// plain SQL scripts in Scripts/, run once each by DbUp on startup.
using DbUp;
using Microsoft.Data.Sqlite;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

// Config via appsettings.json or env (Database__Path, Admin__Token).
var dbPath = builder.Configuration["Database:Path"] ?? "plain-backend.db";
var conn = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;
var adminToken = builder.Configuration["Admin:Token"] ?? "";

// Beacons are cross-origin and carry no cookies/credentials — allow any origin.
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

var app = builder.Build();
app.UseCors();

// Migrations: run each Scripts/*.sql once, tracked in a SchemaVersions table.
var upgrade = DeployChanges.To.SqliteDatabase(conn)
    .WithScriptsFromFileSystem(Path.Combine(AppContext.BaseDirectory, "Scripts"))
    .LogToConsole()
    .Build()
    .PerformUpgrade();
if (!upgrade.Successful)
{
    Console.Error.WriteLine(upgrade.Error);
    Environment.Exit(1);
}

var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
const string thanksHtml = "<!doctype html><meta charset=\"utf-8\"><title>Thanks</title><p>Thanks — your message was received.</p>";

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// POST /events — one view/click beacon. Public. Reads the raw body and parses JSON,
// so application/json and text/plain (navigator.sendBeacon) both work.
app.MapPost("/events", async (HttpContext ctx) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    EventDto? e;
    try { e = JsonSerializer.Deserialize<EventDto>(await reader.ReadToEndAsync(), json); }
    catch { return Results.BadRequest(); }

    var type = e?.Type?.Trim();
    if (type is not ("view" or "click") || string.IsNullOrWhiteSpace(e!.Page)) return Results.BadRequest();

    using var db = new SqliteConnection(conn);
    db.Open();
    var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT INTO Events (Type, Page, Cta, Referrer, CreatedAt) VALUES ($t, $p, $c, $r, $ts)";
    cmd.Parameters.AddWithValue("$t", type);
    cmd.Parameters.AddWithValue("$p", Trunc(e.Page, 512));
    cmd.Parameters.AddWithValue("$c", type == "click" ? Trunc(e.Cta, 128) as object ?? DBNull.Value : DBNull.Value);
    cmd.Parameters.AddWithValue("$r", type == "view" ? Trunc(e.Ref, 512) as object ?? DBNull.Value : DBNull.Value);
    cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("o"));
    cmd.ExecuteNonQuery();
    return Results.NoContent();
});

// GET /reports — aggregated counts per page + per CTA over the last `days` (default 30).
// Bearer-gated when Admin:Token is set; open otherwise.
app.MapGet("/reports", (HttpContext ctx, int? days) =>
{
    if (!string.IsNullOrEmpty(adminToken) &&
        ctx.Request.Headers.Authorization.ToString() != $"Bearer {adminToken}")
        return Results.Unauthorized();

    var window = days is > 0 and <= 365 ? days.Value : 30;
    var cutoff = DateTime.UtcNow.AddDays(-window).ToString("o");

    using var db = new SqliteConnection(conn);
    db.Open();

    var pages = new Dictionary<string, PageAgg>();
    var q1 = db.CreateCommand();
    q1.CommandText = "SELECT Page, SUM(Type = 'view') AS v, SUM(Type = 'click') AS c FROM Events WHERE CreatedAt >= $cut GROUP BY Page";
    q1.Parameters.AddWithValue("$cut", cutoff);
    using (var r = q1.ExecuteReader())
        while (r.Read())
            pages[r.GetString(0)] = new PageAgg { Views = ToInt(r.GetValue(1)), Clicks = ToInt(r.GetValue(2)) };

    var q2 = db.CreateCommand();
    q2.CommandText = "SELECT Page, Cta, COUNT(*) AS c FROM Events WHERE Type = 'click' AND Cta IS NOT NULL AND CreatedAt >= $cut GROUP BY Page, Cta";
    q2.Parameters.AddWithValue("$cut", cutoff);
    using (var r = q2.ExecuteReader())
        while (r.Read())
            if (pages.TryGetValue(r.GetString(0), out var pa)) pa.Ctas.Add(new CtaCount(r.GetString(1), ToInt(r.GetValue(2))));

    var result = pages
        .OrderByDescending(p => p.Value.Views)
        .Select(p => new { page = p.Key, views = p.Value.Views, clicks = p.Value.Clicks, ctas = p.Value.Ctas.OrderByDescending(x => x.Clicks) });
    return Results.Ok(new { range = $"{window}d", pages = result });
});

// POST /contact — a contact-form submission (name/email/message as form data,
// urlencoded or multipart). Answers JSON for the inline fetch path, a small page
// for the no-JS form post.
app.MapPost("/contact", async (HttpRequest req) =>
{
    if (!req.HasFormContentType) return Results.BadRequest();
    var form = await req.ReadFormAsync();
    var email = form["email"].ToString().Trim();
    var message = form["message"].ToString().Trim();
    if (email.Length == 0 || message.Length == 0) return Results.BadRequest();

    using var db = new SqliteConnection(conn);
    db.Open();
    var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT INTO Contacts (Name, Email, Message, CreatedAt) VALUES ($n, $e, $m, $ts)";
    cmd.Parameters.AddWithValue("$n", Trunc(form["name"].ToString(), 200) as object ?? DBNull.Value);
    cmd.Parameters.AddWithValue("$e", Trunc(email, 320));
    cmd.Parameters.AddWithValue("$m", Trunc(message, 5000));
    cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("o"));
    cmd.ExecuteNonQuery();

    return req.Headers.Accept.ToString().Contains("application/json")
        ? Results.Ok(new { ok = true })
        : Results.Content(thanksHtml, "text/html");
});

// POST /feedback — one feedback message from the widget (JSON: message, email?, page?). Public.
app.MapPost("/feedback", async (HttpContext ctx) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    FeedbackDto? f;
    try { f = JsonSerializer.Deserialize<FeedbackDto>(await reader.ReadToEndAsync(), json); }
    catch { return Results.BadRequest(); }
    var message = f?.Message?.Trim();
    if (string.IsNullOrWhiteSpace(message)) return Results.BadRequest();

    using var db = new SqliteConnection(conn);
    db.Open();
    var cmd = db.CreateCommand();
    cmd.CommandText = "INSERT INTO Feedback (Message, Email, Page, CreatedAt) VALUES ($m, $e, $p, $ts)";
    cmd.Parameters.AddWithValue("$m", Trunc(message, 5000));
    cmd.Parameters.AddWithValue("$e", Trunc(f!.Email, 320) as object ?? DBNull.Value);
    cmd.Parameters.AddWithValue("$p", Trunc(f.Page, 512) as object ?? DBNull.Value);
    cmd.Parameters.AddWithValue("$ts", DateTime.UtcNow.ToString("o"));
    cmd.ExecuteNonQuery();
    return Results.NoContent();
});

// GET /feedback — recent messages for the owner. Bearer-gated when Admin:Token is set.
app.MapGet("/feedback", (HttpContext ctx, int? limit) =>
{
    if (!string.IsNullOrEmpty(adminToken) &&
        ctx.Request.Headers.Authorization.ToString() != $"Bearer {adminToken}")
        return Results.Unauthorized();

    var take = limit is > 0 and <= 500 ? limit.Value : 100;
    using var db = new SqliteConnection(conn);
    db.Open();
    var cmd = db.CreateCommand();
    cmd.CommandText = "SELECT Message, Email, Page, CreatedAt FROM Feedback ORDER BY Id DESC LIMIT $take";
    cmd.Parameters.AddWithValue("$take", take);
    var items = new List<object>();
    using var r = cmd.ExecuteReader();
    while (r.Read())
        items.Add(new { message = r.GetString(0), email = r.IsDBNull(1) ? null : r.GetString(1), page = r.IsDBNull(2) ? null : r.GetString(2), createdAt = r.GetString(3) });
    return Results.Ok(new { items });
});

app.Run();

static string Trunc(string? s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
static int ToInt(object v) => v is DBNull ? 0 : Convert.ToInt32(v);

record EventDto(string? Type, string? Page, string? Cta, string? Ref);
record FeedbackDto(string? Message, string? Email, string? Page);
record CtaCount(string Cta, int Clicks);
class PageAgg { public int Views; public int Clicks; public List<CtaCount> Ctas { get; } = new(); }
