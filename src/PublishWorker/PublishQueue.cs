using System.Threading.Channels;

namespace PublishWorker;

/// <summary>
/// The publish queue. The Studio backend enqueues a saved app version;
/// the worker dequeues it and runs the publish pipeline. A long publish
/// never blocks the Platform API.
/// </summary>
public sealed class PublishQueue
{
    private readonly Channel<PublishJob> _channel = Channel.CreateUnbounded<PublishJob>();

    public ValueTask EnqueueAsync(PublishJob job, CancellationToken cancellationToken = default) =>
        _channel.Writer.WriteAsync(job, cancellationToken);

    public IAsyncEnumerable<PublishJob> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}
