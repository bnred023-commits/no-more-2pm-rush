using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using NoMore2PmRush.Data;
using NoMore2PmRush.Middleware;
using NoMore2PmRush.Models;
using NoMore2PmRush.Services;

var builder = WebApplication.CreateBuilder(args);

// 1. Core services & database (SQLite auto-seed for 1-command local demo)
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
                       ?? "Data Source=clubhouse_booking.db";

builder.Services.AddDbContext<BookingDbContext>(opt => opt.UseSqlite(connectionString));
builder.Services.AddSingleton<ClockService>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<MicrosoftSsoService>();
builder.Services.AddScoped<BookingService>();

// 2. Cookie Auth (used by both LocalDemo login & Microsoft Entra ID SSO callback)
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(opt =>
    {
        opt.Cookie.Name = "FactoryBooking.Auth";
        opt.Cookie.HttpOnly = true;
        opt.Cookie.SameSite = SameSiteMode.Lax;
        opt.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        opt.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization(opt =>
{
    opt.AddPolicy("AdminOnly", p => p.RequireRole(nameof(UserRole.Admin)));
});

var app = builder.Build();

// Initialize and seed demo SQLite DB on startup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<BookingDbContext>();
    var clock = scope.ServiceProvider.GetRequiredService<ClockService>();
    BookingDbContext.InitializeAndSeed(db, clock.Now);
}

// Enforce on-site factory Wi-Fi / LAN access before serving UI or API
app.UseMiddleware<FactorySubnetMiddleware>();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

// ---------------------------------------------------------------------------
// Meta & Demo Clock
// ---------------------------------------------------------------------------
app.MapGet("/api/meta", (ClockService clock, MicrosoftSsoService sso, IConfiguration cfg) => Results.Ok(new
{
    appName = "No More 2 PM Rush — Factory Clubhouse Booking",
    authMode = sso.AuthMode,
    microsoftSsoEnabled = sso.IsMicrosoftSsoConfigured,
    serverNow = clock.Now.ToString("yyyy-MM-dd HH:mm:ss"),
    today = clock.Now.ToString("yyyy-MM-dd"),
    clockOverride = clock.OverrideTimeLabel,
    allowClockOverride = clock.AllowOverride,
    allowOffsiteSimulation = cfg.GetValue("Demo:AllowOffsiteSimulation", true)
}));

app.MapPost("/api/demo/clock", (ClockOverrideRequest req, ClockService clock) =>
{
    if (!clock.AllowOverride) return Results.Forbid();
    if (!clock.TrySetOverride(req.SimulatedTime))
        return Results.BadRequest(new { error = "Use HH:mm format (e.g. 06:35) or empty to reset." });

    return Results.Ok(new
    {
        serverNow = clock.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        clockOverride = clock.OverrideTimeLabel
    });
});

// ---------------------------------------------------------------------------
// Authentication (Local Demo + Microsoft Entra ID SSO / OpenID Connect)
// ---------------------------------------------------------------------------
app.MapGet("/api/auth/me", async (ClaimsPrincipal principal, BookingDbContext db) =>
{
    if (principal.Identity?.IsAuthenticated != true)
        return Results.Ok(new { authenticated = false });

    var userId = int.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
    if (user is null) return Results.Ok(new { authenticated = false });

    return Results.Ok(new
    {
        authenticated = true,
        user = new { user.Id, user.EmployeeCode, user.DisplayName, user.Email, role = user.Role.ToString() }
    });
});

app.MapPost("/api/auth/demo-login", async (DemoLoginRequest req, BookingDbContext db, HttpContext http) =>
{
    var code = req.EmployeeCode.Trim().ToUpperInvariant();
    var user = await db.Users.FirstOrDefaultAsync(u => u.EmployeeCode == code);
    if (user is null)
        return Results.Unauthorized();

    var hasher = new PasswordHasher<AppUser>();
    var verify = hasher.VerifyHashedPassword(user, user.PasswordHash, req.Password);
    if (verify == PasswordVerificationResult.Failed)
        return Results.Unauthorized();

    await SignInUserAsync(http, user);
    return Results.Ok(new { user = new { user.Id, user.EmployeeCode, user.DisplayName, user.Email, role = user.Role.ToString() } });
});

app.MapPost("/api/auth/logout", async (HttpContext http) =>
{
    await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok(new { message = "Signed out." });
});

app.MapGet("/api/auth/microsoft/login", (HttpContext http, MicrosoftSsoService sso) =>
{
    if (!sso.IsMicrosoftSsoConfigured)
    {
        return Results.BadRequest(new
        {
            error = "Microsoft SSO is disabled in LocalDemo mode. Configure Auth:Mode=MicrosoftSso with TenantId/ClientId/ClientSecret in appsettings.json to enable."
        });
    }

    var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    var cookieOpts = new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromMinutes(10) };

    http.Response.Cookies.Append("oidc_state", state, cookieOpts);
    http.Response.Cookies.Append("oidc_nonce", nonce, cookieOpts);

    var redirectUri = $"{http.Request.Scheme}://{http.Request.Host}/api/auth/microsoft/callback";
    var url = sso.BuildAuthorizeUrl(redirectUri, state, nonce);
    return Results.Redirect(url);
});

app.MapGet("/api/auth/microsoft/callback", async (HttpContext http, MicrosoftSsoService sso, BookingDbContext db, CancellationToken ct) =>
{
    if (!sso.IsMicrosoftSsoConfigured)
        return Results.BadRequest(new { error = "Microsoft SSO is not enabled." });

    var code = http.Request.Query["code"].ToString();
    var state = http.Request.Query["state"].ToString();
    var expectedState = http.Request.Cookies["oidc_state"];
    var expectedNonce = http.Request.Cookies["oidc_nonce"];

    http.Response.Cookies.Delete("oidc_state");
    http.Response.Cookies.Delete("oidc_nonce");

    if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(expectedNonce) || state != expectedState)
        return Results.BadRequest(new { error = "Invalid OIDC state or authorization code." });

    var redirectUri = $"{http.Request.Scheme}://{http.Request.Host}/api/auth/microsoft/callback";
    var identity = await sso.ExchangeCodeAndValidateAsync(code, redirectUri, expectedNonce, ct);

    var user = await db.Users.FirstOrDefaultAsync(u => u.MicrosoftObjectId == identity.ObjectId || u.Email == identity.Email, ct);
    if (user is null)
    {
        user = new AppUser
        {
            EmployeeCode = $"SSO-{identity.ObjectId[..6].ToUpperInvariant()}",
            DisplayName = identity.DisplayName,
            Email = identity.Email,
            MicrosoftObjectId = identity.ObjectId,
            Role = identity.IsAdmin ? UserRole.Admin : UserRole.Employee
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
    }

    await SignInUserAsync(http, user);
    return Results.Redirect("/");
});

// ---------------------------------------------------------------------------
// Employee Booking Endpoints
// ---------------------------------------------------------------------------
app.MapGet("/api/availability", async (string? date, ClaimsPrincipal principal, ClockService clock, BookingService svc, CancellationToken ct) =>
{
    var targetDate = string.IsNullOrWhiteSpace(date) ? clock.Now.ToString("yyyy-MM-dd") : date;
    int? userId = principal.Identity?.IsAuthenticated == true
        ? int.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!)
        : null;

    var data = await svc.GetAvailabilityAsync(targetDate, userId, ct);
    return Results.Ok(data);
});

app.MapGet("/api/bookings/mine", async (ClaimsPrincipal principal, BookingDbContext db, BookingService svc, CancellationToken ct) =>
{
    await svc.ReleaseExpiredNoShowsAsync(ct);
    var userId = int.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var list = await db.Bookings
        .Include(b => b.Facility)
        .Include(b => b.TimeSlot)
        .Where(b => b.UserId == userId)
        .OrderByDescending(b => b.BookingDate)
        .ThenByDescending(b => b.Id)
        .AsNoTracking()
        .Select(b => new
        {
            b.Id,
            b.BookingDate,
            facilityName = b.Facility!.Name,
            slotLabel = b.TimeSlot!.Label,
            timeRange = $"{b.TimeSlot.StartTime}-{b.TimeSlot.EndTime}",
            status = b.Status.ToString(),
            b.Note
        })
        .ToListAsync(ct);

    return Results.Ok(list);
}).RequireAuthorization();

app.MapPost("/api/bookings", async (CreateBookingRequest req, ClaimsPrincipal principal, BookingDbContext db, BookingService svc, CancellationToken ct) =>
{
    var userId = int.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
    var outcome = await svc.BookSeatAsync(user, req, ct);
    return Results.Json(new { outcome.Success, outcome.Message, bookingId = outcome.Data?.Id }, statusCode: outcome.StatusCode);
}).RequireAuthorization();

app.MapPost("/api/bookings/{id:int}/cancel", async (int id, ClaimsPrincipal principal, BookingDbContext db, BookingService svc, CancellationToken ct) =>
{
    var userId = int.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var user = await db.Users.FirstAsync(u => u.Id == userId, ct);
    var outcome = await svc.CancelBookingAsync(user, id, ct);
    return Results.Json(new { outcome.Success, outcome.Message }, statusCode: outcome.StatusCode);
}).RequireAuthorization();

// ---------------------------------------------------------------------------
// Admin (Jimmy) Endpoints: Check-in, 30-Min Walk-in, Room Open/Close & Closures
// ---------------------------------------------------------------------------
app.MapGet("/api/admin/roster", async (string? date, ClockService clock, BookingDbContext db, BookingService svc, CancellationToken ct) =>
{
    var releasedCount = await svc.ReleaseExpiredNoShowsAsync(ct);
    var targetDate = string.IsNullOrWhiteSpace(date) ? clock.Now.ToString("yyyy-MM-dd") : date;

    var bookings = await db.Bookings
        .Include(b => b.Facility)
        .Include(b => b.TimeSlot)
        .Where(b => b.BookingDate == targetDate)
        .OrderBy(b => b.FacilityId)
        .ThenBy(b => b.TimeSlot!.StartTime)
        .ThenBy(b => b.Id)
        .AsNoTracking()
        .Select(b => new
        {
            b.Id,
            b.BookingDate,
            b.FacilityId,
            facilityName = b.Facility!.Name,
            b.TimeSlotId,
            slotLabel = b.TimeSlot!.Label,
            timeRange = $"{b.TimeSlot.StartTime}-{b.TimeSlot.EndTime}",
            b.EmployeeCode,
            b.EmployeeName,
            status = b.Status.ToString(),
            b.Note
        })
        .ToListAsync(ct);

    var facilities = await db.Facilities
        .Include(f => f.TimeSlots)
        .OrderBy(f => f.Id)
        .AsNoTracking()
        .Select(f => new
        {
            f.Id,
            f.Name,
            f.MaxCapacity,
            f.IsOpen,
            slots = f.TimeSlots.Select(s => new { s.Id, s.Label, s.StartTime, s.EndTime })
        })
        .ToListAsync(ct);

    var closures = await db.Closures
        .Include(c => c.Facility)
        .OrderBy(c => c.ClosedDate)
        .AsNoTracking()
        .Select(c => new { c.Id, c.FacilityId, facilityName = c.Facility!.Name, c.ClosedDate, c.Reason })
        .ToListAsync(ct);

    return Results.Ok(new { date = targetDate, releasedNoShows = releasedCount, bookings, facilities, closures });
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/bookings/{id:int}/checkin", async (int id, BookingService svc, CancellationToken ct) =>
{
    var outcome = await svc.CheckInAsync(id, ct);
    return Results.Json(new { outcome.Success, outcome.Message }, statusCode: outcome.StatusCode);
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/walkin", async (WalkInRequest req, BookingService svc, CancellationToken ct) =>
{
    var outcome = await svc.RegisterWalkInAsync(req, ct);
    return Results.Json(new { outcome.Success, outcome.Message, bookingId = outcome.Data?.Id }, statusCode: outcome.StatusCode);
}).RequireAuthorization("AdminOnly");

app.MapPut("/api/admin/facilities/{id:int}", async (int id, UpdateFacilityRequest req, BookingDbContext db, CancellationToken ct) =>
{
    if (req.MaxCapacity is < 1 or > 200)
        return Results.BadRequest(new { error = "MaxCapacity must be between 1 and 200." });

    var facility = await db.Facilities.FirstOrDefaultAsync(f => f.Id == id, ct);
    if (facility is null) return Results.NotFound(new { error = "Facility not found." });

    facility.IsOpen = req.IsOpen;
    facility.MaxCapacity = req.MaxCapacity;
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { message = $"Updated {facility.Name}: Open={facility.IsOpen}, MaxCapacity={facility.MaxCapacity}" });
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/closures", async (AddClosureRequest req, BookingDbContext db, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.ClosedDate) || string.IsNullOrWhiteSpace(req.Reason))
        return Results.BadRequest(new { error = "ClosedDate and Reason are required." });

    var exists = await db.Closures.AnyAsync(c => c.FacilityId == req.FacilityId && c.ClosedDate == req.ClosedDate, ct);
    if (exists) return Results.Conflict(new { error = "Closure already scheduled for this date." });

    var closure = new FacilityClosure
    {
        FacilityId = req.FacilityId,
        ClosedDate = req.ClosedDate.Trim(),
        Reason = req.Reason.Trim()
    };
    db.Closures.Add(closure);
    await db.SaveChangesAsync(ct);
    return Results.Created($"/api/admin/closures/{closure.Id}", closure);
}).RequireAuthorization("AdminOnly");

app.MapDelete("/api/admin/closures/{id:int}", async (int id, BookingDbContext db, CancellationToken ct) =>
{
    var closure = await db.Closures.FirstOrDefaultAsync(c => c.Id == id, ct);
    if (closure is null) return Results.NotFound();
    db.Closures.Remove(closure);
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { message = "Closure removed." });
}).RequireAuthorization("AdminOnly");

app.Run();

static async Task SignInUserAsync(HttpContext http, AppUser user)
{
    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new(ClaimTypes.Name, user.DisplayName),
        new(ClaimTypes.Email, user.Email),
        new(ClaimTypes.Role, user.Role.ToString()),
        new("employee_code", user.EmployeeCode)
    };

    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await http.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity),
        new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(12) });
}
