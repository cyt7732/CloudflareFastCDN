using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace CloudflareFastCDN.Utils
{
    public class TcpPing
    {
        private const int TcpConnectTimeout = 1000;
        private const int DefaultTcpPort = 443;

        private readonly int _tcpPort;
        private readonly int _pingCount;
        private readonly List<IPAddress> _ips;
        private readonly List<PingData> _csv;
        private readonly SemaphoreSlim _semaphore;

        public TcpPing(List<IPAddress> ipList, int pingCount = 4)
            : this(ipList, pingCount, DefaultTcpPort)
        {
        }

        internal TcpPing(List<IPAddress> ipList, int pingCount, int port)
        {
            _pingCount = Math.Max(1, pingCount);
            _tcpPort = port > 0 ? port : DefaultTcpPort;
            _ips = ipList;
            _csv = new List<PingData>();
            _semaphore = new SemaphoreSlim(Math.Max(1, AppConfig.PingThreads));
        }

        public async Task<List<PingData>> RunAsync()
        {
            if (!_ips.Any())
            {
                return _csv;
            }

            var sw = Stopwatch.StartNew();
            Console.WriteLine($"开始 TCP 快筛（端口 {_tcpPort}，共 {_ips.Count} 个 IP，并发 {AppConfig.PingThreads}）");

            var tasks = _ips.Select(ip => Start(ip)).ToArray();
            await Task.WhenAll(tasks);

            _csv.Sort((a, b) => a.Delay.TotalMicroseconds.CompareTo(b.Delay.TotalMicroseconds));
            Console.WriteLine($"TCP 快筛响应：{_csv.Count}/{_ips.Count}，耗时 {sw.Elapsed.TotalSeconds:0.0} 秒");
            return _csv;
        }

        private async Task Start(IPAddress ip)
        {
            await _semaphore.WaitAsync();
            try
            {
                await TcpingHandler(ip);
            }
            finally
            {
                _semaphore.Release();
            }
        }

        private async Task<(bool, TimeSpan)> Tcping(IPAddress ip)
        {
            using var client = new TcpClient(ip.AddressFamily);
            using var cts = new CancellationTokenSource(TcpConnectTimeout);
            var sw = Stopwatch.StartNew();

            try
            {
                await client.ConnectAsync(ip, _tcpPort, cts.Token);
                sw.Stop();
                return (true, sw.Elapsed);
            }
            catch
            {
                return (false, TimeSpan.Zero);
            }
        }

        private async Task<(int, TimeSpan)> CheckConnection(IPAddress ip)
        {
            int recv = 0;
            TimeSpan totalDelay = TimeSpan.Zero;

            for (int i = 0; i < _pingCount; i++)
            {
                var (ok, delay) = await Tcping(ip);
                if (ok)
                {
                    recv++;
                    totalDelay += delay;
                }
            }

            return (recv, totalDelay);
        }

        private void AppendIPData(PingData data)
        {
            lock (_csv)
            {
                if (AppConfig.VerboseTcpLog)
                {
                    Console.WriteLine($"完成测试 {data.IP} 延时{data.Delay.TotalMilliseconds:00}ms 丢包:{data.Sended - data.Received}");
                }
                _csv.Add(data);
            }
        }

        private async Task TcpingHandler(IPAddress ip)
        {
            var (recv, totalDelay) = await CheckConnection(ip);

            if (recv == 0) return;

            var data = new PingData
            {
                IP = ip,
                Sended = _pingCount,
                Received = recv,
                Delay = TimeSpan.FromMilliseconds(totalDelay.TotalMilliseconds / recv)
            };

            AppendIPData(data);
        }
    }

    public class PingData : IComparable<PingData>
    {
        public IPAddress IP { get; set; }
        public int Sended { get; set; }
        public int Received { get; set; }
        public TimeSpan Delay { get; set; }

        public int CompareTo(PingData other)
        {
            return Delay.CompareTo(other.Delay);
        }
    }
}