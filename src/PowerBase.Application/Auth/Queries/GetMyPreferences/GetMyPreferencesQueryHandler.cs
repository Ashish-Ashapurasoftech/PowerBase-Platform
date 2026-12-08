using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Auth.Queries.GetMyPreferences;

public class GetMyPreferencesQueryHandler
{
    private readonly IUserRepository _userRepo;
    private readonly IQueryContext _queryContext;

    public GetMyPreferencesQueryHandler(IUserRepository userRepo, IQueryContext queryContext)
    {
        _userRepo = userRepo;
        _queryContext = queryContext;
    }

    /// <summary>The current user's personal-preferences JSON (null = never saved). Read from the metadata cache: every page load asks.</summary>
    public async Task<string?> HandleAsync(GetMyPreferencesQuery query, CancellationToken ct = default)
    {
        if (_queryContext.UserId == 0)
            throw new UnauthorizedActionException("get personal preferences");

        return await _userRepo.GetPreferencesJsonAsync(_queryContext.UserId, ct);
    }
}
