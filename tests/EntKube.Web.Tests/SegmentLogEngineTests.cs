using System.Diagnostics;
using EntKube.Web.Data;
using EntKube.Web.Services;
using EntKube.Web.Services.Telemetry;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Environment = EntKube.Web.Data.Environment;

namespace EntKube.Web.Tests;

/// <summary>
/// The Lucene/S3 telemetry segment engine (logs): verifies the query backend
/// (<see cref="SegmentLogService"/> over <see cref="LogSegmentManager"/>) returns the same DTOs as the old
/// Postgres path for search, trace-correlation, label dropdowns, and the volume histogram; that a filtered
/// search over a realistic row count stays cheap against the ~5s the Postgres store took; and that sealing a
/// segment to (local) object storage, cataloging it, and querying it back round-trips — including retention.
///
/// <para>The two performance guards here state their budget as a RATIO against work measured in the same
/// run — indexing the same rows, or the search the dropdown sits in front of — never as a millisecond
/// constant. Both used to assert constants and both failed on a developer machine that was busy compiling
/// something else, which is a test reporting on the host rather than on the code.</para>
/// </summary>
public sealed class SegmentLogEngineTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ApplicationDbContext _context;
    private readonly TestDbContextFactory _factory;
    private readonly ISegmentCatalog _catalog;
    private readonly ClusterTenantResolver _resolver;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _clusterId = Guid.NewGuid();
    private readonly List<SegmentManagerRegistry<LogSegmentManager>> _registries = [];
    private SegmentManagerRegistry<LogSegmentManager>? _registry;
    private readonly List<string> _tempDirs = [];

    public SegmentLogEngineTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _context = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        _context.Database.EnsureCreated();

        Guid envId = Guid.NewGuid();
        _context.Tenants.Add(new Tenant { Id = _tenantId, Name = "Acme", Slug = "acme" });
        _context.Environments.Add(new Environment { Id = envId, TenantId = _tenantId, Name = "prod" });
        _context.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = _clusterId, TenantId = _tenantId, EnvironmentId = envId,
            Name = "c1", ApiServerUrl = "https://k8s.example.com",
        });
        _context.SaveChanges();

        _factory = new TestDbContextFactory(_connection);
        _catalog = new EfSegmentCatalog(_factory);
        _resolver = new ClusterTenantResolver(_factory);
    }

    private static LogIngestRecord Log(DateTime ts, string ns, string pod, short sev, string body, string? trace = null)
        => new(ts, ns, pod, "app", sev, body, trace, null);

    // Builds a fresh per-tenant registry (temp data path + local object storage) and returns this test's
    // tenant manager from it. NewService() then wraps the same registry.
    private LogSegmentManager NewManager(int retentionDays = 14)
    {
        string dataPath = Path.Combine(Path.GetTempPath(), "segtest-" + Guid.NewGuid().ToString("N"));
        _tempDirs.Add(dataPath);
        string blobsDir = Path.Combine(dataPath, "blobs");
        Directory.CreateDirectory(blobsDir);
        var options = new SegmentEngineOptions { DataPath = dataPath, RetentionDays = retentionDays };
        var store = new LocalSegmentBlobStore(blobsDir);
        _registry = new SegmentManagerRegistry<LogSegmentManager>(tid =>
            new LogSegmentManager(tid, _catalog, store, options, NullLogger<LogSegmentManager>.Instance));
        _registries.Add(_registry);
        return _registry.For(_tenantId);
    }

    private LogSegmentManager ManagerWith(params LogIngestRecord[] records)
    {
        LogSegmentManager mgr = NewManager();
        mgr.WriteLogs(_tenantId, _clusterId, records);
        return mgr;
    }

    // Single-tier LogTierRegistries (no verbose registry) — matches these tests, which write every severity
    // straight to the one LogSegmentManager. Tiering behaviour has its own coverage in SegmentLogTierTests.
    private SegmentLogService NewService()
        => new(new LogTierRegistries(_registry!, null, new SegmentEngineOptions()),
               _resolver, NullLogger<SegmentLogService>.Instance);

    private SegmentManagerRegistry<LogSegmentManager> Registry(int retentionDays = 14)
    {
        NewManager(retentionDays);
        return _registry!;
    }

    [Fact]
    public async Task Query_FiltersByNamespaceTextAndSeverity_NewestFirst()
    {
        DateTime t0 = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        LogSegmentManager mgr = ManagerWith(
            Log(t0.AddSeconds(1), "prod", "api-1", 2, "connection established to database"),
            Log(t0.AddSeconds(2), "prod", "api-2", 4, "ERROR failed to reach database timeout", "abc123"),
            Log(t0.AddSeconds(3), "staging", "worker-1", 4, "ERROR unrelated namespace"),
            Log(t0.AddSeconds(4), "prod", "api-1", 4, "ERROR null reference in handler"));
        SegmentLogService svc = NewService();

        var filter = new LogQueryFilter { Namespaces = ["prod"], Text = "database", MinLevel = LogLevel.Error };
        var result = await svc.QueryAsync(_clusterId, filter, t0, t0.AddMinutes(1));

        result.IsSuccess.Should().BeTrue();
        List<LokiLogEntry> entries = result.Data!.SelectMany(s => s.Entries).ToList();
        entries.Should().ContainSingle();
        entries[0].Line.Should().Contain("failed to reach database");
        entries[0].DetectedLevel.Should().Be(LogLevel.Error);
    }

    [Fact]
    public async Task Query_WorkloadChosen_ReturnsOnlyThatWorkloadsPods()
    {
        // Arrange — three workloads share the namespace, and two of them share a name prefix:
        // exactly the case a plain "pod name starts with api" filter gets wrong.
        DateTime t0 = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        ManagerWith(
            Log(t0.AddSeconds(1), "prod", "api-7d9f8c6b5d-x2k4p", 2, "api replica one"),
            Log(t0.AddSeconds(2), "prod", "api-7d9f8c6b5d-b7n2q", 2, "api replica two"),
            Log(t0.AddSeconds(3), "prod", "api-gateway-5b6c7d8f9-zk2m4", 2, "gateway"),
            Log(t0.AddSeconds(4), "prod", "api-0", 2, "a statefulset that is also called api"));
        SegmentLogService svc = NewService();
        LogQueryFilter filter = new()
        {
            Namespaces = ["prod"],
            Workload = LogWorkload.TryCreate(LogWorkloadKind.Deployment, "api"),
        };

        // Act
        KubernetesOperationResult<List<LokiLogStream>> result =
            await svc.QueryAsync(_clusterId, filter, t0, t0.AddMinutes(1));
        KubernetesOperationResult<List<LogHistogramBucket>> histogram =
            await svc.GetHistogramAsync(_clusterId, filter, t0, t0.AddMinutes(1));

        // Assert — the lines, and the volume strip drawn above them, describe the same two pods
        result.IsSuccess.Should().BeTrue();
        result.Data!.SelectMany(s => s.Entries).Select(e => e.Line)
            .Should().BeEquivalentTo("api replica one", "api replica two");
        histogram.Data!.Sum(b => b.Total).Should().Be(2);
    }

    [Fact]
    public async Task QueryByTrace_ReturnsAllLinesForTrace()
    {
        DateTime t0 = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        LogSegmentManager mgr = ManagerWith(
            Log(t0.AddSeconds(1), "prod", "api-1", 2, "start request", "trace-xyz"),
            Log(t0.AddSeconds(2), "prod", "api-1", 4, "boom", "trace-xyz"),
            Log(t0.AddSeconds(3), "prod", "api-1", 2, "other request", "trace-other"));

        var result = await NewService().QueryByTraceAsync(_clusterId, "trace-xyz");

        result.IsSuccess.Should().BeTrue();
        result.Data!.SelectMany(s => s.Entries).Should().HaveCount(2);
    }

    [Fact]
    public async Task Labels_AreScopedToOneCluster_WhenTwoClustersShareASegment()
    {
        // Two clusters of the SAME tenant write into the same segment, so the segment's term dictionary
        // holds both clusters' namespaces. Label discovery reads that dictionary rather than visiting
        // every document — the whole reason the dropdowns are fast — so this is the case that would
        // wrongly offer cluster B's namespaces on cluster A's log viewer.
        Guid clusterB = Guid.NewGuid();
        _context.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterB,
            TenantId = _tenantId,
            EnvironmentId = _context.Environments.First().Id,
            Name = "c2",
            ApiServerUrl = "https://k8s.example.com",
        });
        _context.SaveChanges();

        DateTime t0 = new(2026, 7, 9, 12, 0, 0, DateTimeKind.Utc);
        LogSegmentManager mgr = NewManager();
        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0, "a-only", "api-1", 2, "cluster A")]);
        mgr.WriteLogs(_tenantId, clusterB, [Log(t0, "b-only", "api-2", 2, "cluster B")]);

        SegmentLogService svc = NewService();
        const int allTime = 10_000_000;

        (await svc.GetNamespacesAsync(_clusterId, allTime)).Data.Should().BeEquivalentTo(["a-only"]);
        (await svc.GetNamespacesAsync(clusterB, allTime)).Data.Should().BeEquivalentTo(["b-only"]);

        // Same for the pod dropdown, which additionally narrows by namespace.
        (await svc.GetPodsAsync(_clusterId, "a-only", allTime)).Data.Should().BeEquivalentTo(["api-1"]);
        (await svc.GetPodsAsync(_clusterId, "b-only", allTime)).Data.Should().BeEmpty();
    }

    [Fact]
    public async Task HasData_AnswersPerCluster_AcrossActiveAndSealedSegments()
    {
        // The read-routing probe, which runs in front of every log view: "does the management-plane store
        // hold this cluster's logs?" A second cluster of the same tenant shares the segments, so the
        // answer cannot come from the segment list — and a cluster that stores its logs elsewhere (Loki,
        // or its own in-cluster node) must get a clean "no" rather than a scan that never ends.
        Guid clusterB = Guid.NewGuid();
        _context.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterB,
            TenantId = _tenantId,
            EnvironmentId = _context.Environments.First().Id,
            Name = "c2",
            ApiServerUrl = "https://k8s.example.com",
        });
        _context.SaveChanges();

        // Recent, because routing asks where telemetry is arriving now, not where it once did.
        DateTime now = DateTime.UtcNow;
        LogSegmentManager mgr = ManagerWith(Log(now.AddMinutes(-5), "prod", "api-1", 2, "cluster A only"));
        SegmentLogService svc = NewService();

        (await svc.HasDataAsync(_clusterId)).Should().BeTrue();    // from the active index
        (await svc.HasDataAsync(clusterB)).Should().BeFalse();

        await mgr.RollAndSealAsync();                              // now it is only in a sealed segment

        (await svc.HasDataAsync(_clusterId)).Should().BeTrue();
        (await svc.HasDataAsync(clusterB)).Should().BeFalse();
    }

    [Fact]
    public async Task Labels_And_Histogram_AreComputed()
    {
        DateTime t0 = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        LogSegmentManager mgr = ManagerWith(
            Log(t0.AddSeconds(1), "prod", "api-1", 2, "a"),
            Log(t0.AddSeconds(2), "prod", "api-2", 4, "b"),
            Log(t0.AddSeconds(3), "staging", "worker-1", 1, "c"));
        SegmentLogService svc = NewService();

        // Wide discovery window: the fixtures are timestamped at a fixed absolute date, so scan well
        // past it (the default is only the last hour) to discover every namespace/pod regardless of age.
        const int allTime = 10_000_000;
        (await svc.GetNamespacesAsync(_clusterId, allTime)).Data.Should().BeEquivalentTo(["prod", "staging"]);
        (await svc.GetPodsAsync(_clusterId, "prod", allTime)).Data.Should().BeEquivalentTo(["api-1", "api-2"]);

        var hist = await svc.GetHistogramAsync(
            _clusterId, new LogQueryFilter { Namespaces = ["prod", "staging"] }, t0, t0.AddMinutes(1), buckets: 4);
        hist.IsSuccess.Should().BeTrue();
        hist.Data!.Sum(b => b.Total).Should().Be(3);
        hist.Data!.Sum(b => b.Errors).Should().Be(1);
    }

    [Fact]
    public async Task Seal_ThenQuery_RoundTripsThroughObjectStorage()
    {
        DateTime t0 = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        LogSegmentManager mgr = ManagerWith(
            Log(t0.AddSeconds(1), "prod", "api-1", 2, "before seal one"),
            Log(t0.AddSeconds(2), "prod", "api-1", 4, "ERROR before seal two", "t-1"));

        TelemetrySegment? sealed1 = await mgr.RollAndSealAsync();
        sealed1.Should().NotBeNull();
        sealed1!.DocCount.Should().Be(2);
        mgr.ActiveDocCount.Should().Be(0); // active index rotated to a fresh empty one

        // Catalog row persisted.
        await using (ApplicationDbContext db = _factory.CreateDbContext())
            (await db.TelemetrySegments.CountAsync()).Should().Be(1);

        // The logs are now only in the sealed segment; a query must fetch it back from object storage.
        SegmentLogService svc = NewService();
        var result = await svc.QueryAsync(
            _clusterId, new LogQueryFilter { Namespaces = ["prod"] }, t0, t0.AddMinutes(1));
        result.IsSuccess.Should().BeTrue();
        result.Data!.SelectMany(s => s.Entries).Should().HaveCount(2);

        // A write after sealing lands in the new active index and is unioned with the sealed segment.
        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0.AddSeconds(3), "prod", "api-1", 2, "after seal three")]);
        var after = await svc.QueryAsync(_clusterId, new LogQueryFilter { Namespaces = ["prod"] }, t0, t0.AddMinutes(1));
        after.Data!.SelectMany(s => s.Entries).Should().HaveCount(3);
    }

    [Fact]
    public async Task Retention_DropsExpiredSegments()
    {
        DateTime old = DateTime.UtcNow.AddDays(-30);
        LogSegmentManager mgr = NewManager(retentionDays: 14);
        mgr.WriteLogs(_tenantId, _clusterId, [Log(old, "prod", "api-1", 2, "ancient line")]);
        await mgr.RollAndSealAsync();

        await using (ApplicationDbContext db = _factory.CreateDbContext())
            (await db.TelemetrySegments.CountAsync()).Should().Be(1);

        int dropped = await mgr.DropExpiredAsync();
        dropped.Should().Be(1);

        await using (ApplicationDbContext db = _factory.CreateDbContext())
            (await db.TelemetrySegments.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Reclaiming_disk_drops_the_oldest_segments_first()
    {
        // The volume guard's last resort. It takes by event time, not seal time: a late-sealed backfill of
        // last month's logs is older data than something sealed before it, and dropping by seal order
        // would keep the wrong one.
        DateTime t0 = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        LogSegmentManager mgr = NewManager(retentionDays: 90);

        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0.AddDays(-30), "prod", "api-1", 2, "oldest")]);
        await mgr.RollAndSealAsync();
        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0.AddDays(-10), "prod", "api-1", 2, "middle")]);
        await mgr.RollAndSealAsync();
        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0, "prod", "api-1", 2, "newest")]);
        await mgr.RollAndSealAsync();

        (int dropped, long freed) = await mgr.DropOldestAsync(bytesToFree: 1);

        dropped.Should().Be(1);
        freed.Should().BeGreaterThan(0);

        await using ApplicationDbContext db = _factory.CreateDbContext();
        List<DateTime> left = await db.TelemetrySegments.Select(s => s.MaxTs).OrderBy(t => t).ToListAsync();
        left.Should().HaveCount(2);
        left[0].Should().BeCloseTo(t0.AddDays(-10), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Reclaiming_disk_never_empties_a_signal_completely()
    {
        // An index that has deleted its way to empty answers every query with silence, which reads as
        // "nothing happened" rather than "the disk filled up" — a storage problem turned into an
        // invisible monitoring problem. However much is asked for, one segment stays.
        DateTime t0 = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        LogSegmentManager mgr = NewManager(retentionDays: 90);

        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0.AddDays(-2), "prod", "api-1", 2, "older")]);
        await mgr.RollAndSealAsync();
        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0, "prod", "api-1", 2, "newer")]);
        await mgr.RollAndSealAsync();

        await mgr.DropOldestAsync(bytesToFree: long.MaxValue);

        await using ApplicationDbContext db = _factory.CreateDbContext();
        (await db.TelemetrySegments.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Reclaiming_nothing_is_a_no_op()
    {
        DateTime t0 = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        LogSegmentManager mgr = NewManager(retentionDays: 90);
        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0, "prod", "api-1", 2, "keep me")]);
        await mgr.RollAndSealAsync();

        (int dropped, long freed) = await mgr.DropOldestAsync(bytesToFree: 0);

        dropped.Should().Be(0);
        freed.Should().Be(0);
        await using ApplicationDbContext db = _factory.CreateDbContext();
        (await db.TelemetrySegments.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_dropped_segment_stops_being_queryable_and_its_archive_goes()
    {
        // Catalog row and archive must go together. A row without an archive faults every query that
        // plans around it; an archive without a row is bytes nothing will ever reclaim.
        DateTime t0 = new(2026, 7, 7, 12, 0, 0, DateTimeKind.Utc);
        LogSegmentManager mgr = NewManager(retentionDays: 90);

        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0.AddDays(-5), "prod", "api-1", 4, "ERROR ancient")]);
        await mgr.RollAndSealAsync();
        mgr.WriteLogs(_tenantId, _clusterId, [Log(t0, "prod", "api-1", 4, "ERROR recent")]);
        await mgr.RollAndSealAsync();

        string archives = Path.Combine(_tempDirs[^1], "blobs");
        int before = Directory.EnumerateFiles(archives, "*", SearchOption.AllDirectories).Count();

        await mgr.DropOldestAsync(bytesToFree: 1);

        Directory.EnumerateFiles(archives, "*", SearchOption.AllDirectories).Count().Should().Be(before - 1);

        SegmentLogService svc = NewService();
        var result = await svc.QueryAsync(
            _clusterId, new LogQueryFilter { Namespaces = ["prod"] }, t0.AddDays(-10), t0.AddMinutes(1));

        List<LokiLogEntry> entries = result.Data!.SelectMany(seg => seg.Entries).ToList();
        entries.Should().ContainSingle(e => e.Line.Contains("recent"));
        entries.Should().NotContain(e => e.Line.Contains("ancient"));
    }

    [Fact]
    public async Task Search_Over_50k_Logs_CostsAFractionOfIndexingThem()
    {
        DateTime t0 = new(2026, 7, 7, 0, 0, 0, DateTimeKind.Utc);
        var records = new List<LogIngestRecord>(50_000);
        for (int i = 0; i < 50_000; i++)
        {
            short sev = (short)(i % 25 == 0 ? 4 : 2);
            string body = i % 25 == 0 ? $"ERROR request {i} failed with timeout" : $"handled request {i} ok";
            records.Add(Log(t0.AddMilliseconds(i * 10), "prod", $"api-{i % 8}", sev, body,
                i % 25 == 0 ? $"trace-{i}" : null));
        }
        LogSegmentManager mgr = NewManager();

        // Indexing these same 50,000 rows is the yardstick. It is a substantial, known unit of work over
        // exactly this data on exactly this machine in this run, so it absorbs whatever else the host
        // happens to be doing — which a millisecond constant cannot. This test used to assert one, and it
        // failed on a developer machine that was merely busy compiling something else; a bound that
        // measures the host rather than the code teaches a team to re-run rather than to read.
        var ingestWatch = Stopwatch.StartNew();
        mgr.WriteLogs(_tenantId, _clusterId, records);
        ingestWatch.Stop();

        SegmentLogService svc = NewService();

        var filter = new LogQueryFilter { Namespaces = ["prod"], Text = "timeout", MinLevel = LogLevel.Error };

        // Best of three, not one. Contention on a shared machine is BURSTY: a single measurement can land
        // entirely inside someone else's compile and read several times the true cost, which is what makes
        // a one-shot timing test flap. The minimum is the sample least polluted by whatever else was
        // running, and for a regression guard — comparing implementations, not measuring cold latency —
        // that is the number worth asserting on.
        long searchMs = long.MaxValue;
        KubernetesOperationResult<List<LokiLogStream>>? result = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var sw = Stopwatch.StartNew();
            result = await svc.QueryAsync(_clusterId, filter, t0, t0.AddDays(1), limit: 200);
            sw.Stop();
            searchMs = Math.Min(searchMs, sw.ElapsedMilliseconds);
        }

        result!.IsSuccess.Should().BeTrue();
        result.Data!.SelectMany(s => s.Entries).Should().NotBeEmpty();

        // An inverted index answers a selective query in a small fraction of what it cost to build:
        // measured idle, ~2.7s to index and ~40ms to search, about 70x. A tenth of the indexing time
        // leaves an order of magnitude of headroom and still fails the case this guards — the Postgres
        // store this replaced took over 5s on the same shape, roughly TWICE its own ingest time.
        long budget = Math.Max(1000, ingestWatch.ElapsedMilliseconds / 10);
        searchMs.Should().BeLessThan(budget,
            "a filtered search must cost a fraction of what indexing the same rows cost "
            + "(indexing {0} rows took {1}ms)", records.Count, ingestWatch.ElapsedMilliseconds);
    }

    [Fact]
    public async Task PodDropdown_StaysFast_WhenTheIndexHoldsTensOfThousandsOfPodNames()
    {
        // Pod names churn: every rollout, every restart, every CronJob run mints a new one, and a
        // management-plane segment holds all of them for every cluster of the tenant. So the number of
        // DISTINCT pod values in the index runs into the tens of thousands while the dropdown the viewer
        // wants is a few dozen — and an implementation whose cost follows the former rather than the
        // caller's own filter takes tens of seconds to fill a picker that sits in front of the search.
        // That is what this pins: 25k pod names, four leaves, one namespace asked for. Kept deliberately
        // small enough not to starve the rest of the suite, which runs test classes in parallel.
        DateTime t0 = DateTime.UtcNow.AddMinutes(-30);
        LogSegmentManager mgr = NewManager();

        const int lines = 50_000, distinctPods = 25_000, leaves = 4;
        for (int leaf = 0; leaf < leaves; leaf++)
        {
            var batch = new List<LogIngestRecord>(lines / leaves);
            for (int i = 0; i < lines / leaves; i++)
            {
                int n = leaf * (lines / leaves) + i;
                // Two namespaces; the queried one carries a small, stable set of pods, the other carries
                // the churn. Neither the count nor the cost of the noise may reach the answer.
                bool quiet = n % 10 == 0;
                string ns = quiet ? "prod" : "batch";
                string pod = quiet ? $"api-{n / 10 % 6}" : $"job-{n % distinctPods}-7f3c9a1e";
                batch.Add(Log(t0.AddMilliseconds(n), ns, pod, 2, $"line {n}"));
            }
            mgr.WriteLogs(_tenantId, _clusterId, batch);
            if (leaf < leaves - 1) await mgr.RollAndSealAsync();
        }

        SegmentLogService svc = NewService();

        // Baseline: the SEARCH this dropdown sits in front of, over the same index. Measuring against it
        // rather than against a millisecond constant is what makes this test about the code instead of
        // about the machine — a loaded laptop or a small CI runner slows both numbers together, and the
        // ratio is what the defect changed. (Absolute bounds here failed on a developer machine that was
        // merely busy, which teaches a team to re-run rather than to read.)
        var searchWatch = Stopwatch.StartNew();
        await svc.QueryAsync(_clusterId, new LogQueryFilter { Namespaces = ["prod"] }, t0.AddHours(-1), DateTime.UtcNow, 200);
        searchWatch.Stop();

        var podWatch = Stopwatch.StartNew();
        KubernetesOperationResult<List<string>> pods = await svc.GetPodsAsync(_clusterId, "prod", 60);
        podWatch.Stop();

        pods.Data.Should().BeEquivalentTo(["api-0", "api-1", "api-2", "api-3", "api-4", "api-5"]);

        // Reading the values off the filter's own matched documents costs about what matching them costs,
        // so the dropdown lands at a fraction of the search. The probe-per-distinct-value implementation
        // this replaced cost roughly 250x the search on this shape (10.4s against 41ms when it was first
        // measured), because its work followed the whole index rather than the query. Ten times the search
        // is far above the former and far below the latter.
        long budget = Math.Max(1000, searchWatch.ElapsedMilliseconds * 10);
        podWatch.ElapsedMilliseconds.Should().BeLessThan(budget,
            "filling the pod dropdown must cost what the query costs, not what the index holds "
            + "(search took {0}ms)", searchWatch.ElapsedMilliseconds);
    }

    [Fact]
    public async Task Labels_DescribeTheSelectedWindow_NotTheWholeSegment()
    {
        // A segment spans far more time than the range the viewer asked for, so bounding the query to the
        // window only by which SEGMENTS it opens leaves the dropdown describing a different period than
        // the log list below it: a pod retired an hour ago is offered, and searching for it finds nothing.
        DateTime now = DateTime.UtcNow;
        LogSegmentManager mgr = ManagerWith(
            Log(now.AddMinutes(-90), "prod", "retired-pod", 2, "before the window"),
            Log(now.AddMinutes(-5), "prod", "live-pod", 2, "inside the window"));

        SegmentLogService svc = NewService();

        (await svc.GetPodsAsync(_clusterId, "prod", 60)).Data.Should().BeEquivalentTo(["live-pod"]);
        // Widen the window and the retired pod is offered again — it was never dropped, only out of range.
        (await svc.GetPodsAsync(_clusterId, "prod", 180)).Data
            .Should().BeEquivalentTo(["live-pod", "retired-pod"]);
    }

    [Fact]
    public async Task LabelCache_DoesNotServeOneTiersAnswerAsAnothers()
    {
        // One PROCESS runs more than one instance of this service at different scopes — the indexer serves
        // its public routes over the whole index and the querier's internal ones over the hot tier alone —
        // and the label cache is static. Keyed without the scope, the first question asked wins for the
        // next 30 seconds whichever tier asked it, and the sealed tier legitimately answers "no pods" for
        // a window whose data has not been sealed yet. That empty list then IS the pod dropdown.
        DateTime now = DateTime.UtcNow;
        LogSegmentManager mgr = ManagerWith(Log(now.AddMinutes(-5), "prod", "api-1", 2, "live"));

        // Nothing is sealed, so the sealed tier is genuinely empty — and must stay a successful, empty
        // answer rather than becoming every other tier's answer.
        var sealedTier = new SegmentLogService(
            new LogTierRegistries(_registry!, null, new SegmentEngineOptions()),
            _resolver, NullLogger<SegmentLogService>.Instance, SegmentScope.Sealed);
        var wholeIndex = new SegmentLogService(
            new LogTierRegistries(_registry!, null, new SegmentEngineOptions()),
            _resolver, NullLogger<SegmentLogService>.Instance, SegmentScope.All);

        KubernetesOperationResult<List<string>> sealedPods = await sealedTier.GetPodsAsync(_clusterId, "prod", 60);
        sealedPods.IsSuccess.Should().BeTrue();
        sealedPods.Data.Should().BeEmpty();

        // Same tenant, cluster, field, namespace and window — every component of the old cache key.
        (await wholeIndex.GetPodsAsync(_clusterId, "prod", 60)).Data.Should().BeEquivalentTo(["api-1"]);
        (await wholeIndex.GetNamespacesAsync(_clusterId, 60)).Data.Should().BeEquivalentTo(["prod"]);
    }

    [Fact]
    public async Task Tenants_AreIsolated_NoCrossTenantLogs()
    {
        // A second tenant + cluster. Telemetry must be tenant-scoped: neither tenant can see the other's logs.
        Guid tenantB = Guid.NewGuid(), clusterB = Guid.NewGuid(), envB = Guid.NewGuid();
        _context.Tenants.Add(new Tenant { Id = tenantB, Name = "Beta", Slug = "beta-" + tenantB.ToString("N")[..8] });
        _context.Environments.Add(new Environment { Id = envB, TenantId = tenantB, Name = "prod" });
        _context.KubernetesClusters.Add(new KubernetesCluster
        {
            Id = clusterB, TenantId = tenantB, EnvironmentId = envB, Name = "c2", ApiServerUrl = "https://k8s.example.com",
        });
        _context.SaveChanges();

        DateTime t0 = new(2026, 7, 8, 12, 0, 0, DateTimeKind.Utc);
        SegmentManagerRegistry<LogSegmentManager> reg = Registry();
        reg.For(_tenantId).WriteLogs(_tenantId, _clusterId, [Log(t0, "prod", "api-1", 2, "tenant A private log")]);
        reg.For(tenantB).WriteLogs(tenantB, clusterB, [Log(t0, "prod", "api-1", 2, "tenant B private log")]);

        // Seal tenant A so its data lives only in a sealed (tenant-scoped) segment; B stays in its active index.
        await reg.For(_tenantId).RollAndSealAsync();

        SegmentLogService svc = NewService();
        var window = (from: t0.AddMinutes(-1), to: t0.AddMinutes(1));
        var a = await svc.QueryAsync(_clusterId, new LogQueryFilter { Namespaces = ["prod"] }, window.from, window.to);
        var b = await svc.QueryAsync(clusterB, new LogQueryFilter { Namespaces = ["prod"] }, window.from, window.to);

        a.Data!.SelectMany(s => s.Entries).Should().ContainSingle().Which.Line.Should().Contain("tenant A");
        b.Data!.SelectMany(s => s.Entries).Should().ContainSingle().Which.Line.Should().Contain("tenant B");

        // Cross-tenant catalog isolation: each tenant's sealed/active segments are tagged with its TenantId.
        await using ApplicationDbContext db = _factory.CreateDbContext();
        (await db.TelemetrySegments.CountAsync(s => s.TenantId == tenantB)).Should().Be(0); // B not sealed yet
        (await db.TelemetrySegments.Where(s => s.Signal == "logs").AllAsync(s => s.TenantId == _tenantId)).Should().BeTrue();
    }

    public void Dispose()
    {
        foreach (SegmentManagerRegistry<LogSegmentManager> r in _registries) r.Dispose();
        _context.Dispose();
        _connection.Dispose();
        foreach (string d in _tempDirs)
            try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch { /* temp */ }
    }
}
