
namespace Ark.Tools.Outbox;


public sealed record OutboxMessage
{
    /// <summary>
    /// Headers set by the Producer and used by the Consumer to propage the message to the Broker
    /// </summary>
    public Dictionary<string, string>? Headers { get; init; }
    /// <summary>
    /// Body of the message
    /// </summary>
    public byte[]? Body { get; init; }

    // The header that Ark.Tools.MediatorFramework.Messaging writes on the messages of an ordered queue.
    internal bool _hasOrderingKey => Headers?.ContainsKey("amf1-ordering-key") == true;
}