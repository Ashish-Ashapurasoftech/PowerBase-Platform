namespace PowerBase.Application.Records;

/// <summary>
/// Turns Form Rule enforcement (<see cref="FormRuleServerValidator"/>) off for the writes made inside a scope, and only there.
/// The Quickbase-compatible API (XML API_* actions and the /v1 REST records calls) opens one around its record writes:
/// in Quickbase, form rules run only in the browser form, never on an API call (verified on the live realm 2026-12-08:
/// a "require" rule did not stop API_AddRecord, API_EditRecord or POST /v1/records). Field-level Required / Unique and
/// Custom Data Rules still apply, as they do in Quickbase. Every other caller keeps today's full check.
/// </summary>
/// <remarks>The flag flows with the async call chain (AsyncLocal), so it never leaks to other requests.</remarks>
public static class FormRuleBypass
{
    private static readonly AsyncLocal<int> _depth = new();

    /// <summary>True inside a <see cref="Begin"/> scope.</summary>
    public static bool IsActive => _depth.Value > 0;

    /// <summary>Starts a scope; dispose it to end it.</summary>
    public static IDisposable Begin()
    {
        _depth.Value++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _depth.Value--;
        }
    }
}
