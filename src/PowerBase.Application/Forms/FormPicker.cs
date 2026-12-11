using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Forms;

/// <summary>
/// Picks the form a user gets for a table in a mode (add / edit / view). The record page shows this form
/// (ResolveFormQuery), and a save checks only this form's Require / Prevent save rules (FormRuleServerValidator),
/// so the page and the server always agree on which rules apply. Order:
/// 1. an explicit form (the page's <c>?dfid=</c>), when it is a form of this table;
/// 2. the report's own form (the page's <c>?reportId=</c>), when that report has one;
/// 3. the user's role form for the mode, then the "Everyone" form for the mode (view falls back to the edit form);
/// 4. the table's default form, else its first form.
/// </summary>
public static class FormPicker
{
    public static async Task<Form?> PickAsync(
        Guid tablePublicId,
        long? appId,
        string mode,
        Guid? reportId,
        Guid? formId,
        long userId,
        IFormRepository formRepo,
        IReportRepository? reportRepo,
        IAppUserRepository appUserRepo,
        CancellationToken ct)
    {
        var forms = await formRepo.ListByTableAsync(tablePublicId, ct);
        if (forms is null || forms.Count == 0) return null;

        // 1. Explicit form (?dfid=) — only a form of this table counts.
        if (formId.HasValue)
        {
            var explicitForm = forms.FirstOrDefault(f => f.PublicId == formId.Value);
            if (explicitForm != null) return explicitForm;
        }

        // 2. The report's own form. Only a form of this table counts, so a report of another table changes nothing.
        if (reportId.HasValue && reportRepo != null)
        {
            try
            {
                var report = await reportRepo.GetByPublicIdAsync(reportId.Value, ct);
                if (report?.ViewEditFormId is long reportFormId)
                {
                    var reportForm = forms.FirstOrDefault(f => f.Id == reportFormId);
                    if (reportForm != null) return reportForm;
                }
            }
            catch
            {
                // Report not found: ignore it.
            }
        }

        // 3. Role form for the mode: the user's role first, then "Everyone" (RolePublicId null).
        var roleOverrides = await formRepo.GetRoleFormOverridesAsync(tablePublicId, ct)
            ?? Array.Empty<(Guid? RolePublicId, Guid? EditFormPublicId, Guid? AddFormPublicId, Guid? ViewFormPublicId)>();
        Guid? userRoleId = null;
        try
        {
            var resolvedAppId = appId ?? await formRepo.GetAppIdByPublicIdAsync(forms[0].PublicId, ct);
            userRoleId = await appUserRepo.GetUserRolePublicIdAsync(resolvedAppId, userId, ct);
        }
        catch
        {
            // User not in the app: only the "Everyone" form can apply.
        }

        var normalizedMode = (mode ?? "").ToLowerInvariant();
        Guid? Pick((Guid? RolePublicId, Guid? EditFormPublicId, Guid? AddFormPublicId, Guid? ViewFormPublicId) o) => normalizedMode switch
        {
            "view" => o.ViewFormPublicId ?? o.EditFormPublicId,
            "edit" => o.EditFormPublicId,
            _ => o.AddFormPublicId,
        };
        var userRoleOverride = userRoleId.HasValue ? roleOverrides.FirstOrDefault(r => r.RolePublicId == userRoleId.Value) : default;
        var everyoneOverride = roleOverrides.FirstOrDefault(r => r.RolePublicId == null);
        var overrideFormPublicId = Pick(userRoleOverride) ?? Pick(everyoneOverride);
        if (overrideFormPublicId.HasValue)
        {
            var overrideForm = forms.FirstOrDefault(f => f.PublicId == overrideFormPublicId.Value);
            if (overrideForm != null) return overrideForm;
        }

        // 4. Default form, else the first one.
        return forms.FirstOrDefault(f => f.IsDefault) ?? forms.FirstOrDefault();
    }
}
