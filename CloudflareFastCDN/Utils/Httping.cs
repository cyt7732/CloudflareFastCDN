using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace CloudflareFastCDN.Utils
{
    public class Httping
    {
        private const string DefaultProbeUrl = "https://www.visa.cn/";
        private const int DefaultSpeedTestBytes = 4 * 1024 * 1024;
        internal const int MinValidSpeedTestBytes = 64 * 1024;
        private static readonly TimeSpan BackoffPause = TimeSpan.FromMinutes(5);
        private static readonly string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";

        public async Task<(int success, TimeSpan totalDelay, string error)> Ping(IPAddress ip, int pingCount = 3, TimeSpan? minInterval = null, TimeSpan? maxInterval = null)
        {
            var result = await PingWithOutcome(ip, pingCount, minInterval, maxInterval);
            var total = result.WarmMs.Sum() + (result.ColdSucceeded ? result.ColdMs : 0);
            return (result.Success, TimeSpan.FromMilliseconds(total), result.Error);
        }

        /// <summary>
        /// 连续探测同一个 IP。
        /// 第 1 次是冷启动（新建 TCP + TLS 握手），第 2 次起走连接复用 ——
        /// 两者必须分开统计，不能平均，原因见 ProbeStats 的注释。
        /// </summary>
        /// <param name="pauseOnBackoff">
        /// 遇到 403/429 时是否暂停 5 分钟再继续。串行精测必须暂停（防止被拉黑）；
        /// 并发粗筛不能暂停 —— 一个候选卡 5 分钟会把整轮拖死，粗筛只做淘汰，直接判失败即可。
        /// </param>
        internal async Task<ProbeStats> PingWithOutcome(IPAddress ip, int pingCount = 3, TimeSpan? minInterval = null, TimeSpan? maxInterval = null, bool pauseOnBackoff = true, int minRequiredSuccess = 0)
        {
            var probeTimeout = TimeSpan.FromMilliseconds(AppConfig.HttpProbeTimeoutMs);
            using var client = CreateClient(ip, probeTimeout);

            int success = 0;
            string lastError = string.Empty;
            var coldMs = 0d;
            var coldSucceeded = false;
            var warmMs = new List<double>();

            for (int i = 0; i < pingCount; i++)
            {
                var pingResult = await SendProbeAsync(client, probeTimeout);
                if (pingResult.success)
                {
                    success++;
                    if (i == 0)
                    {
                        coldMs = pingResult.delay.TotalMilliseconds;
                        coldSucceeded = true;
                    }
                    else
                    {
                        warmMs.Add(pingResult.delay.TotalMilliseconds);
                    }
                }
                else
                {
                    lastError = pingResult.error;
                }

                if (pingResult.skipNode)
                {
                    return new ProbeStats
                    {
                        Success = success,
                        Total = pingCount,
                        ColdSucceeded = coldSucceeded,
                        ColdMs = coldMs,
                        WarmMs = warmMs,
                        Error = lastError,
                        SkipNode = true
                    };
                }

                var remaining = pingCount - 1 - i;
                if (minRequiredSuccess > 0 && success + remaining < minRequiredSuccess)
                {
                    break;
                }

                if (pingResult.shouldBackoff && pauseOnBackoff)
                {
                    await PauseAfterBackoffAsync(pingResult.error);
                }
                else if (i < pingCount - 1)
                {
                    var delay = GetRandomDelay(minInterval, maxInterval);
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay);
                    }
                }
            }

            return new ProbeStats
            {
                Success = success,
                Total = pingCount,
                ColdSucceeded = coldSucceeded,
                ColdMs = coldMs,
                WarmMs = warmMs,
                Error = lastError,
                SkipNode = false
            };
        }

        public async Task<(bool success, TimeSpan delay, string error)> SinglePing(IPAddress ip, bool pauseAfterBackoff = true)
        {
            var probeTimeout = TimeSpan.FromMilliseconds(AppConfig.HttpProbeTimeoutMs);
            using var client = CreateClient(ip, probeTimeout);
            var pingResult = await SendProbeAsync(client, probeTimeout);
            if (pauseAfterBackoff && pingResult.shouldBackoff)
            {
                await PauseAfterBackoffAsync(pingResult.error);
            }

            return (pingResult.success, pingResult.delay, pingResult.error);
        }

        /// <summary>
        /// 冷启动探测：每次都用**全新连接**（新建 HttpClient），测完整「建连 + TLS + 请求」的时间。
        ///
        /// 用途：识别「稳态很快、但每次新连接偶尔抽风」的 IP。
        /// 现有 PingWithOutcome 复用连接，只能看到第 1 次冷启动，之后都是热路径，
        /// 看不出「这个 IP 隔几次就给你来一个 1.5 秒」——而低频访问每次都是新连接，
        /// 这种抖动才是最伤体验的。这里连测 N 次，用中位数和离散系数衡量真实稳定性。
        /// </summary>
        internal async Task<IReadOnlyList<double>> ColdProbeAsync(IPAddress ip, int count, TimeSpan interval, int minRequiredSuccess = 0)
        {
            var results = new List<double>(count);
            var probeTimeout = TimeSpan.FromMilliseconds(AppConfig.HttpProbeTimeoutMs);

            for (int i = 0; i < count; i++)
            {
                // 每次循环用独立 client，dispose 即断开，保证下一次是真正的冷启动
                using var client = CreateClient(ip, probeTimeout);
                var pingResult = await SendProbeAsync(client, probeTimeout);
                if (pingResult.success)
                {
                    results.Add(pingResult.delay.TotalMilliseconds);
                }
                else if (pingResult.skipNode)
                {
                    // 403 等确定性拒绝直接放弃余下探测
                    break;
                }

                var remaining = count - 1 - i;
                if (minRequiredSuccess > 0 && results.Count + remaining < minRequiredSuccess)
                {
                    break;
                }

                if (i < count - 1 && interval > TimeSpan.Zero)
                {
                    await Task.Delay(interval);
                }
            }

            return results;
        }

        public async Task<(bool success, bool missing, double mbps, long bytesRead, TimeSpan duration, string error)> SpeedTest(IPAddress ip, int maxBytes = DefaultSpeedTestBytes)
        {
            var speedTestTimeout = TimeSpan.FromMilliseconds(AppConfig.HttpSpeedTestTimeoutMs);
            var speedTestIdleTimeout = TimeSpan.FromMilliseconds(AppConfig.HttpSpeedTestIdleTimeoutMs);
            using var client = CreateClient(ip, speedTestTimeout);
            var speedResult = await DownloadSpeedTestAsync(client, maxBytes, speedTestTimeout, speedTestIdleTimeout);
            if (speedResult.shouldBackoff)
            {
                await PauseAfterBackoffAsync(speedResult.error);
            }

            return (speedResult.success, speedResult.missing, speedResult.mbps, speedResult.bytesRead, speedResult.duration, speedResult.error);
        }

        private static HttpClient CreateClient(IPAddress ip, TimeSpan timeout)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = timeout,
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(ip, context.DnsEndPoint.Port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };

            var client = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7");
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("gzip");
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("deflate");
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("br");
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("zstd");
            client.DefaultRequestHeaders.ConnectionClose = false;
            client.DefaultRequestHeaders.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-Site", "none");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Sec-Fetch-User", "?1");
            client.DefaultRequestHeaders.TryAddWithoutValidation("sec-ch-ua", "\"Google Chrome\";v=\"141\", \"Chromium\";v=\"141\", \"Not_A Brand\";v=\"24\"");
            client.DefaultRequestHeaders.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
            client.DefaultRequestHeaders.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Priority", "u=0, i");

            foreach (var header in AppConfig.HttpProbeHeaders)
            {
                client.DefaultRequestHeaders.Remove(header.Key);
                client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
            }

            return client;
        }

        private static async Task<(bool success, TimeSpan delay, string error, bool shouldBackoff, bool skipNode)> SendProbeAsync(HttpClient client, TimeSpan timeout)
        {
            var getResult = await SendAsync(client, HttpMethod.Get, timeout);
            return (getResult.success, getResult.delay, getResult.error, getResult.shouldBackoff, getResult.skipNode);
        }

        private static async Task<(bool success, TimeSpan delay, HttpStatusCode statusCode, string error, bool shouldBackoff, bool skipNode)> SendAsync(HttpClient client, HttpMethod method, TimeSpan timeout)
        {
            using var request = new HttpRequestMessage(method, GetProbeUri());
            var stopwatch = Stopwatch.StartNew();
            using var timeoutCts = new CancellationTokenSource(timeout);

            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                stopwatch.Stop();

                if (IsValidStatusCode(response.StatusCode))
                {
                    return (true, stopwatch.Elapsed, response.StatusCode, string.Empty, false, false);
                }

                var error = $"HTTP {(int)response.StatusCode} {response.StatusCode} ({method.Method})";
                Debug.WriteLine($"HTTP probe failed, {error}");
                var skipNode = response.StatusCode == HttpStatusCode.Forbidden;
                return (false, TimeSpan.Zero, response.StatusCode, error, !skipNode && ShouldBackoff(response.StatusCode), skipNode);
            }
            catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested)
            {
                Debug.WriteLine($"HTTP probe timed out after {timeout.TotalMilliseconds:0}ms: {ex.Message}");
                return (false, TimeSpan.Zero, 0, $"Timeout after {timeout.TotalMilliseconds:0}ms ({method.Method})", false, false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                return (false, TimeSpan.Zero, 0, $"{ex.GetType().Name}: {ex.Message}", false, false);
            }
        }

        private static async Task PauseAfterBackoffAsync(string error)
        {
            Console.WriteLine($"HTTP Ping触发退避：{error}，暂停{BackoffPause.TotalSeconds:0}秒后继续");
            await Task.Delay(BackoffPause);
        }

        private static async Task<(bool success, bool missing, double mbps, long bytesRead, TimeSpan duration, string error, bool shouldBackoff)> DownloadSpeedTestAsync(HttpClient client, int maxBytes, TimeSpan totalTimeout, TimeSpan idleTimeout)
        {
            var speedUri = GetSpeedTestUri();
            using var request = new HttpRequestMessage(HttpMethod.Get, speedUri);
            using var totalTimeoutCts = new CancellationTokenSource(totalTimeout);

            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, totalTimeoutCts.Token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return (false, true, 0, 0, TimeSpan.Zero, $"HTTP {(int)response.StatusCode} {response.StatusCode}", false);
                }

                if (response.StatusCode != HttpStatusCode.OK)
                {
                    var error = $"HTTP {(int)response.StatusCode} {response.StatusCode}";
                    Debug.WriteLine($"Speed test failed, {error}");
                    return (false, false, 0, 0, TimeSpan.Zero, error, ShouldBackoff(response.StatusCode));
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                var path = speedUri.AbsolutePath;
                var expectsHtml = path == "/" ||
                    path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
                if (!expectsHtml && string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, true, 0, 0, TimeSpan.Zero, $"响应类型为 text/html，疑似 SPA 回退页或测速文件缺失（{path}）", false);
                }

                using var stream = await response.Content.ReadAsStreamAsync(totalTimeoutCts.Token);
                byte[] buffer = new byte[64 * 1024];
                long totalBytesRead = 0;
                var stopwatch = Stopwatch.StartNew();

                while (totalBytesRead < maxBytes)
                {
                    var bytesToRead = (int)Math.Min(buffer.Length, maxBytes - totalBytesRead);
                    using var idleTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(totalTimeoutCts.Token);
                    idleTimeoutCts.CancelAfter(idleTimeout);

                    // ResponseHeadersRead only covers headers; this prevents the body read from hanging forever.
                    var read = await stream.ReadAsync(buffer.AsMemory(0, bytesToRead), idleTimeoutCts.Token);
                    if (read == 0)
                    {
                        break;
                    }

                    totalBytesRead += read;
                }

                stopwatch.Stop();

                if (totalBytesRead <= 0 || stopwatch.Elapsed <= TimeSpan.Zero)
                {
                    return (false, false, 0, totalBytesRead, stopwatch.Elapsed, $"No data read, bytes={totalBytesRead}", false);
                }

                if (totalBytesRead < MinValidSpeedTestBytes)
                {
                    return (false, true, 0, totalBytesRead, stopwatch.Elapsed, $"测速载荷过小（{totalBytesRead}B < {MinValidSpeedTestBytes / 1024}KB），疑似文件缺失或异常响应", false);
                }

                var mbps = totalBytesRead * 8d / stopwatch.Elapsed.TotalSeconds / 1_000_000d;
                return (true, false, mbps, totalBytesRead, stopwatch.Elapsed, string.Empty, false);
            }
            catch (OperationCanceledException ex) when (totalTimeoutCts.IsCancellationRequested)
            {
                Debug.WriteLine($"Speed test timed out after {totalTimeout.TotalMilliseconds:0}ms: {ex.Message}");
                return (false, false, 0, 0, TimeSpan.Zero, $"Timeout after {totalTimeout.TotalMilliseconds:0}ms", false);
            }
            catch (OperationCanceledException ex)
            {
                Debug.WriteLine($"Speed test stalled for more than {idleTimeout.TotalMilliseconds:0}ms: {ex.Message}");
                return (false, false, 0, 0, TimeSpan.Zero, $"Idle timeout after {idleTimeout.TotalMilliseconds:0}ms", false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                return (false, false, 0, 0, TimeSpan.Zero, $"{ex.GetType().Name}: {ex.Message}", false);
            }
        }

        private static bool IsValidStatusCode(HttpStatusCode statusCode)
        {
            var numericCode = (int)statusCode;
            return numericCode >= 200 && numericCode < 400;
        }

        private static bool ShouldBackoff(HttpStatusCode statusCode)
        {
            return statusCode == HttpStatusCode.Forbidden || statusCode == HttpStatusCode.TooManyRequests;
        }

        private static TimeSpan GetRandomDelay(TimeSpan? minDelay, TimeSpan? maxDelay)
        {
            var min = minDelay ?? TimeSpan.Zero;
            var max = maxDelay ?? min;
            if (min <= TimeSpan.Zero && max <= TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            if (max <= min)
            {
                return min;
            }

            var milliseconds = Random.Shared.NextInt64((long)min.TotalMilliseconds, (long)max.TotalMilliseconds + 1);
            return TimeSpan.FromMilliseconds(milliseconds);
        }

        private static Uri GetProbeUri()
        {
            return Uri.TryCreate(AppConfig.HttpProbeUrl, UriKind.Absolute, out var probeUri)
                ? probeUri
                : new Uri(DefaultProbeUrl);
        }

        internal static Uri GetSpeedTestUri()
        {
            if (!string.IsNullOrWhiteSpace(AppConfig.HttpSpeedTestUrl) &&
                Uri.TryCreate(AppConfig.HttpSpeedTestUrl, UriKind.Absolute, out var customUri) &&
                (customUri.Scheme == Uri.UriSchemeHttp || customUri.Scheme == Uri.UriSchemeHttps))
            {
                return customUri;
            }

            return new Uri(GetProbeUri(), "/speedtest");
        }
    }
}
