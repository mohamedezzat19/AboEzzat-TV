namespace AboEzzatReceiver.Windows;

// A single monotonic generation gate shared by video, image, Stop and Home.
// A 64-bit generation avoids practical wraparound during long-running receiver sessions.
internal sealed class PlaybackRequestGate
{
    private long _generation;

    public long BeginRequest() => Interlocked.Increment(ref _generation);

    public long Invalidate() => Interlocked.Increment(ref _generation);

    public bool IsCurrent(long generation) =>
        generation != 0 && generation == Interlocked.Read(ref _generation);
}
