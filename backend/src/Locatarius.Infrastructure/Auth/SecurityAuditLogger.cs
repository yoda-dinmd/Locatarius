using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Locatarius.Infrastructure.Auth;

public static class SecurityAuditEvents
{
    public const string AuthLoginSuccess = "AUTH_LOGIN_SUCCESS";
    public const string AuthLoginFailed = "AUTH_LOGIN_FAILED";
    public const string AuthAccountLocked = "AUTH_ACCOUNT_LOCKED";
    public const string AuthPasswordChanged = "AUTH_PASSWORD_CHANGED";
    public const string AuthLogout = "AUTH_LOGOUT";
    public const string AccessDenied = "ACCESS_DENIED";
    public const string ResidentCreated = "RESIDENT_CREATED";
    public const string ResidentDeactivated = "RESIDENT_DEACTIVATED";
}

public static class SecurityAuditOutcomes
{
    public const string Success = "Success";
    public const string Denied = "Denied";
    public const string Locked = "Locked";
}

public sealed class SecurityAuditLogger(
    ILogger<SecurityAuditLogger> logger,
    TimeProvider? timeProvider = null)
{
    private static readonly HashSet<string> AllowedOutcomes =
    [
        SecurityAuditOutcomes.Success,
        SecurityAuditOutcomes.Denied,
        SecurityAuditOutcomes.Locked
    ];

    public static SecurityAuditLogger Null { get; } =
        new(NullLogger<SecurityAuditLogger>.Instance);

    private TimeProvider Clock => timeProvider ?? TimeProvider.System;

    public void LogEvent(
        string eventCode,
        Guid? actorUserId,
        Guid? targetId,
        string outcome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventCode);
        if (!AllowedOutcomes.Contains(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), "Invalid security audit outcome.");
        }

        var utcTimestamp = Clock.GetUtcNow().ToUniversalTime();
        var level = outcome == SecurityAuditOutcomes.Success
            ? LogLevel.Information
            : LogLevel.Warning;

        logger.Log(
            level,
            "SecurityAudit EventCode={EventCode} ActorUserId={ActorUserId} TargetId={TargetId} Outcome={Outcome} UtcTimestamp={UtcTimestamp:O}",
            eventCode,
            actorUserId,
            targetId,
            outcome,
            utcTimestamp);
    }

    public void LogLoginSuccess(Guid actorUserId) =>
        LogEvent(SecurityAuditEvents.AuthLoginSuccess, actorUserId, null, SecurityAuditOutcomes.Success);

    public void LogLoginFailed(Guid? actorUserId) =>
        LogEvent(SecurityAuditEvents.AuthLoginFailed, actorUserId, null, SecurityAuditOutcomes.Denied);

    public void LogAccountLocked(Guid actorUserId) =>
        LogEvent(SecurityAuditEvents.AuthAccountLocked, actorUserId, null, SecurityAuditOutcomes.Locked);

    public void LogPasswordChanged(Guid actorUserId) =>
        LogEvent(SecurityAuditEvents.AuthPasswordChanged, actorUserId, null, SecurityAuditOutcomes.Success);

    public void LogLogout(Guid actorUserId) =>
        LogEvent(SecurityAuditEvents.AuthLogout, actorUserId, null, SecurityAuditOutcomes.Success);

    public void LogAccessDenied(Guid? actorUserId, Guid? targetId = null) =>
        LogEvent(SecurityAuditEvents.AccessDenied, actorUserId, targetId, SecurityAuditOutcomes.Denied);

    public void LogResidentCreated(Guid adminUserId, Guid residentId) =>
        LogEvent(SecurityAuditEvents.ResidentCreated, adminUserId, residentId, SecurityAuditOutcomes.Success);

    public void LogResidentDeactivated(Guid adminUserId, Guid residentId) =>
        LogEvent(SecurityAuditEvents.ResidentDeactivated, adminUserId, residentId, SecurityAuditOutcomes.Success);
}
