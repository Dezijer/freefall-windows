using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Freefall.Desktop;

internal static class Program
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static int _passed;

    public static async Task Main()
    {
        await GuardsAndRetry();
        await CancellationAndTimeout();
        await TeardownBeatsLateResult();
        await PurgeBeforeListening();
        await InterruptPlayback();
        GestureOnlySamplesAnAvailableHold();
        await ReleaseFinalizesWithoutCanceling();
        await TapAndCancelWhileDraining();
#if WINDOWS
        using (var voice = new DesktopVoice())
        {
            await Throws<OperationCanceledException>(voice.ListenAsync(new CancellationToken(true)),
                "production constructor: pre-cancellation");
            voice.Dispose();
            await Throws<ObjectDisposedException>(voice.ListenAsync(default),
                "production constructor: disposed");
        }
#endif
        Console.WriteLine($"{_passed} voice controller checks passed (no audio devices accessed).");
    }

    private static async Task GuardsAndRetry()
    {
        var calls = 0;
        var release = Pending<string>();
        using (var voice = Create(t => { calls++; return release.Task.WaitAsync(t); }))
        {
            await Throws<OperationCanceledException>(voice.ListenAsync(new CancellationToken(true)), "pre-cancellation");
            Check(calls == 0, "pre-cancellation does not start a recognizer");

            Task<string> request = voice.ListenAsync(default);
            await Throws<InvalidOperationException>(voice.ListenAsync(default), "second invocation rejected");
            Check(calls == 1, "duplicate did not start a second recognizer");

            voice.Stop();
            await Throws<OperationCanceledException>(request, "Stop cancels listening");
            Check(request.IsCanceled, "stopped request is a canceled task");

            release.SetResult("    Уточни расписание   ");
            Check(await voice.ListenAsync(default).WaitAsync(Deadline) == "Уточни расписание",
                "a fresh request returns the trimmed Unicode phrase");

            voice.Dispose();
            await Throws<ObjectDisposedException>(voice.ListenAsync(default), "disposed controller rejects new input");
            Check(calls == 2, "disposed controller never starts a recognizer");
        }

        using (var voice = Create(_ => Task.FromResult(" \t ")))
            await Throws<InvalidOperationException>(voice.ListenAsync(default), "empty phrase is not submitted");

        bool failedOnce = false;
        using (var voice = Create(_ =>
        {
            if (!failedOnce)
            {
                failedOnce = true;
                throw new InvalidOperationException("speech language unavailable");
            }
            return Task.FromResult("retry OK");
        }))
        {
            await Throws<InvalidOperationException>(voice.ListenAsync(default), "recognizer failure reaches caller");
            Check(await voice.ListenAsync(default).WaitAsync(Deadline) == "retry OK", "recognizer failure releases guard");
        }
    }

    private static async Task CancellationAndTimeout()
    {
        using (var voice = new DesktopVoice((t, _, _) => Pending<string>().Task.WaitAsync(t), NoOutput,
            TimeSpan.FromMilliseconds(75)))
            await Throws<TimeoutException>(voice.ListenAsync(default), "silence produces the controller's own timeout");

        using var external = new CancellationTokenSource();
        using var cancelable = Create(t => Pending<string>().Task.WaitAsync(t));
        var request = cancelable.ListenAsync(external.Token);
        external.Cancel();
        await Throws<OperationCanceledException>(request, "caller token propagates");

        var next = cancelable.ListenAsync(default);
        cancelable.Dispose();
        await Throws<OperationCanceledException>(next, "disposing an active controller cancels input");
        cancelable.Dispose();
        cancelable.Stop();
    }

    private static async Task TeardownBeatsLateResult()
    {
        var obtained = Pending<string>();
        using var voice = Create(_ => obtained.Task);
        var request = voice.ListenAsync(default);
        voice.Stop();

        Check(!request.IsCompleted, "Stop does not report completion before the recognizer releases");
        obtained.SetResult("stale phrase");
        await Throws<OperationCanceledException>(request, "late result cannot win over Stop");
    }

    private static async Task PurgeBeforeListening()
    {
        var started = Pending<bool>();
        var finalReply = Pending<bool>();
        var spoken = new ConcurrentQueue<string>();
        var transcript = Pending<string>();
        bool released = false;

        using var voice = new DesktopVoice((t, _, _) =>
        {
            Check(released, "queued audio is purged before recording");
            return transcript.Task.WaitAsync(t);
        }, (text, t) =>
        {
            spoken.Enqueue(text);
            if (text == "first")
            {
                started.SetResult(true);
                released = SpinWait.SpinUntil(() => t.IsCancellationRequested, Deadline);
            }
            if (text == "final") finalReply.SetResult(true);
        }, Deadline);
        voice.Speak(" ");
        voice.Speak(" first ");
        voice.Speak("stale");
        await started.Task.WaitAsync(Deadline);

        var request = voice.ListenAsync(default);
        voice.Speak("do not echo while listening");
        transcript.SetResult("new input");
        await request.WaitAsync(Deadline);

        voice.Speak("next");
        voice.Speak("final");
        await finalReply.Task.WaitAsync(Deadline);
        Check(string.Join(",", spoken) == "first,next,final",
            "spoken replies stay ordered, excluding blanks, echoes and stale replies");
    }

    private static async Task InterruptPlayback()
    {
        var began = Pending<bool>();
        var silenced = Pending<bool>();
        using var voice = new DesktopVoice((_, _, _) => Task.FromResult(""), (text, t) =>
        {
            if (text == "missing voice") throw new InvalidOperationException("no speaker");
            began.SetResult(true);
            if (SpinWait.SpinUntil(() => t.IsCancellationRequested, Deadline))
                silenced.SetResult(true);
        }, Deadline);
        voice.Speak("missing voice");
        voice.Speak("test");
        await began.Task.WaitAsync(Deadline);
        voice.Stop();
        Check(await silenced.Task.WaitAsync(Deadline), "failed speech is recoverable; Stop interrupts playback");
    }

    private static void GestureOnlySamplesAnAvailableHold()
    {
        var gesture = new PushToTalkGesture();
        int reads = 0, releaseCount = 0;
        bool control = false, space = true;
        bool ChordDown() { reads++; return control && space; }

        Check(!gesture.StillHeld(ChordDown) && reads == 0, "idle does not sample global keys");
        Check(!gesture.TryBegin(false, ChordDown, out _) && reads == 0,
            "opt-out, modal or busy gate prevents even a key sample");
        Check(!gesture.TryBegin(true, ChordDown, out _) && reads == 1,
            "queued hotkey after one key is up does not start listening");

        control = true;
        Check(gesture.TryBegin(true, ChordDown, out var released) && gesture.HasSession,
            "registered press starts one hold");
        using var watch = released.Register(() => releaseCount++);
        int beforeDuplicate = reads;
        Check(!gesture.TryBegin(true, ChordDown, out _) && reads == beforeDuplicate,
            "a repeated press cannot start another hold or sample again");
        Check(gesture.StillHeld(ChordDown) && !released.IsCancellationRequested, "held keys keep the current input open");

        space = false;
        Check(!gesture.StillHeld(ChordDown) && released.IsCancellationRequested && releaseCount == 1,
            "Space key-up requests a graceful finish exactly once");
        int after = reads;
        Check(!gesture.StillHeld(ChordDown) && reads == after, "no key sampling while SAPI drains");
        space = true;
        Check(!gesture.TryBegin(true, ChordDown, out _) && reads == after, "cannot restart while SAPI drains");

        gesture.End();
        Check(!gesture.HasSession && gesture.TryBegin(true, ChordDown, out _), "after teardown a new press starts a fresh hold");
        control = false;
        Check(!gesture.StillHeld(ChordDown), "Control key-up also ends the hold");
        gesture.End();
    }

    private static async Task ReleaseFinalizesWithoutCanceling()
    {
        var began = Pending<bool>();
        var draining = Pending<bool>();
        var final = Pending<string>();
        using var released = new CancellationTokenSource();
        using var voice = new DesktopVoice(async (stop, finish, ready) =>
        {
            var signal = Pending<bool>();
            using var report = finish.Register(() => signal.SetResult(true));
            ready?.Invoke();
            await signal.Task.WaitAsync(stop);
            draining.SetResult(!stop.IsCancellationRequested);
            return await final.Task.WaitAsync(stop);
        }, NoOutput, Deadline);
        var request = voice.ListenAsync(default, released.Token, () => began.SetResult(true));
        await began.Task.WaitAsync(Deadline);
        Check(!request.IsCompleted, "while held there is no draft");
        released.Cancel();
        Check(await draining.Task.WaitAsync(Deadline), "button release signals finish, not cancel");
        Check(!request.IsCompleted, "release waits for recognizer teardown and buffered results");

        final.SetResult("first phrase second phrase");
        Check(await request.WaitAsync(Deadline) == "first phrase second phrase", "release returns one editable transcript");
    }

    private static async Task TapAndCancelWhileDraining()
    {
        using (var released = new CancellationTokenSource())
        {
            var started = false;
            using var voice = new DesktopVoice((_, _, _) =>
            {
                started = true;
                return Task.FromResult("should never capture");
            }, NoOutput, Deadline);
            released.Cancel();
            await Throws<InvalidOperationException>(voice.ListenAsync(default, released.Token), "expired hold is rejected");
            Check(!started, "released before setup: microphone never starts");
        }

        using (var held = new CancellationTokenSource())
        using (var voice = new DesktopVoice((_, _, _) => Task.FromResult("premature text"), NoOutput, Deadline))
            await Throws<InvalidOperationException>(voice.ListenAsync(default, held.Token),
                "early backend termination cannot supply a draft while still held");

        using (var released = new CancellationTokenSource())
        {
            var final = Pending<string>();
            using var voice = new DesktopVoice((_, _, _) => final.Task, NoOutput, Deadline);
            var request = voice.ListenAsync(default, released.Token);
            released.Cancel();
            voice.Stop();
            final.SetResult("must not be added to the draft");
            await Throws<OperationCanceledException>(request, "cancel while draining wins over release");
        }
    }

    private static DesktopVoice Create(Func<CancellationToken, Task<string>> listen) =>
        new((t, _, _) => listen(t), NoOutput, Deadline);

    private static void NoOutput(string text, CancellationToken token) { }

    private static TaskCompletionSource<T> Pending<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
        Interlocked.Increment(ref _passed);
    }

    private static async Task Throws<T>(Task task, string description) where T : Exception
    {
        // Keep the fixture's watchdog distinct from a genuine timeout under test.
        if (await Task.WhenAny(task, Task.Delay(Deadline)) != task)
            throw new InvalidOperationException("Fixture did not complete: " + description);
        try { await task; }
        catch (T) { Check(true, description); return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}: {description}");
    }
}
