using EntKube.Installer;

namespace EntKube.Web.Tests;

/// <summary>
/// Covers the last thing an install does: waiting for EntKube to answer at its address.
///
/// With a public hostname there are two things behind that address. Caddy answers on the ports,
/// and passes each request on to the app. Caddy is up within a second. The app is not — it brings
/// its database up to date first. In between, Caddy answers every request itself, with a 502:
/// "I am here, the thing behind me is not."
///
/// That answer was once taken for the app's, and the installer said "installed" and pointed the
/// operator at an address that showed an error page. It was seen happening on a real install. So
/// the answers that mean "not yet" are waited out, and when they never stop, the operator is sent
/// to the app's log rather than to Caddy's.
/// </summary>
public class InstallerFirstAnswerTests
{
    private static Answers PublicInstall() => new()
    {
        Directory = "/opt/entkube",
        Exposure = Exposure.PublicTls,
        Domain = "entkube.example.com",
    };

    [Fact]
    public void A_proxy_that_answers_before_the_app_is_ready_is_waited_out()
    {
        Host host = new(502, 502, 503, 302);
        Log log = new();
        InstallRunner runner = new(host, log) { ProbePause = TimeSpan.FromMilliseconds(1) };

        runner.CheckHost("/opt/entkube");

        bool answered = runner.WaitForHttp(PublicInstall());

        Assert.True(answered);
        Assert.Contains(log.Lines, line => line.Contains("302 from https://entkube.example.com"));
        Assert.DoesNotContain(log.Lines, line => line.Contains("502 from"));
        Assert.Equal(4, host.Probes);
    }

    [Fact]
    public void An_app_that_never_comes_up_behind_its_proxy_is_what_the_operator_is_sent_to_look_at()
    {
        Host host = new(502);
        Log log = new();
        InstallRunner runner = new(host, log)
        {
            ProbePause = TimeSpan.FromMilliseconds(1),
            ProbeBudget = TimeSpan.FromMilliseconds(150),
        };

        runner.CheckHost("/opt/entkube");

        bool answered = runner.WaitForHttp(PublicInstall());

        Assert.False(answered);

        string said = string.Join('\n', log.Lines);
        Assert.Contains("502", said);
        Assert.Contains("docker compose logs entkube", said);
        Assert.DoesNotContain("No answer from", said);
    }

    [Fact]
    public void Silence_is_still_reported_as_silence()
    {
        Host host = new();
        Log log = new();
        InstallRunner runner = new(host, log)
        {
            ProbePause = TimeSpan.FromMilliseconds(1),
            ProbeBudget = TimeSpan.FromMilliseconds(50),
        };

        runner.CheckHost("/opt/entkube");

        bool answered = runner.WaitForHttp(PublicInstall());

        Assert.False(answered);
        Assert.Contains(log.Lines, line => line.Contains("No answer from https://entkube.example.com"));
    }

    /// <summary>A server whose address answers with these statuses in turn, then keeps giving the last.</summary>
    private sealed class Host(params int[] statuses) : IExecutor
    {
        public int Probes { get; private set; }

        public int? ProbeHttp(string url)
        {
            int? status = statuses.Length == 0 ? null : statuses[Math.Min(Probes, statuses.Length - 1)];
            Probes++;

            return status;
        }

        public string Target => "test-host";

        public bool IsLocal => true;

        public bool ElevationInUse => false;

        public ExecResult Run(
            string file, IReadOnlyList<string> args, TimeSpan? timeout = null, Action<string>? onLine = null)
        {
            // Enough of a Docker for the installer to find its tools and list its containers.
            string command = string.Join(' ', [file, .. args]);

            return command switch
            {
                "docker compose version --short" => new ExecResult(0, "2.40.0\n", string.Empty),
                _ when command.StartsWith("docker version", StringComparison.Ordinal) => new ExecResult(0, "29.1.0\n", string.Empty),
                _ => new ExecResult(0, string.Empty, string.Empty),
            };
        }

        public ExecResult RunUnelevated(string file, IReadOnlyList<string> args, TimeSpan? timeout = null) =>
            Run(file, args, timeout);

        public void WriteFile(string path, string content, bool secret = false) { }

        public string? ReadFile(string path) => null;

        public bool FileExists(string path) => false;

        public void EnsureWritableDirectory(string path) { }

        public bool IsPortFree(int port) => true;

        public void Dispose() { }
    }

    private sealed class Log : IInstallLog
    {
        public List<string> Lines { get; } = [];

        public void Step(string label, string outcome) => Lines.Add($"{label}: {outcome}");

        public void Warn(string message) => Lines.Add(message);

        public void Detail(string message) => Lines.Add(message);
    }
}
