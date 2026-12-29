using System.Text.RegularExpressions;
using EntKube.Web.Components.Pages.Shared;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;

namespace EntKube.Web.Tests;

/// <summary>
/// A page that refreshes itself on a timer cannot take the server down when one refresh fails.
///
/// <para>The story: the blueprint rollout panel and the cluster bootstrap panel each read their
/// runs again every three seconds, off a <see cref="Timer"/>. The callback was an <c>async</c>
/// lambda, which a timer runs as <c>async void</c>: an exception thrown in it is not handed to
/// anyone, it is rethrown on a thread-pool thread, and that ends the process. So one database
/// timeout while somebody had either panel open — or a tick that raced the panel being closed —
/// stopped EntKube for everybody. The test suite found it the same way: its test host crashed
/// with "no such table: BootstrapRuns" when a tick outlived its test's database.</para>
/// </summary>
public sealed class RefreshTickTests
{
    [Fact]
    public async Task A_refresh_that_fails_is_logged_and_goes_no_further()
    {
        Mock<ILogger> logger = new();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        Func<Task> tick = () => RefreshTick.RunAsync(
            () => throw new InvalidOperationException("the database went away"), logger.Object, "the rollouts");

        await tick.Should().NotThrowAsync();

        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains("the rollouts")),
            It.Is<Exception>(e => e.Message == "the database went away"),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public void The_timer_callback_runs_the_refresh_through_the_guard()
    {
        // What the panels hand the timer. It is what the thread pool calls, so it is what must
        // never throw.
        Mock<ILogger> logger = new();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        TimerCallback callback = RefreshTick.Guarded(
            () => throw new InvalidOperationException("the database went away"), logger.Object, "the rollouts");

        Action tick = () => callback(null);

        tick.Should().NotThrow();
        logger.Verify(l => l.Log(
            LogLevel.Warning,
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.Is<Exception>(e => e.Message == "the database went away"),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task A_page_that_has_gone_away_is_not_worth_a_warning()
    {
        // Closing the page and the timer's last tick can cross: the tick then finds the page's
        // renderer disposed. Nothing is wrong, so nothing is said above Debug.
        Mock<ILogger> logger = new();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        await RefreshTick.RunAsync(() => throw new ObjectDisposedException("renderer"), logger.Object, "the rollouts");

        logger.Verify(l => l.Log(
            It.Is<LogLevel>(level => level > LogLevel.Debug),
            It.IsAny<EventId>(),
            It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
    }

    [Fact]
    public async Task A_refresh_that_succeeds_runs_once_and_says_nothing()
    {
        Mock<ILogger> logger = new();
        int runs = 0;

        await RefreshTick.RunAsync(() => { runs++; return Task.CompletedTask; }, logger.Object, "the rollouts");

        runs.Should().Be(1);
        logger.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log)).Should().BeEmpty();
    }

    /// <summary>
    /// The ratchet. A timer callback written as an <c>async</c> lambda is <c>async void</c>, and
    /// any exception in it ends the process; <see cref="RefreshTick.Guarded"/> is the way to refresh
    /// from a timer. Every component and service is searched, because a background service's timer
    /// takes the server down just the same.
    /// </summary>
    [Fact]
    public void No_timer_is_given_an_async_callback()
    {
        string src = Path.Combine(ApiDocumentSnapshotTests.RepoRoot(), "src");
        Regex asyncTimerCallback = new(@"new\s+(System\.Threading\.)?Timer\s*\(\s*async\b");

        List<string> offenders = Directory
            .EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".razor", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => asyncTimerCallback.IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(src, path))
            .ToList();

        offenders.Should().BeEmpty("an async timer callback is async void, and its first exception stops the server");
    }
}
