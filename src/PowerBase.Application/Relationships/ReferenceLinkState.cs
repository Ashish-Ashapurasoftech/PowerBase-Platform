using PowerBase.Domain.Entities;

namespace PowerBase.Application.Relationships;

/// <summary>The one rule for whether a relationship is "linked": its reference field is a live field of type Reference,
/// so its column holds parent row Ids. When the field was converted to another type (Text, Number, ...) the relationship
/// is "unlinked" — the column is plain data and nothing may read it as a parent row Id.</summary>
public static class ReferenceLinkState
{
    /// <summary>The message of the <see cref="PowerBase.Domain.Exceptions.ValidationException"/> a command raises when it needs a linked relationship.</summary>
    public const string UnlinkedMessage = "This relationship's reference field doesn't link (its type doesn't fit the parent's key).";

    public static bool IsLinked(AppField? referenceField) =>
        referenceField is { IsDeleted: false } && referenceField.TypeCode == "Reference";

    /// <summary>Linked when <paramref name="childFields"/> holds a live Reference field with <paramref name="referenceFid"/>;
    /// a missing field is not linked.</summary>
    public static bool IsLinked(IReadOnlyList<AppField> childFields, int referenceFid) =>
        IsLinked(childFields.FirstOrDefault(f => f.Fid == referenceFid));

    /// <summary>True only when <paramref name="childFields"/> holds the reference field and it is not linked. A reference missing from the
    /// list (a partial one) is not "unlinked" — a caller reading from a partial list keeps its earlier behaviour, as the repository's
    /// field lookup does.</summary>
    public static bool IsUnlinked(IReadOnlyList<AppField> childFields, int referenceFid) =>
        childFields.FirstOrDefault(f => f.Fid == referenceFid) is { } field && !IsLinked(field);
}
