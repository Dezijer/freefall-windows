namespace Freefall.Desktop;

/// Mirrors KillSwitch::on_escape from the Rust core while the WPF window
/// has focus, including time spent starting Python before native hooks exist.
internal sealed class StartupEscape
{
    private long? first;

    public void Reset() => first = null;

    public bool Press(long tick, bool repeat)
    {
        if (repeat) return false;
        if (first is long previous && tick >= previous && tick - previous <= 1000)
        {
            Reset();
            return true;
        }
        first = tick;
        return false;
    }
}
