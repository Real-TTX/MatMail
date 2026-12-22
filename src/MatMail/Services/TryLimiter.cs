namespace MatMail.Services;

/// <summary>
/// Counts how often a person has tried something that must not be tried without end (asking for links, looking up people), over a sliding window.
/// Whoever asks <see cref="Allow"/> asks it before the answer is worked out, so a try that is refused afterwards counts as well: nobody finds
/// out by trying which addresses have an account. In memory only: a restart forgets it, like the throttles of the mail servers.
/// </summary>
public sealed class TryLimiter(TimeProvider time)
{
    private const int PruneEvery = 256;

    private sealed record Tries(Queue<DateTime> Times, TimeSpan Window);

    private readonly Dictionary<(string What, long UserId), Tries> _tries = [];
    private readonly Lock _lock = new();
    private int _operations;

    /// <summary>Whether the person may do it once more now; a yes counts as a try.</summary>
    /// <param name="what">What is counted; always the same window for the same thing.</param>
    public bool Allow(string what, long userId, int max, TimeSpan window)
    {
        DateTime now = time.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            if (++_operations % PruneEvery == 0)
            {
                Prune(now);
            }

            if (!_tries.TryGetValue((what, userId), out Tries? tries))
            {
                _tries[(what, userId)] = tries = new Tries(new Queue<DateTime>(), window);
            }

            DropExpired(tries, now);
            if (tries.Times.Count >= max)
            {
                return false;
            }

            tries.Times.Enqueue(now);
            return true;
        }
    }

    private static void DropExpired(Tries tries, DateTime now)
    {
        while (tries.Times.Count > 0 && tries.Times.Peek() <= now - tries.Window)
        {
            tries.Times.Dequeue();
        }
    }

    private void Prune(DateTime now)
    {
        foreach ((var key, Tries tries) in _tries)
        {
            DropExpired(tries, now);
            if (tries.Times.Count == 0)
            {
                _tries.Remove(key);   // allowed while a dictionary is enumerated
            }
        }
    }
}
