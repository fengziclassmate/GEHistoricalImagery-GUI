using System.Runtime.CompilerServices;

namespace GEHistoricalImagery;

internal class ParallelProcessor<TResult>
{
    private volatile int _parallelism;
    public int Parallelism
    {
        get => _parallelism;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1, nameof(Parallelism));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 100, nameof(Parallelism));
            _parallelism = value;
        }
    }
    public ParallelProcessor(int parallelism)
    {
        Parallelism = parallelism;
    }

    public IAsyncEnumerable<TResult> EnumerateResults(IEnumerable<Func<TResult>> generator, CancellationToken cancellationToken = default)
        => EnumerateResults(generator.Select(Task.Run), cancellationToken);

    public IAsyncEnumerable<TResult> EnumerateResults(IEnumerable<Func<Task<TResult>?>> generator, CancellationToken cancellationToken = default)
        => EnumerateResults(generator.Select(Task.Run), cancellationToken);


    public async IAsyncEnumerable<TResult> EnumerateResults(IEnumerable<Task<TResult>> generator, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var tasks = new HashSet<Task<TResult>>();
        using var iterator = generator.GetEnumerator();
        var exhausted = false;
        try
        {
            while (!exhausted || tasks.Count > 0)
            {
                while (!exhausted && tasks.Count < Parallelism)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (iterator.MoveNext())
                        tasks.Add(iterator.Current);
                    else
                        exhausted = true;
                }
                if (tasks.Count == 0) break;
                cancellationToken.ThrowIfCancellationRequested();
                var completed = await Task.WhenAny(tasks).ConfigureAwait(false);
                tasks.Remove(completed);
                var result = await completed.ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    (result as IDisposable)?.Dispose();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                yield return result;
            }
        }
        finally
        {
            // Native datasets must outlive their producers, including cancellation and early exit.
            foreach (var pending in tasks)
            {
                try { (await pending.ConfigureAwait(false) as IDisposable)?.Dispose(); }
                catch { /* Observe failures while preserving the original exception. */ }
            }
        }
    }
}
