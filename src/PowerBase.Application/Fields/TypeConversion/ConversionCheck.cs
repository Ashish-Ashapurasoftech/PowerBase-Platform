namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>How a field's data moves when its type changes. See docs/field-type-conversion.md.</summary>
public enum ConversionKind
{
    /// <summary>Every stored value is re-typed by <see cref="FieldValueConverter"/>.</summary>
    ScalarToScalar,
    /// <summary>Number ↔ Currency ↔ Percent ↔ Rating — same column, Percent rescaled ×/÷100 (the existing Display-As switch).</summary>
    NumericFamily,
    /// <summary>Evaluated formula values are converted and stored; the expression is discarded.</summary>
    FormulaToScalar,
    /// <summary>Stored data is discarded; settings reset to defaults (no old expression restored).</summary>
    ScalarToFormula,
    /// <summary>No stored data; the expression is kept and recompiled against the new result type.</summary>
    FormulaToFormula,
    /// <summary>A Lookup / Summary / Report Link's computed values are frozen into a new stored column.</summary>
    ComputedToScalar,
    /// <summary>A Lookup / Summary / Report Link becomes a formula: no values kept, empty expression.</summary>
    ComputedToFormula,
    /// <summary>A Reference becomes a formula returning its parent's key; the relationship is kept.</summary>
    ReferenceToFormula,
    /// <summary>A Reference becomes another regular type that fits its parent's key; the relationship is kept and only the field's type label changes.</summary>
    ReferenceRetype,
    /// <summary>A Reference becomes a type that doesn't fit its parent's key (or a Report Link / Multi-select): the relationship is kept but the field no longer links.
    /// Each record keeps its parent's key value, converted by the normal value rules.</summary>
    ReferenceUnlink,
    /// <summary>A Reference becomes a formula type that doesn't fit its parent's key: unlinked, with an empty formula.</summary>
    ReferenceUnlinkToFormula,
    /// <summary>An unlinked reference field becomes a type that fits the parent's key: each value is matched to a parent again and the field links.</summary>
    ReferenceRelink,
    /// <summary>Any field becomes a Report Link: it has no column, so stored values are discarded and the link's settings come from the request.</summary>
    ToReportLink,
    /// <summary>A regular field (stored or formula) becomes a Lookup of the same type through one of its table's linked relationships
    /// (Quickbase "Lookup - &lt;type&gt;"): its column is dropped and the lookup's settings come from the request.</summary>
    ToLookup,
}

/// <summary>How much existing data the conversion can lose — drives the warning shown before Change Type.</summary>
public enum DataLossLevel
{
    /// <summary>Every value survives (e.g. anything → Text, Date → DateTime).</summary>
    None,
    /// <summary>Values that don't fit the new type become blank.</summary>
    Possible,
    /// <summary>All existing values are discarded (→ File, Scalar → Formula).</summary>
    Destructive,
}

/// <summary>Result of asking the matrix whether <see cref="SourceTypeCode"/> may become <see cref="TargetTypeCode"/>.</summary>
public sealed record ConversionCheck(
    string SourceTypeCode,
    string TargetTypeCode,
    bool IsAllowed,
    ConversionKind? Kind,
    DataLossLevel? Loss,
    string? BlockedReason)
{
    public static ConversionCheck Blocked(string source, string target, string reason) =>
        new(source, target, false, null, null, reason);

    public static ConversionCheck Allowed(string source, string target, ConversionKind kind, DataLossLevel loss) =>
        new(source, target, true, kind, loss, null);
}

/// <summary>The relationship-field kind a field is (None for every other type).</summary>
/// <remarks><c>UnlinkedReference</c> is a field of another type that is still some relationship's reference field (the relationship's
/// reference was changed to a type that doesn't link).</remarks>
public enum RelationshipRole { None, Lookup, Summary, ReportLink, Reference, UnlinkedReference }

/// <summary>Facts about the field (not its type) that restrict which targets are allowed.</summary>
/// <param name="IsSystemField">Record ID#, Date Created, … — never convertible.</param>
/// <param name="IsRelationshipKey">The field is a parent table's key / display key — only key-eligible targets.</param>
/// <param name="IsUniqueLocked">The field is unique and a key (RelationshipKeyRules) — only targets that can be unique.</param>
/// <param name="Role">Lookup / Summary / Report Link / Reference, which have their own conversion rules.</param>
/// <param name="ValueTypeCode">The type of value a Lookup / Summary / Report Link holds (drives data loss).</param>
/// <param name="ReferenceKeyTypeCode">A Reference's parent key type (RecordId counts as Number).</param>
/// <param name="RoleBlockedReason">When set, the relationship field can't change type, for this reason.</param>
/// <param name="ValueSourceSettingsJson">A Lookup's root source field's settings (or a Report Link's source field's):
/// the display options its values are read with (e.g. a Duration's unit), not the relationship field's own settings.</param>
/// <param name="CanBecomeLookup">The field's table is the child of a linked relationship whose parent has a field of the same type
/// (LookupTargetSources), so "Lookup" may be offered.</param>
/// <param name="LookupBlockedReason">Why "Lookup" can't be offered when <paramref name="CanBecomeLookup"/> is false.</param>
public sealed record FieldConversionConstraints(
    bool IsSystemField = false,
    bool IsRelationshipKey = false,
    bool IsUniqueLocked = false,
    RelationshipRole Role = RelationshipRole.None,
    string? ValueTypeCode = null,
    string? ReferenceKeyTypeCode = null,
    string? RoleBlockedReason = null,
    string? ValueSourceSettingsJson = null,
    bool CanBecomeLookup = false,
    string? LookupBlockedReason = null)
{
    public static readonly FieldConversionConstraints None = new();
}
