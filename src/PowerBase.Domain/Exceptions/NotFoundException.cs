namespace PowerBase.Domain.Exceptions;

public class NotFoundException : DomainException
{
    public NotFoundException(string resource, object id)
        : base($"{resource.ToUpper()}_NOT_FOUND", $"{resource} '{id}' was not found.") { }

    /// <summary>Same error code as the two-argument form (from <paramref name="resource"/>), with
    /// <paramref name="displayName"/> as the name the user reads in the message.</summary>
    public NotFoundException(string resource, object id, string displayName)
        : base($"{resource.ToUpper()}_NOT_FOUND", $"{displayName} '{id}' was not found.") { }
}
