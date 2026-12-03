using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Exceptions;
using Microsoft.Extensions.DependencyInjection;

namespace PowerBase.API.Attributes;

public enum AppAccessResolver { ByAppId, ByAppPublicId, ByTableId, ByTablePublicId, ByReportPublicId, ByFormPublicId, ByFormRulePublicId, ByPagePublicId, ByPipelinePublicId, ByPipelineEdit, ByRoleId, ByRelationshipId }

/// <summary>
/// Requires the caller to be an app member (any role). Does NOT require a specific permission code.
/// Used on data-access endpoints (records, report run/export) where access is governed
/// entirely by table-level granular permissions, not flat permission codes.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public class RequireAppMemberAttribute : Attribute, IFilterFactory
{
    private readonly AppAccessResolver _resolver;

    public RequireAppMemberAttribute(AppAccessResolver resolver) => _resolver = resolver;

    public bool IsReusable => false;

    public IFilterMetadata CreateInstance(IServiceProvider serviceProvider) =>
        new AppMemberFilter(serviceProvider.GetRequiredService<IAppAccessService>(), _resolver);
}

internal class AppMemberFilter : IAsyncActionFilter
{
    private readonly IAppAccessService _accessService;
    private readonly AppAccessResolver _resolver;

    public AppMemberFilter(IAppAccessService accessService, AppAccessResolver resolver)
    {
        _accessService = accessService;
        _resolver = resolver;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var route = context.RouteData.Values;
        var memberScope = (context.HttpContext.RequestServices.GetService<IServerTiming>() ?? NoServerTiming.Instance).Measure("member");
        try
        {
            switch (_resolver)
            {
                case AppAccessResolver.ByTableId:
                    var tableId = Guid.Parse(route["tableId"]!.ToString()!);
                    await _accessService.RequireMembershipByTablePublicIdAsync(tableId, context.HttpContext.RequestAborted);
                    break;
                case AppAccessResolver.ByReportPublicId:
                    var reportId = Guid.Parse(route["publicId"]!.ToString()!);
                    await _accessService.RequireMembershipByReportPublicIdAsync(reportId, context.HttpContext.RequestAborted);
                    break;
                case AppAccessResolver.ByPagePublicId:
                    var pageId = Guid.Parse(route["publicId"]!.ToString()!);
                    await _accessService.RequireMembershipByPagePublicIdAsync(pageId, context.HttpContext.RequestAborted);
                    break;
                case AppAccessResolver.ByAppId:
                    var appId = Guid.Parse(route["appId"]!.ToString()!);
                    await _accessService.RequireMembershipByAppPublicIdAsync(appId, context.HttpContext.RequestAborted);
                    break;
                default:
                    throw new InvalidOperationException($"RequireAppMember does not support resolver {_resolver}");
            }
        }
        catch (UnauthorizedActionException ex)
        {
            context.Result = new ObjectResult(new { error = new { code = "FORBIDDEN", message = ex.Message } })
            { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }
        catch (NotFoundException ex)
        {
            context.Result = new ObjectResult(new { error = new { code = "NOT_FOUND", message = ex.Message } })
            { StatusCode = StatusCodes.Status404NotFound };
            return;
        }
        memberScope.Dispose();
        await next();
    }
}

[AttributeUsage(AttributeTargets.Method)]
public class RequireAppPermissionAttribute : Attribute, IFilterFactory
{
    private readonly string _permissionCode;
    private readonly AppAccessResolver _resolver;

    public RequireAppPermissionAttribute(string permissionCode, AppAccessResolver resolver)
    {
        _permissionCode = permissionCode;
        _resolver = resolver;
    }

    public bool IsReusable => false;

    public IFilterMetadata CreateInstance(IServiceProvider serviceProvider) =>
        new AppPermissionFilter(serviceProvider.GetRequiredService<IAppAccessService>(), _permissionCode, _resolver);
}

internal class AppPermissionFilter : IAsyncActionFilter
{
    private readonly IAppAccessService _accessService;
    private readonly string _permissionCode;
    private readonly AppAccessResolver _resolver;

    public AppPermissionFilter(IAppAccessService accessService, string permissionCode, AppAccessResolver resolver)
    {
        _accessService = accessService;
        _permissionCode = permissionCode;
        _resolver = resolver;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var route = context.RouteData.Values;

        try
        {
            switch (_resolver)
            {
                case AppAccessResolver.ByAppId:
                    var appId = Guid.Parse(route["appId"]!.ToString()!);
                    await _accessService.RequirePermissionByAppPublicIdAsync(appId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByAppPublicId:
                    var appPubId = Guid.Parse(route["publicId"]!.ToString()!);
                    await _accessService.RequirePermissionByAppPublicIdAsync(appPubId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByTableId:
                    var tableId = Guid.Parse(route["tableId"]!.ToString()!);
                    await _accessService.RequirePermissionByTablePublicIdAsync(tableId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByTablePublicId:
                    var tablePubId = Guid.Parse(route["publicId"]!.ToString()!);
                    await _accessService.RequirePermissionByTablePublicIdAsync(tablePubId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByReportPublicId:
                    var reportPubId = Guid.Parse(route["publicId"]!.ToString()!);
                    await _accessService.RequirePermissionByReportPublicIdAsync(reportPubId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByFormPublicId:
                    var formPubId = Guid.Parse(route["publicId"]!.ToString()!);
                    await _accessService.RequirePermissionByFormPublicIdAsync(formPubId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByFormRulePublicId:
                    var rulePubId = Guid.Parse(route["ruleId"]!.ToString()!);
                    await _accessService.RequirePermissionByFormRulePublicIdAsync(rulePubId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByPagePublicId:
                    var pagePubId = Guid.Parse(route["publicId"]!.ToString()!);
                    await _accessService.RequirePermissionByPagePublicIdAsync(pagePubId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByPipelinePublicId:
                    var pipelinePubId = Guid.Parse(route["publicId"]!.ToString()!);
                    await _accessService.RequirePermissionByPipelinePublicIdAsync(pipelinePubId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByPipelineEdit:
                    var pipelineEditId = Guid.Parse(route["publicId"]!.ToString()!);
                    await _accessService.RequirePipelineEditAsync(pipelineEditId, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByRoleId:
                    var roleId = Guid.Parse(route["roleId"]!.ToString()!);
                    await _accessService.RequirePermissionByRolePublicIdAsync(roleId, _permissionCode, context.HttpContext.RequestAborted);
                    break;

                case AppAccessResolver.ByRelationshipId:
                    var relId = Guid.Parse(route["relId"]!.ToString()!);
                    await _accessService.RequirePermissionByRelationshipPublicIdAsync(relId, _permissionCode, context.HttpContext.RequestAborted);
                    break;
            }
        }
        catch (UnauthorizedActionException ex)
        {
            context.Result = new ObjectResult(new
            {
                error = new { code = "FORBIDDEN", message = ex.Message }
            })
            { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }
        catch (NotFoundException ex)
        {
            context.Result = new ObjectResult(new
             {
                error = new { code = "NOT_FOUND", message = ex.Message }
            })
            { StatusCode = StatusCodes.Status404NotFound };
            return;
        }

        await next();
    }
}


/// <summary>App Users endpoints (route <c>apps/{appId}/users</c>): needs ANY of the given permission codes — none = any member of
/// the app. Super Admin, Tenant Admin and the app owner always pass. Role hierarchy rules stay in the command handlers.</summary>
[AttributeUsage(AttributeTargets.Method)]
public class RequireAppUsersAccessAttribute : Attribute, IFilterFactory
{
    private readonly string[] _anyOf;

    public RequireAppUsersAccessAttribute(params string[] anyOfPermissionCodes) => _anyOf = anyOfPermissionCodes;

    public bool IsReusable => false;

    public IFilterMetadata CreateInstance(IServiceProvider serviceProvider) =>
        new AppUsersAccessFilter(serviceProvider.GetRequiredService<IAppAccessService>(), _anyOf);
}

internal class AppUsersAccessFilter : IAsyncActionFilter
{
    private readonly IAppAccessService _accessService;
    private readonly string[] _anyOf;

    public AppUsersAccessFilter(IAppAccessService accessService, string[] anyOf)
    {
        _accessService = accessService;
        _anyOf = anyOf;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        try
        {
            var appId = Guid.Parse(context.RouteData.Values["appId"]!.ToString()!);
            await _accessService.RequireAppUsersAccessByAppPublicIdAsync(appId, _anyOf, context.HttpContext.RequestAborted);
        }
        catch (UnauthorizedActionException ex)
        {
            context.Result = new ObjectResult(new { error = new { code = "FORBIDDEN", message = ex.Message } })
            { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }
        catch (NotFoundException ex)
        {
            context.Result = new ObjectResult(new { error = new { code = "NOT_FOUND", message = ex.Message } })
            { StatusCode = StatusCodes.Status404NotFound };
            return;
        }

        await next();
    }
}
