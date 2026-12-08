namespace PowerBase.Application.Records.Queries.GetRecord;

/// <param name="OnlyFids">When set, only these computed fields (and the computed fields they depend on) are projected;
/// stored fields are always read. Null = every visible field, as before.</param>
public record GetRecordQuery(Guid TablePublicId, Guid RecordPublicId, IReadOnlyCollection<long>? OnlyFids = null);
