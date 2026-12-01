using EntKube.SelfHeal;
using k8s;

// The EntKube self-heal watchdog. It runs inside a cluster and restarts Deployments the
// Kubernetes deployment controller has stopped working on — see docs/self-heal.md for the
// incident that asked for it. This file only puts the pieces together: a cluster to talk
// to, the loop that looks at it, and the page Prometheus reads the restart counter from.

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// The watchdog is the pod's ServiceAccount and nothing more. Outside a cluster (a
// developer's machine) it falls back to the local kubeconfig.
builder.Services.AddSingleton<IKubernetes>(_ =>
{
    KubernetesClientConfiguration config = KubernetesClientConfiguration.IsInCluster()
        ? KubernetesClientConfiguration.InClusterConfig()
        : KubernetesClientConfiguration.BuildConfigFromConfigFile();

    return new Kubernetes(config);
});

builder.Services.AddSingleton(SelfHealPolicy.Default);
builder.Services.AddSingleton<SelfHealMetrics>();
builder.Services.AddSingleton<IDeploymentCluster, KubernetesDeploymentCluster>();
builder.Services.AddSingleton<SelfHealWatchdog>();
builder.Services.AddSingleton<SelfHealLoop>();
builder.Services.AddHostedService(services => services.GetRequiredService<SelfHealLoop>());

WebApplication app = builder.Build();

// Prometheus scrapes this. One counter, pre-seeded at zero for every watched Deployment.
app.MapGet("/metrics", (SelfHealMetrics metrics) =>
    Results.Text(metrics.Render(), "text/plain; version=0.0.4; charset=utf-8"));

// The kubelet asks this. A watchdog that has stopped looking is worse than none, because
// everyone believes it is there — so it reports unhealthy when no round has completed for
// a while, and the kubelet restarts it.
app.MapGet("/healthz", (SelfHealLoop loop) =>
    loop.IsLooking(DateTimeOffset.UtcNow) ? Results.Ok("ok") : Results.StatusCode(503));

app.Run();

/// <summary>
/// The loop: one look at the cluster every half minute, for as long as the pod lives.
/// </summary>
public sealed class SelfHealLoop(SelfHealWatchdog watchdog, ILogger<SelfHealLoop> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>How long without a completed round before we call ourselves unhealthy.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromMinutes(5);

    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;

    private long lastCompletedRoundTicks;

    public bool IsLooking(DateTimeOffset now)
    {
        long ticks = Interlocked.Read(ref lastCompletedRoundTicks);
        DateTimeOffset lastSign = ticks == 0 ? startedAt : new DateTimeOffset(ticks, TimeSpan.Zero);

        return now - lastSign < Silence;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Self-heal watchdog started; looking every {Seconds}s", Interval.TotalSeconds);

        using PeriodicTimer timer = new PeriodicTimer(Interval);

        do
        {
            try
            {
                await watchdog.TickAsync(DateTimeOffset.UtcNow, stoppingToken);
                Interlocked.Exchange(ref lastCompletedRoundTicks, DateTimeOffset.UtcNow.UtcTicks);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The API server being unreachable for a round is expected during exactly
                // the kind of control-plane trouble this exists for. Log it and look again.
                logger.LogError(ex, "Self-heal round failed; trying again in {Seconds}s", Interval.TotalSeconds);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
