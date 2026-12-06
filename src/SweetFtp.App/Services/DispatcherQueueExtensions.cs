using Microsoft.UI.Dispatching;

namespace SweetFtp.App.Services;

public static class DispatcherQueueExtensions
{
    /// <summary>Runs an async function on the dispatcher thread and returns its result.</summary>
    public static Task<T> EnqueueAsync<T>(this DispatcherQueue dispatcher, Func<Task<T>> function)
    {
        if (dispatcher.HasThreadAccess)
        {
            return function();
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    tcs.SetResult(await function());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            }))
        {
            tcs.SetException(new InvalidOperationException("The UI thread is shutting down."));
        }

        return tcs.Task;
    }

    public static Task EnqueueAsync(this DispatcherQueue dispatcher, Func<Task> function) =>
        dispatcher.EnqueueAsync(async () =>
        {
            await function();
            return true;
        });
}
