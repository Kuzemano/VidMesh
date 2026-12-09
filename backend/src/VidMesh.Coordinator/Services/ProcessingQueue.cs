using System.Threading.Channels;

namespace VidMesh.Coordinator;

/// <summary>
/// The hand-off between the upload endpoint and the video-processing worker.
/// Uploading returns "202 Accepted" immediately; the slow work (ffmpeg, hashing, copying to nodes) happens
/// later in the background. The endpoint puts the new video's id here, and the worker takes ids out one by one.
/// Register as a singleton (the producer and the consumer must share the same instance).
/// </summary>
public class ProcessingQueue
{
    // Unbounded: adding never blocks or fails, so an upload request is never held up by the queue.
    // SingleReader: exactly one worker consumes, which lets the channel skip some locking.
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true });

    /// <summary>Adds a video id to the end of the queue. Returns immediately.</summary>
    public void Enqueue(string videoId)
    {
        // An unbounded channel that hasn't been completed always accepts the write.
        if (!_channel.Writer.TryWrite(videoId))
            throw new InvalidOperationException("The processing queue is closed.");
    }

    /// <summary>
    /// Yields video ids in the order they were added, waiting (without using a thread) whenever the queue is empty.
    /// The sequence ends only when <paramref name="cancellationToken"/> is cancelled (app shutdown).
    /// </summary>
    public IAsyncEnumerable<string> ReadAllAsync(CancellationToken cancellationToken)
        => _channel.Reader.ReadAllAsync(cancellationToken);
}
