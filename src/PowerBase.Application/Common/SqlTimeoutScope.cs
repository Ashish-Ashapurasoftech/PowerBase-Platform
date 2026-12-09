namespace PowerBase.Application.Common;

/// <summary>
/// A per-request SQL command timeout, applied by the connection factories to every connection opened inside the scope.
/// The Quickbase-compatible API (XML /db/* and REST /v1/*) runs its requests with no command timeout (user decision 2026-12-08):
/// a slow query must still answer, never fail with a timeout error. A call still stops when its client goes away,
/// because every query also receives the request's cancellation token.
/// </summary>
/// <remarks>The value flows with the async call chain (AsyncLocal), so it never reaches other requests.</remarks>
public static class SqlTimeoutScope
{
    /// <summary>SqlClient's "no limit".</summary>
    public const int NO_LIMIT = 0;

    private static readonly AsyncLocal<int?> _seconds = new();

    /// <summary>The command timeout (seconds) set by the current scope, or null outside one.</summary>
    public static int? CommandTimeoutSeconds => _seconds.Value;

    /// <summary>Starts a scope with no command timeout; dispose it to go back to the normal one.</summary>
    public static IDisposable NoLimit() => Begin(NO_LIMIT);

    /// <summary>Starts a scope with this command timeout (seconds, 0 = no limit); dispose it to go back.</summary>
    public static IDisposable Begin(int seconds)
    {
        var previous = _seconds.Value;
        _seconds.Value = seconds;
        return new Scope(previous);
    }

    private sealed class Scope(int? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _seconds.Value = previous;
        }
    }
}
