namespace KeepmarkApi.Errors;

/// <summary>Base class mirroring api/src/exception.ts ApiException.
/// Code is the class name so old clients mapping status codes keep working.</summary>
public abstract class XbsException(string message, int statusCode) : Exception(message)
{
    public virtual string Code => GetType().Name;
    public int StatusCode { get; } = statusCode;
}

public sealed class InvalidSyncIdException(string? message = null)
    : XbsException(message ?? "Invalid sync ID", 401);

public sealed class SyncNotFoundException(string? message = null)
    : XbsException(message ?? "Sync does not exist", 401);

public sealed class RequiredDataNotFoundException(string? message = null)
    : XbsException(message ?? "Unable to find required data", 400);

public sealed class NewSyncsForbiddenException(string? message = null)
    : XbsException(message ?? "The service is not accepting new syncs", 405);

public sealed class NewSyncsLimitExceededException(string? message = null)
    : XbsException(message ?? "Client has exceeded the daily new syncs limit", 406);

public sealed class RouteNotImplementedException(string? message = null)
    : XbsException(message ?? "The requested route has not been implemented", 404)
{
    // Wire name must match Node's NotImplementedException (System already owns that name).
    public override string Code => "NotImplementedException";
}

public sealed class SyncConflictException(string? message = null)
    : XbsException(message ?? "A sync conflict was detected", 409);

public sealed class UnsupportedVersionException(string? message = null)
    : XbsException(message ?? "The requested API version is not supported", 412);

public sealed class SyncDataLimitExceededException(string? message = null)
    : XbsException(message ?? "Sync data limit exceeded", 413);

public sealed class RequestThrottledException(string? message = null)
    : XbsException(message ?? "Too many requests", 429);

public sealed class OriginNotPermittedException(string? message = null)
    : XbsException(message ?? "Client not permitted to access this service", 500);

public sealed class UnspecifiedException(string? message = null)
    : XbsException(message ?? "An unspecified error has occurred", 500);

public sealed class ServiceNotAvailableException(string? message = null)
    : XbsException(message ?? "The service is currently offline", 503);

// ---- v1.2 handoff vouchers ----

public sealed class InvalidHandoffRequestException(string? message = null)
    : XbsException(message ?? "The handoff request is not valid", 400);

/// <summary>Unknown, expired, already redeemed, revoked or locked after too
/// many wrong codes: the same answer for all, so a caller learns nothing more.</summary>
public sealed class HandoffNotFoundException(string? message = null)
    : XbsException(message ?? "The handoff does not exist or is no longer valid", 404);

/// <summary>Wrong code for a code-protected voucher that is still valid.
/// The HTTP layer sends <see cref="AttemptsLeft"/> as X-Handoff-Attempts-Left;
/// 0 means the voucher has just been deleted.</summary>
public sealed class HandoffAuthFailedException(int attemptsLeft, string? message = null)
    : XbsException(message ?? "The handoff code is not correct", 403)
{
    public int AttemptsLeft { get; } = attemptsLeft;
}

public sealed class HandoffLimitExceededException(string? message = null)
    : XbsException(message ?? "Too many active handoffs for this sync", 406);

public sealed class HandoffExistsException(string? message = null)
    : XbsException(message ?? "A handoff with this ID already exists", 409);
