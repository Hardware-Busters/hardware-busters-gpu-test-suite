namespace GpuSuite.Load;

/// <summary>
/// Pure numeric helpers behind the cooler sweep — the power axis, the settle-test slope, and the
/// reference-power interpolation. Extracted from <see cref="CoolerTestRunner"/> so they can be unit-tested
/// offline (see the CLI's <c>selftest-cooler</c>) without any GPU or hardware.
/// </summary>
public static class CoolerMath
{
    /// <summary>Inclusive power axis from <paramref name="from"/> to <paramref name="to"/> by |step|
    /// (ascending or descending); a non-positive step falls back to 25 W.</summary>
    public static List<double> PowerAxis(double from, double to, double step)
    {
        var list = new List<double>();
        double s = Math.Abs(step) < 1 ? 25 : Math.Abs(step);
        if (to >= from)
            for (double w = from; w <= to + 1e-6; w += s) list.Add(w);
        else
            for (double w = from; w >= to - 1e-6; w -= s) list.Add(w);

        // A non-divisible step must still test the requested endpoint.  For example, 80→250 W in
        // 25 W increments formerly stopped at 230 W and silently omitted the requested 250 W point.
        if (list.Count == 0 || Math.Abs(list[^1] - to) > 1e-6)
            list.Add(to);
        return list;
    }

    /// <summary>Least-squares slope of y vs t in units per MINUTE (null if fewer than 3 finite points or t is flat).</summary>
    public static double? SlopePerMinute(IReadOnlyList<(double T, double Y)> pts)
    {
        int n = 0;
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        foreach (var (t, y) in pts)
        {
            if (!double.IsFinite(t) || !double.IsFinite(y)) continue;
            n++; sx += t; sy += y; sxx += t * t; sxy += t * y;
        }
        if (n < 3) return null;
        double denom = n * sxx - sx * sx;
        if (Math.Abs(denom) < 1e-9) return null;
        double slopePerSec = (n * sxy - sx * sy) / denom;
        return double.IsFinite(slopePerSec) ? slopePerSec * 60.0 : null;
    }

    /// <summary>Linear interpolation of y at <paramref name="x"/> over (x,y) points (unsorted ok); clamps to
    /// the end values outside the data range. Null if there are no finite points.</summary>
    public static double? InterpolateAt(IReadOnlyList<(double X, double Y)> points, double x)
    {
        if (!double.IsFinite(x) || points.Count == 0) return null;
        var pts = points.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y)).OrderBy(p => p.X).ToList();
        if (pts.Count == 0) return null;
        if (x <= pts[0].X) return pts[0].Y;
        if (x >= pts[^1].X) return pts[^1].Y;
        for (int i = 1; i < pts.Count; i++)
            if (x <= pts[i].X)
            {
                var (x0, y0) = pts[i - 1];
                var (x1, y1) = pts[i];
                if (Math.Abs(x1 - x0) < 1e-9) return (y0 + y1) * 0.5;
                double t = (x - x0) / (x1 - x0);
                return y0 + t * (y1 - y0);
            }
        return pts[^1].Y;
    }

    /// <summary>Strict linear interpolation of y at <paramref name="x"/> over finite (x,y) points.
    /// Never extrapolates or clamps outside the measured [min X, max X] span — returns null when
    /// <paramref name="x"/> is out of range so unreached reference wattages are never fabricated.</summary>
    public static double? InterpolateStrict(IReadOnlyList<(double X, double Y)> points, double x)
    {
        if (!double.IsFinite(x) || points.Count == 0) return null;
        var pts = points.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y)).OrderBy(p => p.X).ToList();
        if (pts.Count == 0) return null;
        const double tol = 1e-6;
        if (x < pts[0].X - tol || x > pts[^1].X + tol) return null;
        if (pts.Count == 1 || x <= pts[0].X) return pts[0].Y;
        if (x >= pts[^1].X) return pts[^1].Y;
        for (int i = 1; i < pts.Count; i++)
            if (x <= pts[i].X)
            {
                var (x0, y0) = pts[i - 1];
                var (x1, y1) = pts[i];
                if (Math.Abs(x1 - x0) < 1e-9) return (y0 + y1) * 0.5;
                double t = (x - x0) / (x1 - x0);
                return y0 + t * (y1 - y0);
            }
        return pts[^1].Y;
    }
}
