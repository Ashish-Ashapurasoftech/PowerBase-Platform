using PowerBase.Domain.Entities;

namespace PowerBase.Application.Common.Interfaces;

public interface IFormRepository
{
    Task<Form> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<long> GetAppIdByPublicIdAsync(Guid formPublicId, CancellationToken ct = default);
    /// <summary>The internal AppTable id the form belongs to, or null if the form is missing.</summary>
    Task<long?> GetTableIdByFormIdAsync(long formId, CancellationToken ct = default);
    Task<IReadOnlyList<Form>> ListByTableAsync(Guid tablePublicId, CancellationToken ct = default);
    Task<(long Id, Guid PublicId)> CreateAsync(Form form, CancellationToken ct = default);
    Task<int> UpdateSettingsAsync(Guid publicId, string name, bool autoAddNewFields, bool showBuiltInFields,
        string saveOptions, byte[] rowVersion, bool? isQuickPeekForm = null, bool? isQuickPeekDefault = null, CancellationToken ct = default);
    Task<int> DeleteAsync(Guid publicId, CancellationToken ct = default);
    /// <summary>The record picker choice of one form element, by the element's PublicId; null when it does not exist.</summary>
    Task<PowerBase.Application.Common.Models.RecordPickerElementDto?> GetRecordPickerElementAsync(Guid elementPublicId, CancellationToken ct = default);
    Task<IReadOnlyList<FormSection>> GetLayoutAsync(long formId, CancellationToken ct = default);
    Task<IReadOnlyList<FormPage>> GetPagesAsync(long formId, CancellationToken ct = default);

    /// <summary>Replaces a form's entire layout (pages + sections + blocks + elements) in one
    /// transaction, and updates the form-level page-nav/theme settings alongside it — pages are
    /// part of the layout, not a separate endpoint. <paramref name="sectionPageLinks"/> and
    /// <paramref name="elementPageLinks"/> map a section/element (by reference, matching the
    /// instances inside <paramref name="sections"/>) to the PublicId of the page it belongs to,
    /// resolved against the freshly-(re)inserted <paramref name="pages"/> in the same transaction.</summary>
    Task SaveLayoutAsync(
        long formId,
        IReadOnlyList<FormSection> sections,
        IReadOnlyList<FormPage>? pages = null,
        string? pageNavMode = null,
        bool? alwaysTabsOnView = null,
        string? themeJson = null,
        IReadOnlyDictionary<FormSection, Guid>? sectionPageLinks = null,
        IReadOnlyDictionary<FormElement, Guid>? elementPageLinks = null,
        CancellationToken ct = default);
    Task AppendFieldToLastSectionAsync(long formId, int fieldFid, CancellationToken ct = default);
    /// <summary>Appends one fully-built section (with its blocks and elements) after the form's last
    /// section, on the same page as that section, without touching any existing layout row.</summary>
    Task AppendSectionAsync(long formId, FormSection section, CancellationToken ct = default);
    /// <summary>Removes every Report form element (on any form) that points at the given report. Rule actions
    /// aimed at such an element are cleared first.</summary>
    Task DeleteReportElementsAsync(Guid reportPublicId, CancellationToken ct = default);
    /// <summary>Copies a form's layout and pages. <c>Map</c> pairs each section, block, element and page of the
    /// original with its copy, so the original's rules can be copied onto the new form.</summary>
    Task<(long Id, Guid PublicId, PowerBase.Application.Forms.FormCopyIdMap Map)> DuplicateAsync(Guid sourcePublicId, string newName, long userId, CancellationToken ct = default);
    Task SetDefaultAsync(Guid tablePublicId, Guid formPublicId, CancellationToken ct = default);
    /// <summary>Flags/un-flags one form as a Quick Peek form. Non-exclusive: other forms on the
    /// table keep their own flag.</summary>
    Task SetQuickPeekFormAsync(Guid formPublicId, bool enabled, CancellationToken ct = default);
    /// <summary>Makes this form the table's default Quick Peek form (flagging it and clearing the
    /// previous default). A no-op if it already is the default.</summary>
    Task SetQuickPeekDefaultAsync(Guid formPublicId, CancellationToken ct = default);
    /// <summary>The table's default Quick Peek form (IsQuickPeekDefault), or null if none.</summary>
    Task<Form?> GetQuickPeekFormAsync(Guid tablePublicId, CancellationToken ct = default);
    Task<IReadOnlyList<(Guid? RolePublicId, Guid? EditFormPublicId, Guid? AddFormPublicId, Guid? ViewFormPublicId)>> GetRoleFormOverridesAsync(Guid tablePublicId, CancellationToken ct = default);
    Task UpdateRoleFormOverridesAsync(Guid tablePublicId, IEnumerable<(Guid? RolePublicId, Guid? EditFormPublicId, Guid? AddFormPublicId, Guid? ViewFormPublicId)> overrides, CancellationToken ct = default);
}
