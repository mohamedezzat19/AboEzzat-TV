namespace AboEzzatReceiver.Windows;

// A single generation gate shared by video, image, Stop and Home operations.
// Async playback continuations must verify their captured generation immediately
// before attaching a source to the UI player. Incrementing the generation is
// lock-free so request admission and UI-dispatch invalidation remain immediate.
internal sealed class PlaybackRequestGate
{
    private int _generation;

    public int BeginRequest() => Interlocked.Increment(ref _generation);

    public int Invalidate() => Interlocked.Increment(ref _generation);

    public bool IsCurrent(int generation) =>
        generation != 0 && generation == Volatile.Read(ref _generation);
}
