using System.Collections.Concurrent;
using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.QbMigration;

/// <summary>PowerBase accounts for the QuickBase users a record names (Record Owner, Last Modified By, User fields) who aren't
/// members of the tenant. QuickBase keeps every user who ever owned or changed a record — former staff, people outside the app
/// — so without this the owner would fall back to the migration user and Last Modified By would be empty.
/// <list type="bullet">
/// <item>An existing PowerBase account with that email is used; when loading, it also gets an <b>inactive</b> membership of
/// this tenant if it has none, so every owner belongs to the tenant (the account itself and its other tenants are not touched).</item>
/// <item>Otherwise, when creating is allowed (loading, not validating), an account is created with no password and no email
/// sent. The account's status follows QuickBase, as for app users: Registered → active and email verified; otherwise (or when
/// QuickBase can't be asked) inactive.</item>
/// </list>
/// The tenant membership is always created <b>inactive</b> with the tenant "User" role, and there is no app access: in QuickBase
/// these people aren't users of the app, and an inactive membership means nobody can sign in to the tenant through a password
/// reset until an administrator deliberately gives them access (e.g. adds them to an app).
/// Safe with several workers: the account is looked up and created under a lock, so one email gets one account.
/// Results are cached for the process.</summary>
public sealed class QbmMissingUsers(Func<SqlConnection> control, ITenantConnectionFactory? tenant = null)
{
    private readonly ConcurrentDictionary<long, byte> _named = new();
    private readonly ConcurrentQueue<string> _renamed = new();
    private readonly ConcurrentQueue<string> _statusSynced = new();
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

        var existing = new List<(string Email, long Id)>();
        await using (var conn = control())
            foreach (var batch in todo.Chunk(1000))
                foreach (var (email, id) in await conn.QueryAsync<(string, long)>(new CommandDefinition(
                    "SELECT EmailNormalized, Id FROM core.[User] WHERE IsDeleted = 0 AND EmailNormalized IN @batch",
                    new { batch }, cancellationToken: ct)))
                    existing.Add((email, id));

        if (!create)
        {
            foreach (var (email, id) in existing) found[email] = id; // validating: look up only, cache nothing
            return found;
        }
        var toCreate = todo.Where(e => existing.All(x => x.Email != e)).ToList();

        // One creator at a time in this process; the SQL lock below covers other workers on other machines.
        await _gate.WaitAsync(ct);
        try
        {
            var userRole = await UserRoleAsync(tenantId, ct);
            foreach (var (email, id) in existing)
            {
                if (await AddMembershipAsync(tenantId, userRole, id, addedBy, ct))
                    _created.Enqueue($"{email} (existing account, added to the tenant)");
                found[email] = _known[email] = id;
            }
            foreach (var email in toCreate)
            {
                var original = names.FirstOrDefault(n => Normalize(n.Key) == email);
                found[email] = _known[email] = await CreateAsync(tenantId, userRole, original.Key ?? email, original.Value, addedBy, ct);
            }
        }
        finally { _gate.Release(); }
        return found;
    }

    /// <summary>Gives the accounts the migration created (no password, never signed in) the name QuickBase shows for them, so
    /// Record Owner / Last Modified By read as in QuickBase ("Sarah Rieder", not "srieder" from an earlier run). Real PowerBase
    /// accounts are never renamed, and neither are users of the app being migrated: their names are kept by the users step
    /// (unique in the app). "No password, never signed in" also fits someone invited who hasn't accepted yet, so an account is
    /// only renamed when it is a member of this tenant and of no other (deleted memberships count) and has no unused invitation.
    /// A renamed person who is a user of another app keeps that app's stored name in step, so its user cards still find them.
    /// A name another member of the tenant already has gets " (domain)"; names are cut to the column sizes. The same accounts
    /// also take QuickBase's "Registered" as their status (Registered → active and email verified, otherwise inactive), like
    /// newly created ones; when QuickBase can't be asked, the status is left alone. Tenant memberships are never touched (they
    /// stay inactive). Each account is looked at once per process.</summary>
    public async Task SyncNamesAsync(long tenantId, long appId, IReadOnlyDictionary<string, string?> qbNames, IReadOnlyDictionary<string, long> ids,
        CancellationToken ct = default)
    {
        var wanted = new Dictionary<long, (string Email, string Name)>();
        foreach (var (email, qbName) in qbNames)
            if (!string.IsNullOrWhiteSpace(qbName) && ids.TryGetValue(Normalize(email), out var id) && _named.TryAdd(id, 0))
                wanted[id] = (email.Trim(), Cap(qbName.Trim(), MaxName));
        if (wanted.Count == 0) return;

        var appUsers = new HashSet<long>();
        if (tenant is not null)
        {
            await using var t = await tenant.CreateAsync(ct);
            appUsers.UnionWith(await t.QueryAsync<long>(new CommandDefinition(
                "SELECT DISTINCT UserId FROM meta.AppUser WHERE IsDeleted = 0 AND AppId = @appId AND UserId IN @ids",
                new { appId, ids = wanted.Keys.ToList() }, cancellationToken: ct)));
        }
        await using var conn = control();
        var accounts = (await conn.QueryAsync<(long Id, string? Name, bool Active)>(new CommandDefinition($"""
            SELECT u.Id, u.Name, u.IsActive FROM core.[User] u
            WHERE u.Id IN @ids AND {RenameableSql}
            """, new { ids = wanted.Keys.ToList(), tenantId }, cancellationToken: ct))).ToList();
        foreach (var (id, current, active) in accounts)
        {
            if (appUsers.Contains(id)) continue;
            var (email, qbName) = wanted[id];
            await SyncStatusAsync(conn, tenantId, id, email, active, ct);
            if (string.Equals(current, qbName, StringComparison.Ordinal)) continue;
            var taken = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM core.[User] u JOIN meta.TenantUser tu ON tu.UserId = u.Id AND tu.TenantId = @tenantId
                WHERE u.Id <> @id AND u.IsDeleted = 0 AND u.Name = @qbName
                """, new { tenantId, id, qbName }, cancellationToken: ct)) > 0;
            var at = email.IndexOf('@');
            var suffix = taken && at > 0 ? $" ({email[(at + 1)..]})" : "";
            var name = Cap(Cap(qbName, Math.Max(1, MaxName - suffix.Length)) + suffix, MaxName);
            if (string.Equals(current, name, StringComparison.Ordinal)) continue;
            var (_, first, last) = SplitName(name, email);
            // The same checks again in the UPDATE, in case the account signed in or was invited meanwhile.
            if (await conn.ExecuteAsync(new CommandDefinition($"""
                UPDATE u SET Name = @name, FirstName = @first, LastName = @last, ModifiedOn = SYSUTCDATETIME()
                FROM core.[User] u WHERE u.Id = @id AND {RenameableSql}
                """, new { id, name, first, last, tenantId }, cancellationToken: ct)) == 0) continue;
            if (tenant is not null)
            {
                await using var t = await tenant.CreateAsync(ct);
                await t.ExecuteAsync(new CommandDefinition(
                    "UPDATE meta.AppUser SET UserName = @name WHERE UserId = @id AND IsDeleted = 0 AND AppId <> @appId",
                    new { id, name, appId }, cancellationToken: ct));
            }
            _renamed.Enqueue(id.ToString(System.Globalization.CultureInfo.InvariantCulture)); // ids only: no names in the log
        }
    }

    /// <summary>An account the migration owns takes QuickBase's "Registered" (see <see cref="SyncNamesAsync"/>).</summary>
    private async Task SyncStatusAsync(SqlConnection conn, long tenantId, long id, string email, bool active, CancellationToken ct)
    {
        if (IsRegistered is null || await IsRegistered(email, ct) is not { } registered || registered == active) return;
        if (await conn.ExecuteAsync(new CommandDefinition($"""
            UPDATE u SET IsActive = @registered, IsEmailVerified = @registered, ModifiedOn = SYSUTCDATETIME()
            FROM core.[User] u WHERE u.Id = @id AND {RenameableSql}
            """, new { id, registered, tenantId }, cancellationToken: ct)) > 0)
            _statusSynced.Enqueue($"{id} ({(registered ? "active" : "inactive")})");
    }

    /// <summary>User ids whose account status was set as in QuickBase since the last call (for the operator's log; no names).</summary>
    public IReadOnlyList<string> TakeStatusSynced()
    {
        var list = new List<string>();
        while (_statusSynced.TryDequeue(out var e)) list.Add(e);
        return list;
    }

    /// <summary>Accounts renamed by the migration: created by it (no password, never signed in), a member of this tenant only
    /// (a deleted membership elsewhere counts as elsewhere), and no unused invitation. Alias <c>u</c> = core.[User].</summary>
    private const string RenameableSql = """
        u.IsDeleted = 0 AND (u.HashedPassword IS NULL OR u.HashedPassword = '') AND u.LastLoginOn IS NULL
        AND EXISTS (SELECT 1 FROM meta.TenantUser tu WHERE tu.UserId = u.Id AND tu.TenantId = @tenantId AND tu.IsDeleted = 0)
        AND NOT EXISTS (SELECT 1 FROM meta.TenantUser o WHERE o.UserId = u.Id AND o.TenantId <> @tenantId)
        AND NOT EXISTS (SELECT 1 FROM audit.InviteToken i WHERE i.UserId = u.Id AND i.UsedOn IS NULL)
        """;

    /// <summary>User ids of the accounts renamed since the last call (for the operator's log; no names).</summary>
    public IReadOnlyList<string> TakeRenamed()
    {
        var list = new List<string>();
        while (_renamed.TryDequeue(out var e)) list.Add(e);
        return list;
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
            await conn.ExecuteAsync(new CommandDefinition(MembershipSql, new { tenantId, id, userRole, addedBy }, tx, cancellationToken: ct));
            _created.Enqueue($"{email.Trim()} (account {(active ? "active" : "inactive")}, as in QuickBase)");
        }
        await tx.CommitAsync(ct);
        return id.Value;
    }

    // Always inactive, tenant "User" role, never owner: see the class summary.
    private const string MembershipSql = """
        IF NOT EXISTS (SELECT 1 FROM meta.TenantUser WITH (UPDLOCK, HOLDLOCK) WHERE TenantId = @tenantId AND UserId = @id)
            INSERT INTO meta.TenantUser (TenantId, UserId, TenantRoleId, IsOwner, IsActive, InvitedBy, CreatedBy)
            VALUES (@tenantId, @id, @userRole, 0, 0, @addedBy, @addedBy)
        """;

    /// <summary>An inactive membership of this tenant for an existing account that has none; true when one was added.</summary>
    private async Task<bool> AddMembershipAsync(long tenantId, long userRole, long id, long addedBy, CancellationToken ct)
    {
        await using var conn = control();
        return await conn.ExecuteAsync(new CommandDefinition(MembershipSql, new { tenantId, id, userRole, addedBy }, cancellationToken: ct)) > 0;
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
        var name = Cap(string.IsNullOrWhiteSpace(qbName) ? email.Split('@')[0] : qbName.Trim(), MaxName);
        var space = name.IndexOf(' ');
        return space > 0 ? (name, Cap(name[..space], MaxPart), Cap(name[(space + 1)..].Trim(), MaxPart)) : (name, Cap(name, MaxPart), null);
    }

    // core.[User]: Name NVARCHAR(200), FirstName / LastName NVARCHAR(100).
    private const int MaxName = 200, MaxPart = 100;

    /// <summary>At most <paramref name="max"/> characters, never cutting a surrogate pair in half.</summary>
    public static string Cap(string value, int max)
    {
        if (value.Length <= max) return value;
        var cut = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..cut].TrimEnd();
    }

    private static string Normalize(string email) => email.Trim().ToUpperInvariant();
}
