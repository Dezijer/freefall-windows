using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Freefall.Desktop;

/// <summary>
/// Explicit dictation and optional spoken replies. There is no
/// shared recognizer, always-on session, audio file or network fallback.
/// </summary>
internal sealed partial class DesktopVoice : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<CancellationToken, CancellationToken, Action?, Task<string>> _listen;
    private readonly Action<string, CancellationToken> _speak;
    private readonly TimeSpan _limit;
    private CancellationTokenSource? _listening;
    private CancellationTokenSource? _speaking;
    private Task _replies = Task.CompletedTask;
    private bool _disposed;

    // The controller can be exercised without microphone or speaker access.
    internal DesktopVoice(Func<CancellationToken, CancellationToken, Action?, Task<string>> listen,
        Action<string, CancellationToken> speak, TimeSpan limit)
    {
        _listen = listen;
        _speak = speak;
        _limit = limit;
    }

    // The optional release signal finishes recording; cancellation discards it.
    public async Task<string> ListenAsync(CancellationToken cancellation, CancellationToken released = default,
        Action? onListening = null)
    {
        cancellation.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Task quiet;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listening != null)
                throw new InvalidOperationException("Already listening. Press Esc to cancel.");
            _listening = stop;
            CancelReplies();
            quiet = _replies;
        }

        string text;
        try
        {
            using var timeout = new CancellationTokenSource(_limit);
            using var session = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, timeout.Token);
            try
            {
                // Let the previous voice purge its output before opening the mic.
                await quiet.WaitAsync(session.Token).ConfigureAwait(false);
                session.Token.ThrowIfCancellationRequested();
                if (released.IsCancellationRequested)
                    throw new InvalidOperationException("Hold Ctrl + Space while you speak.");
                text = await _listen(session.Token, released, onListening).ConfigureAwait(false);
                session.Token.ThrowIfCancellationRequested();
                if (released.CanBeCanceled && !released.IsCancellationRequested)
                    throw new InvalidOperationException("Listening stopped before you released the keys. Try again.");
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                throw new TimeoutException("Listening timed out. Try again or type your request.");
            }
        }
        finally
        {
            lock (_gate) _listening = null;
        }
        // Esc may have arrived during teardown, after the final result.
        stop.Token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("No clear phrase. Try again or type your request.");
        return text.Trim();
    }

    public void Speak(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate)
        {
            if (_disposed || _listening != null) return;
            var token = (_speaking ??= new CancellationTokenSource()).Token;
            // Preserve the order of streamed replies; a stopped generation
            // never resumes, even if another reply arrives immediately.
            _replies = _replies.ContinueWith(_ =>
            {
                if (!token.IsCancellationRequested) BestEffort(() => _speak(text.Trim(), token));
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _listening?.Cancel();
            CancelReplies();
        }
    }

    private void CancelReplies()
    {
        _speaking?.Cancel();
        _speaking?.Dispose();
        _speaking = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Stop();
        }
    }

    private static void BestEffort(Action action)
    {
        try { action(); }
        catch (Exception error)
        {
            // A missing voice or failed COM cleanup must not stop other cleanup.
            // Never log a transcript, an answer or a device-specific message.
            Trace.TraceWarning("Windows speech unavailable (0x{0:X8}).", error.HResult);
        }
    }
}
