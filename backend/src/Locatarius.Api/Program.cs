using Microsoft.AspNetCore.DataProtection;
using System.Globalization;
using HeaderNames = Microsoft.Net.Http.Headers.HeaderNames;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.HttpOverrides;
using System.Threading.RateLimiting;
using Locatarius.Infrastructure;
using Locatarius.Infrastructure.Auth;
using Locatarius.Infrastructure.Issues;
using Locatarius.Infrastructure.Persistence;
using Locatarius.Infrastructure.Residents;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Compose persists these keys across backend recreation; host access controls
// protect the local development volume. Production needs key encryption at rest.
if (builder.Configuration["DataProtection:KeyPath"] is { Length: > 0 } keyPath)
    builder.Services.AddDataProtection().SetApplicationName("Locatarius")
        .PersistKeysToFileSystem(new DirectoryInfo(keyPath));

builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();
builder.Services.AddControllers();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddOptions<ForwardedHeadersOptions>()
    .Configure<IConfiguration>((options, configuration) =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        var value = configuration["Proxy:TrustedProxy"];
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (!IPAddress.TryParse(value, out var address))
                throw new InvalidOperationException("Proxy:TrustedProxy must be one IP address.");
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            options.KnownProxies.Add(address);
        }
    });

builder.Services.AddSingleton<SecurityAuditLogger>();
builder.Services.AddScoped<AuthenticationService>();
builder.Services.AddScoped<SessionAuthorizationService>();
builder.Services.AddScoped<ResidentAdministrationService>();
builder.Services.AddScoped<IssueService>();

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "__Host-locatarius-csrf";
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.Path = "/";
    options.HeaderName = "X-CSRF-TOKEN";
});

builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("login", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromSeconds(60),
                QueueLimit = 0
            }));

    options.OnRejected = async (context, cancellationToken) =>
    {
        var retryAfterSeconds = 60;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
        {
            retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        }

        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.HttpContext.Response.ContentType = "application/json";
        context.HttpContext.Response.Headers[HeaderNames.RetryAfter] = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

        var payload = JsonSerializer.Serialize(new
        {
            error = new
            {
                code = "RATE_LIMITED",
                message = "Too many requests. Try again later.",
                fields = new Dictionary<string, string[]>()
            }
        });

        await context.HttpContext.Response.WriteAsync(payload, cancellationToken);
    };
});

builder.Services.AddDbContext<LocatariusDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddSingleton<PasswordHasher>();
builder.Services.AddScoped<DatabaseSeeder>();
builder.Services.AddScoped<DemoDataSeeder>();

var app = builder.Build();

// Without an explicitly configured proxy, ignore all forwarded headers.
// DevOps supplies Proxy__TrustedProxy after assigning nginx's Docker address.
if (!string.IsNullOrWhiteSpace(app.Configuration["Proxy:TrustedProxy"]))
    app.UseForwardedHeaders();

// Safety net: never leak exception details through the /api contract.
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Exception)
    {
        if (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json";

            var payload = JsonSerializer.Serialize(new
            {
                error = new
                {
                    code = "INTERNAL_ERROR",
                    message = "An unexpected error occurred.",
                    fields = new Dictionary<string, string[]>()
                }
            });

            await context.Response.WriteAsync(payload);
        }
    }
});

if (app.Configuration.GetValue<bool>("RUN_MIGRATIONS"))
{
    await using (var scope = app.Services.CreateAsyncScope())
    {
        var dbContext = scope.ServiceProvider
            .GetRequiredService<LocatariusDbContext>();

        await dbContext.Database.MigrateAsync();

        var seeder = scope.ServiceProvider
            .GetRequiredService<DatabaseSeeder>();

        await seeder.SeedAsync();

        var demoDataSeeder = scope.ServiceProvider
            .GetRequiredService<DemoDataSeeder>();

        await demoDataSeeder.SeedAsync();
    }
    
    // If this instance is only running as a migrator, we can exit gracefully
    if (app.Configuration.GetValue<bool>("EXIT_AFTER_MIGRATIONS"))
    {
        return;
    }
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseRateLimiter();

app.MapHealthChecks("/health/live");
app.MapGet("/health/ready", async (LocatariusDbContext db, CancellationToken ct) =>
{
    try
    {
        await db.Users.AsNoTracking().Select(user => user.UserId).Take(1).ToListAsync(ct);
        return Results.Text("Ready");
    }
    catch (Exception)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});
app.MapControllers();

app.Run();

public partial class Program { }
