namespace ContactSync.Core.Infrastructure;

public enum AccountKind { Microsoft, Google }

/// <summary>
/// The user must sign in again (token expired, revoked, password changed, policy). The tray app
/// turns this into a "Reconnect" notification; it never retries in a loop.
/// </summary>
public sealed class ReconnectRequiredException(AccountKind account, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public AccountKind Account { get; } = account;
}

/// <summary>
/// The signed-in account differs from the one bound at setup. Syncing would copy contacts into
/// (or delete from) the wrong address book, so the run stops until someone confirms.
/// </summary>
public sealed class AccountMismatchException(AccountKind account, string expected, string actual)
    : Exception($"Signed in to a different {account} account than the one set up for sync (expected {expected}, got {actual}).")
{
    public AccountKind Account { get; } = account;
    public string Expected { get; } = expected;
    public string Actual { get; } = actual;
}

/// <summary>Settings are missing something required (e.g. no Google client configured yet).</summary>
public sealed class NotConfiguredException(string message) : Exception(message);
