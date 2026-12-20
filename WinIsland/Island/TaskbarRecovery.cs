namespace WinIsland.Island;

// Explorer creates the tray, buttons and notification area in separate passes.
internal sealed class TaskbarRecovery
{
    private long _due = long.MaxValue;
    private int _attempt;

    internal void Restart(long now)
    {
        _attempt = 0;
        _due = now;
    }

    internal bool Due(long now) => now >= _due;

    internal void Probed(long now, bool valid)
    {
        int delay = _attempt++ switch
        {
            0 => 750,
            1 => 2000,
            2 => 5000,
            _ => valid ? 30000 : 10000
        };
        _due = now + delay;
    }

    internal static bool Drifted(int dx, int dy, int dw, int dh) =>
        Math.Abs(dx) > 1 || Math.Abs(dy) > 1 || Math.Abs(dw) > 1 || Math.Abs(dh) > 1;
}
