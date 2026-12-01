using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Locatarius.Domain.Entities;
using Locatarius.Domain.Enums;
using Locatarius.Infrastructure.Auth;
using Locatarius.Infrastructure.Persistence;
using Locatarius.Infrastructure.Residents;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Locatarius.Infrastructure.Tests;

public sealed class SecurityAuditLoggerTests
{
    private static readonly DateTimeOffset FixedLocalTime =
        new(2026, 12, 1, 20, 30, 0, TimeSpan.FromHours(2));

    [Fact]
    public async Task ServicesEmitAllStructuredAuditEventsWithUuidsAndNeverLeakSecrets()
    {
        const string adminEmail = "admin.secret@locatarius.test";
        const string residentEmail = "resident.secret@locatarius.test";
        const string unknownEmail = "unknown.secret@locatarius.test";
        const string adminInitialPassword = "AdminTempPassword#2026!";
        const string adminNewPassword = "AdminPermanentPassword#2026!";
        const string residentTempPassword = "ResidentTempPassword#2026!";
        const string residentNewPassword = "ResidentPermanentPassword#2026!";
        const string wrongPassword = "WrongGuessPassword#2026!";

        var sink = new CapturingLogger<SecurityAuditLogger>();
        var clock = new FixedClock(FixedLocalTime);
        var auditLogger = new SecurityAuditLogger(sink, clock);
        var passwordHasher = new PasswordHasher();

        await using var db = new LocatariusDbContext(
            new DbContextOptionsBuilder<LocatariusDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);

        var adminId = Guid.NewGuid();
        var buildingId = Guid.NewGuid();
        var apartmentId = Guid.NewGuid();

        db.Users.Add(new User
        {
            UserId = adminId,
            FirstName = "SecretAdminFirst",
            LastName = "SecretAdminLast",
            IsActive = true,
            Role = new UserRole { UserId = adminId, Role = UserRoleType.Admin },
            Credential = new UserCredential
            {
                UserId = adminId,
                Email = adminEmail,
                PasswordHash = passwordHasher.HashPassword(adminInitialPassword),
                MustChangePassword = true
            }
        });
        db.Buildings.Add(new Building
        {
            BuildingId = buildingId,
            AdminId = adminId,
            BuildingNumber = "A",
            NumberOfFloors = 4,
            Address = new Address
            {
                AddressId = Guid.NewGuid(),
                Locality = "Chisinau",
                District = "Centru",
                Street = "Strada Test 1"
            }
        });
        db.Apartments.Add(new Apartment
        {
            ApartmentId = apartmentId,
            BuildingId = buildingId,
            ApartmentNumber = "101",
            Floor = 1
        });
        await db.SaveChangesAsync();

        var authService = new AuthenticationService(db, passwordHasher, clock, auditLogger);
        var authzService = new SessionAuthorizationService(db, authService, auditLogger);
        var residentService = new ResidentAdministrationService(db, passwordHasher, auditLogger);

        // 1. Unknown email -> AUTH_LOGIN_FAILED (ActorUserId = null, Outcome = Denied)
        await authService.LoginAsync(unknownEmail, wrongPassword, default);

        // 2. Admin restricted login -> AUTH_LOGIN_SUCCESS + password change -> AUTH_PASSWORD_CHANGED
        var adminRestrictedLogin = await authService.LoginAsync(adminEmail, adminInitialPassword, default);
        var adminRestrictedSession = (await authService.ResolveSessionAsync(adminRestrictedLogin.SessionToken, default)).Session!;
        var adminFullLogin = await authService.ChangePasswordAsync(adminRestrictedSession, adminNewPassword, default);

        // 3. Admin creates resident -> RESIDENT_CREATED
        var createResult = await residentService.CreateResidentAsync(
            adminId,
            new CreateResidentCommand("SecretResFirst", "SecretResLast", residentEmail, apartmentId, residentTempPassword),
            default);
        Assert.Equal(CreateResidentStatus.Created, createResult.Status);
        var residentId = createResult.Resident!.Id;

        // 4. Resident fails 4 times (AUTH_LOGIN_FAILED) and locks on 5th + 6th attempt (AUTH_ACCOUNT_LOCKED)
        for (var i = 0; i < 5; i++)
        {
            await authService.LoginAsync(residentEmail, wrongPassword, default);
        }
        await authService.LoginAsync(residentEmail, residentTempPassword, default);

        // Advance clock past lockout window so resident can complete onboarding
        clock.Advance(TimeSpan.FromMinutes(16));

        var residentRestrictedLogin = await authService.LoginAsync(residentEmail, residentTempPassword, default);
        // Restricted session denied full-session endpoint -> ACCESS_DENIED
        var deniedRestricted = await authzService.AuthorizeAsync(
            residentRestrictedLogin.SessionToken, SessionType.Full, requireAdmin: true, default);
        Assert.Equal(SessionAuthorizationStatus.WrongSessionType, deniedRestricted.Status);

        var residentRestrictedSession = (await authService.ResolveSessionAsync(residentRestrictedLogin.SessionToken, default)).Session!;
        var residentFullLogin = await authService.ChangePasswordAsync(residentRestrictedSession, residentNewPassword, default);

        // Full resident session denied admin endpoint -> ACCESS_DENIED
        var deniedAdmin = await authzService.AuthorizeAsync(
            residentFullLogin.SessionToken, SessionType.Full, requireAdmin: true, default);
        Assert.Equal(SessionAuthorizationStatus.Forbidden, deniedAdmin.Status);

        // 5. Admin deactivates resident -> RESIDENT_DEACTIVATED
        var deactivateStatus = await residentService.DeactivateResidentAsync(adminId, residentId, default);
        Assert.Equal(DeactivateResidentStatus.Deactivated, deactivateStatus);

        // 6. Admin logs out -> AUTH_LOGOUT
        var adminFullSession = (await authService.ResolveSessionAsync(adminFullLogin.SessionToken, default)).Session!;
        await authService.LogoutAsync(adminFullSession, default);

        var emittedCodes = sink.Entries.Select(e => e.GetString("EventCode")).ToList();
        Assert.Contains(SecurityAuditEvents.AuthLoginFailed, emittedCodes);
        Assert.Contains(SecurityAuditEvents.AuthLoginSuccess, emittedCodes);
        Assert.Contains(SecurityAuditEvents.AuthPasswordChanged, emittedCodes);
        Assert.Contains(SecurityAuditEvents.ResidentCreated, emittedCodes);
        Assert.Contains(SecurityAuditEvents.AuthAccountLocked, emittedCodes);
        Assert.Contains(SecurityAuditEvents.AccessDenied, emittedCodes);
        Assert.Contains(SecurityAuditEvents.ResidentDeactivated, emittedCodes);
        Assert.Contains(SecurityAuditEvents.AuthLogout, emittedCodes);

        // Verify structured parameters and exact ActorUserId / TargetId / Outcome / UtcTimestamp
        var unknownFailed = sink.Entries.First(e => e.GetString("EventCode") == SecurityAuditEvents.AuthLoginFailed);
        Assert.Null(unknownFailed.GetGuid("ActorUserId"));
        Assert.Null(unknownFailed.GetGuid("TargetId"));
        Assert.Equal(SecurityAuditOutcomes.Denied, unknownFailed.GetString("Outcome"));

        var createdEntry = sink.Entries.Single(e => e.GetString("EventCode") == SecurityAuditEvents.ResidentCreated);
        Assert.Equal(adminId, createdEntry.GetGuid("ActorUserId"));
        Assert.Equal(residentId, createdEntry.GetGuid("TargetId"));
        Assert.Equal(SecurityAuditOutcomes.Success, createdEntry.GetString("Outcome"));
        Assert.Contains(adminId.ToString(), createdEntry.Message);
        Assert.Contains(residentId.ToString(), createdEntry.Message);

        var lockedEntries = sink.Entries.Where(e => e.GetString("EventCode") == SecurityAuditEvents.AuthAccountLocked).ToList();
        Assert.Equal(2, lockedEntries.Count);
        Assert.All(lockedEntries, entry =>
        {
            Assert.Equal(residentId, entry.GetGuid("ActorUserId"));
            Assert.Equal(SecurityAuditOutcomes.Locked, entry.GetString("Outcome"));
        });

        var deactivatedEntry = sink.Entries.Single(e => e.GetString("EventCode") == SecurityAuditEvents.ResidentDeactivated);
        Assert.Equal(adminId, deactivatedEntry.GetGuid("ActorUserId"));
        Assert.Equal(residentId, deactivatedEntry.GetGuid("TargetId"));
        Assert.Equal(SecurityAuditOutcomes.Success, deactivatedEntry.GetString("Outcome"));

        Assert.All(sink.Entries, entry =>
        {
            Assert.True(entry.Parameters.ContainsKey("EventCode"));
            Assert.True(entry.Parameters.ContainsKey("ActorUserId"));
            Assert.True(entry.Parameters.ContainsKey("TargetId"));
            Assert.True(entry.Parameters.ContainsKey("Outcome"));
            var timestamp = Assert.IsType<DateTimeOffset>(entry.Parameters["UtcTimestamp"]);
            Assert.Equal(TimeSpan.Zero, timestamp.Offset);
        });

        var forbiddenValues = new[]
        {
            adminEmail,
            residentEmail,
            unknownEmail,
            adminInitialPassword,
            adminNewPassword,
            residentTempPassword,
            residentNewPassword,
            wrongPassword,
            adminRestrictedLogin.SessionToken!,
            adminFullLogin.SessionToken!,
            residentRestrictedLogin.SessionToken!,
            residentFullLogin.SessionToken!,
            SessionTokenGenerator.HashToken(adminFullLogin.SessionToken!),
            SessionTokenGenerator.HashToken(residentFullLogin.SessionToken!),
            (await db.UserCredentials.SingleAsync(c => c.UserId == adminId)).PasswordHash,
            (await db.UserCredentials.SingleAsync(c => c.UserId == residentId)).PasswordHash
        };

        foreach (var entry in sink.Entries)
        {
            foreach (var secret in forbiddenValues)
            {
                Assert.DoesNotContain(secret, entry.Message, StringComparison.OrdinalIgnoreCase);
                foreach (var value in entry.Parameters.Values.Where(v => v is not null))
                {
                    Assert.DoesNotContain(secret, value!.ToString()!, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Fact]
    public async Task HttpPipelineLogsAuditEventsWithoutLeakingEmailsPasswordsOrTokens()
    {
        const string adminEmail = "http.admin@locatarius.test";
        const string residentEmail = "http.resident@locatarius.test";
        const string adminInitialPassword = "HttpAdminStartPassword!123";
        const string adminNewPassword = "HttpAdminChangedPassword!456";
        const string residentTempPassword = "HttpResidentTempPassword!789";

        var provider = new CapturingLoggerProvider();
        await using var factory = new AuditTestFactory(provider);

        Guid adminId;
        Guid apartmentId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LocatariusDbContext>();
            var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
            adminId = Guid.NewGuid();
            var buildingId = Guid.NewGuid();
            apartmentId = Guid.NewGuid();

            db.Users.Add(new User
            {
                UserId = adminId,
                FirstName = "HttpAdmin",
                LastName = "User",
                IsActive = true,
                Role = new UserRole { UserId = adminId, Role = UserRoleType.Admin },
                Credential = new UserCredential
                {
                    UserId = adminId,
                    Email = adminEmail,
                    PasswordHash = hasher.HashPassword(adminInitialPassword),
                    MustChangePassword = true
                }
            });
            db.Buildings.Add(new Building
            {
                BuildingId = buildingId,
                AdminId = adminId,
                BuildingNumber = "B1",
                NumberOfFloors = 2,
                Address = new Address
                {
                    AddressId = Guid.NewGuid(),
                    Locality = "Chisinau",
                    District = "Centru",
                    Street = "Strada Audit 10"
                }
            });
            db.Apartments.Add(new Apartment
            {
                ApartmentId = apartmentId,
                BuildingId = buildingId,
                ApartmentNumber = "1A",
                Floor = 1
            });
            await db.SaveChangesAsync();
        }

        using var adminClient = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var csrfJson = await adminClient.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        var csrfToken = csrfJson.GetProperty("token").GetString()!;
        adminClient.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrfToken);

        var loginResp = await adminClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = adminEmail,
            password = adminInitialPassword
        });
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);

        var changeResp = await adminClient.PostAsJsonAsync("/api/auth/change-password", new
        {
            newPassword = adminNewPassword,
            confirmPassword = adminNewPassword
        });
        Assert.Equal(HttpStatusCode.OK, changeResp.StatusCode);

        var createResp = await adminClient.PostAsJsonAsync("/api/residents", new
        {
            firstName = "Ana",
            lastName = "Audit",
            email = residentEmail,
            apartmentId = apartmentId.ToString(),
            temporaryPassword = residentTempPassword,
            confirmPassword = residentTempPassword
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var residentId = (await createResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        const string residentNewPassword = "HttpResidentPermanentPassword!999";
        using var residentClient = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var residentCsrfJson = await residentClient.GetFromJsonAsync<JsonElement>("/api/auth/csrf");
        var residentCsrfToken = residentCsrfJson.GetProperty("token").GetString()!;
        residentClient.DefaultRequestHeaders.Add("X-CSRF-TOKEN", residentCsrfToken);

        var residentLoginResp = await residentClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = residentEmail,
            password = residentTempPassword
        });
        Assert.Equal(HttpStatusCode.OK, residentLoginResp.StatusCode);
        Assert.Equal("change_password", (await residentLoginResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("next").GetString());

        var restrictedDeniedResp = await residentClient.GetAsync("/api/residents");
        Assert.Equal(HttpStatusCode.Forbidden, restrictedDeniedResp.StatusCode);
        Assert.Equal("FORBIDDEN", (await restrictedDeniedResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());

        var residentChangeResp = await residentClient.PostAsJsonAsync("/api/auth/change-password", new
        {
            newPassword = residentNewPassword,
            confirmPassword = residentNewPassword
        });
        Assert.Equal(HttpStatusCode.OK, residentChangeResp.StatusCode);
        Assert.Equal("app", (await residentChangeResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("next").GetString());

        var residentMeResp = await residentClient.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal("resident", residentMeResp.GetProperty("role").GetString());
        Assert.False(residentMeResp.GetProperty("mustChangePassword").GetBoolean());

        var fullDeniedResp = await residentClient.GetAsync("/api/residents");
        Assert.Equal(HttpStatusCode.Forbidden, fullDeniedResp.StatusCode);
        Assert.Equal("FORBIDDEN", (await fullDeniedResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());

        var deleteResp = await adminClient.DeleteAsync($"/api/residents/{residentId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

        var revokedMeResp = await residentClient.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, revokedMeResp.StatusCode);
        Assert.Equal("UNAUTHENTICATED", (await revokedMeResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("code").GetString());

        var logoutResp = await adminClient.PostAsJsonAsync("/api/auth/logout", new { });
        Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);

        var auditEntries = provider.Entries
            .Where(e => e.Category == typeof(SecurityAuditLogger).FullName)
            .ToList();

        Assert.Contains(auditEntries, e => e.GetString("EventCode") == SecurityAuditEvents.AuthLoginSuccess && e.GetGuid("ActorUserId") == adminId);
        Assert.Contains(auditEntries, e => e.GetString("EventCode") == SecurityAuditEvents.AuthPasswordChanged && e.GetGuid("ActorUserId") == adminId);
        Assert.Contains(auditEntries, e => e.GetString("EventCode") == SecurityAuditEvents.ResidentCreated && e.GetGuid("ActorUserId") == adminId && e.GetGuid("TargetId") == residentId);
        Assert.Contains(auditEntries, e => e.GetString("EventCode") == SecurityAuditEvents.AccessDenied && e.GetGuid("ActorUserId") == residentId);
        Assert.Contains(auditEntries, e => e.GetString("EventCode") == SecurityAuditEvents.ResidentDeactivated && e.GetGuid("ActorUserId") == adminId && e.GetGuid("TargetId") == residentId);
        Assert.Contains(auditEntries, e => e.GetString("EventCode") == SecurityAuditEvents.AuthLogout && e.GetGuid("ActorUserId") == adminId);

        var sensitiveValues = new[]
        {
            adminEmail,
            residentEmail,
            adminInitialPassword,
            adminNewPassword,
            residentTempPassword,
            residentNewPassword,
            csrfToken,
            residentCsrfToken
        };

        foreach (var entry in provider.Entries)
        {
            foreach (var secret in sensitiveValues)
            {
                Assert.DoesNotContain(secret, entry.Message, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Theory]
    [InlineData("", "Success")]
    [InlineData("   ", "Success")]
    [InlineData("AUTH_LOGIN_SUCCESS", "InvalidOutcome")]
    public void LogEventRejectsInvalidEventCodeOrOutcome(string eventCode, string outcome)
    {
        var audit = new SecurityAuditLogger(new CapturingLogger<SecurityAuditLogger>());
        Assert.ThrowsAny<ArgumentException>(() => audit.LogEvent(eventCode, Guid.NewGuid(), null, outcome));
    }

    private sealed class FixedClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset current = initial;
        public void Advance(TimeSpan delta) => current = current.Add(delta);
        public override DateTimeOffset GetUtcNow() => current;
    }

    private sealed record CapturedLogEntry(
        string Category,
        LogLevel Level,
        string Message,
        IReadOnlyDictionary<string, object?> Parameters)
    {
        public string? GetString(string key) =>
            Parameters.TryGetValue(key, out var value) ? value as string : null;

        public Guid? GetGuid(string key) =>
            Parameters.TryGetValue(key, out var value) && value is Guid guid ? guid : null;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<CapturedLogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                {
                    parameters[pair.Key] = pair.Value;
                }
            }

            Entries.Enqueue(new CapturedLogEntry(
                typeof(T).FullName ?? typeof(T).Name,
                logLevel,
                formatter(state, exception),
                parameters));
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<CapturedLogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CategoryLogger(categoryName, Entries);

        public void Dispose() { }

        private sealed class CategoryLogger(
            string category,
            ConcurrentQueue<CapturedLogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var pair in pairs)
                    {
                        parameters[pair.Key] = pair.Value;
                    }
                }

                entries.Enqueue(new CapturedLogEntry(
                    category,
                    logLevel,
                    formatter(state, exception),
                    parameters));
            }
        }
    }

    private sealed class AuditTestFactory(ILoggerProvider loggerProvider) : WebApplicationFactory<Program>
    {
        private readonly string database = Guid.NewGuid().ToString();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RUN_MIGRATIONS"] = "false",
                ["EXIT_AFTER_MIGRATIONS"] = "false",
                ["Proxy:TrustedProxy"] = ""
            }));
            builder.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(loggerProvider);
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<LocatariusDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<LocatariusDbContext>>();
                services.AddDbContext<LocatariusDbContext>(options => options.UseInMemoryDatabase(database));
            });
        }
    }
}
