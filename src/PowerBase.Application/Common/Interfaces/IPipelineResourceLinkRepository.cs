using PowerBase.Domain.Entities;

namespace PowerBase.Application.Common.Interfaces;

/// <summary>PowerFlows "Link (advanced)" pairs (meta.PipelineResourceLink, tenant DB).</summary>
public interface IPipelineResourceLinkRepository
{
    /// <summary>Links the two resource instances (again: the pair becomes the newest link of both).</summary>
    Task LinkAsync(PipelineResourceRef sideA, PipelineResourceRef sideB, CancellationToken ct = default);

    /// <summary>
    /// The newest resource of the wanted channel/resource linked to <paramref name="from"/>, whichever side each was on; null when none.
    /// </summary>
    Task<PipelineResourceRef?> FindLinkedAsync(PipelineResourceRef from, string channel, string resource, CancellationToken ct = default);
}
