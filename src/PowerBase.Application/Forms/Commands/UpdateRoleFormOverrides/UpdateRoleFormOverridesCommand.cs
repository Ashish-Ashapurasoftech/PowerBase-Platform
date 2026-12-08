using PowerBase.Application.Common.Interfaces;

namespace PowerBase.Application.Forms.Commands.UpdateRoleFormOverrides;

/// <param name="ViewFormId">Form for view mode; null = view with the edit form.</param>
public record RoleFormOverrideCommandDto(Guid? RoleId, Guid? EditFormId, Guid? AddFormId, Guid? ViewFormId = null);

public record UpdateRoleFormOverridesCommand(Guid TableId, List<RoleFormOverrideCommandDto> Overrides);

public class UpdateRoleFormOverridesCommandHandler
{
    private readonly IFormRepository _formRepo;

    public UpdateRoleFormOverridesCommandHandler(IFormRepository formRepo)
    {
        _formRepo = formRepo;
    }

    public async Task HandleAsync(UpdateRoleFormOverridesCommand request, CancellationToken ct)
    {
        var overrides = request.Overrides.Select(o => (o.RoleId, o.EditFormId, o.AddFormId, o.ViewFormId));
        await _formRepo.UpdateRoleFormOverridesAsync(request.TableId, overrides, ct);
    }
}
