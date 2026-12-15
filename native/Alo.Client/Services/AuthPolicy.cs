using System.Net;
using System.Text;
using System.Text.Json;
using Alo.Client.Models;

namespace Alo.Client.Services;

internal enum AuthBarrier
{
    None, RetryStorage, RetrySession, PendingToken, UnknownRegistration,
    PendingBinding, PendingLogout, Cleanup, Conflict
}

internal enum AuthFault { Rejected, InvalidSession, VerifySession, Unavailable, UnknownOutcome, Protocol, Cancelled }

internal static class AuthPolicy
{
    internal static bool ValidNickname(string value) => InRange(value, 1, 32);
    internal static bool ValidLogin(string value) => InRange(value, 1, 64);
    internal static bool ValidPassword(string value, bool binding) => InRange(value, binding ? 12 : 1, 256);

    internal static bool CanBind(AppSnapshot snapshot, AuthBarrier barrier) =>
        (barrier is AuthBarrier.None or AuthBarrier.PendingToken)
        && snapshot is { Auth: AuthPhase.SignedIn, Connection: ConnectionPhase.Online, Account.Bound: false };

    internal static bool CanLogout(AppSnapshot snapshot, AuthBarrier barrier, bool durable, bool recoverable) =>
        durable && recoverable && barrier == AuthBarrier.None
        && snapshot is { Auth: AuthPhase.SignedIn, Connection: ConnectionPhase.Online, Account.Bound: true };

    internal static AuthFault Classify(Exception error, bool authenticated, bool mutation)
    {
        if (error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
            return authenticated
                ? error is AloApiException { InvalidToken: true } ? AuthFault.InvalidSession : AuthFault.VerifySession
                : AuthFault.Protocol;
        if (error is HttpRequestException { StatusCode: HttpStatusCode.BadRequest }) return AuthFault.Rejected;
        if (error is OperationCanceledException && !mutation) return AuthFault.Cancelled;
        if (error is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError }
            or TimeoutException or OperationCanceledException or JsonException)
            return mutation ? AuthFault.UnknownOutcome : AuthFault.Unavailable;
        return AuthFault.Protocol;
    }

    private static bool InRange(string text, int min, int max)
    {
        int count = 0;
        foreach (var _ in text.Trim().EnumerateRunes())
            if (++count > max) return false;
        return count >= min;
    }
}
