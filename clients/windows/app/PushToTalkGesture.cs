using System;
using System.Threading;

namespace Freefall.Desktop;

// Only the UI thread owns the gesture. Press originates with a registered
// hotkey; sampling can finish an existing hold but can never start one.
internal sealed class PushToTalkGesture
{
    private CancellationTokenSource? _released;
    public bool HasSession => _released != null;

    public bool TryBegin(bool available, Func<bool> chordDown, out CancellationToken released)
    {
        released = default;
        if (!available || _released != null || !chordDown()) return false;
        _released = new CancellationTokenSource();
        released = _released.Token;
        return true;
    }

    public bool StillHeld(Func<bool> chordDown)
    {
        if (_released is not { IsCancellationRequested: false } current) return false;
        if (chordDown()) return true;
        current.Cancel();
        return false;
    }

    // Called only after the recognizer has finished or canceled, not to
    // request finalization. A cancellation must never commit a partial draft.
    public void End()
    {
        _released?.Dispose();
        _released = null;
    }
}
