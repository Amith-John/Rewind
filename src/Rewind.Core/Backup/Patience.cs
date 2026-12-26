namespace Rewind.Core.Backup;

/// <summary>For steps that can't be interrupted. Cancelling stops waiting for them; they end by themselves and change nothing that matters.</summary>
internal static class Patience
{
    /// <param name="late">What to do with a result that nobody waited for.</param>
    /// <param name="limit">How long to wait at most. Then <paramref name="instead"/> is used.</param>
    public static T Run<T>(Func<T> work, CancellationToken cancel, Action<T>? late = null, TimeSpan? limit = null, Func<T>? instead = null)
    {
        cancel.ThrowIfCancellationRequested();
        var task = Task.Run(work, CancellationToken.None);
        try { return task.WaitAsync(limit ?? Timeout.InfiniteTimeSpan, cancel).GetAwaiter().GetResult(); }
        catch (Exception e) when (!task.IsCompleted && (e is TimeoutException && instead is not null || e is OperationCanceledException && cancel.IsCancellationRequested))
        {
            task.ContinueWith(done =>
            {
                if (done.IsCompletedSuccessfully) late?.Invoke(done.Result);
                else _ = done.Exception;
            }, TaskScheduler.Default);
            if (e is TimeoutException) return instead!();
            throw;
        }
    }
}
