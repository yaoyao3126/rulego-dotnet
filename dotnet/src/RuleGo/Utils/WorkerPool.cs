namespace RuleGo.Utils;

/// <summary>Bounds how many tasks run at once. Submit rejects work instead of queueing when full.</summary>
public sealed class WorkerPool(int maxWorkers = int.MaxValue) : ITaskPool
{
    private int _running;
    private volatile bool _stopped;

    public int Running => Volatile.Read(ref _running);

    public void Submit(Func<Task> task)
    {
        if (_stopped || Interlocked.Increment(ref _running) is var n && n > maxWorkers)
        {
            if (!_stopped) Interlocked.Decrement(ref _running);
            throw new RuleGoException("no idle workers");
        }
        _ = Task.Run(async () =>
        {
            try { await task().ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _running); }
        });
    }

    public void Start() => _stopped = false;
    public void Stop() => _stopped = true;
    public void Release() => Stop();
}
