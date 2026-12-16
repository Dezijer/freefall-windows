using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Freefall.Desktop;

// Keep OS dependencies out of the controller so its start/stop, queuing and
// cancellation behavior can be tested without Windows or an audio device.
internal sealed partial class DesktopVoice
{
    public DesktopVoice() : this(DictateAsync, ReadAloud, TimeSpan.FromSeconds(20)) { }

    private static Task<string> DictateAsync(CancellationToken token, CancellationToken released, Action? onListening)
    {
        // SAPI Automation dispatches recognition events via a COM apartment.
        // Pump only this private STA, never a nested loop on the UI thread.
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                string text;
                try { text = Capture(token, released, onListening); }
                finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
                done.TrySetResult(text);
            }
            catch (Exception error)
            {
                if (token.IsCancellationRequested) done.TrySetCanceled(token);
                else done.TrySetException(new InvalidOperationException(
                    "Check desktop microphone access and the installed Windows speech language, or type your request.", error));
            }
        }) { IsBackground = true, Name = "Freefall dictation" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return done.Task;
    }

    // _ISpeechRecoContextEvents and DISPID_SpeechRecoContextEvents (sapi.h).
    private static readonly Guid RecoEvents = new("7B8FCB42-0E9D-4F00-A048-7B04D6179D3D");
    private const int StartStream = 1, EndStream = 2, Recognition = 7, FalseRecognition = 11;

    private static string Capture(CancellationToken token, CancellationToken released, Action? onListening)
    {
        token.ThrowIfCancellationRequested();
        if (released.IsCancellationRequested) return "";
        bool hold = released.CanBeCanceled;
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        using var wake = token.Register(() => frame.Continue = false);
        using var com = new SapiObjects();
        dynamic recognizer = com.Create("SAPI.SpInprocRecognizer");
        RequireDesktopEngine(com.Keep((object)recognizer.Recognizer));

        // Use SAPI's configured default input, not the first enumerated device.
        dynamic category = com.Create("SAPI.SpObjectTokenCategory");
        category.SetId(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Speech\AudioInput", false);
        dynamic input = com.Create("SAPI.SpObjectToken");
        input.SetId((string)category.Default, "", false);

        object context = com.Keep((object)recognizer.CreateRecoContext());
        ((dynamic)context).RetainedAudio = 0; // SRAONone
        ((dynamic)context).EventInterests = 16384 | 1 | 16 | 512; // stream start/end, final accepted/rejected
        dynamic grammar = com.Keep((object)((dynamic)context).CreateGrammar(1));
        grammar.DictationLoad("", 0);
        var phrases = new List<string>();
        Exception? failure = null;
        Action<int, object> started = (_, _) =>
        {
            if (frame.Continue && !token.IsCancellationRequested && !released.IsCancellationRequested)
                BestEffort(() => onListening?.Invoke());
        };
        Action<int, object, int, object> recognized = (_, _, _, result) =>
        {
            if (!frame.Continue) return;
            try
            {
                dynamic info = com.Keep((object)((dynamic)result).PhraseInfo);
                string text = ((string)info.GetText(0, -1, true)).Trim();
                if (text.Length != 0) phrases.Add(text);
                if (!hold) frame.Continue = false;
            }
            catch (Exception error) { failure = error; frame.Continue = false; }
        };
        // A rejected phrase may still contain text. Never return that guess.
        Action<int, object, object> rejected = (_, _, _) => { if (!hold) frame.Continue = false; };
        Action<int, object, bool> ended = (_, _, _) => frame.Continue = false;

        // As in System.Speech's RecognizeAsyncStop, SRSInactive closes the
        // input and lets SAPI finish buffered audio. Do it on the recognizer's
        // apartment. Wait for EndStream (bounded) before returning the draft.
        var drain = new DispatcherTimer(DispatcherPriority.Send, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        drain.Tick += (_, _) => frame.Continue = false;
        using var finish = released.Register(() => dispatcher.BeginInvoke(DispatcherPriority.Send, (Action)(() =>
        {
            if (!frame.Continue || token.IsCancellationRequested) return;
            try
            {
                recognizer.State = 0; // SRSInactive, without purging
                if (frame.Continue) drain.Start();
            }
            catch (Exception error) { failure = error; frame.Continue = false; }
        })));

        try
        {
            ComEventsHelper.Combine(context, RecoEvents, StartStream, started);
            ComEventsHelper.Combine(context, RecoEvents, EndStream, ended);
            ComEventsHelper.Combine(context, RecoEvents, Recognition, recognized);
            ComEventsHelper.Combine(context, RecoEvents, FalseRecognition, rejected);
            token.ThrowIfCancellationRequested();
            if (released.IsCancellationRequested) return "";
            recognizer.AudioInput = input;
            token.ThrowIfCancellationRequested();
            if (released.IsCancellationRequested) return "";
            grammar.DictationSetState(hold ? 1 : 3); // SGDSActive or SGDSActiveWithAutoPause
            Dispatcher.PushFrame(frame);
            token.ThrowIfCancellationRequested();
            if (failure != null) throw new InvalidOperationException("Speech recognition failed.", failure);
            return string.Join(" ", phrases);
        }
        finally
        {
            // Native events can be delivered during teardown. Do not reenter
            // the graceful-stop callback once the frame has ended.
            frame.Continue = false;
            drain.Stop();
            // Stop capture and purge buffered audio before completing the task,
            // even if activation failed partway through or the device vanished.
            BestEffort(() => recognizer.State = 3); // SRSInactiveWithPurge
            BestEffort(() => grammar.DictationSetState(0));
            BestEffort(() => ComEventsHelper.Remove(context, RecoEvents, StartStream, started));
            BestEffort(() => ComEventsHelper.Remove(context, RecoEvents, EndStream, ended));
            BestEffort(() => ComEventsHelper.Remove(context, RecoEvents, Recognition, recognized));
            BestEffort(() => ComEventsHelper.Remove(context, RecoEvents, FalseRecognition, rejected));
        }
    }

    private static void ReadAloud(string text, CancellationToken token)
    {
        using var com = new SapiObjects();
        dynamic voice = com.Create("SAPI.SpVoice");
        RequireDesktopEngine(com.Keep((object)voice.Voice));
        if (token.IsCancellationRequested) return;
        // Never interpret a model reply as SAPI XML, an audio URI or a path.
        const int asyncText = 1 | 16; // SVSFlagsAsync | SVSFIsNotXML
        const int purge = 2;
        voice.Speak(text, asyncText);
        while (!voice.WaitUntilDone(25))
        {
            if (!token.IsCancellationRequested) continue;
            voice.Speak("", asyncText | purge);
            break;
        }
    }

    private static void RequireDesktopEngine(dynamic engine)
    {
        // A third-party SAPI default may proxy audio or text to a service.
        if (!engine.MatchesAttributes("Vendor=Microsoft") &&
            !engine.MatchesAttributes("Vendor=Microsoft Corporation"))
            throw new InvalidOperationException("Select a Microsoft desktop speech engine in Windows.");
    }

    // Each operation owns all these objects on one thread. Release in reverse
    // order instead of waiting for a collection to close the audio device.
    private sealed class SapiObjects : IDisposable
    {
        private readonly Stack<object> _objects = new();

        public dynamic Create(string progId) =>
            Keep(Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!);

        public dynamic Keep(object instance)
        {
            _objects.Push(instance);
            return instance;
        }

        public void Dispose()
        {
            while (_objects.TryPop(out var item))
                BestEffort(() => Marshal.ReleaseComObject(item));
        }
    }
}
