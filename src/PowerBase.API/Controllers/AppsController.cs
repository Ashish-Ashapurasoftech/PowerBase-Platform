using Microsoft.AspNetCore.Mvc;
using PowerBase.API.Attributes;
using PowerBase.Application.Common.Interfaces;
using PowerBase.API.Models;
using PowerBase.API.Models.Apps;
using PowerBase.Application.Apps.Commands.BulkDeleteApps;
using PowerBase.Application.Apps.Commands.ChangeAppTimeZone;
using PowerBase.Application.Apps.Commands.CreateApp;
using PowerBase.Application.Apps.Commands.DeleteApp;
using PowerBase.Application.Apps.Commands.UpdateApp;
using PowerBase.Application.Apps.Queries.GetApp;
using PowerBase.Application.Apps.Queries.ListApps;
using PowerBase.Application.Reports.Queries.GetRolesReportsMatrix;
using PowerBase.Application.Reports.Commands.UpdateReportVisibilityMatrix;
using PowerBase.Application.Common.Models;
using PowerBase.Domain.Constants;
using PowerBase.Domain.ValueObjects;
using System.Text.Json;
using PowerBase.Application.Apps.Queries.GetAppStorageUsage;

namespace PowerBase.API.Controllers;

[ApiController]
[Route("apps")]
public class AppsController : ControllerBase
{
    private readonly CreateAppCommandHandler _createHandler;
    private readonly UpdateAppCommandHandler _updateHandler;
    private readonly ChangeAppTimeZoneCommandHandler _changeTimeZoneHandler;
    private readonly DeleteAppCommandHandler _deleteHandler;
    private readonly BulkDeleteAppsCommandHandler _bulkDeleteHandler;
    private readonly GetAppQueryHandler _getHandler;
    private readonly ListAppsQueryHandler _listHandler;
    private readonly PowerBase.Application.Apps.Queries.GetAppPermissions.GetAppPermissionsQueryHandler _getPermissionsHandler;
    private readonly PowerBase.Application.Apps.Queries.GetMyAppRoles.GetMyAppRolesQueryHandler _getMyRolesHandler;
    private readonly GetRolesReportsMatrixQueryHandler _getRolesReportsMatrixHandler;
    private readonly UpdateReportVisibilityMatrixCommandHandler _updateReportVisibilityMatrixHandler;
    private readonly GetAppStorageUsageQueryHandler _getStorageUsageHandler;
    private readonly IAppRepository _appRepo;
    private readonly IQueryContext _queryContext;

    public AppsController(
        CreateAppCommandHandler createHandler,
        UpdateAppCommandHandler updateHandler,
        ChangeAppTimeZoneCommandHandler changeTimeZoneHandler,
        DeleteAppCommandHandler deleteHandler,
        BulkDeleteAppsCommandHandler bulkDeleteHandler,
        GetAppQueryHandler getHandler,
        ListAppsQueryHandler listHandler,
        PowerBase.Application.Apps.Queries.GetAppPermissions.GetAppPermissionsQueryHandler getPermissionsHandler,
        PowerBase.Application.Apps.Queries.GetMyAppRoles.GetMyAppRolesQueryHandler getMyRolesHandler,
        GetRolesReportsMatrixQueryHandler getRolesReportsMatrixHandler,
        UpdateReportVisibilityMatrixCommandHandler updateReportVisibilityMatrixHandler,
        GetAppStorageUsageQueryHandler getStorageUsageHandler,
        IAppRepository appRepo,
        IQueryContext queryContext)
    {
        _createHandler = createHandler;
        _updateHandler = updateHandler;
        _changeTimeZoneHandler = changeTimeZoneHandler;
        _deleteHandler = deleteHandler;
        _bulkDeleteHandler = bulkDeleteHandler;
        _getHandler = getHandler;
        _listHandler = listHandler;
        _getPermissionsHandler = getPermissionsHandler;
        _getMyRolesHandler = getMyRolesHandler;
        _getRolesReportsMatrixHandler = getRolesReportsMatrixHandler;
        _updateReportVisibilityMatrixHandler = updateReportVisibilityMatrixHandler;
        _getStorageUsageHandler = getStorageUsageHandler;
        _appRepo = appRepo;
        _queryContext = queryContext;
    }

    /// <summary>Create a new app for the current tenant.</summary>
    [HttpPost]
    [RequirePermission(PermissionCodes.AppsCreate)]
    [ProducesResponseType(typeof(ApiResponse<AppResponse>), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Create([FromBody] CreateAppRequest request, CancellationToken ct)
    {
        var command = new CreateAppCommand(
            request.Name,
            request.Description,
            request.Icon,
            request.Color,
            request.Tables.Select(t => new TableSpec(
                t.Name,
                t.SingularLabel,
                t.PluralLabel,
                t.Icon,
                t.Description,
                t.Config,
                t.Fields?.Select(f => new AppFieldSpec(f.Label, f.TypeCode, f.Settings, f.IsEncrypted)).ToList())).ToList(),
            request.IsEncrypted);
        var result = await _createHandler.HandleAsync(command, ct);
        var response = MapToAppResponse(result);
        return StatusCode(StatusCodes.Status201Created, new ApiResponse<AppResponse>(response));
    }

    /// <summary>List all apps for the current tenant.</summary>
    [HttpGet]
    [RequirePermission(PermissionCodes.AppsRead)]
    [ProducesResponseType(typeof(ApiListResponse<AppListItemResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> List([FromQuery] int page = 1, [FromQuery] int pageSize = 20, [FromQuery] string? sortField = null, [FromQuery] string sortOrder = "asc", CancellationToken ct = default)
    {
        var result = await _listHandler.HandleAsync(new ListAppsQuery(page, pageSize, null, sortField, IsDescending(sortOrder)), ct);
        var items = result.Items.Select(MapToAppListItem).ToList();
        return Ok(new ApiListResponse<AppListItemResponse>(items, result.Total, result.Page, result.PageSize));
    }

    private static bool IsDescending(string? sortOrder) =>
        string.Equals(sortOrder, "desc", StringComparison.OrdinalIgnoreCase);

    /// <summary>Search apps by name for the current tenant.</summary>
    [HttpGet("search")]
    [RequirePermission(PermissionCodes.AppsRead)]
    [ProducesResponseType(typeof(ApiListResponse<AppListItemResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Search([FromQuery] string name = "", [FromQuery] int page = 1, [FromQuery] int pageSize = 20, [FromQuery] string? sortField = null, [FromQuery] string sortOrder = "asc", CancellationToken ct = default)
    {
        // GAP #11: Delegate the name filter directly to the database query handler
        var result = await _listHandler.HandleAsync(new ListAppsQuery(page, pageSize, name, sortField, IsDescending(sortOrder)), ct);
        var items = result.Items.Select(MapToAppListItem).ToList();
        return Ok(new ApiListResponse<AppListItemResponse>(items, result.Total, result.Page, result.PageSize));
    }

    private static readonly string[] ExportColumns =
        ["PublicId", "Name", "Description", "Color", "Icon", "Status", "CreatedOn", "OwnerName"];

    private async Task<IReadOnlyList<PowerBase.Domain.Entities.App>> GetExportItemsAsync(string? name, CancellationToken ct)
    {
        var allItems = await _appRepo.ListAllByUserAsync(_queryContext.UserId, ct);
        if (string.IsNullOrWhiteSpace(name))
            return allItems;

        return allItems
            .Where(a => a.Name.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>Export apps for the current tenant to CSV. Filters by name when <paramref name="name"/> is supplied.</summary>
    [HttpGet("export")]
    [RequirePermission(PermissionCodes.AppsRead)]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Export([FromQuery] string? name = null, CancellationToken ct = default)
    {
        var allItems = await GetExportItemsAsync(name, ct);

        var csvBuilder = new System.Text.StringBuilder();
        csvBuilder.AppendLine(string.Join(",", ExportColumns));

        foreach (var app in allItems)
        {
            csvBuilder.AppendLine(string.Join(",",
                EscapeCsvField(app.PublicId.ToString()),
                EscapeCsvField(app.Name),
                EscapeCsvField(app.Description),
                EscapeCsvField(app.Color),
                EscapeCsvField(app.Icon),
                EscapeCsvField(app.Status),
                EscapeCsvField(app.CreatedOn.ToString("MM-dd-yyyy")),
                EscapeCsvField(app.OwnerName)
            ));
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(csvBuilder.ToString());
        return File(bytes, "text/csv", "apps.csv");
    }

    /// <summary>Export apps for the current tenant to Excel (.xlsx). Filters by name when <paramref name="name"/> is supplied.</summary>
    [HttpGet("export/xlsx")]
    [RequirePermission(PermissionCodes.AppsRead)]
    [ProducesResponseType(typeof(FileResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> ExportXlsx([FromQuery] string? name = null, CancellationToken ct = default)
    {
        var allItems = await GetExportItemsAsync(name, ct);

        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("Apps");

        for (var ci = 0; ci < ExportColumns.Length; ci++)
        {
            var cell = ws.Cell(1, ci + 1);
            cell.Value = ExportColumns[ci];
            cell.Style.Font.Bold = true;
        }

        var row = 2;
        foreach (var app in allItems)
        {
            ws.Cell(row, 1).Value = app.PublicId.ToString();
            ws.Cell(row, 2).Value = app.Name;
            ws.Cell(row, 3).Value = app.Description ?? string.Empty;
            ws.Cell(row, 4).Value = app.Color ?? string.Empty;
            ws.Cell(row, 5).Value = app.Icon ?? string.Empty;
            ws.Cell(row, 6).Value = app.Status;
            ws.Cell(row, 7).Value = app.CreatedOn.ToString("MM-dd-yyyy");
            ws.Cell(row, 8).Value = app.OwnerName ?? string.Empty;
            row++;
        }

        ws.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "apps.xlsx");
    }

    private static string EscapeCsvField(string? field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return string.Empty;
        }

        bool mustQuote = field.Contains(',') || field.Contains('"') || field.Contains('\n') || field.Contains('\r');
        if (mustQuote)
        {
            return $"\"{field.Replace("\"", "\"\"")}\"";
        }

        return field;
    }


    /// <summary>Get a single app by its public ID.</summary>
    [HttpGet("{publicId:guid}")]
    [RequirePermission(PermissionCodes.AppsRead)]
    [ProducesResponseType(typeof(ApiResponse<AppResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid publicId, CancellationToken ct)
    {
        var app = await _getHandler.HandleAsync(new GetAppQuery(publicId), ct);
        return Ok(new ApiResponse<AppResponse>(MapToAppResponse(app)));
    }

    /// <summary>Get dynamic storage usage for the database and files directory of this app.</summary>
    [HttpGet("{publicId:guid}/storage-usage")]
    [RequirePermission(PermissionCodes.AppsRead)]
    [ProducesResponseType(typeof(ApiResponse<AppStorageUsageResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetStorageUsage(Guid publicId, CancellationToken ct)
    {
        var result = await _getStorageUsageHandler.HandleAsync(new GetAppStorageUsageQuery(publicId), ct);
        return Ok(new ApiResponse<AppStorageUsageResult>(result));
    }

    /// <summary>The app was opened: build, in the background, the runtime field cache its reports filter / group on (runtime field cache
    /// plan, P7). Returns at once; does nothing while RuntimeCache:Enabled is off.</summary>
    [HttpPost("{publicId:guid}/runtime-cache/warm")]
    [RequirePermission(PermissionCodes.AppsRead)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> WarmRuntimeCache(Guid publicId,
        [FromServices] PowerBase.Application.RuntimeCache.IRuntimeFieldCacheStore cache,
        [FromServices] PowerBase.Application.RuntimeCache.IRuntimeCacheQueue queue,
        [FromServices] IAppRepository apps, [FromServices] IQueryContext queryContext, CancellationToken ct)
    {
        if (!cache.IsEnabled) return Accepted();
        var app = await apps.GetByPublicIdAsync(publicId, ct);
        queue.Enqueue(new PowerBase.Application.RuntimeCache.RuntimeCacheJob(queryContext.TenantId, queryContext.UserId, app.Id));
        return Accepted();
    }

    /// <summary>Get current user's active permissions for this app.</summary>
    [HttpGet("{publicId:guid}/permissions")]
    [RequirePermission(PermissionCodes.AppsRead)]
    [ProducesResponseType(typeof(ApiResponse<PowerBase.Application.Apps.Queries.GetAppPermissions.AppPermissionsResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetPermissions(Guid publicId,
        [FromServices] PowerBase.Application.Common.Interfaces.IAppPermissionWarmer permissionWarmer, CancellationToken ct)
    {
        var result = await _getPermissionsHandler.HandleAsync(new PowerBase.Application.Apps.Queries.GetAppPermissions.GetAppPermissionsQuery(publicId), ct);
        // Every app entry makes this call: this app only, in the background, load the rest of what the user's permission checks here will
        // read (every table's access, report visibility, navigation) so the next pages are answered from Redis.
        permissionWarmer.QueueWarmUp(publicId);
        return Ok(new ApiResponse<PowerBase.Application.Apps.Queries.GetAppPermissions.AppPermissionsResult>(result));
    }

    /// <summary>Every role name the current user holds in this app (direct + group-derived). Separate
    /// from /permissions, whose single RoleName is read all over the frontend and stays unchanged.</summary>
    [HttpGet("{publicId:guid}/my-roles")]
    [RequirePermission(PermissionCodes.AppsRead)]
    [ProducesResponseType(typeof(ApiResponse<PowerBase.Application.Apps.Queries.GetMyAppRoles.MyAppRolesResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetMyRoles(Guid publicId, CancellationToken ct)
    {
        var result = await _getMyRolesHandler.HandleAsync(new PowerBase.Application.Apps.Queries.GetMyAppRoles.GetMyAppRolesQuery(publicId), ct);
        return Ok(new ApiResponse<PowerBase.Application.Apps.Queries.GetMyAppRoles.MyAppRolesResult>(result));
    }

    /// <summary>Update an app's name, description, icon, or color.</summary>
    [HttpPatch("{publicId:guid}")]
    [RequireAppPermission(PermissionCodes.AppsUpdate, AppAccessResolver.ByAppPublicId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(Guid publicId, [FromBody] UpdateAppRequest request, CancellationToken ct)
    {
        await _updateHandler.HandleAsync(new UpdateAppCommand(publicId, request.Name, request.Description, request.Icon, request.Color, request.Formatting, request.SecurityOptions, request.IsEncrypted), ct);
        return NoContent();
    }

    /// <summary>Change the app's time zone. Stored Date/Time values are instants and do not move; their display, typing and formulas follow
    /// the new zone. App administrators only; the change is audited with the zone before and after.</summary>
    [HttpPut("{publicId:guid}/timezone")]
    [RequireAppPermission(PermissionCodes.AppsUpdate, AppAccessResolver.ByAppPublicId)]
    [ProducesResponseType(typeof(ApiResponse<ChangeAppTimeZoneResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ChangeTimeZone(Guid publicId, [FromBody] ChangeAppTimeZoneRequest request, CancellationToken ct)
    {
        var result = await _changeTimeZoneHandler.HandleAsync(new ChangeAppTimeZoneCommand(publicId, request.TimeZoneId), ct);
        return Ok(new ApiResponse<ChangeAppTimeZoneResponse>(new ChangeAppTimeZoneResponse(result.TimeZoneId, result.PreviousTimeZoneId, result.Changed)));
    }

    /// <summary>Soft-delete an app by its public ID.</summary>
    [HttpDelete("{publicId:guid}")]
    [RequirePermission(PermissionCodes.AppsDelete)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(Guid publicId, CancellationToken ct)
    {
        await _deleteHandler.HandleAsync(new DeleteAppCommand(publicId), ct);
        return NoContent();
    }

    /// <summary>Soft-delete multiple apps by their public IDs.</summary>
    [HttpDelete("bulk")]
    [RequirePermission(PermissionCodes.AppsDelete)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> BulkDelete([FromBody] BulkDeleteAppsRequest request, CancellationToken ct)
    {
        await _bulkDeleteHandler.HandleAsync(new BulkDeleteAppsCommand(request.PublicIds), ct);
        return NoContent();
    }

    /// <summary>Get the roles and reports visibility matrix for this app.</summary>
    [HttpGet("{publicId:guid}/roles-reports-matrix")]
    [RequireAppPermission(PermissionCodes.RolesManage, AppAccessResolver.ByAppPublicId)]
    [ProducesResponseType(typeof(ApiResponse<RolesReportsMatrixResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetRolesReportsMatrix(Guid publicId, CancellationToken ct)
    {
        var result = await _getRolesReportsMatrixHandler.HandleAsync(new GetRolesReportsMatrixQuery(publicId), ct);
        return Ok(new ApiResponse<RolesReportsMatrixResult>(result));
    }

    /// <summary>Update the roles and reports visibility matrix for this app.</summary>
    [HttpPut("{publicId:guid}/roles-reports-matrix")]
    [RequireAppPermission(PermissionCodes.RolesManage, AppAccessResolver.ByAppPublicId)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UpdateRolesReportsMatrix(Guid publicId, [FromBody] UpdateReportVisibilityMatrixRequest request, CancellationToken ct)
    {
        var updates = request.Updates.Select(u => new ReportVisibilityUpdate(u.ReportPublicId, u.Visibility, u.VisibleToRoleIds)).ToList();
        await _updateReportVisibilityMatrixHandler.HandleAsync(new UpdateReportVisibilityMatrixCommand(publicId, updates), ct);
        return NoContent();
    }

    private static AppResponse MapToAppResponse(CreateAppResult result) => new()
    {
        PublicId = result.PublicId,
        Name = result.Name,
        Description = result.Description,
        Icon = result.Icon,
        Color = result.Color,
        Status = result.Status,
        CreatedOn = result.CreatedOn,
        OwnerName = result.OwnerName,
        IsEncrypted = result.IsEncrypted
    };

    private static AppResponse MapToAppResponse(PowerBase.Domain.Entities.App app)
    {
        var formatting = string.IsNullOrEmpty(app.Formatting)
            ? null
            : JsonSerializer.Deserialize<AppFormattingSettings>(app.Formatting, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppFormattingSettings();
        // meta.App.TimeZoneId is the source of truth; the JSON's Date.TimeZone only mirrors it, so a screen reading formatting sees the real zone.
        if (formatting is not null)
        {
            formatting.Date ??= new DateFormatSettings();
            formatting.Date.TimeZone = app.TimeZoneId;
        }

        var security = string.IsNullOrEmpty(app.SecurityOptions)
            ? null
            : JsonSerializer.Deserialize<AppSecurityOptionsSettings>(app.SecurityOptions, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppSecurityOptionsSettings();

        return new AppResponse
        {
            PublicId = app.PublicId,
            Name = app.Name,
            Description = app.Description,
            Icon = app.Icon,
            Color = app.Color,
            Formatting = formatting,
            TimeZoneId = app.TimeZoneId,
            SecurityOptions = security,
            Status = app.Status,
            CreatedOn = app.CreatedOn,
            OwnerName = app.OwnerName,
            IsEncrypted = app.IsEncrypted,
        };
    }

    private static AppListItemResponse MapToAppListItem(AppListItemDto app)
    {
        return new AppListItemResponse
        {
            PublicId = app.PublicId,
            Name = app.Name,
            Description = app.Description,
            Icon = app.Icon,
            Color = app.Color,
            Status = app.Status,
            CreatedOn = app.CreatedOn,
            OwnerName = app.OwnerName,
            IsEncrypted = app.IsEncrypted,
        };
    }
}
