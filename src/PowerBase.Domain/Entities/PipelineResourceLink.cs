namespace PowerBase.Domain.Entities;

/// <summary>One side of a PowerFlows "Link (advanced)" pair: which resource instance it is.</summary>
public sealed record PipelineResourceRef(string Channel, string Resource, string Scope, string Id);
