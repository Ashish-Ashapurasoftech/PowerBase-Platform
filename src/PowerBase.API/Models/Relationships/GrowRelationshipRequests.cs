using PowerBase.Application.Reports;

namespace PowerBase.API.Models.Relationships;

/// <summary>Add lookup fields to an existing relationship's child table.</summary>
public class AddLookupFieldsRequest
{
    public List<LookupSpecRequest> Lookups { get; set; } = new();
}

/// <summary>Add a summary field to an existing relationship's parent table.</summary>
public class AddSummaryFieldRequest
{
    public string Label { get; set; } = string.Empty;
    /// <summary>Count | Exists | Sum | Avg | Min | Max | DistinctCount | CombinedText.</summary>
    public string Function { get; set; } = "Count";
    /// <summary>Child field Fid to aggregate; required for every function except Count/Exists.</summary>
    public int? TargetFid { get; set; }
    /// <summary>Optional "matching criteria": only summarize child records matching this filter.</summary>
    public FilterGroup? MatchingCriteria { get; set; }

    // ── Combined Text only (ignored for other functions) ──

    /// <summary>Separator between values, e.g. ", ", "\n", " | " (max 10 chars). Null ⇒ ", ".</summary>
    public string? Delimiter { get; set; }
    /// <summary>Child field Fid to order values by; null ⇒ record creation order.</summary>
    public int? SortFid { get; set; }
    /// <summary>Reverse the order (by SortFid, or newest record first when unset).</summary>
    public bool SortDescending { get; set; }
    /// <summary>Include each unique value only once.</summary>
    public bool DistinctValues { get; set; }
}

/// <summary>Edit an existing summary field: same shape as <see cref="AddSummaryFieldRequest"/>, plus
/// an optional reason recorded on the field's version history.</summary>
public class UpdateSummaryFieldRequest : AddSummaryFieldRequest
{
    /// <summary>Why the summary changed (shown in the field's Version History). Optional.</summary>
    public string? CommitMessage { get; set; }
}

/// <summary>Change an existing relationship's display key override (scoped to this relationship only).</summary>
public class UpdateDisplayKeyRequest
{
    /// <summary>Parent field Fid to use as the picker/grid/filter label; 3 or null reverts to Standard key.</summary>
    public int? DisplayKeyFieldFid { get; set; }
}

/// <summary>Choose the relationship's reference proxy (Quickbase's "Proxy field").</summary>
public class UpdateProxyFieldRequest
{
    /// <summary>Fid of a lookup of this relationship or a formula field on the child table; null clears the proxy.</summary>
    public int? ProxyFid { get; set; }
}

/// <summary>Turn "Display as a link to the parent record" on or off for the relationship's reference field or one of
/// its lookup fields (Quickbase's DisplayAsLinkToParent).</summary>
public class UpdateParentLinkRequest
{
    public bool DisplayAsLinkToParent { get; set; }
}

/// <summary>Lookup field options: the Reference field (by its relationship) and the parent Value field a Lookup pulls.</summary>
public class UpdateLookupSourceRequest
{
    /// <summary>PublicId of the relationship whose Reference field the lookup follows (one the table is the child of).</summary>
    public Guid RelationshipId { get; set; }
    /// <summary>Fid of the field on that relationship's parent table whose value is pulled down.</summary>
    public int SourceFid { get; set; }
    /// <summary>Reason recorded on the field's Version History. Optional.</summary>
    public string? CommitMessage { get; set; }
}

/// <summary>Make a Reference calculated by a formula.</summary>
public class UpdateReferenceFormulaRequest
{
    /// <summary>The formula that returns the parent's key, as typed (fields by name). Required.</summary>
    public string? Expression { get; set; }
    /// <summary>The chosen formula type (Formula_Number / Formula_Text / Formula_Date / Formula_DateTime). Null = the parent key's type.</summary>
    public string? TargetTypeCode { get; set; }
    /// <summary>Reason recorded on the field's Version History. Optional.</summary>
    public string? CommitMessage { get; set; }
}

/// <summary>Replace the dependent-dropdown conditions of a relationship's Reference field.</summary>
public class UpdateReferenceFilterRequest
{
    public List<ReferenceFilterConditionRequest> Conditions { get; set; } = new();

    /// <summary>Filter over the PARENT table's fields (same shape as a report's advanced filter). A condition
    /// with valueMode "parentField" compares to the current value of the form field whose Fid is its
    /// valueFieldId. Null/empty clears the tree filter.</summary>
    public FilterGroup? FilterTree { get; set; }

    /// <summary>True switches the filter off (every parent record offered, the conditions kept); false switches it
    /// back on. Null leaves it as it is.</summary>
    public bool? FilterDisabled { get; set; }

    /// <summary>True: while a controlling form field is blank, offer every record instead of none (and allow saving
    /// such a choice). False: offer none until a selection is made. Null leaves it as it is.</summary>
    public bool? ShowAllWhenBlank { get; set; }
}

/// <summary>Junction mode when <see cref="JunctionTableId"/> is set; otherwise direct (<see cref="ParentFid"/>).</summary>
public class ReferenceFilterConditionRequest
{
    /// <summary>Fid of the field on this (child) table whose form value drives the filter.</summary>
    public int FormFid { get; set; }
    public int? ParentFid { get; set; }
    public Guid? JunctionTableId { get; set; }
    public int? JunctionParentFid { get; set; }
    public int? JunctionValueFid { get; set; }
}
