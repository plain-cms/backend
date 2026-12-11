// plain-backend (.NET 10) — a minimal backend for the plain CMS.
// Implements the sales-analytics contract: POST /events (view/click beacons) and
// GET /reports (aggregated counts). Storage is one SQLite file; schema changes are
// plain SQL scripts in Scripts/, run once each by DbUp on startup.
using DbUp;
using Microsoft.Data.Sqlite;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

// Config via appsettings.json or env (Database__Path, Admin__Repo, Admin__Token).
var dbPath = builder.Configuration["Database:Path"] ?? "plain-backend.db";
var conn = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;
var adminToken = builder.Configuration["Admin:Token"] ?? "";
// Optional comma-separated hosts (Feedback__Origins): POST /feedback must carry a matching Origin.
var feedbackOrigins = (builder.Configuration["Feedback:Origins"] ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(h => h.ToLowerInvariant()).ToArray();
var feedbackHits = new Dictionary<string, List<DateTime>>(); // ip -> accepted messages, last 24h
var adminRepo = builder.Configuration["Admin:Repo"] ?? "";   // "owner/name": GitHub mode — caller needs push access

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

// --- Admin auth for GET /reports and GET /feedback ---------------------------
// Admin:Repo set  → GitHub mode: the caller's Bearer must be a GitHub token whose user
//                   has push access to that repo, verified live against GitHub (cached ~60s).
// else Admin:Token → static shared-secret. else → open (submissions/beacons are public anyway).
var http = new HttpClient();
http.DefaultRequestHeaders.UserAgent.ParseAdd("plain-backend/2.0");   // GitHub requires a User-Agent
var authCache = new Dictionary<string, (bool ok, DateTime exp)>();

async Task<bool> Authorized(HttpContext ctx)
{
    if (!string.IsNullOrEmpty(adminRepo))
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        var token = header["Bearer ".Length..].Trim();
        if (token.Length == 0) return false;
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
        lock (authCache) { if (authCache.TryGetValue(key, out var c) && c.exp > DateTime.UtcNow) return c.ok; }
        var ok = await GithubHasPush(token);
        lock (authCache) { authCache[key] = (ok, DateTime.UtcNow.AddSeconds(60)); }
        return ok;
    }
    if (!string.IsNullOrEmpty(adminToken))
        return ctx.Request.Headers.Authorization.ToString() == $"Bearer {adminToken}";
    return true;
}

// True if the token has push access to Admin:Repo, or (App-token-safe fallback) is the
// repo owner's. Fails closed on any network/parse error.
async Task<bool> GithubHasPush(string token)
{
    var repoJson = await GithubGet($"https://api.github.com/repos/{adminRepo}", token);
    if (repoJson is not null)
    {
        using var doc = JsonDocument.Parse(repoJson);
        if (doc.RootElement.TryGetProperty("permissions", out var perms)
            && perms.TryGetProperty("push", out var push) && push.ValueKind == JsonValueKind.True)
            return true;
    }
    var userJson = await GithubGet("https://api.github.com/user", token);
    if (userJson is not null)
    {
        using var doc = JsonDocument.Parse(userJson);
        if (doc.RootElement.TryGetProperty("login", out var login)
            && string.Equals(login.GetString(), adminRepo.Split('/')[0], StringComparison.OrdinalIgnoreCase))
            return true;
    }
    return false;
}

async Task<string?> GithubGet(string url, string token)
{
    try
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new("Bearer", token);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        var res = await http.SendAsync(req);
        return res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync() : null;
    }
    catch { return null; }
}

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
app.MapGet("/reports", async (HttpContext ctx, int? days) =>
{
    if (!await Authorized(ctx)) return Results.Unauthorized();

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
    var spam = FeedbackSpamReason(f!, message, ctx, db);
    if (spam is not null)
    {
        // Answer exactly like a success so a bot can't tell it was filtered.
        app.Logger.LogWarning("Feedback dropped ({Reason}) from {Ip}", spam, ClientIp(ctx));
        return Results.NoContent();
    }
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
app.MapGet("/feedback", async (HttpContext ctx, int? limit) =>
{
    if (!await Authorized(ctx)) return Results.Unauthorized();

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

// --- Feedback spam guard -------------------------------------------------------
// The widget sends a hidden honeypot (`website`, always empty for people) and `elapsedMs`
// (time since the panel opened). Scripts that POST straight to the API send neither.

string? FeedbackSpamReason(FeedbackDto f, string message, HttpContext ctx, SqliteConnection db)
{
    if (!string.IsNullOrEmpty(f.Website)) return "honeypot";
    if (f.ElapsedMs is null || f.ElapsedMs < 3000) return "too fast or not from the widget";
    if (feedbackOrigins.Length > 0)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        var host = Uri.TryCreate(origin, UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : null;
        if (host is null || !feedbackOrigins.Any(h => host == h || host.EndsWith("." + h)))
            return $"origin {(origin.Length > 0 ? origin : "missing")}";
    }
    if (System.Text.RegularExpressions.Regex.Matches(message, @"(https?://|www\.)\S+", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count >= 2)
        return "links";

    var dup = db.CreateCommand();
    dup.CommandText = "SELECT 1 FROM Feedback WHERE Message = $m AND CreatedAt >= $since LIMIT 1";
    dup.Parameters.AddWithValue("$m", Trunc(message, 5000));
    dup.Parameters.AddWithValue("$since", DateTime.UtcNow.AddDays(-1).ToString("o"));
    if (dup.ExecuteScalar() is not null) return "duplicate";

    var ip = ClientIp(ctx);
    var now = DateTime.UtcNow;
    lock (feedbackHits)
    {
        var hits = feedbackHits.TryGetValue(ip, out var h) ? h : feedbackHits[ip] = new List<DateTime>();
        hits.RemoveAll(t => now - t > TimeSpan.FromDays(1));
        if (hits.Count(t => now - t < TimeSpan.FromMinutes(10)) >= 3 || hits.Count >= 20) return "rate limit";
        hits.Add(now);
        if (feedbackHits.Count > 10000) feedbackHits.Remove(feedbackHits.Keys.First());
    }
    return null;
}

app.Run();

static string Trunc(string? s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
static string ClientIp(HttpContext ctx) =>
    ctx.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim() is { Length: > 0 } fwd
        ? fwd : ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
static int ToInt(object v) => v is DBNull ? 0 : Convert.ToInt32(v);

record EventDto(string? Type, string? Page, string? Cta, string? Ref);
record FeedbackDto(string? Message, string? Email, string? Page, string? Website, long? ElapsedMs);
record CtaCount(string Cta, int Clicks);
class PageAgg { public int Views; public int Clicks; public List<CtaCount> Ctas { get; } = new(); }
