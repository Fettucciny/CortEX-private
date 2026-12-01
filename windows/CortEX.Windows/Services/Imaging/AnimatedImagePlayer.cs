using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;

namespace CortEX.Services.Imaging;

/// Plays an animated WebP (or GIF) page by decoding its frames with SkiaSharp's codec and pushing
/// them into a WriteableBitmap at up to 30 fps (spec §15.5/15.6, simplified for desktop):
/// - frames are decoded once, in order, on a background thread (diff-encoded frames need the
///   previous one), scaled so the long side is ≤ maxDim (cap 2048) and all frames fit a 384 MB budget;
///   playback starts as soon as frame 0 is ready and holds the last frame while decoding catches up
///   (this replaces the iOS rolling window / preload classification / choppy prompt);
/// - boomerang (ping-pong) looping when the `boomerangMode` setting is on and there are ≥ 3 frames;
/// - per-frame enhancement is not applied (spec §15.7 not ported).
/// Create and use on the UI thread.
public sealed class AnimatedImagePlayer : IDisposable
{
    private const long FrameBudgetBytes = 384L * 1024 * 1024;
    private const int MaxDimCap = 2048;

    private readonly byte[] _data;
    private readonly DispatcherQueue _queue;
    private readonly CancellationTokenSource _cts = new();
    private DispatcherQueueTimer? _timer;
    private byte[]?[] _frames = [];
    private double[] _delays = [];
    private double _total;
    private int _decoded;
    private int _shown = -1;
    private DateTime _start;
    private bool _boomerang;

    public WriteableBitmap? Surface { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public bool IsDisposed { get; private set; }

    /// Raised once the first frame is on the surface (UI thread).
    public event Action? Started;
    /// Raised when decoding fails (UI thread).
    public event Action<string>? Failed;

    public AnimatedImagePlayer(byte[] data, DispatcherQueue queue)
    {
        _data = data;
        _queue = queue;
    }

    public void Start(int maxDim)
    {
        _boomerang = Settings.GetBool(Keys.BoomerangMode, true);
        var ct = _cts.Token;
        maxDim = Math.Clamp(maxDim, 64, MaxDimCap);
        Task.Run(() => Decode(maxDim, ct), ct);
    }

    private void Decode(int maxDim, CancellationToken ct)
    {
        try
        {
            using var data = SKData.CreateCopy(_data);
            using var codec = SKCodec.Create(data);
            if (codec is null) { Fail("Can't read the animation"); return; }
            var count = Math.Max(1, codec.FrameCount);
            var infos = codec.FrameInfo;
            var cw = codec.Info.Width; var ch = codec.Info.Height;
            var delays = new double[count];
            for (var i = 0; i < count; i++)
            {
                var ms = i < infos.Length ? infos[i].Duration : 0;
                delays[i] = ms > 0 ? ms / 1000.0 : 0.1;
            }
            if (delays.Sum() <= 0) Array.Fill(delays, 0.1);

            // output size: long side ≤ maxDim, and every frame must fit the memory budget
            var scale = Math.Min(1.0, (double)maxDim / Math.Max(cw, ch));
            var bytesPerFrame = cw * scale * ch * scale * 4;
            if (bytesPerFrame * count > FrameBudgetBytes) scale *= Math.Sqrt(FrameBudgetBytes / (bytesPerFrame * count));
            var ow = Math.Max(1, (int)(cw * scale)); var oh = Math.Max(1, (int)(ch * scale));

            var frames = new byte[]?[count];
            _queue.TryEnqueue(() =>
            {
                if (IsDisposed) return;
                _frames = frames; _delays = delays; _total = delays.Sum();
                Width = ow; Height = oh;
                Surface = new WriteableBitmap(ow, oh);
            });

            var info = new SKImageInfo(cw, ch, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var canvas = new SKBitmap(info);
            canvas.Erase(SKColors.Transparent);
            var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None);
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var required = i < infos.Length ? infos[i].RequiredFrame : -1;
                // the canvas holds frame i-1, which is always a valid prior frame when one is required
                var prior = required == -1 ? -1 : i - 1;
                if (prior == -1) canvas.Erase(SKColors.Transparent);
                var r = codec.GetPixels(info, canvas.GetPixels(), new SKCodecOptions(i, prior));
                if (r is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                {
                    if (i == 0) { Fail($"Frame decode failed ({r})"); return; }
                    frames[i] = frames[i - 1];
                }
                else if (ow == cw && oh == ch) frames[i] = canvas.Bytes;
                else
                {
                    using var scaled = canvas.Resize(new SKImageInfo(ow, oh, SKColorType.Bgra8888, SKAlphaType.Premul), sampling);
                    frames[i] = scaled?.Bytes;
                }
                Interlocked.Exchange(ref _decoded, i + 1);
                if (i == 0) _queue.TryEnqueue(BeginPlayback);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Fail(e.Message); }
    }

    private void Fail(string message)
    {
        LogManager.Shared.Log("Reader", $"animation: {message}");
        _queue.TryEnqueue(() => { if (!IsDisposed) Failed?.Invoke(message); });
    }

    private void BeginPlayback()
    {
        if (IsDisposed || Surface is null) return;
        _start = DateTime.UtcNow;
        Show(0);
        Started?.Invoke();
        _timer = _queue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(33); // 30 fps display tick
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    private void Tick()
    {
        if (IsDisposed || _frames.Length == 0) return;
        var elapsed = (DateTime.UtcNow - _start).TotalSeconds;
        int idx;
        if (_boomerang && _frames.Length >= 3)
        {
            var period = 2 * _total;
            var t = elapsed % period;
            idx = t < _total ? FrameAt(t) : FrameAt(period - t);
        }
        else idx = FrameAt(elapsed % _total);
        if (idx == _shown) return;
        if (idx >= Volatile.Read(ref _decoded)) return; // still decoding: keep the previous frame
        Show(idx);
    }

    private int FrameAt(double t)
    {
        double acc = 0;
        for (var i = 0; i < _delays.Length; i++)
        {
            acc += _delays[i];
            if (t < acc) return i;
        }
        return _delays.Length - 1;
    }

    private void Show(int idx)
    {
        if (Surface is null || idx >= _frames.Length || _frames[idx] is not { } px) return;
        using (var s = Surface.PixelBuffer.AsStream())
            s.Write(px, 0, Math.Min(px.Length, (int)Surface.PixelBuffer.Capacity));
        Surface.Invalidate();
        _shown = idx;
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        _cts.Cancel();
        _timer?.Stop();
        _timer = null;
        _frames = [];
        Surface = null;
    }
}
