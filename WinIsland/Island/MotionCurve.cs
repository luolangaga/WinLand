namespace WinIsland.Island;

internal static class MotionCurve
{
    // Same cubic Bezier as Motion.Ease. Solve x(u) for time before evaluating y(u).
    internal static double Ease(double time)
    {
        if (time <= 0) return 0;
        if (time >= 1) return 1;
        double u = time;
        for (int i = 0; i < 5; i++)
        {
            double error = u * (0.6 + u * (u - 0.6)) - time;
            u = Math.Clamp(u - error / (0.6 + u * (3 * u - 1.2)), 0, 1);
        }
        return u * u * (3 - 2 * u);
    }
}
