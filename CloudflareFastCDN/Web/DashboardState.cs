using System.Text.Json;
using CloudflareFastCDN.Utils;

namespace CloudflareFastCDN.Web
{
    internal enum DashboardPhase
    {
        Starting,
        InitialCheck,
        Selecting,
        Revalidating,
        Waiting,
        SupplementalCheck,
        NotConfigured
    }

    /// <summary>
    /// 运行状态与历史数据，供 Web 管理页面读取。所有成员线程安全。
    /// </summary>
    internal static class DashboardState
    {
        private const int MaxLatencySamples = 5000;
        private const int MaxRuns = 200;
        private const int MaxHealthEvents = 50;
        private const int StatusHealthEventLimit = 30;

        private static readonly string HistoryFile =
            File.Exists("/.dockerenv")
                ? "/data/web_history.json"
                : "web_history.json";

        private static readonly object SyncRoot = new();
        private static readonly DateTimeOffset StartedAt = DateTimeOffset.Now;
        private static List<LatencySample> _latency = new();
        private static List<SelectionRun> _runs = new();
        private static List<AssignedIpInfo> _assignedIps = new();
        private static List<DomainGroupInfo> _domainGroups = new();
        private static List<SeedPoolEntry> _seedPool = new();
        private static List<HealthEvent> _healthEvents = new();
        private static SubnetSummaryInfo? _subnetSummary;
        private static DashboardPhase _phase = DashboardPhase.Starting;
        private static string? _phaseDetail;
        private static DateTimeOffset _phaseStartedAt = DateTimeOffset.Now;
        private static DateTimeOffset? _nextCheckAt;
        private static SelectionRun? _currentRun;
        private static int _historyVersion;

        public static DashboardPhase CurrentPhase
        {
            get
            {
                lock (SyncRoot)
                {
                    return _phase;
                }
            }
        }

        public static void Initialize()
        {
            lock (SyncRoot)
            {
                LoadHistory();
            }
        }

        public static void SetDomainGroups(List<DomainGroupInfo> domainGroups)
        {
            lock (SyncRoot)
            {
                _domainGroups = domainGroups;
            }
        }

        public static void SetSeedPoolInfo(IEnumerable<(string Ip, double Score, double DelayMs, string LastSeen)> entries)
        {
            lock (SyncRoot)
            {
                _seedPool = entries
                    .OrderBy(item => item.Score)
                    .Select(item => new SeedPoolEntry
                    {
                        Ip = item.Ip,
                        Score = Round(item.Score),
                        DelayMs = Round(item.DelayMs),
                        LastSeen = item.LastSeen
                    })
                    .ToList();
            }
        }

        public static void SetSubnetSummary(SubnetSummarySnapshot snapshot)
        {
            lock (SyncRoot)
            {
                _subnetSummary = new SubnetSummaryInfo
                {
                    TotalSubnets = snapshot.TotalSubnets,
                    RecordedSubnets = snapshot.RecordedSubnets,
                    HttpHitSubnets = snapshot.HttpHitSubnets,
                    TopSubnets = snapshot.TopSubnets.Select(item => new SubnetEntryInfo
                    {
                        Subnet = item.Subnet,
                        Score = item.Score,
                        BestScore = item.BestScore,
                        Hits = item.Hits,
                        Failures = item.Failures,
                        TcpScore = item.TcpScore,
                        WeightPct = item.WeightPct,
                        LastSeen = item.LastSeen
                    }).ToList()
                };
            }
        }

        public static void RecordHealthEvent(string type, string? ip, string? targetIp, double? latencyMs, double? thresholdMs, string message)
        {
            lock (SyncRoot)
            {
                _healthEvents.Add(new HealthEvent
                {
                    Time = TimestampedConsole.Now,
                    Type = type,
                    Ip = ip ?? string.Empty,
                    TargetIp = targetIp,
                    LatencyMs = Round(latencyMs),
                    ThresholdMs = Round(thresholdMs),
                    Message = message
                });
                if (_healthEvents.Count > MaxHealthEvents)
                {
                    _healthEvents.RemoveRange(0, _healthEvents.Count - MaxHealthEvents);
                }
            }
        }

        public static void UpdateRank1AssignedIp(string ip, double warmMs, double coldMs)
        {
            lock (SyncRoot)
            {
                var now = DateTimeOffset.Now;
                var info = new AssignedIpInfo
                {
                    Rank = 1,
                    Ip = ip,
                    BaselineMs = Round(warmMs),
                    ColdMs = coldMs > 0 ? Round(coldMs) : null,
                    LastDelayMs = Round(warmMs > 0 ? warmMs : coldMs),
                    LastCheckedAt = now,
                    LastCheckOk = true
                };

                var idx = _assignedIps.FindIndex(item => item.Rank == 1);
                if (idx >= 0)
                {
                    _assignedIps[idx] = info;
                }
                else
                {
                    _assignedIps.Add(info);
                    _assignedIps.Sort((a, b) => a.Rank.CompareTo(b.Rank));
                }
            }
        }

        public static void SetPhase(DashboardPhase phase, string? detail = null)
        {
            lock (SyncRoot)
            {
                if (_phase != phase)
                {
                    _phase = phase;
                    _phaseStartedAt = DateTimeOffset.Now;
                }

                _phaseDetail = detail;
                if (phase != DashboardPhase.Waiting && phase != DashboardPhase.SupplementalCheck)
                {
                    _nextCheckAt = null;
                }
            }
        }

        public static void SetWaiting(DateTimeOffset nextCheckAt)
        {
            lock (SyncRoot)
            {
                SetPhase(DashboardPhase.Waiting);
                _nextCheckAt = nextCheckAt;
            }
        }

        public static void SetAssignedIps(IEnumerable<(int Rank, string Ip, double BaselineMs, double ColdMs)> assignedIps)
        {
            lock (SyncRoot)
            {
                var now = DateTimeOffset.Now;
                _assignedIps = assignedIps
                    .OrderBy(item => item.Rank)
                    .Select(item => new AssignedIpInfo
                    {
                        Rank = item.Rank,
                        Ip = item.Ip,
                        BaselineMs = Round(item.BaselineMs),
                        ColdMs = item.ColdMs > 0 ? Round(item.ColdMs) : null,
                        LastDelayMs = Round(item.BaselineMs),
                        LastCheckedAt = now,
                        LastCheckOk = true
                    })
                    .ToList();
            }
        }

        /// <summary>
        /// 记录一次 HTTP 延迟检查；delayMs 为 null 表示检查失败。
        /// delayMs / baselineMs 都是**稳态**延时，coldMs 是冷启动延时（仅展示）。
        /// </summary>
        public static void RecordCheck(int rank, string ip, double? delayMs, string source, double? baselineMs = null, double? coldMs = null)
        {
            lock (SyncRoot)
            {
                var now = DateTimeOffset.Now;
                AddLatencySample(new LatencySample
                {
                    Time = now,
                    Rank = rank,
                    Ip = ip,
                    DelayMs = Round(delayMs),
                    Source = source
                });

                var assigned = _assignedIps.FirstOrDefault(item => item.Rank == rank && item.Ip == ip);
                if (assigned != null)
                {
                    assigned.LastDelayMs = Round(delayMs);
                    assigned.LastCheckedAt = now;
                    assigned.LastCheckOk = delayMs.HasValue;
                    if (coldMs.HasValue && coldMs.Value > 0)
                    {
                        assigned.ColdMs = Round(coldMs.Value);
                    }
                    if (baselineMs.HasValue)
                    {
                        assigned.BaselineMs = Round(baselineMs.Value);
                    }
                    else if (assigned.BaselineMs <= 0 && delayMs.HasValue)
                    {
                        // 基线缺失（首次分配或旧数据）时，用本次测得的延迟补上，避免一直显示 0
                        assigned.BaselineMs = Round(delayMs.Value);
                    }
                }

                SaveHistory();
            }
        }

        public static void BeginRun(string trigger, string mode)
        {
            lock (SyncRoot)
            {
                _currentRun = new SelectionRun
                {
                    Id = (_runs.Count == 0 ? 0 : _runs.Max(run => run.Id)) + 1,
                    StartedAt = DateTimeOffset.Now,
                    Trigger = trigger,
                    Mode = mode
                };
                SetPhase(DashboardPhase.Selecting, "准备抽样");
            }
        }

        public static void UpdateRun(Action<SelectionRun> update, string? phaseDetail = null)
        {
            lock (SyncRoot)
            {
                if (_currentRun != null)
                {
                    update(_currentRun);
                }

                if (phaseDetail != null && _phase == DashboardPhase.Selecting)
                {
                    _phaseDetail = phaseDetail;
                }
            }
        }

        public static void SetSelectionDetail(string detail)
        {
            UpdateRun(_ => { }, detail);
        }

        public static void CompleteRun(IEnumerable<(int Rank, string Ip, double DelayMs, double ColdMs)> assignedIps, bool hadPassedCandidates = true)
        {
            lock (SyncRoot)
            {
                if (_currentRun == null)
                {
                    return;
                }

                var run = _currentRun;
                _currentRun = null;
                run.FinishedAt = DateTimeOffset.Now;
                run.Assigned = assignedIps
                    .Select(item => new RunAssignment { Rank = item.Rank, Ip = item.Ip, DelayMs = Round(item.DelayMs), ColdMs = Round(item.ColdMs) })
                    .ToList();

                if (hadPassedCandidates)
                {
                    run.Note = run.Assigned.Count > 0 ? $"已分配{run.Assigned.Count}个IP"
                        : run.HttpCandidates == 0 ? "没有IP进入HTTP验证阶段"
                        : run.HttpPassed == 0 ? "没有IP通过HTTP验证"
                        : "DNS更新失败";
                }
                else
                {
                    run.Note = run.Assigned.Count > 0
                        ? "无候选通过门槛，保持当前IP"
                        : run.HttpCandidates == 0 ? "没有IP进入HTTP验证阶段" : "没有IP通过HTTP验证";
                }

                _runs.Add(run);
                if (_runs.Count > MaxRuns)
                {
                    _runs.RemoveRange(0, _runs.Count - MaxRuns);
                }

                if (hadPassedCandidates)
                {
                    foreach (var assigned in run.Assigned)
                    {
                        AddLatencySample(new LatencySample
                        {
                            Time = run.FinishedAt.Value,
                            Rank = assigned.Rank,
                            Ip = assigned.Ip,
                            DelayMs = assigned.DelayMs,
                            Source = "优选"
                        });
                    }

                    SetAssignedIps(run.Assigned.Select(item => (item.Rank, item.Ip, item.DelayMs, item.ColdMs)));
                }
                else if (_assignedIps.Count == 0 && run.Assigned.Count > 0)
                {
                    SetAssignedIps(run.Assigned.Select(item => (item.Rank, item.Ip, item.DelayMs, item.ColdMs)));
                }

                SaveHistory();
            }
        }

        public static byte[] GetStatusJson()
        {
            // 先读取控制状态，避免与 RuntimeControl 的锁形成嵌套
            var pending = RuntimeControl.Pending;
            lock (SyncRoot)
            {
                var status = new StatusResponse
                {
                    ServerTime = DateTimeOffset.Now,
                    StartedAt = StartedAt,
                    Phase = FormatPhase(_phase),
                    PhaseDetail = _phaseDetail,
                    PhaseStartedAt = _phaseStartedAt,
                    NextCheckAt = _nextCheckAt,
                    PendingAction = pending switch
                    {
                        ManualCommand.FullSelection => "select",
                        ManualCommand.Revalidate => "revalidate",
                        _ => null
                    },
                    AssignedIps = _assignedIps,
                    DomainGroups = _domainGroups,
                    SeedPool = _seedPool,
                    HealthEvents = _healthEvents.AsEnumerable().Reverse().Take(StatusHealthEventLimit).ToList(),
                    SubnetSummary = _subnetSummary,
                    CurrentRun = _currentRun,
                    CompletedRuns = _runs.Count,
                    LastRunFinishedAt = _runs.Count > 0 ? _runs[^1].FinishedAt : null,
                    HistoryVersion = _historyVersion
                };

                return JsonSerializer.SerializeToUtf8Bytes(status, WebJsonContext.Default.StatusResponse);
            }
        }

        public static byte[] GetHistoryJson()
        {
            lock (SyncRoot)
            {
                var history = new HistoryData
                {
                    Latency = _latency,
                    Runs = _runs
                };

                return JsonSerializer.SerializeToUtf8Bytes(history, WebJsonContext.Default.HistoryData);
            }
        }

        private static void AddLatencySample(LatencySample sample)
        {
            _latency.Add(sample);
            if (_latency.Count > MaxLatencySamples)
            {
                _latency.RemoveRange(0, _latency.Count - MaxLatencySamples);
            }
        }

        private static void LoadHistory()
        {
            if (!File.Exists(HistoryFile))
            {
                return;
            }

            try
            {
                var history = JsonSerializer.Deserialize(File.ReadAllText(HistoryFile), WebJsonContext.Default.HistoryData);
                _latency = history?.Latency ?? new();
                _runs = history?.Runs ?? new();
                _historyVersion++;
                Console.WriteLine($"已加载Web历史数据：{_runs.Count}次优选记录，{_latency.Count}个延迟采样");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"加载Web历史数据失败，将重新记录：{ex.Message}");
            }
        }

        private static void SaveHistory()
        {
            _historyVersion++;
            try
            {
                var history = new HistoryData
                {
                    Latency = _latency,
                    Runs = _runs
                };
                AtomicFile.WriteAllBytes(HistoryFile, JsonSerializer.SerializeToUtf8Bytes(history, WebJsonContext.Default.HistoryData));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"保存Web历史数据失败：{ex.Message}");
            }
        }

        private static string FormatPhase(DashboardPhase phase)
        {
            return phase switch
            {
                DashboardPhase.Starting => "starting",
                DashboardPhase.InitialCheck => "initial-check",
                DashboardPhase.Selecting => "selecting",
                DashboardPhase.Revalidating => "revalidating",
                DashboardPhase.Waiting => "waiting",
                DashboardPhase.SupplementalCheck => "supplemental-check",
                DashboardPhase.NotConfigured => "not-configured",
                _ => "unknown"
            };
        }

        private static double Round(double value)
        {
            return Math.Round(value, 2);
        }

        private static double? Round(double? value)
        {
            return value.HasValue ? Math.Round(value.Value, 2) : null;
        }
    }

    internal sealed class StatusResponse
    {
        public DateTimeOffset ServerTime { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public string Phase { get; set; } = string.Empty;
        public string? PhaseDetail { get; set; }
        public DateTimeOffset PhaseStartedAt { get; set; }
        public DateTimeOffset? NextCheckAt { get; set; }
        public string? PendingAction { get; set; }
        public List<AssignedIpInfo> AssignedIps { get; set; } = new();
        public List<DomainGroupInfo> DomainGroups { get; set; } = new();
        public List<SeedPoolEntry> SeedPool { get; set; } = new();
        public List<HealthEvent> HealthEvents { get; set; } = new();
        public SubnetSummaryInfo? SubnetSummary { get; set; }
        public SelectionRun? CurrentRun { get; set; }
        public int CompletedRuns { get; set; }
        public DateTimeOffset? LastRunFinishedAt { get; set; }
        public int HistoryVersion { get; set; }
    }

    internal sealed class HistoryData
    {
        public List<LatencySample> Latency { get; set; } = new();
        public List<SelectionRun> Runs { get; set; } = new();
    }

    internal sealed class AssignedIpInfo
    {
        public int Rank { get; set; }
        public string Ip { get; set; } = string.Empty;

        /// <summary>稳态延时（热路径），排名依据。</summary>
        public double BaselineMs { get; set; }

        /// <summary>冷启动延时（首次访问体验），不参与排名。</summary>
        public double? ColdMs { get; set; }

        public double? LastDelayMs { get; set; }
        public DateTimeOffset? LastCheckedAt { get; set; }
        public bool LastCheckOk { get; set; }
    }

    internal sealed class LatencySample
    {
        public DateTimeOffset Time { get; set; }
        public int Rank { get; set; }
        public string Ip { get; set; } = string.Empty;
        public double? DelayMs { get; set; }
        public string Source { get; set; } = string.Empty;
    }

    internal sealed class SelectionRun
    {
        public long Id { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public string Trigger { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public int Sampled { get; set; }
        public int FirstRoundPassed { get; set; }
        public int SecondRoundPassed { get; set; }
        public int CachedSampled { get; set; }
        public int CachedPassed { get; set; }

        /// <summary>并发粗筛的候选数（TCP 延迟最低的一批）。</summary>
        public int CoarseCandidates { get; set; }

        /// <summary>粗筛通过、进入串行精测筛选范围的候选数。</summary>
        public int CoarsePassed { get; set; }

        public int HttpCandidates { get; set; }
        public int HttpPassed { get; set; }
        public List<CandidateResult> Candidates { get; set; } = new();
        public List<DnsUpdateResult> DnsUpdates { get; set; } = new();
        public List<RunAssignment> Assigned { get; set; } = new();
        public string? Note { get; set; }
    }

    internal sealed class CandidateResult
    {
        public string Ip { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public double? PingMs { get; set; }
        public int HttpSuccess { get; set; }
        public int HttpTotal { get; set; }
        public double? HttpAvgMs { get; set; }
        public double? Mbps { get; set; }
        public bool Passed { get; set; }
        public string? Error { get; set; }
    }

    internal sealed class DnsUpdateResult
    {
        public string Provider { get; set; } = string.Empty;
        public string Domain { get; set; } = string.Empty;
        public int Rank { get; set; }
        public string Ip { get; set; } = string.Empty;
        public bool Success { get; set; }
    }

    internal sealed class RunAssignment
    {
        public int Rank { get; set; }
        public string Ip { get; set; } = string.Empty;

        /// <summary>稳态延时。</summary>
        public double DelayMs { get; set; }

        /// <summary>冷启动延时。</summary>
        public double ColdMs { get; set; }
    }

    internal sealed class DomainGroupInfo
    {
        public int Rank { get; set; }
        public string Provider { get; set; } = string.Empty;
        public List<string> Domains { get; set; } = new();
    }

    internal sealed class SeedPoolEntry
    {
        public string Ip { get; set; } = string.Empty;
        public double Score { get; set; }
        public double DelayMs { get; set; }
        public string LastSeen { get; set; } = string.Empty;
    }

    internal sealed class HealthEvent
    {
        public DateTimeOffset Time { get; set; }
        public string Type { get; set; } = string.Empty;
        public string Ip { get; set; } = string.Empty;
        public string? TargetIp { get; set; }
        public double? LatencyMs { get; set; }
        public double? ThresholdMs { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    internal sealed class SubnetSummaryInfo
    {
        public int TotalSubnets { get; set; }
        public int RecordedSubnets { get; set; }
        public int HttpHitSubnets { get; set; }
        public List<SubnetEntryInfo> TopSubnets { get; set; } = new();
    }

    internal sealed class SubnetEntryInfo
    {
        public string Subnet { get; set; } = string.Empty;
        public double Score { get; set; }
        public double BestScore { get; set; }
        public int Hits { get; set; }
        public int Failures { get; set; }
        public double TcpScore { get; set; }
        public double WeightPct { get; set; }
        public string LastSeen { get; set; } = string.Empty;
    }
}
