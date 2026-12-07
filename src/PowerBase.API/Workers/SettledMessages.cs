using System.Collections.Concurrent;
using System.Collections.Generic;
using Azure.Messaging.ServiceBus;

namespace PowerBase.API.Workers;

/// <summary>
/// The messages of the batch in hand that are already settled (completed or dead-lettered), or whose lock is gone. The lock renewal of
/// <see cref="SearchIndexerWorker"/> leaves them alone: renewing a settled message always fails, and the Service Bus client writes a
/// warning for every such failure (500 of them in one minute after a restart, when 495 of a batch of 500 heavy pages were sent back at once).
/// Keyed by lock token, which changes with every delivery, so a redelivered message is never mistaken for a settled one.
/// </summary>
internal sealed class SettledMessages
{
    private readonly ConcurrentDictionary<string, byte> _tokens = new();

    public int Count => _tokens.Count;

    public void Mark(ServiceBusReceivedMessage message) => _tokens[message.LockToken] = 0;

    public bool IsSettled(ServiceBusReceivedMessage message) => _tokens.ContainsKey(message.LockToken);

    /// <summary>Called when the batch is over, so the set never grows.</summary>
    public void Forget(IEnumerable<ServiceBusReceivedMessage> messages)
    {
        foreach (var message in messages) _tokens.TryRemove(message.LockToken, out _);
    }
}
