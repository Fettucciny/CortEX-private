using System.Collections.Concurrent;
using System.Net;
using System.Security.Authentication;
using System.Text;
using System.Threading.Channels;
using CortEX.Services.Library;

namespace CortEX.Services.Downloads;

/// One finished batch transfer (iOS PageCompletion).
public readonly record struct PageCompletion(int PageIndex, bool Success, bool Retriable);

/// HTTP transfer layer for downloads (iOS BackgroundDownloadManager, foreground part): batch transfers that
/// report into a per-gallery completion stream, single transfers, rate-limit flags and byte accounting.
public sealed class TransferClient
{
    public static TransferClient Shared { get; } = new();

    private static void Log(string msg) => LogManager.Shared.Log("BGDownload", msg);

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.All,
        MaxConnectionsPerServer = 8,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(30),
    }) { Timeout = TimeSpan.FromSeconds(120) };

    /// 4 transfers per host at a time (iOS httpMaximumConnectionsPerHost = 4). The stall watchdog starts
    /// only once a slot is held, so queued transfers aren't killed for waiting.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _hostSlots = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Registration(long gid, int pageIndex, string finalPath)
    {
        public long Gid { get; } = gid;
        public int PageIndex { get; } = pageIndex;
        public string FinalPath { get; } = finalPath;
        public CancellationTokenSource Cts { get; } = new();
    }

    private readonly object _gate = new();
    private readonly Dictionary<long, Channel<PageCompletion>> _streams = [];
    private readonly Dictionary<long, HashSet<Registration>> _tasks = [];
    private readonly HashSet<long> _rateLimited = [];

    // byte accounting
    private readonly Dictionary<long, long> _accumulator = [];
    private readonly Dictionary<long, long> _cumulative = [];
    private readonly Dictionary<long, DateTime> _lastSample = [];

    /// Per-gid progress hint after each (also dropped) completion.
    public event Action<long>? ProgressHint;

    private static string TempDir => AppPaths.Ensure(Path.Combine(LibraryPaths.Temp, "dl"));

    // MARK: rate limit

    public bool IsRateLimited(long gid) { lock (_gate) return _rateLimited.Contains(gid); }
    public void ClearRateLimit(long gid) { lock (_gate) _rateLimited.Remove(gid); }

    public void TripRateLimit(long gid)
    {
        lock (_gate) _rateLimited.Add(gid);
        Log($"rate limit tripped gid={gid}");
    }

    // MARK: bytes

    private void AddBytes(long gid, long n)
    {
        lock (_gate)
        {
            _accumulator[gid] = _accumulator.GetValueOrDefault(gid) + n;
            _cumulative[gid] = _cumulative.GetValueOrDefault(gid) + n;
        }
    }

    public long TotalBytesReceivedThisSession(long gid) { lock (_gate) return _cumulative.GetValueOrDefault(gid); }

    public void ResetCumulativeBytes(long gid)
    {
        lock (_gate)
        {
            _cumulative[gid] = 0;
            _accumulator[gid] = 0;
            _lastSample[gid] = DateTime.UtcNow;
        }
    }

    /// Bytes per second since the previous call (destructive: one consumer per gid).
    public double SampleBytesPerSecond(long gid)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var last = _lastSample.GetValueOrDefault(gid, now);
            var acc = _accumulator.GetValueOrDefault(gid);
            _accumulator[gid] = 0;
            _lastSample[gid] = now;
            var dt = (now - last).TotalSeconds;
            return dt > 0.05 ? acc / dt : 0;
        }
    }

    // MARK: batch API

    public ChannelReader<PageCompletion> MakeStream(long gid)
    {
        var ch = Channel.CreateUnbounded<PageCompletion>(new UnboundedChannelOptions { SingleReader = true });
        lock (_gate)
        {
            if (_streams.TryGetValue(gid, out var old)) old.Writer.TryComplete();
            _streams[gid] = ch;
        }
        return ch.Reader;
    }

    public void FinishStream(long gid)
    {
        lock (_gate)
        {
            if (_streams.Remove(gid, out var ch)) ch.Writer.TryComplete();
        }
    }

    public void CancelAllTasks(long gid)
    {
        List<Registration> list;
        lock (_gate)
        {
            if (!_tasks.Remove(gid, out var set)) return;
            list = [.. set];
        }
        foreach (var r in list) { try { r.Cts.Cancel(); } catch { } }
        if (list.Count > 0) Log($"cancelled {list.Count} tasks gid={gid}");
    }

    public int RunningTaskCount(long gid) { lock (_gate) return _tasks.TryGetValue(gid, out var s) ? s.Count : 0; }

    /// Start a transfer now (limited by the per-host slots); its result goes to gid's stream.
    public void Enqueue(string url, long gid, int pageIndex, string finalPath, IReadOnlyDictionary<string, string> headers)
    {
        var reg = new Registration(gid, pageIndex, finalPath);
        lock (_gate)
        {
            if (!_tasks.TryGetValue(gid, out var set)) _tasks[gid] = set = [];
            set.Add(reg);
        }
        _ = Task.Run(() => RunBatch(url, reg, headers));
    }

    private bool Unregister(Registration reg)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(reg.Gid, out var set) || !set.Remove(reg)) return false;
            if (set.Count == 0) _tasks.Remove(reg.Gid);
            return true;
        }
    }

    private void Emit(Registration reg, PageCompletion c)
    {
        var live = Unregister(reg);
        if (live)
        {
            Channel<PageCompletion>? ch;
            lock (_gate) _streams.TryGetValue(reg.Gid, out ch);
            ch?.Writer.TryWrite(c);
        }
        try { ProgressHint?.Invoke(reg.Gid); } catch { }
    }

    /// 509 / quota / ban: stop the whole gallery.
    private void Halt(Registration reg, string why)
    {
        TripRateLimit(reg.Gid);
        Log($"halt gid={reg.Gid} page={reg.PageIndex}: {why}");
        Emit(reg, new PageCompletion(reg.PageIndex, false, false));
        CancelAllTasks(reg.Gid);
        FinishStream(reg.Gid);
    }

    private async Task RunBatch(string url, Registration reg, IReadOnlyDictionary<string, string> headers)
    {
        var tmp = Path.Combine(TempDir, $"{Guid.NewGuid():N}.tmp");
        SemaphoreSlim? slot = null;
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                Emit(reg, new PageCompletion(reg.PageIndex, false, false));
                return;
            }
            slot = _hostSlots.GetOrAdd(uri.Host, _ => new SemaphoreSlim(4, 4));
            await slot.WaitAsync(reg.Cts.Token).ConfigureAwait(false);

            var lastProgress = DateTime.UtcNow;
            var started = DateTime.UtcNow;
            long received = 0;
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(reg.Cts.Token);
            var killed = false;
            var tracker = Task.Run(async () =>
            {
                // SpeedTracker: no bytes for > 5 s, or < 100 B/s averaged over >= 30 s
                while (!watchdog.IsCancellationRequested)
                {
                    try { await Task.Delay(500, watchdog.Token).ConfigureAwait(false); } catch { return; }
                    var now = DateTime.UtcNow;
                    var span = (now - started).TotalSeconds;
                    if ((now - lastProgress).TotalSeconds > 5 || (span >= 30 && Interlocked.Read(ref received) / span < 100))
                    {
                        killed = true;
                        try { watchdog.Cancel(); } catch { }
                        return;
                    }
                }
            });

            HttpResponseMessage? res = null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
                res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, watchdog.Token).ConfigureAwait(false);
                lastProgress = DateTime.UtcNow;
                var status = (int)res.StatusCode;
                var ctype = res.Content.Headers.ContentType?.MediaType ?? "";

                if (res.Headers.TryGetValues("cf-mitigated", out var cf) && cf.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase)))
                {
                    Emit(reg, new PageCompletion(reg.PageIndex, false, true));
                    return;
                }
                if (status is < 200 or > 299)
                {
                    if (status == 509) { Halt(reg, "HTTP 509"); return; }
                    if (ctype.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) && status is 200 or 302)
                    {
                        Halt(reg, "quota redirect");
                        return;
                    }
                    Emit(reg, new PageCompletion(reg.PageIndex, false, true));
                    return;
                }

                await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                await using (var stream = await res.Content.ReadAsStreamAsync(watchdog.Token).ConfigureAwait(false))
                {
                    var buf = new byte[81920];
                    int n;
                    while ((n = await stream.ReadAsync(buf, watchdog.Token).ConfigureAwait(false)) > 0)
                    {
                        await fs.WriteAsync(buf.AsMemory(0, n), watchdog.Token).ConfigureAwait(false);
                        Interlocked.Add(ref received, n);
                        lastProgress = DateTime.UtcNow;
                        AddBytes(reg.Gid, n);
                    }
                }
            }
            catch (Exception) when (killed || reg.Cts.IsCancellationRequested)
            {
                if (killed) Log($"speed tracker cancelled gid={reg.Gid} page={reg.PageIndex}");
                TryDelete(tmp);
                Emit(reg, new PageCompletion(reg.PageIndex, false, true));
                return;
            }
            catch (Exception e)
            {
                Log($"transfer error gid={reg.Gid} page={reg.PageIndex}: {e.GetType().Name} {e.Message}");
                TryDelete(tmp);
                Emit(reg, new PageCompletion(reg.PageIndex, false, true));
                return;
            }
            finally
            {
                try { watchdog.Cancel(); } catch { }
                res?.Dispose();
            }

            // 2xx: move to the final path, then validate
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(reg.FinalPath)!);
                File.Move(tmp, reg.FinalPath, overwrite: true);
            }
            catch (Exception e)
            {
                Log($"move failed gid={reg.Gid} page={reg.PageIndex}: {e.Message}");
                TryDelete(tmp);
                Emit(reg, new PageCompletion(reg.PageIndex, false, false));
                return;
            }
            var check = Classify(url, reg.FinalPath);
            switch (check)
            {
                case FileCheck.Ok:
                    Emit(reg, new PageCompletion(reg.PageIndex, true, false));
                    break;
                case FileCheck.Banned:
                    TryDelete(reg.FinalPath);
                    Halt(reg, "ban body");
                    break;
                default:
                    TryDelete(reg.FinalPath);
                    Emit(reg, new PageCompletion(reg.PageIndex, false, true));
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            TryDelete(tmp);
            Emit(reg, new PageCompletion(reg.PageIndex, false, true));
        }
        catch (Exception e)
        {
            Log($"batch task failed gid={reg.Gid} page={reg.PageIndex}: {e.Message}");
            TryDelete(tmp);
            Emit(reg, new PageCompletion(reg.PageIndex, false, true));
        }
        finally
        {
            slot?.Release();
        }
    }

    private enum FileCheck { Ok, Invalid, Warning509, Banned }

    private static FileCheck Classify(string url, string path)
    {
        long size;
        try { size = new FileInfo(path).Length; } catch { return FileCheck.Invalid; }
        if (ImageSniff.IsValidImageFile(path))
        {
            if (Is509Gif(url, path, size)) return FileCheck.Warning509;
            return FileCheck.Ok;
        }
        if (size < 500)
        {
            try
            {
                var text = Encoding.UTF8.GetString(File.ReadAllBytes(path));
                if (text.Contains("temporarily banned") || text.Contains("ban expires")) return FileCheck.Banned;
            }
            catch { }
        }
        return FileCheck.Invalid;
    }

    private static bool Is509Gif(string url, string path, long size)
    {
        var p = url.Split('?')[0];
        if (p.EndsWith("/509.gif", StringComparison.OrdinalIgnoreCase) || p.EndsWith("/509s.gif", StringComparison.OrdinalIgnoreCase)) return true;
        if (size >= 5000) return false;
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> b = stackalloc byte[4];
            return f.Read(b) == 4 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8';
        }
        catch { return false; }
    }

    // MARK: single-task API

    /// iOS downloadToFile: 2xx → move to finalPath → true; anything else false. Bytes count for gid.
    /// Throws EhTlsException for TLS failures (callers switch to a mirror).
    public async Task<bool> DownloadToFile(string url, string finalPath, IReadOnlyDictionary<string, string> headers, long? gid, CancellationToken ct)
    {
        var tmp = Path.Combine(TempDir, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(120));
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return false;
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            await using (var stream = await res.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await stream.ReadAsync(buf, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n), timeout.Token).ConfigureAwait(false);
                    if (gid is { } g) AddBytes(g, n);
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            File.Move(tmp, finalPath, overwrite: true);
            return true;
        }
        catch (HttpRequestException e) when (e.InnerException is AuthenticationException || e.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new TlsFailureException(e.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception e)
        {
            Log($"single download failed: {e.Message}");
            return false;
        }
        finally { TryDelete(tmp); }
    }

    /// Plain GET into memory (covers).
    public async Task<byte[]?> FetchBytes(string url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;
            return await res.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch { return null; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

public sealed class TlsFailureException(string message) : Exception(message);
