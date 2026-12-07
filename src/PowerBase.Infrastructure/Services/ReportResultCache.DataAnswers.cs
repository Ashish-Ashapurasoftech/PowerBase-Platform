using System.Security.Cryptography;
using System.Text;
using Dapper;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Infrastructure.Diagnostics;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// The <see cref="IDataAnswerCache"/> side of the report result cache: the same lookup, the same store, only the question is not a report.
/// A (kind, subject) pair takes the place of the report id in the keys, as a Guid worked out from both (so no key can meet a real report's).
/// </summary>
public sealed partial class ReportResultCache : IDataAnswerCache
{
    public async Task<ReportResultLookup> LookupAsync(string kind, Guid subjectPublicId, string question, string shape, CancellationToken ct = default)
    {
        if (!On || QueryContext.TenantId <= 0 || QueryContext.UserId <= 0) return ReportResultLookup.None;
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _downUntilTicks)) { CacheMetrics.ResultCache("skip-down"); return ReportResultLookup.None; }

        var stamp = await _metadata.VersionStampAsync(QueryContext.TenantId);
        if (stamp is null) { CacheMetrics.ResultCache("skip-versions"); return ReportResultLookup.None; }

        var subject = SubjectId(kind, subjectPublicId);
        if (TableScopeActive)
        {
            var scoped = await LookupByTablesAsync(subject, question, shape, stamp, ct);
            if (scoped is not null) return scoped;
            // Fall back to tenant scope if the database cannot report per-table write times (as the reports do).
        }

        (long Dbts, bool Quiet) version;
        await using (var connection = await OpenConnectionAsync(ct))
            version = await connection.QuerySingleAsync<(long, bool)>(new CommandDefinition(DataVersionSql, cancellationToken: ct));
        if (!version.Quiet) { CacheMetrics.ResultCache("skip-write-open"); return ReportResultLookup.None; }

        return await ReadBodyAsync(KeyFor(QueryContext.TenantId, QueryContext.UserId, stamp, version.Dbts, subject, question), null, null, ct);
    }

    /// <summary>The Guid that stands for "this kind of answer about this subject" in the keys (the slot a report id takes for reports).</summary>
    internal static Guid SubjectId(string kind, Guid subjectPublicId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"data-answer\u0001{kind}\u0001{subjectPublicId:N}"))[..16]);
}
