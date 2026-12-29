namespace EntKube.Web.Components.Pages.Shared;

/// <summary>
/// The one way a page refreshes itself from a timer.
///
/// <para>A panel that shows something still running — a bootstrap, a rollout — reads it again
/// every few seconds off a <see cref="Timer"/>. A timer hands its callback no way to report a
/// failure, so a callback written as an <c>async</c> lambda is <c>async void</c>: the first
/// exception in it is rethrown on a thread-pool thread, and that ends the process. One database
/// timeout while somebody had the panel open stopped EntKube for everybody.</para>
///
/// <para>So the refresh runs here instead, where a failure is caught and written down. The page
/// keeps what it showed last, and the next tick tries again.</para>
/// </summary>
public static class RefreshTick
{
    /// <summary>A timer callback that runs <paramref name="refresh"/> and never lets it throw.</summary>
    /// <param name="what">What is being refreshed, in words, for the log.</param>
    public static TimerCallback Guarded(Func<Task> refresh, ILogger logger, string what) =>
        state => _ = RunAsync(refresh, logger, what);

    /// <summary>Runs one refresh. Whatever happens in it, nothing comes out of here.</summary>
    public static async Task RunAsync(Func<Task> refresh, ILogger logger, string what)
    {
        try
        {
            await refresh();
        }
        catch (ObjectDisposedException)
        {
            // The page was closed while this tick was on its way, so its renderer is gone. There is
            // nothing left to refresh and nothing wrong.
            logger.LogDebug("Skipped refreshing {What}: the page has gone away.", what);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Refreshing {What} failed; the next tick tries again.", what);
        }
    }
}
