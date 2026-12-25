namespace Rewind.Core.Backup;

/// <summary>For steps that can't be interrupted. Cancelling stops waiting for them; they end by themselves and change nothing that matters.</summary>
internal static class Patience
{
    /// <param name="late">What to do with a result that nobody waited for.</param>
    public static T Run<T>(Func<T> work, CancellationToken cancel, Action<T>? late = null)
    {
        cancel.ThrowIfCancellationRequested();
        var task = Task.Run(work, CancellationToken.None);
        try { return task.WaitAsync(cancel).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            task.ContinueWith(done =>
            {
                if (done.IsCompletedSuccessfully) late?.Invoke(done.Result);
                else _ = done.Exception;
            }, TaskScheduler.Default);
            throw;
        }
    }
}
