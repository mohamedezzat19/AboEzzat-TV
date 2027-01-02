namespace AboEzzatReceiver.Windows;

// A single generation gate shared by video, image, Stop and Home operations.
// TryCommit makes the final source attachment atomic with request invalidation:
// a newer Cast request can never slip between the current-generation check and
// the actual player/source mutation.
internal sealed class PlaybackRequestGate
{
    private readonly object _sync = new();
    private int _generation;

    public int BeginRequest()
    {
        lock (_sync)
            return AdvanceGeneration();
    }

    public int Invalidate()
    {
        lock (_sync)
            return AdvanceGeneration();
    }

    public bool IsCurrent(int generation)
    {
        lock (_sync)
            return generation != 0 && generation == _generation;
    }

    // Keep the action small and synchronous. Callers use this only for the final
    // UI source attachment; never await or call back into this gate from commit.
    public bool TryCommit(int generation, Action commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        lock (_sync)
        {
            if (generation == 0 || generation != _generation)
                return false;

            commit();
            return true;
        }
    }

    private int AdvanceGeneration()
    {
        unchecked { _generation++; }
        if (_generation == 0)
            _generation = 1;
        return _generation;
    }
}
