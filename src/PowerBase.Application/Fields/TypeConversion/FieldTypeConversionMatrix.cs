namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>
/// Single source of truth for which field type may change into which, what kind of data move that is,
/// and how much data it can lose. Pure — no repositories; the Change Type preview/execute handlers and the
/// frontend's target dropdown (via the API) both read from here. Rules: docs/field-type-conversion.md.
/// </summary>
public static class FieldTypeConversionMatrix
{
    public static readonly IReadOnlyList<string> SupportedScalarTypes =
    [
        "Text", "TextMultiLine", "RichText", "SingleSelect",
        "Number", "Currency", "Percent", "Rating",
        "Date", "DateTime", "Time", "Duration",
        "Boolean", "Email", "Phone", "Url", "File", "User",
        "MultiSelect",
    ];

    /// <summary>Types a field can become but never be changed from (their values are lists, not scalars).</summary>
    public static readonly IReadOnlySet<string> TargetOnlyTypes =
        new HashSet<string>(StringComparer.Ordinal) { "MultiSelect" };

    /// <summary>Each supported formula type and the scalar type its evaluated value behaves like.</summary>
    private static readonly IReadOnlyDictionary<string, string> FormulaScalarTwins = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Formula_Text"] = "Text",
        ["Formula_Number"] = "Number",
        ["Formula_Date"] = "Date",
        ["Formula_DateTime"] = "DateTime",
        ["Formula_Duration"] = "Duration",
        ["Formula_Bool"] = "Boolean",
        ["Formula_User"] = "User",
        ["Formula_Url"] = "Url",
        ["Formula_Time"] = "Time",
        ["Formula_Phone"] = "Phone",
        ["Formula_Email"] = "Email",
        ["Formula_RichText"] = "RichText",
    };

    public static IReadOnlyCollection<string> SupportedFormulaTypes => (IReadOnlyCollection<string>)FormulaScalarTwins.Keys;

    /// <summary>Types a relationship key field may hold — mirrors SetKeyCommandHandler's eligible list.</summary>
    public static readonly IReadOnlySet<string> KeyEligibleTypes =
        new HashSet<string>(StringComparer.Ordinal) { "Text", "Number", "Currency", "Percent", "Rating", "Date" };

    private static readonly IReadOnlySet<string> NumericFamily =
        new HashSet<string>(StringComparer.Ordinal) { "Number", "Currency", "Percent", "Rating" };

    /// <summary>Scalar pairs (besides → Text) where every value survives.</summary>
    private static readonly IReadOnlySet<(string, string)> LosslessPairs = new HashSet<(string, string)>
    {
        ("Date", "DateTime"),
        ("Email", "Url"), ("Email", "SingleSelect"), ("Url", "SingleSelect"), ("Text", "SingleSelect"),
        ("Boolean", "Number"), ("Boolean", "Currency"), ("Boolean", "Rating"),
        ("Number", "Currency"), ("Currency", "Number"), ("Number", "Rating"), ("Currency", "Rating"),
        ("Number", "Percent"), ("Currency", "Percent"), ("Percent", "Number"), ("Percent", "Currency"),
    };

    public static bool IsFormula(string typeCode) => FormulaScalarTwins.ContainsKey(typeCode);

    /// <summary>A formula has no column to index; every other type follows the field page's capability matrix.</summary>
    public static bool CanBeUnique(string typeCode) =>
        !IsFormula(typeCode) && FieldGeneralSettingsCapability.Resolve(typeCode, null)?.Unique != false;

    public static bool IsSupported(string typeCode) =>
        IsFormula(typeCode) || SupportedScalarTypes.Contains(typeCode, StringComparer.Ordinal);

    /// <summary>The scalar type whose value rules apply to <paramref name="typeCode"/>'s values
    /// (itself for scalars, the twin for formulas).</summary>
    public static string ValueTypeOf(string typeCode) =>
        FormulaScalarTwins.TryGetValue(typeCode, out var twin) ? twin : typeCode;

    private const string KeyBlockedMessage = "This field is a relationship key; it can only become Text, Numeric, Currency, Percent, Rating or Date.";
    private const string UniqueBlockedMessage = "This field is a key and must stay unique; a field of this type can't be unique.";

    /// <summary>Report Link is only ever a target: it needs a table and field to match, supplied with the request.</summary>
    public const string ReportLinkTypeCode = "ReportLink";

    /// <summary>Why a Multi-select Text field can't change type (PowerBase can't convert its list values back to a scalar, as in Quickbase).</summary>
    public const string MultiSelectSourceMessage = "You can't change the type of a Multi-select Text field";

    /// <summary>Lookup is only ever a target ("Lookup - &lt;type&gt;"): the relationship and parent field come with the request.</summary>
    public const string LookupTypeCode = "Lookup";

    public static IReadOnlyList<string> AllSupportedTypes { get; } =
        [.. SupportedScalarTypes, .. FormulaScalarTwins.Keys, ReportLinkTypeCode, LookupTypeCode];

    /// <summary>Every target <paramref name="sourceTypeCode"/> may change into, in dropdown order, with its check.</summary>
    public static IReadOnlyList<ConversionCheck> GetAllowedTargets(string sourceTypeCode, FieldConversionConstraints? constraints = null) =>
        AllSupportedTypes
            .Select(target => Check(sourceTypeCode, target, constraints))
            .Where(c => c.IsAllowed)
            .ToList();

    public static ConversionCheck Check(string sourceTypeCode, string targetTypeCode, FieldConversionConstraints? constraints = null)
    {
        constraints ??= FieldConversionConstraints.None;

        if (constraints.IsSystemField)
            return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode, "System fields can't change type.");
        if (sourceTypeCode == "MultiSelect")
            return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode, MultiSelectSourceMessage);
        if (targetTypeCode == LookupTypeCode)
            return CheckToLookup(sourceTypeCode, constraints);
        if (constraints.Role == RelationshipRole.UnlinkedReference)
        {
            if (CheckUnlinkedReference(sourceTypeCode, targetTypeCode, constraints) is { } unlinked) return unlinked;
        }
        else if (constraints.Role != RelationshipRole.None)
            return CheckRelationshipRole(sourceTypeCode, targetTypeCode, constraints);
        if (!IsSupported(sourceTypeCode))
            return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode, $"Changing the type of a {sourceTypeCode} field isn't supported.");
        if (targetTypeCode == ReportLinkTypeCode)
        {
            if (constraints.IsRelationshipKey)
                return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode,
                    "This field is a relationship key; it can only become Text, Numeric, Currency, Percent, Rating or Date.");
            if (constraints.IsUniqueLocked)
                return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode,
                    "This field is a key and must stay unique; a field of this type can't be unique.");
            return ConversionCheck.Allowed(sourceTypeCode, targetTypeCode, ConversionKind.ToReportLink, DataLossLevel.Destructive);
        }
        if (!IsSupported(targetTypeCode))
            return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode, $"Changing a field to {targetTypeCode} isn't supported.");
        if (sourceTypeCode == targetTypeCode)
            return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode, "The field already has this type.");
        if (constraints.IsRelationshipKey && !KeyEligibleTypes.Contains(targetTypeCode))
            return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode,
                "This field is a relationship key; it can only become Text, Numeric, Currency, Percent, Rating or Date.");
        if (constraints.IsUniqueLocked && !CanBeUnique(targetTypeCode))
            return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode,
                "This field is a key and must stay unique; a field of this type can't be unique.");

        var sourceIsFormula = IsFormula(sourceTypeCode);
        var targetIsFormula = IsFormula(targetTypeCode);

        if (sourceIsFormula && targetIsFormula)
            return ConversionCheck.Allowed(sourceTypeCode, targetTypeCode, ConversionKind.FormulaToFormula, DataLossLevel.None);
        if (targetIsFormula)
            return ConversionCheck.Allowed(sourceTypeCode, targetTypeCode, ConversionKind.ScalarToFormula, DataLossLevel.Destructive);

        // As a source, File converts through its file names; nothing evaluates into a File.
        if (sourceIsFormula && targetTypeCode == "File")
            return ConversionCheck.Blocked(sourceTypeCode, targetTypeCode, "A formula can't become a File Attachment field.");

        if (sourceIsFormula)
            return ConversionCheck.Allowed(sourceTypeCode, targetTypeCode, ConversionKind.FormulaToScalar,
                LossFor(ValueTypeOf(sourceTypeCode), targetTypeCode));

        var kind = NumericFamily.Contains(sourceTypeCode) && NumericFamily.Contains(targetTypeCode)
            ? ConversionKind.NumericFamily
            : ConversionKind.ScalarToScalar;
        return ConversionCheck.Allowed(sourceTypeCode, targetTypeCode, kind, LossFor(sourceTypeCode, targetTypeCode));
    }

    /// <summary>A regular field (stored or formula) becoming a Lookup of the same type (spec 2026-12-09-change-type-to-lookup §5.1).
    /// Relationship fields, keys and fields whose table has no same-type parent field to look up are refused.</summary>
    private static ConversionCheck CheckToLookup(string source, FieldConversionConstraints c)
    {
        var reason = c.Role switch
        {
            RelationshipRole.Reference or RelationshipRole.UnlinkedReference => "A relationship's reference field can't become a lookup.",
            RelationshipRole.Lookup => "The field already has this type.",
            RelationshipRole.Summary or RelationshipRole.ReportLink => "A summary or report link field can't become a lookup.",
            _ when !IsSupported(source) => $"Changing the type of a {source} field isn't supported.",
            _ when c.IsRelationshipKey => "This field is a relationship key; it can't become a lookup.",
            _ when c.IsUniqueLocked => UniqueBlockedMessage,
            _ when !c.CanBecomeLookup => c.LookupBlockedReason ?? LookupTargetSources.NoRelationshipMessage,
            _ => null,
        };
        return reason is null
            ? ConversionCheck.Allowed(source, LookupTypeCode, ConversionKind.ToLookup, DataLossLevel.Destructive)
            : ConversionCheck.Blocked(source, LookupTypeCode, reason);
    }

    /// <summary>The check for an unlinked reference field (a plain field that is still a relationship's reference): a type that fits the
    /// parent's key links it again; any other type is an ordinary Change Type (null — the caller carries on with the regular rules).</summary>
    private static ConversionCheck? CheckUnlinkedReference(string source, string target, FieldConversionConstraints c)
    {
        if (c.RoleBlockedReason is { } reason) return ConversionCheck.Blocked(source, target, reason);

        if (ReferenceTypeFit.Fits(c.ReferenceKeyTypeCode ?? "Text", target))
        {
            // Linking again (or a formula) makes the field a Reference / formula: neither can be a relationship key or stay unique.
            if (c.IsRelationshipKey)
                return ConversionCheck.Blocked(source, target, KeyBlockedMessage);
            if (c.IsUniqueLocked)
                return ConversionCheck.Blocked(source, target, UniqueBlockedMessage);
            return ConversionCheck.Allowed(source, target,
                IsFormula(target) ? ConversionKind.ReferenceToFormula : ConversionKind.ReferenceRelink, DataLossLevel.Possible);
        }

        // A Report Link holds no stored values, but (as in Quickbase) it can still become any type: a regular type is a new empty
        // column that stays unlinked, a formula type an empty formula. The ordinary rules don't take a Report Link as a source.
        if (source == ReportLinkTypeCode)
        {
            if (target == ReportLinkTypeCode)
                return ConversionCheck.Blocked(source, target, "The field already has this type.");
            if (!IsSupported(target))
                return ConversionCheck.Blocked(source, target, $"Changing a field to {target} isn't supported.");
            if (c.IsRelationshipKey && !KeyEligibleTypes.Contains(target))
                return ConversionCheck.Blocked(source, target, KeyBlockedMessage);
            if (c.IsUniqueLocked && !CanBeUnique(target))
                return ConversionCheck.Blocked(source, target, UniqueBlockedMessage);
            return ConversionCheck.Allowed(source, target,
                IsFormula(target) ? ConversionKind.ReferenceUnlinkToFormula : ConversionKind.ReferenceUnlink, DataLossLevel.Possible);
        }
        return null;
    }

    private static ConversionCheck CheckRelationshipRole(string source, string target, FieldConversionConstraints c)
    {
        if (c.RoleBlockedReason is { } reason) return ConversionCheck.Blocked(source, target, reason);

        if (c.Role == RelationshipRole.Reference)
        {
            // A type that fits the parent's key keeps the link; any other type (a Report Link and Multi-select Text included) unlinks it.
            var fits = ReferenceTypeFit.Fits(c.ReferenceKeyTypeCode ?? "Text", target);
            var kind = (fits, IsFormula(target)) switch
            {
                (true, true) => ConversionKind.ReferenceToFormula,
                (true, false) => ConversionKind.ReferenceRetype,
                (false, true) => ConversionKind.ReferenceUnlinkToFormula,
                _ => ConversionKind.ReferenceUnlink,
            };
            return ConversionCheck.Allowed(source, target, kind, fits && !IsFormula(target) ? DataLossLevel.None : DataLossLevel.Possible);
        }

        if (target == ReportLinkTypeCode && c.Role == RelationshipRole.ReportLink)
            return ConversionCheck.Blocked(source, target, "The field already has this type.");
        if (target != ReportLinkTypeCode && !IsSupported(target))
            return ConversionCheck.Blocked(source, target, $"Changing a field to {target} isn't supported.");

        // A Lookup / Summary / Report Link that is a relationship key (or a key that must stay unique) keeps the same
        // limits as any other key field. A Report Link has no column, so it can be neither.
        if (c.IsRelationshipKey && (target == ReportLinkTypeCode || !KeyEligibleTypes.Contains(target)))
            return ConversionCheck.Blocked(source, target,
                "This field is a relationship key; it can only become Text, Numeric, Currency, Percent, Rating or Date.");
        if (c.IsUniqueLocked && (target == ReportLinkTypeCode || !CanBeUnique(target)))
            return ConversionCheck.Blocked(source, target,
                "This field is a key and must stay unique; a field of this type can't be unique.");

        if (target == ReportLinkTypeCode)
            return ConversionCheck.Allowed(source, target, ConversionKind.ToReportLink, DataLossLevel.Destructive);
        // Like a formula, a computed value can't be frozen into a file.
        if (target == "File")
            return ConversionCheck.Blocked(source, target, "A lookup, summary or report link can't become a File Attachment field.");
        if (IsFormula(target))
            return ConversionCheck.Allowed(source, target, ConversionKind.ComputedToFormula, DataLossLevel.Destructive);
        return ConversionCheck.Allowed(source, target, ConversionKind.ComputedToScalar, LossFor(c.ValueTypeCode ?? "Text", target));
    }

    private static DataLossLevel LossFor(string valueType, string target)
    {
        if (target == "File") return DataLossLevel.Destructive;
        if (target == "MultiSelect") return DataLossLevel.None;        // all text is kept as items
        if (valueType == target) return DataLossLevel.None;           // formula → its own scalar twin
        if (target is "Text" or "TextMultiLine" or "RichText") return DataLossLevel.None;
        return LosslessPairs.Contains((valueType, target)) ? DataLossLevel.None : DataLossLevel.Possible;
    }
}
