using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Application.Forms;

namespace PowerBase.Application.Forms.Queries.ResolveForm;

/// <param name="FormId">Explicit form (the record page's <c>?dfid=</c>, as in Quickbase): wins over the report and
/// role forms when it is a form of this table; otherwise ignored and the normal resolution applies.</param>
public record ResolveFormQuery(Guid TableId, string Mode, Guid? ReportId, Guid? FormId = null);

public class ResolveFormQueryHandler
{
    private readonly IFormRepository _formRepo;
    private readonly IReportRepository _reportRepo;
    private readonly IAppUserRepository _appUserRepo;
    private readonly IQueryContext _queryContext;

    public ResolveFormQueryHandler(IFormRepository formRepo, IReportRepository reportRepo, IAppUserRepository appUserRepo, IQueryContext queryContext)
    {
        _formRepo = formRepo;
        _reportRepo = reportRepo;
        _appUserRepo = appUserRepo;
        _queryContext = queryContext;
    }

    public async Task<FormDetail?> HandleAsync(ResolveFormQuery request, CancellationToken ct)
    {
        // Shared with the save-time rule check (FormRuleServerValidator), so the form shown here is the form whose rules a save checks.
        var form = await FormPicker.PickAsync(request.TableId, appId: null, request.Mode, request.ReportId, request.FormId,
            _queryContext.UserId, _formRepo, _reportRepo, _appUserRepo, ct);
        return form == null ? null : MapToDetail(form);
    }

    private static FormDetail MapToDetail(Form f) => new()
    {
        Id               = f.PublicId,
        Name             = f.Name,
        IsDefault        = f.IsDefault,
        AutoAddNewFields = f.AutoAddNewFields,
        ShowBuiltInFields = f.ShowBuiltInFields,
        SaveOptions      = f.SaveOptions,
        DisplayOrder     = f.DisplayOrder,
        CreatedOn        = f.CreatedOn,
        RowVersion       = f.RowVersion,
    };
}
