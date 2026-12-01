using System.Collections.Concurrent;
using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace PowerBase.Infrastructure.QbMigration;

/// <summary>PowerBase accounts for the QuickBase users a record names (Record Owner, Last Modified By, User fields) who aren't
/// members of the tenant. QuickBase keeps every user who ever owned or changed a record — former staff, people outside the app
/// — so without this the owner would fall back to the migration user and Last Modified By would be empty.
/// <list type="bullet">
/// <item>An existing PowerBase account with that email is used as it is (its memberships are not touched).</item>
/// <item>Otherwise, when creating is allowed (loading, not validating), an account is created with no password and no email
/// sent, plus a membership of this tenant with the tenant "User" role. Its status follows QuickBase, as for app users:
/// Registered → active and email verified; otherwise (or when QuickBase can't be asked) inactive. No app access: in QuickBase
/// these people aren't users of the app either.</item>
/// </list>
/// Safe with several workers: the account is looked up and created under a lock, so one email gets one account.
/// Results are cached for the process.</summary>
public sealed class QbmMissingUsers(Func<SqlConnection> control)
{
    private readonly ConcurrentDictionary<string, long> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, long> _userRoleByTenant = new();
    private readonly ConcurrentQueue<string> _created = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>QuickBase's "Registered" check for an email (QbUserDirectoryReader.IsRegisteredAsync). Not set = inactive.</summary>
    public Func<string, CancellationToken, Task<bool?>>? IsRegistered { get; set; }

    /// <summary>The PowerBase user id for each email (upper-cased key) that has, or — with <paramref name="create"/> — now has,
    /// an account. <paramref name="names"/> maps each email to the name QuickBase shows for it.</summary>
    public async Task<Dictionary<string, long>> ResolveAsync(long tenantId, IReadOnlyDictionary<string, string?> names, long addedBy,
        bool create, CancellationToken ct = default)
    {
        var found = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var todo = new List<string>();
        foreach (var email in names.Keys.Select(Normalize).Distinct())
            if (_known.TryGetValue(email, out var id)) found[email] = id;
            else todo.Add(email);
        if (todo.Count == 0) return found;

        await using (var conn = control())
            foreach (var batch in todo.Chunk(1000))
                foreach (var (email, id) in await conn.QueryAsync<(string, long)>(new CommandDefinition(
                    "SELECT EmailNormalized, Id FROM core.[User] WHERE IsDeleted = 0 AND EmailNormalized IN @batch",
                    new { batch }, cancellationToken: ct)))
                    found[email] = _known[email] = id;

        if (!create) return found;
        var toCreate = todo.Where(e => !found.ContainsKey(e)).ToList();
        if (toCreate.Count == 0) return found;

        // One creator at a time in this process; the SQL lock below covers other workers on other machines.
        await _gate.WaitAsync(ct);
        try
        {
            var userRole = await UserRoleAsync(tenantId, ct);
            foreach (var email in toCreate)
            {
                var original = names.FirstOrDefault(n => Normalize(n.Key) == email);
                found[email] = _known[email] = await CreateAsync(tenantId, userRole, original.Key ?? email, original.Value, addedBy, ct);
            }
        }
        finally { _gate.Release(); }
        return found;
    }

    /// <summary>Emails of the accounts created since the last call (for the operator's log).</summary>
    public IReadOnlyList<string> TakeCreated()
    {
        var list = new List<string>();
        while (_created.TryDequeue(out var e)) list.Add(e);
        return list;
    }

    private async Task<long> CreateAsync(long tenantId, long userRole, string email, string? qbName, long addedBy, CancellationToken ct)
    {
        var normalized = Normalize(email);
        // Asked before the SQL transaction, so no lock is held while QuickBase answers.
        var active = IsRegistered is not null && await IsRegistered(email.Trim(), ct) == true;
        await using var conn = control();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        var id = await conn.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            "SELECT Id FROM core.[User] WITH (UPDLOCK, HOLDLOCK) WHERE EmailNormalized = @normalized AND IsDeleted = 0",
            new { normalized }, tx, cancellationToken: ct));
        if (id is null)
        {
            var (name, first, last) = SplitName(qbName, email);
            id = await conn.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO core.[User] (Email, EmailNormalized, HashedPassword, Name, FirstName, LastName, IsEmailVerified, IsActive, IsDeleted, CreatedBy)
                OUTPUT INSERTED.Id VALUES (@email, @normalized, '', @name, @first, @last, @active, @active, 0, @addedBy)
                """, new { email = email.Trim(), normalized, name, first, last, active, addedBy }, tx, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM meta.TenantUser WHERE TenantId = @tenantId AND UserId = @id)
                    INSERT INTO meta.TenantUser (TenantId, UserId, TenantRoleId, IsOwner, IsActive, InvitedBy, CreatedBy)
                    VALUES (@tenantId, @id, @userRole, 0, @active, @addedBy, @addedBy)
                """, new { tenantId, id, userRole, active, addedBy }, tx, cancellationToken: ct));
            _created.Enqueue($"{email.Trim()} ({(active ? "active" : "inactive")})");
        }
        await tx.CommitAsync(ct);
        return id.Value;
    }

    private async Task<long> UserRoleAsync(long tenantId, CancellationToken ct)
    {
        if (_userRoleByTenant.TryGetValue(tenantId, out var cached)) return cached;
        await using var conn = control();
        var id = await conn.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            "SELECT TOP 1 Id FROM meta.TenantRole WHERE TenantId = @tenantId AND Name = 'User'", new { tenantId }, cancellationToken: ct))
            ?? throw new InvalidOperationException($"Tenant {tenantId} has no tenant role named 'User'.");
        return _userRoleByTenant[tenantId] = id;
    }

    /// <summary>QuickBase's display name split for the account: "First Last" → first word / the rest. No name → the part
    /// before the @.</summary>
    public static (string Name, string? First, string? Last) SplitName(string? qbName, string email)
    {
        var name = string.IsNullOrWhiteSpace(qbName) ? email.Split('@')[0] : qbName.Trim();
        var space = name.IndexOf(' ');
        return space > 0 ? (name, name[..space], name[(space + 1)..].Trim()) : (name, name, null);
    }

    private static string Normalize(string email) => email.Trim().ToUpperInvariant();
}
