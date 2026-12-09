namespace PowerBase.Domain.Exceptions;

// A service still answered with an error status after the step's own retries: the run is not retried again, but Handle
// Errors can recover it.
public sealed class PipelineRemoteServiceException : PipelineNonRetryableException
{
    public int StatusCode { get; }

    public PipelineRemoteServiceException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }
}
