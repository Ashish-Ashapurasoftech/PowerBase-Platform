using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PowerBase.Application.Common.Interfaces;

public interface IMessagePublisher
{
    Task PublishAsync<T>(T message, CancellationToken ct = default);
    Task PublishPriorityAsync<T>(T message, CancellationToken ct = default);
    Task PublishBatchAsync<T>(IEnumerable<T> messages, CancellationToken ct = default);
    Task PublishPriorityBatchAsync<T>(IEnumerable<T> messages, CancellationToken ct = default);

    /// <summary>
    /// False when no Service Bus connection is configured: every publish is then a silent no-op. A caller that counts an attempt (the search
    /// relay) must check this first, or it records a send that never happened.
    /// </summary>
    bool IsConfigured => true;
}
