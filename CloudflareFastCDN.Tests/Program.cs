using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CloudflareFastCDN;
using CloudflareFastCDN.Settings;
using CloudflareFastCDN.Utils;
using CloudflareFastCDN.Web;

var tempDir = Path.Combine(Path.GetTempPath(), $"cfcdn_tests_{Guid.NewGuid():N}");
Directory.CreateDirectory(tempDir);

var passed = 0;
var failed = 0;

async Task RunTestAsync(string name, Func<Task> body)
{
    try
    {
        await body();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex}");
        failed++;
    }
}

void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

// 1. AtomicFile
await RunTestAsync("AtomicFile write/overwrite leaves no temp files", () =>
{
    var path = Path.Combine(tempDir, "sub", "state.json");
    AtomicFile.WriteAllText(path, "{\"v\":1}");
    AtomicFile.WriteAllText(path, "{\"v\":2}");
    Assert(File.ReadAllText(path) == "{\"v\":2}", "Content mismatch after overwrite");
    var leftovers = Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp.*");
    Assert(leftovers.Length == 0, $"Found leftover temp files: {leftovers.Length}");
    return Task.CompletedTask;
});

// 2. TcpPing: instance _pingCount isolation & RST/closed port rejection
await RunTestAsync("TcpPing isolates pingCount and rejects closed port (no 1ms RST false positive)", async () =>
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var openPort = ((IPEndPoint)listener.LocalEndpoint).Port;

    // Reserve a closed port by starting and stopping a listener
    int closedPort;
    using (var closedListener = new TcpListener(IPAddress.Loopback, 0))
    {
        closedListener.Start();
        closedPort = ((IPEndPoint)closedListener.LocalEndpoint).Port;
    }

    var acceptCts = new CancellationTokenSource();
    var acceptTask = Task.Run(async () =>
    {
        while (!acceptCts.IsCancellationRequested)
        {
            try
            {
                using var c = await listener.AcceptTcpClientAsync(acceptCts.Token);
            }
            catch
            {
                break;
            }
        }
    });

    try
    {
        var pingOpen = new TcpPing(new List<IPAddress> { IPAddress.Loopback }, pingCount: 3, port: openPort);
        var pingTwo = new TcpPing(new List<IPAddress> { IPAddress.Loopback }, pingCount: 2, port: openPort);
        var resOpen = await pingOpen.RunAsync();
        var resTwo = await pingTwo.RunAsync();
        Assert(resOpen.Count == 1 && resOpen[0].Sended == 3 && resOpen[0].Received == 3,
            $"Expected 3/3 on pingOpen, got count={resOpen.Count} sended={resOpen.FirstOrDefault()?.Sended}");
        Assert(resTwo.Count == 1 && resTwo[0].Sended == 2 && resTwo[0].Received == 2,
            $"Expected 2/2 on pingTwo");

        var pingClosed = new TcpPing(new List<IPAddress> { IPAddress.Loopback }, pingCount: 3, port: closedPort);
        var resClosed = await pingClosed.RunAsync();
        Assert(resClosed.Count == 0, $"Closed port should yield 0 results, got {resClosed.Count}");
    }
    finally
    {
        acceptCts.Cancel();
        listener.Stop();
        await acceptTask;
    }
});

// 3. Httping: timeout does NOT set SkipNode, early exit works, 403 sets SkipNode
await RunTestAsync("Httping handles 4/5 with 1 timeout, early exit, and 403 SkipNode", async () =>
{
    var oldUrl = AppConfig.HttpProbeUrl;
    var oldTimeout = AppConfig.HttpProbeTimeoutMs;
    AppConfig.HttpProbeTimeoutMs = 250;

    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    AppConfig.HttpProbeUrl = $"http://127.0.0.1:{port}/";

    var mode = "four_ok_one_timeout";
    var reqCount = 0;
    var cts = new CancellationTokenSource();
    var serverTask = Task.Run(async () =>
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cts.Token);
            }
            catch
            {
                break;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var buf = new byte[4096];
                    try
                    {
                        while (!cts.IsCancellationRequested)
                        {
                            var n = await stream.ReadAsync(buf, cts.Token);
                            if (n == 0) break;

                            var idx = Interlocked.Increment(ref reqCount);
                            if (mode == "four_ok_one_timeout" && idx == 5)
                            {
                                await Task.Delay(800, cts.Token);
                                break;
                            }
                            if (mode == "early_exit")
                            {
                                await Task.Delay(800, cts.Token);
                                break;
                            }

                            var statusLine = mode == "forbidden"
                                ? "HTTP/1.1 403 Forbidden\r\n"
                                : "HTTP/1.1 200 OK\r\n";
                            var resp = Encoding.ASCII.GetBytes(statusLine + "Content-Length: 2\r\nConnection: keep-alive\r\n\r\nok");
                            await stream.WriteAsync(resp, cts.Token);
                            await stream.FlushAsync(cts.Token);
                        }
                    }
                    catch
                    {
                        // ignore disconnect/timeout
                    }
                }
            });
        }
    });

    try
    {
        var httpPing = new Httping();

        // Case A: 4 OK + 1 timeout -> Success==4, SkipNode==false
        reqCount = 0;
        mode = "four_ok_one_timeout";
        var p1 = await httpPing.PingWithOutcome(IPAddress.Loopback, 5, TimeSpan.Zero, TimeSpan.Zero, pauseOnBackoff: false, minRequiredSuccess: 4);
        Assert(p1.Success == 4 && !p1.SkipNode && p1.Total == 5,
            $"Expected 4/5 SkipNode=false, got Success={p1.Success} SkipNode={p1.SkipNode} Error={p1.Error}");

        // Case B: 2 timeouts on 5 probes with minRequiredSuccess=4 -> early exits after 2 requests!
        reqCount = 0;
        mode = "early_exit";
        var p2 = await httpPing.PingWithOutcome(IPAddress.Loopback, 5, TimeSpan.Zero, TimeSpan.Zero, pauseOnBackoff: false, minRequiredSuccess: 4);
        Assert(p2.Success == 0 && !p2.SkipNode && reqCount <= 2,
            $"Expected early exit after <=2 reqs, got reqCount={reqCount}");

        // Case C: 403 -> SkipNode==true
        reqCount = 0;
        mode = "forbidden";
        var p3 = await httpPing.PingWithOutcome(IPAddress.Loopback, 5, TimeSpan.Zero, TimeSpan.Zero, pauseOnBackoff: false, minRequiredSuccess: 4);
        Assert(p3.SkipNode, "Expected 403 to set SkipNode=true");
    }
    finally
    {
        cts.Cancel();
        listener.Stop();
        await serverTask;
        AppConfig.HttpProbeUrl = oldUrl;
        AppConfig.HttpProbeTimeoutMs = oldTimeout;
    }
});

// 4. SwitchState: baseline & health threshold clamp
await RunTestAsync("SwitchState prevents cold baseline drift and clamps health threshold", () =>
{
    SwitchState.StateFilePath = Path.Combine(tempDir, "switch_state.json");
    var st = new SwitchState();
    st.MarkSwitched("1.2.3.4", 120, 100, 450);

    // Noisy supplemental check with 900ms cold must NOT raise CurrentColdMs
    st.UpdateBaseline(200, 180, 900, allowRaiseColdBaseline: false);
    Assert(Math.Abs(st.CurrentColdMs - 450) < 0.01, $"Cold baseline drifted to {st.CurrentColdMs}");

    // Faster measurement CAN lower CurrentColdMs
    st.UpdateBaseline(110, 95, 380, allowRaiseColdBaseline: false);
    Assert(Math.Abs(st.CurrentColdMs - 380) < 0.01, $"Expected cold baseline lowered to 380, got {st.CurrentColdMs}");

    // Telecom (threshold 700): 450*1.8=810, 300*1.8->clamped 700, 900*1.8->capped 1050
    Assert(Math.Abs(SwitchState.ComputeHealthSlowThreshold(300, 700) - 700) < 0.01, "Expected 700 floor");
    Assert(Math.Abs(SwitchState.ComputeHealthSlowThreshold(450, 700) - 810) < 0.01, "Expected 810");
    Assert(Math.Abs(SwitchState.ComputeHealthSlowThreshold(900, 700) - 1050) < 0.01, "Expected 1050 cap");

    // Unicom (threshold 1000): 750*1.8=1350, 950*1.8->capped 1500
    Assert(Math.Abs(SwitchState.ComputeHealthSlowThreshold(750, 1000) - 1350) < 0.01, "Expected 1350");
    Assert(Math.Abs(SwitchState.ComputeHealthSlowThreshold(950, 1000) - 1500) < 0.01, "Expected 1500 cap");
    return Task.CompletedTask;
});

// 5. Coarse screening cold-start ranking
await RunTestAsync("RankCoarseResults prioritizes cold-stable candidates over warm-fast cold-1800ms traps", () =>
{
    var list = new List<(IPAddress Ip, double WarmScore, double ColdMs)>
    {
        (IPAddress.Parse("10.0.0.1"), 95, 1800),
        (IPAddress.Parse("10.0.0.2"), 120, 380),
        (IPAddress.Parse("10.0.0.3"), 110, 820),
        (IPAddress.Parse("10.0.0.4"), 90, 1500)
    };
    var ranked = CloudflareFastCDN.Program.RankCoarseResults(list, 700);
    Assert(ranked[0].Ip.ToString() == "10.0.0.2", $"Expected 10.0.0.2 first, got {ranked[0].Ip}");
    Assert(ranked[1].Ip.ToString() == "10.0.0.3", $"Expected 10.0.0.3 second, got {ranked[1].Ip}");
    Assert(ranked[2].Ip.ToString() == "10.0.0.4", $"Expected 10.0.0.4 third (lower cold in tier2), got {ranked[2].Ip}");
    Assert(ranked[3].Ip.ToString() == "10.0.0.1", $"Expected 10.0.0.1 last, got {ranked[3].Ip}");
    return Task.CompletedTask;
});

// 6. SubnetScoreTable: legacy load, EMA, failure pull-up, time decay, snapshot
await RunTestAsync("SubnetScoreTable penalizes zombie subnets and applies EMA + time decay", () =>
{
    var tablePath = Path.Combine(tempDir, "subnet_scores.json");
    SubnetScoreTable.TableFilePath = tablePath;

    var ipFile = Path.Combine(tempDir, "ip.txt");
    File.WriteAllText(ipFile, "172.64.229.0/24\n172.64.52.0/24\n108.162.198.0/24\n");

    // Legacy JSON without HttpScore/Failures
    var nowStr = TimestampedConsole.Now.ToString("yyyy-MM-dd HH:mm:ss");
    var oldStr = TimestampedConsole.Now.AddDays(-14).ToString("yyyy-MM-dd HH:mm:ss");
    File.WriteAllText(tablePath, JsonSerializer.Serialize(new[]
    {
        new { Subnet = "172.64.229.0/24", BestScore = 200.0, Hits = 1, TcpScore = 300.0, TcpSamples = 5, LastSeen = nowStr },
        new { Subnet = "108.162.198.0/24", BestScore = 200.0, Hits = 2, TcpScore = 300.0, TcpSamples = 5, LastSeen = oldStr }
    }));

    var table = new SubnetScoreTable();
    table.Load(ipFile);

    // 14-day old subnet should decay toward 500: 500 + (200-500)*0.25 = 425
    var decayed = table.ScoreOf("108.162.198.0/24");
    Assert(Math.Abs(decayed - 425) < 5, $"Expected decayed score ~425, got {decayed}");

    // 3 HTTP failures on zombie 172.64.229.0/24 must push effective score > 500
    var zombieIp = IPAddress.Parse("172.64.229.10");
    table.RecordHttpFailure(zombieIp);
    table.RecordHttpFailure(zombieIp);
    table.RecordHttpFailure(zombieIp);
    var penalized = table.ScoreOf("172.64.229.0/24");
    Assert(penalized > 500, $"Expected penalized zombie score > 500, got {penalized}");

    // Fresh hit on 172.64.52.0/24
    table.RecordHit(IPAddress.Parse("172.64.52.10"), 220);
    table.RecordHit(IPAddress.Parse("172.64.52.20"), 260);
    var snap = table.GetSnapshot(10);
    Assert(snap.TotalSubnets == 3 && snap.TopSubnets.Count >= 2, "Invalid snapshot counts");
    Assert(snap.TopSubnets[0].Subnet == "172.64.52.0/24", $"Expected 172.64.52.0/24 top, got {snap.TopSubnets[0].Subnet}");
    return Task.CompletedTask;
});

// 7. SeedPool: cold-fail tolerance, min protected floor, oldest rotation, quick-switch order
await RunTestAsync("SeedPool preserves floor on cold misses, evicts on hard failures, rotates oldest", () =>
{
    SeedPool.PoolFilePath = Path.Combine(tempDir, "seed_pool.json");
    if (File.Exists(SeedPool.PoolFilePath)) File.Delete(SeedPool.PoolFilePath);

    var pool = new SeedPool();
    pool.AddOrUpdate(IPAddress.Parse("1.1.1.1"), 110, 90);
    pool.AddOrUpdate(IPAddress.Parse("1.1.1.2"), 120, 95);
    pool.AddOrUpdate(IPAddress.Parse("1.1.1.3"), 130, 100);
    pool.AddOrUpdate(IPAddress.Parse("1.1.1.4"), 140, 105);
    pool.AddOrUpdate(IPAddress.Parse("1.1.1.5"), 150, 110);
    pool.Save();

    // Manipulate LastSeen so 1.1.1.5 is oldest and 1.1.1.4 is newer
    var entries = JsonSerializer.Deserialize<List<SeedRecord>>(File.ReadAllText(SeedPool.PoolFilePath))!;
    entries.First(e => e.Ip == "1.1.1.4").LastSeen = "2026-11-28 12:00:00";
    entries.First(e => e.Ip == "1.1.1.5").LastSeen = "2026-11-28 08:00:00";
    File.WriteAllText(SeedPool.PoolFilePath, JsonSerializer.Serialize(entries));

    pool = new SeedPool();
    pool.Load();
    var refine = pool.SelectForRefine(4).Select(ip => ip.ToString()).ToList();
    Assert(refine.Count == 4 && refine.Contains("1.1.1.5"),
        $"Expected SelectForRefine(4) to rotate oldest 1.1.1.5, got {string.Join(",", refine)}");

    // Cold fail 3 times on 1.1.1.4 -> evicted (5 -> 4) and 1.1.1.3 -> evicted (4 -> 3)
    var ip4 = IPAddress.Parse("1.1.1.4");
    Assert(!pool.RecordFailure(ip4, isHardFailure: false), "1st cold fail shouldn't evict");
    Assert(!pool.RecordFailure(ip4, isHardFailure: false), "2nd cold fail shouldn't evict");
    Assert(pool.RecordFailure(ip4, isHardFailure: false), "3rd cold fail should evict when count > 3");

    var ip3 = IPAddress.Parse("1.1.1.3");
    pool.RecordFailure(ip3, isHardFailure: false);
    pool.RecordFailure(ip3, isHardFailure: false);
    Assert(pool.RecordFailure(ip3, isHardFailure: false) && pool.Count == 3, "Expected count == 3");

    // At floor (Count == 3), cold fail 3+ times must NOT evict
    var ip2 = IPAddress.Parse("1.1.1.2");
    for (int i = 0; i < 4; i++)
    {
        Assert(!pool.RecordFailure(ip2, isHardFailure: false), "Cold fail should respect MinProtectedSeeds=3");
    }
    Assert(pool.Count == 3, $"Expected floor 3, got {pool.Count}");

    // QuickSwitch candidates should exclude 1.1.1.1 and rank 0-failure 1.1.1.5 ahead of 4-failure 1.1.1.2
    var qs = pool.GetCandidatesForQuickSwitch("1.1.1.1", 5);
    Assert(qs.Count == 2 && qs[0].Ip == "1.1.1.5", $"Expected 1.1.1.5 before degraded 1.1.1.2, got {qs.FirstOrDefault()?.Ip}");

    // Hard failure evicts even below floor (2 strikes) on a fresh seed
    var ip5 = IPAddress.Parse("1.1.1.5");
    Assert(!pool.RecordFailure(ip5, isHardFailure: true), "1st hard failure shouldn't evict");
    Assert(pool.RecordFailure(ip5, isHardFailure: true) && pool.Count == 2, "Hard failure should evict at 2 strikes");
    return Task.CompletedTask;
});

// 8. Serialization & embedded HTML check
await RunTestAsync("WebJsonContext, DnsPropagationMonitor, SettingsManager, and index.html serialize/load cleanly", () =>
{
    SettingsManager.Initialize(Array.Empty<string>(), isDocker: false);
    DashboardState.RecordHealthEvent("黄牌", "1.2.3.4", null, 950, 810, "首字节 950ms 超过阈值 810ms");
    DashboardState.UpdateRank1AssignedIp("1.2.3.4", 110, 420);
    DashboardState.SetSubnetSummary(new SubnetSummarySnapshot
    {
        TotalSubnets = 5956,
        RecordedSubnets = 100,
        HttpHitSubnets = 10,
        TopSubnets = new List<SubnetEntrySnapshot>
        {
            new() { Subnet = "172.64.52.0/24", Score = 190.5, BestScore = 186.7, Hits = 12, Failures = 1, TcpScore = 300, WeightPct = 0.85, LastSeen = "2026-11-28 13:00:00" }
        }
    });

    var statusJson = Encoding.UTF8.GetString(DashboardState.GetStatusJson());
    Assert(statusJson.Contains("healthEvents") && statusJson.Contains("subnetSummary"), "Status JSON missing new fields");

    var historyJson = Encoding.UTF8.GetString(DashboardState.GetHistoryJson());
    Assert(historyJson.Contains("runs"), "History JSON invalid");

    var propJson = Encoding.UTF8.GetString(DnsPropagationMonitor.GetResponseJson());
    Assert(propJson.Contains("overall"), "Propagation JSON invalid");

    var settings = SettingsManager.GetSettings();
    Assert(settings.Groups.Any(g => g.Items.Any(i => i.Key == "VERBOSE_TCP_LOG")), "Missing VERBOSE_TCP_LOG setting");
    Assert(settings.Groups.Any(g => g.Items.Any(i => i.Key == "HTTP_SPEEDTEST_URL")), "Missing HTTP_SPEEDTEST_URL setting");
    Assert(settings.Groups.Any(g => g.Items.Any(i => i.Key == "MIN_SPEED_MBPS")), "Missing MIN_SPEED_MBPS setting");
    Assert(settings.Groups.Any(g => g.Items.Any(i => i.Key == "TARGET_SPEED_MBPS")), "Missing TARGET_SPEED_MBPS setting");

    using var stream = typeof(DashboardState).Assembly.GetManifestResourceStream("CloudflareFastCDN.Web.index.html");
    Assert(stream != null, "Missing embedded index.html");
    using var reader = new StreamReader(stream!);
    var html = reader.ReadToEnd();
    Assert(html.Contains("healthBody") && html.Contains("subnetBody") && html.Contains("dnsPropBody"), "index.html missing new dashboard sections");
    return Task.CompletedTask;
});

// 9. Httping.SpeedTest: SPA 200-OK trap defense, minimum payload threshold, no 5-min timeout backoff
await RunTestAsync("Httping.SpeedTest rejects SPA HTML fallback & tiny payload without timeout backoff", async () =>
{
    var oldProbeUrl = AppConfig.HttpProbeUrl;
    var oldSpeedUrl = AppConfig.HttpSpeedTestUrl;
    var oldSpeedTimeout = AppConfig.HttpSpeedTestTimeoutMs;
    var oldIdleTimeout = AppConfig.HttpSpeedTestIdleTimeoutMs;

    AppConfig.HttpSpeedTestTimeoutMs = 300;
    AppConfig.HttpSpeedTestIdleTimeoutMs = 200;

    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var cts = new CancellationTokenSource();

    var currentPathMode = "spa_small";
    var serverTask = Task.Run(async () =>
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cts.Token);
            }
            catch
            {
                break;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var reqBuf = new byte[4096];
                    try
                    {
                        var n = await stream.ReadAsync(reqBuf, cts.Token);
                        if (n == 0) return;

                        if (currentPathMode == "timeout")
                        {
                            await Task.Delay(700, cts.Token);
                            return;
                        }

                        byte[] body;
                        string contentType;
                        switch (currentPathMode)
                        {
                            case "spa_small":
                                contentType = "text/html; charset=utf-8";
                                body = Encoding.UTF8.GetBytes(new string('a', 700));
                                break;
                            case "spa_large_html":
                                contentType = "text/html; charset=utf-8";
                                body = Encoding.UTF8.GetBytes(new string('b', 80 * 1024));
                                break;
                            case "json_too_small":
                                contentType = "application/json";
                                body = Encoding.UTF8.GetBytes(new string('c', 16 * 1024));
                                break;
                            default:
                                contentType = "application/json";
                                body = Encoding.UTF8.GetBytes(new string('d', 128 * 1024));
                                break;
                        }

                        var header = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(header, cts.Token);
                        await stream.WriteAsync(body, cts.Token);
                        await stream.FlushAsync(cts.Token);
                    }
                    catch
                    {
                        // ignore timeout/disconnect
                    }
                }
            });
        }
    });

    try
    {
        var httpPing = new Httping();

        // a) 700 B text/html SPA fallback
        currentPathMode = "spa_small";
        AppConfig.HttpSpeedTestUrl = $"http://127.0.0.1:{port}/data/catalog.std.json";
        var resA = await httpPing.SpeedTest(IPAddress.Loopback);
        Assert(!resA.success && resA.missing, $"Case A expected missing=true, got success={resA.success} missing={resA.missing}");

        // b) 80 KB text/html SPA fallback (non-.html path)
        currentPathMode = "spa_large_html";
        var resB = await httpPing.SpeedTest(IPAddress.Loopback);
        Assert(!resB.success && resB.missing, $"Case B expected missing=true for text/html on non-html path");

        // c) 16 KB application/json (< 64 KB)
        currentPathMode = "json_too_small";
        var resC = await httpPing.SpeedTest(IPAddress.Loopback);
        Assert(!resC.success && resC.missing && resC.bytesRead == 16 * 1024, $"Case C expected missing=true for 16KB payload");

        // d) 128 KB application/json valid payload
        currentPathMode = "json_ok";
        var resD = await httpPing.SpeedTest(IPAddress.Loopback);
        Assert(resD.success && !resD.missing && resD.bytesRead == 128 * 1024 && resD.mbps > 0,
            $"Case D expected valid speedtest, got success={resD.success} bytes={resD.bytesRead} mbps={resD.mbps}");

        // e) Timeout must return quickly without 5-min backoff stall
        currentPathMode = "timeout";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var resE = await httpPing.SpeedTest(IPAddress.Loopback);
        sw.Stop();
        Assert(!resE.success && !resE.missing && sw.ElapsedMilliseconds < 2000,
            $"Case E expected fast timeout failure, elapsed={sw.ElapsedMilliseconds}ms");
    }
    finally
    {
        cts.Cancel();
        listener.Stop();
        await serverTask;
        AppConfig.HttpProbeUrl = oldProbeUrl;
        AppConfig.HttpSpeedTestUrl = oldSpeedUrl;
        AppConfig.HttpSpeedTestTimeoutMs = oldSpeedTimeout;
        AppConfig.HttpSpeedTestIdleTimeoutMs = oldIdleTimeout;
    }
});

// 10. Proposal A scoring: comfort penalty, floor gate, anti-0-pass fallback, SwitchState currentRoundScore
await RunTestAsync("Proposal A ApplySpeedGateAndPenalty and SwitchState same-round evaluation", () =>
{
    Assert(Math.Abs(CloudflareFastCDN.Program.ComputeSpeedAdjustedScore(100, 20, 10) - 100) < 0.001, "Expected 1.0x at >= target");
    Assert(Math.Abs(CloudflareFastCDN.Program.ComputeSpeedAdjustedScore(100, 4, 10) - 121) < 0.001, "Expected +21% penalty at 4/10 Mbps");

    var ipSlow = IPAddress.Parse("10.0.0.1");
    var ipFast = IPAddress.Parse("10.0.0.2");
    var ipReject = IPAddress.Parse("10.0.0.3");
    var ipUntested = IPAddress.Parse("10.0.0.4");

    var list1 = new List<CloudflareFastCDN.Program.SpeedCandidate>
    {
        new(ipSlow, 100, TimeSpan.FromMilliseconds(90), 400, SpeedTested: true, SpeedOk: true, Mbps: 4.0, null),
        new(ipReject, 105, TimeSpan.FromMilliseconds(95), 410, SpeedTested: true, SpeedOk: true, Mbps: 2.5, null),
        new(ipFast, 110, TimeSpan.FromMilliseconds(100), 420, SpeedTested: true, SpeedOk: true, Mbps: 20.0, null),
        new(ipUntested, 112, TimeSpan.FromMilliseconds(102), 425, SpeedTested: false, SpeedOk: false, Mbps: null, null)
    };

    var out1 = CloudflareFastCDN.Program.ApplySpeedGateAndPenalty(list1, bandwidthPriority: false, minSpeedMbps: 4, targetSpeedMbps: 10);
    Assert(!out1.UsedFallback && out1.Survivors[0].Ip.Equals(ipFast), $"Expected 20Mbps ipFast (110) to beat 4Mbps ipSlow (121), got {out1.Survivors[0].Ip}");
    Assert(out1.RejectedReasons.ContainsKey(ipReject.ToString()), "Expected 2.5Mbps candidate to be eliminated");
    Assert(out1.Survivors[^1].Ip.Equals(ipUntested), "Untested candidate must remain after speed-verified survivors");

    // All below floor -> graceful fallback keeps fastest positive candidate
    var list2 = new List<CloudflareFastCDN.Program.SpeedCandidate>
    {
        new(ipSlow, 100, TimeSpan.FromMilliseconds(90), 400, SpeedTested: true, SpeedOk: true, Mbps: 1.5, null),
        new(ipFast, 110, TimeSpan.FromMilliseconds(100), 420, SpeedTested: true, SpeedOk: true, Mbps: 3.2, null),
        new(ipReject, 115, TimeSpan.FromMilliseconds(105), 430, SpeedTested: true, SpeedOk: false, Mbps: null, "Timeout")
    };
    var out2 = CloudflareFastCDN.Program.ApplySpeedGateAndPenalty(list2, bandwidthPriority: false, minSpeedMbps: 4, targetSpeedMbps: 10);
    Assert(out2.UsedFallback && !out2.AllSpeedTestsFailed && out2.Survivors[0].Ip.Equals(ipFast), "Fallback should pick fastest (3.2 Mbps)");
    Assert(out2.RejectedReasons.ContainsKey(ipReject.ToString()) && !out2.RejectedReasons.ContainsKey(ipSlow.ToString()), "Fallback keeps positive candidates");

    // All failed -> fallback preserves latency order cleanly
    var list3 = new List<CloudflareFastCDN.Program.SpeedCandidate>
    {
        new(ipSlow, 100, TimeSpan.FromMilliseconds(90), 400, SpeedTested: true, SpeedOk: false, Mbps: null, "Timeout"),
        new(ipFast, 110, TimeSpan.FromMilliseconds(100), 420, SpeedTested: true, SpeedOk: false, Mbps: null, "Timeout")
    };
    var out3 = CloudflareFastCDN.Program.ApplySpeedGateAndPenalty(list3, bandwidthPriority: false, minSpeedMbps: 4, targetSpeedMbps: 10);
    Assert(out3.UsedFallback && out3.AllSpeedTestsFailed && out3.RejectedReasons.Count == 0 && out3.Survivors[0].Ip.Equals(ipSlow), "All-failed fallback should preserve latency rank");

    // SwitchState evaluates using currentRoundScore (125) instead of stale CurrentScore (105)
    SwitchState.StateFilePath = Path.Combine(tempDir, "switch_state_round.json");
    var st = new SwitchState();
    st.MarkSwitched(ipSlow.ToString(), 105, 90, 400);
    var (swSameScale, _) = st.Evaluate(ipFast.ToString(), 100, currentRank: 2, candidateCount: 5, currentRoundScore: 125);
    Assert(swSameScale, "Expected switch when penalized currentRoundScore (125) makes candidate (100) >15% better");
    return Task.CompletedTask;
});

try
{
    Directory.Delete(tempDir, recursive: true);
}
catch
{
    // ignore temp cleanup failure
}

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
