namespace AboEzzatReceiver.Windows;

// Keeps the newest TCP accept-order operation authoritative even when HTTP
// parsing finishes out of order on different parser workers.
internal sealed class MediaRequestOrderGate
{
    private readonly object _sync = new();
    private long _latestSequence;

    public long LatestSequence
    {
        get
        {
            lock (_sync)
                return _latestSequence;
        }
    }

    public bool TryAdvance(long acceptedSequence)
    {
        if (acceptedSequence <= 0)
            return false;

        lock (_sync)
        {
            if (acceptedSequence <= _latestSequence)
                return false;

            _latestSequence = acceptedSequence;
            return true;
        }
    }

    public void AdvanceTo(long acceptedSequence)
    {
        if (acceptedSequence <= 0)
            return;

        lock (_sync)
        {
            if (acceptedSequence > _latestSequence)
                _latestSequence = acceptedSequence;
        }
    }

    public bool IsCurrent(long acceptedSequence)
    {
        lock (_sync)
            return acceptedSequence > 0 && _latestSequence == acceptedSequence;
    }
}
