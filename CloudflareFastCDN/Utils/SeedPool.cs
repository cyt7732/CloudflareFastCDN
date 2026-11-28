using System.Globalization;
using System.Net;
using System.Text.Json;

namespace CloudflareFastCDN.Utils
{
    public class SeedRecord
    {
        public string Ip { get; set; } = string.Empty;
        public double Score { get; set; }        // 稳定性评分，越低越好
        public double DelayMs { get; set; }      // 稳态延迟
        public int ConsecutiveFailures { get; set; } = 0;
        public string LastSeen { get; set; } = string.Empty;
    }

    /// <summary>
    /// 种子 IP 库：记录历史评分最优的具体 IP，下一轮优选时优先复用。
    /// 容量 10，超出按评分淘汰最差的；硬故障连续失败 2 次移除，冷启动超限连续 3 次移除且保底留存不少于 3 个。
    /// </summary>
    public class SeedPool
    {
        private const int MaxSeeds = 10;
        private const int FailureEvictThreshold = 2;
        private const int ColdFailureEvictThreshold = 3;
        private const int MinProtectedSeeds = 3;

        private static readonly object FileLock = new();

        internal static string PoolFilePath { get; set; } =
            File.Exists("/.dockerenv") ? "/data/seed_pool.json" : "seed_pool.json";

        private List<SeedRecord> _seeds = new();

        public int Count => _seeds.Count;

        public void Load()
        {
            lock (FileLock)
            {
                if (!File.Exists(PoolFilePath))
                    return;

                try
                {
                    var json = File.ReadAllText(PoolFilePath);
                    _seeds = JsonSerializer.Deserialize<List<SeedRecord>>(json) ?? new();
                    _seeds.Sort((a, b) => a.Score.CompareTo(b.Score));
                    if (_seeds.Count > MaxSeeds)
                    {
                        Console.WriteLine($"种子库裁剪：{_seeds.Count} 个 → {MaxSeeds} 个（保留评分最优）");
                        _seeds = _seeds.Take(MaxSeeds).ToList();
                    }
                }
                catch
                {
                    _seeds = new();
                }
            }
        }

        public List<IPAddress> GetIPs()
        {
            var result = new List<IPAddress>();
            foreach (var record in _seeds)
            {
                if (IPAddress.TryParse(record.Ip, out var ip))
                    result.Add(ip);
            }
            return result;
        }

        /// <summary>
        /// 挑选进入精测的种子 IP：前 count-1 个取评分最优，最后 1 个取最久未测（LastSeen 最早），
        /// 避免排名靠后的种子长期挂着白天旧分却不复测。
        /// </summary>
        public List<IPAddress> SelectForRefine(int count)
        {
            if (count <= 0 || _seeds.Count == 0)
                return new List<IPAddress>();

            if (_seeds.Count <= count)
                return GetIPs();

            var topCount = Math.Max(1, count - 1);
            var selected = new List<SeedRecord>(_seeds.Take(topCount));

            var remaining = _seeds.Skip(topCount)
                .OrderBy(r => ParseLastSeen(r.LastSeen))
                .FirstOrDefault();
            if (remaining != null)
            {
                selected.Add(remaining);
            }

            var result = new List<IPAddress>(selected.Count);
            foreach (var record in selected)
            {
                if (IPAddress.TryParse(record.Ip, out var ip))
                    result.Add(ip);
            }
            return result;
        }

        /// <summary>
        /// 获取快速切换候选：排除当前 IP，优先选无连续失败记录且评分最优的种子。
        /// </summary>
        public List<SeedRecord> GetCandidatesForQuickSwitch(string? excludeIp, int count = 5)
        {
            return _seeds
                .Where(r => string.IsNullOrEmpty(excludeIp) || !string.Equals(r.Ip, excludeIp, StringComparison.OrdinalIgnoreCase))
                .OrderBy(r => r.ConsecutiveFailures)
                .ThenBy(r => r.Score)
                .Take(count)
                .ToList();
        }

        public bool Contains(IPAddress ip)
        {
            var s = ip.ToString();
            return _seeds.Any(r => r.Ip == s);
        }

        public List<SeedRecord> GetEntries() => new(_seeds);

        /// <summary>
        /// 入库或更新：每轮实测覆盖更新，超过容量淘汰最差。
        /// </summary>
        public void AddOrUpdate(IPAddress ip, double score, double delayMs)
        {
            var key = ip.ToString();
            var existing = _seeds.FirstOrDefault(r => r.Ip == key);
            var nowText = TimestampedConsole.Now.ToString("yyyy-MM-dd HH:mm:ss");

            if (existing != null)
            {
                // 每轮全测，直接用本轮结果覆盖，反映当前真实状态
                existing.Score = score;
                existing.DelayMs = delayMs;
                existing.ConsecutiveFailures = 0;
                existing.LastSeen = nowText;
            }
            else
            {
                _seeds.Add(new SeedRecord
                {
                    Ip = key,
                    Score = score,
                    DelayMs = delayMs,
                    ConsecutiveFailures = 0,
                    LastSeen = nowText
                });
            }

            _seeds.Sort((a, b) => a.Score.CompareTo(b.Score));

            while (_seeds.Count > MaxSeeds)
            {
                var evicted = _seeds[^1];
                _seeds.RemoveAt(_seeds.Count - 1);
                Console.WriteLine($"种子库淘汰：{evicted.Ip}（评分 {evicted.Score:0.00}，容量已满 {MaxSeeds}）");
            }
        }

        /// <summary>
        /// 直接移除某个 IP（保留显式剔除接口）。
        /// </summary>
        public bool Remove(IPAddress ip)
        {
            var key = ip.ToString();
            var removed = _seeds.RemoveAll(r => r.Ip == key);
            if (removed > 0)
            {
                Console.WriteLine($"种子库剔除：{key}（冷启动抖动过大）");
                return true;
            }
            return false;
        }

        /// <summary>
        /// 记录测试失败：
        ///   isHardFailure=true（HTTP 不可用）→ 连续 2 次直接淘汰；
        ///   isHardFailure=false（HTTP 可用但冷启动超门槛）→ 连续 3 次且种子数 > 3 才淘汰，防止晚间整体拥塞把备选池掏空。
        /// </summary>
        public bool RecordFailure(IPAddress ip, bool isHardFailure = true, string? reason = null)
        {
            var key = ip.ToString();
            var record = _seeds.FirstOrDefault(r => r.Ip == key);
            if (record == null)
                return false;

            record.ConsecutiveFailures++;
            record.LastSeen = TimestampedConsole.Now.ToString("yyyy-MM-dd HH:mm:ss");

            if (isHardFailure)
            {
                if (record.ConsecutiveFailures >= FailureEvictThreshold)
                {
                    _seeds.Remove(record);
                    Console.WriteLine($"种子库淘汰：{key} 连续{record.ConsecutiveFailures}次测试失败");
                    return true;
                }
                return false;
            }

            if (record.ConsecutiveFailures >= ColdFailureEvictThreshold && _seeds.Count > MinProtectedSeeds)
            {
                _seeds.Remove(record);
                Console.WriteLine($"种子库剔除：{key} 连续{record.ConsecutiveFailures}次{reason ?? "冷启动不稳"}");
                return true;
            }

            Console.WriteLine($"种子库留观：{key}（{reason ?? "冷启动超门槛"} {record.ConsecutiveFailures}/{ColdFailureEvictThreshold}，当前库内 {_seeds.Count} 个）");
            return false;
        }

        public void Save()
        {
            lock (FileLock)
            {
                try
                {
                    var json = JsonSerializer.Serialize(_seeds, new JsonSerializerOptions { WriteIndented = true });
                    AtomicFile.WriteAllText(PoolFilePath, json);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"保存种子库失败: {ex.Message}");
                }
            }
        }

        private static DateTime ParseLastSeen(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return DateTime.MinValue;

            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                ? dt
                : DateTime.MinValue;
        }
    }
}
