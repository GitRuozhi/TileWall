using System.Diagnostics;
using Microsoft.UI.Dispatching;
using TileWall.Core.Shell;
using TileWall.Graphics;

namespace TileWall.ApplicationModel;

/// <summary>Advances one image on its scene's UI thread, using time only while playing.</summary>
internal sealed class MemberImagePlayback(DispatcherQueue dispatcher,
    Func<CancellationToken, Task<MemberImageAnimation?>> open, Action<PuzzleFrame> publish)
{
    private readonly CancellationTokenSource _lifetime = new();
    private MemberImageAnimation? _animation;
    private MemberAnimationFrame? _ready;
    private DispatcherQueueTimer? _timer;
    private Task _read = Task.CompletedTask;
    private Task? _stop;
    private TimeSpan _remaining;
    private long _clockStarted;
    private long? _framesRemaining;
    private int _consecutiveImmediateFrames;
    private bool _playing;
    private bool _finished;
    private bool _stopping;

    internal PuzzleFrame? Current { get; private set; }
    internal bool HasPendingRead => !_read.IsCompleted;

    internal void SetPlaying(bool playing)
    {
        if (_playing == playing || _stopping) return;
        _playing = playing;
        if (!playing)
        {
            if (_timer?.IsRunning == true)
            {
                _timer.Stop();
                _remaining -= Stopwatch.GetElapsedTime(_clockStarted);
            }
            return;
        }

        if (_finished) return;
        if (_remaining > TimeSpan.Zero) StartClock();
        else if (_ready is not null) PresentReady();
        ReadNext();
    }

    private void ReadNext()
    {
        if (!_playing || _stopping || _finished || _ready is not null || !_read.IsCompleted) return;
        _read = ReadNextAsync();
    }

    private async Task ReadNextAsync()
    {
        try
        {
            if (_animation is null)
            {
                _animation = await open(_lifetime.Token);
                if (_stopping) return;
                if (_animation is null)
                {
                    _finished = true;
                    return;
                }
                if (_animation.PlayCount is { } count)
                    _framesRemaining = (long)count * _animation.FrameCount;
            }

            var next = await _animation.ReadNextAsync(_lifetime.Token);
            if (_stopping) return;
            if (next is null)
            {
                Finish();
                return;
            }
            _ready = next;
            if (_playing && _remaining <= TimeSpan.Zero) PresentReady();
        }
        catch (OperationCanceledException) when (_stopping) { }
        catch (Exception ex)
        {
            Finish();
            AppLog.Warn("MemberImagePlayback", ex.Message);
        }
    }

    private void PresentReady()
    {
        var next = _ready!;
        _ready = null;
        if (_framesRemaining is { } frames)
        {
            _framesRemaining = frames - 1;
            if (_framesRemaining == 0) Finish();
        }
        _remaining = next.Duration;
        if (_remaining == TimeSpan.Zero && !_finished && _animation is { } animation)
        {
            // Explicit zero-delay GIF frames still participate in composition and disposal.
            if (++_consecutiveImmediateFrames < animation.FrameCount)
            {
                dispatcher.TryEnqueue(ReadNext);
                return;
            }
            // An entirely instantaneous loop needs a visible stopping point and a clock.
            _remaining = TimeSpan.FromMilliseconds(100);
        }
        _consecutiveImmediateFrames = 0;
        Current = next.Frame;
        publish(next.Frame);
        if (_playing && !_stopping && !_finished)
        {
            StartClock();
            // Prepare at most one successor while this frame is on screen.
            // Enqueue after the in-flight read returns so providers never overlap.
            dispatcher.TryEnqueue(ReadNext);
        }
    }

    private void StartClock()
    {
        _timer ??= CreateClock();
        _timer.Interval = _remaining > TimeSpan.Zero ? _remaining : TimeSpan.FromMilliseconds(1);
        _clockStarted = Stopwatch.GetTimestamp();
        _timer.Start();
    }

    private DispatcherQueueTimer CreateClock()
    {
        var timer = dispatcher.CreateTimer();
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (!_playing || _stopping) return;
            _remaining = TimeSpan.Zero;
            if (_ready is not null) PresentReady();
            else ReadNext();
        };
        return timer;
    }

    private void Finish()
    {
        _finished = true;
        _animation?.Dispose();
        _animation = null;
    }

    internal Task StopAsync() => _stop ??= StopCoreAsync();

    private async Task StopCoreAsync()
    {
        _stopping = true;
        _timer?.Stop();
        _lifetime.Cancel();
        try { await _read; }
        finally
        {
            Finish();
            Current = null;
            _ready = null;
            _lifetime.Dispose();
        }
    }
}
