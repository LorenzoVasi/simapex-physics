namespace SimApex.Analysis.Tuning;

/// <summary>One detected hands-off oscillation episode.</summary>
/// <param name="Start">Game time of the first window, s.</param>
/// <param name="End">Game time of the last window end, s.</param>
/// <param name="SpeedKmh">Mean speed, km/h.</param>
/// <param name="FrequencyHz">Dominant frequency in the 3–9 Hz band.</param>
/// <param name="Amplitude">Peak steering deviation, fraction of full lock.</param>
/// <param name="AmplitudeRatio">Band amplitude relative to the median of hands-on straights.</param>
/// <param name="EnvelopeRate">Slope of ln(peak amplitude) over 1.5 s from the first significant peak, 1/s (positive = growing).</param>
/// <param name="DampingRatio">ζ ≈ −rate / (2π f): negative means the oscillation grows by itself.</param>
/// <param name="FfbSaturation">Fraction of the episode with the game's FFB at ±1.</param>
/// <param name="PeaksUsed">Peaks used for the envelope fit.</param>
public sealed record HandsOffEpisode(
    double Start,
    double End,
    double SpeedKmh,
    double FrequencyHz,
    double Amplitude,
    double AmplitudeRatio,
    double EnvelopeRate,
    double DampingRatio,
    double FfbSaturation,
    int PeaksUsed);

/// <summary>
/// A release declared by the driver with the clutch marker (tap the clutch, then let go of the wheel).
/// Unlike automatic detection, it is found even when nothing oscillates, so a stable release is measurable.
/// </summary>
/// <param name="Time">Game time when the clutch went back up, s.</param>
/// <param name="Duration">Length of the analysed window (until brake, cornering or 4 s), s.</param>
/// <param name="SpeedKmh">Mean speed in the window, km/h.</param>
/// <param name="Amplitude">Peak steering deviation from the slow trend in the window, fraction of full lock.</param>
/// <param name="AmplitudeRatio">Strongest 1.5 s 3–9 Hz band amplitude relative to the hands-on baseline.</param>
/// <param name="Oscillating">True when the amplitude clearly exceeds the hands-on level.</param>
/// <param name="Episode">Envelope fit when oscillating, otherwise null.</param>
public sealed record HandsOffRelease(double Time, double Duration, double SpeedKmh, double Amplitude, double AmplitudeRatio, bool Oscillating, HandsOffEpisode? Episode);

/// <summary>Summary of test T2.</summary>
/// <param name="Episodes">Automatically detected oscillation episodes.</param>
/// <param name="BaselineAmplitude">Median 3–9 Hz amplitude on straights (hands on), fraction of full lock.</param>
/// <param name="MedianDampingRatio">Median ζ over episodes.</param>
/// <param name="TargetDampingRatio">Pass threshold.</param>
/// <param name="Passed">True when there is at least one release or episode, every episode has ζ ≥ target, and every
/// marked release is either calm or damped with ζ ≥ target.</param>
/// <param name="Releases">Releases marked by the driver with the clutch.</param>
public sealed record HandsOffResult(
    IReadOnlyList<HandsOffEpisode> Episodes,
    double BaselineAmplitude,
    double MedianDampingRatio,
    double TargetDampingRatio,
    bool Passed,
    IReadOnlyList<HandsOffRelease>? Releases = null)
{
    /// <summary>Marked releases (empty when none).</summary>
    public IReadOnlyList<HandsOffRelease> MarkedReleases => Releases ?? [];

    /// <summary>Releases plus unmarked episodes: what counts towards the three trials of T2.</summary>
    public int Trials => MarkedReleases.Count + Episodes.Count(e => !MarkedReleases.Any(r => Overlaps(r, e)));

    /// <summary>True when an automatic episode is the same event as a marked release.</summary>
    public static bool Overlaps(HandsOffRelease r, HandsOffEpisode e) => e.End >= r.Time - 1 && e.Start <= r.Time + r.Duration + 1;
}

/// <summary>
/// Test T2: the driver releases the wheel on a straight. The free response of wheel + base + game FFB is
/// recognised by its 3–9 Hz steering oscillation, and its damping is estimated from the envelope.
/// A target ζ of 0.12 means the oscillation falls below 10% within about three cycles.
/// </summary>
public static class HandsOffAnalysis
{
    public const double DefaultTargetDamping = 0.12;
    private const double Rate = 100; // Hz, resampling rate
    private const double Window = 2.0; // s
    private const double Step = 0.5; // s

    public static HandsOffResult Analyse(
        IReadOnlyList<TelemetryFrame> frames, double minSpeedKmh = 100, double detectionRatio = 8, double minAmplitude = 0.01, double targetDamping = DefaultTargetDamping)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var rs = Resample(frames);
        int n = (int)(Window * Rate);
        int step = (int)(Step * Rate);
        var windows = new List<(int Start, double Amp, double Freq)>();
        for (int i = 0; i + n <= rs.Count; i += step)
        {
            bool straight = true;
            for (int k = i; k < i + n && straight; k++)
            {
                var f = rs[k];
                straight = f.SpeedKmh >= minSpeedKmh && Math.Abs(f.LatAccelG) < 0.5 && f.Brake < 0.05;
            }

            if (straight)
            {
                var (amp, freq) = BandAmplitude(rs, i, n);
                windows.Add((i, amp, freq));
            }
        }

        if (windows.Count == 0)
        {
            return new HandsOffResult([], double.NaN, double.NaN, targetDamping, false);
        }

        double baseline = Stats.Percentile(windows.Select(w => w.Amp), 0.5);
        var hot = windows.Where(w => w.Amp > detectionRatio * baseline && w.Amp > minAmplitude / 2).ToList();
        var episodes = new List<HandsOffEpisode>();
        int e = 0;
        while (e < hot.Count)
        {
            int first = e;
            while (e + 1 < hot.Count && hot[e + 1].Start - hot[e].Start <= step)
            {
                e++;
            }

            var best = hot.Skip(first).Take(e - first + 1).MaxBy(w => w.Amp);
            int s = hot[first].Start;
            int end = Math.Min(rs.Count, hot[e].Start + n);
            var ep = Episode(rs, s, end, best.Freq, best.Amp / baseline);
            if (ep is not null && ep.Amplitude >= minAmplitude)
            {
                episodes.Add(ep);
            }

            e++;
        }

        var releases = MarkedReleases(rs, baseline, minSpeedKmh, minAmplitude);
        double medianZeta = episodes.Count > 0 ? Stats.Percentile(episodes.Select(x => x.DampingRatio), 0.5) : double.NaN;
        var result = new HandsOffResult(episodes, baseline, medianZeta, targetDamping, false, releases);
        bool passed = result.Trials > 0
            && episodes.All(x => x.DampingRatio >= targetDamping)
            && releases.All(r => !r.Oscillating || r.Episode?.DampingRatio >= targetDamping);
        return result with { Passed = passed };
    }

    /// <summary>Clutch marker thresholds: pressed above <see cref="ClutchDown"/>, back below <see cref="ClutchUp"/> within <see cref="MaxTap"/> s.</summary>
    public const double ClutchDown = 0.6;
    public const double ClutchUp = 0.2;
    public const double MaxTap = 1.5;

    /// <summary>Times (s) of clutch taps at speed: the driver's "I am letting go now" marker.</summary>
    public static IReadOnlyList<double> FindMarkers(IReadOnlyList<TelemetryFrame> frames, double minSpeedKmh = 100)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var markers = new List<double>();
        for (int i = 1; i < frames.Count; i++)
        {
            if (frames[i].Clutch <= ClutchDown || frames[i - 1].Clutch > ClutchDown)
            {
                continue;
            }

            int j = i;
            while (j < frames.Count && frames[j].Clutch >= ClutchUp && frames[j].Time - frames[i].Time <= MaxTap)
            {
                j++;
            }

            if (j < frames.Count && frames[j].Clutch < ClutchUp && frames[j].SpeedKmh >= minSpeedKmh
                && (markers.Count == 0 || frames[j].Time - markers[^1] >= 3))
            {
                markers.Add(frames[j].Time);
            }

            i = j;
        }

        return markers;
    }

    private static List<HandsOffRelease> MarkedReleases(List<TelemetryFrame> rs, double baseline, double minSpeedKmh, double minAmplitude)
    {
        var releases = new List<HandsOffRelease>();
        int k = 0;
        foreach (double t in FindMarkers(rs, minSpeedKmh))
        {
            // The hands leave the wheel just after the clutch comes back up.
            while (k < rs.Count && rs[k].Time < t + 0.3)
            {
                k++;
            }

            int start = k, end = k;
            while (end < rs.Count && end - start < 4 * Rate)
            {
                var f = rs[end];
                if (f.SpeedKmh < minSpeedKmh || Math.Abs(f.LatAccelG) >= 0.5 || f.Brake >= 0.05 || f.Clutch > ClutchDown)
                {
                    break;
                }

                end++;
            }

            int len = end - start;
            if (len < 1.5 * Rate)
            {
                continue;
            }

            // A well-damped response is over in a fraction of a second: take the strongest 1.5 s sub-window
            // so it is not diluted by the calm rest of the window.
            int sub = (int)(1.5 * Rate);
            double amp = 0, freq = 0;
            for (int a = start; a + sub <= end; a += (int)(0.25 * Rate))
            {
                var (am, fr) = BandAmplitude(rs, a, sub);
                if (am > amp)
                {
                    (amp, freq) = (am, fr);
                }
            }

            double ratio = amp / baseline;
            // The band amplitude says whether there is more 3–9 Hz motion than with hands on; the peak deviation
            // (in fractions of full lock, like minAmplitude) says whether it is large enough to matter.
            var ep = Episode(rs, start, end, freq, ratio);
            double peak = ep?.Amplitude ?? 0;
            bool oscillating = ratio > 3 && peak >= minAmplitude / 2;
            double speed = 0;
            for (int i = start; i < end; i++)
            {
                speed += rs[i].SpeedKmh;
            }

            releases.Add(new HandsOffRelease(t, len / Rate, speed / len, peak, ratio, oscillating, oscillating ? ep : null));
        }

        return releases;
    }

    private static HandsOffEpisode? Episode(List<TelemetryFrame> rs, int start, int end, double freq, double ratio)
    {
        int len = end - start;
        if (len < Rate)
        {
            return null;
        }

        // Remove slow steering with a moving average of one period.
        int half = Math.Max(1, (int)(Rate / freq / 2));
        var x = new double[len];
        for (int i = 0; i < len; i++)
        {
            int a = Math.Max(start, start + i - half), b = Math.Min(end - 1, start + i + half);
            double m = 0;
            for (int k = a; k <= b; k++)
            {
                m += rs[k].Steering;
            }

            x[i] = rs[start + i].Steering - m / (b - a + 1);
        }

        var peaks = new List<(double T, double A)>();
        double maxAbs = x.Max(Math.Abs);
        for (int i = 1; i < len - 1; i++)
        {
            if (x[i] > 0 && x[i] >= x[i - 1] && x[i] > x[i + 1] && x[i] > 0.1 * maxAbs)
            {
                peaks.Add((i / Rate, x[i]));
            }
        }

        // The free response starts at the first significant peak (the release), not at the window start.
        double firstPeak = peaks.Count > 0 ? peaks[0].T : 0;
        var fit = peaks.Where(p => p.T <= firstPeak + 1.5).ToList();
        double rate = double.NaN;
        // Two peaks are enough for a logarithmic decrement; a strongly damped release rarely shows more above 10%.
        if (fit.Count >= 2)
        {
            double mt = fit.Average(p => p.T), ml = fit.Average(p => Math.Log(p.A));
            double num = fit.Sum(p => (p.T - mt) * (Math.Log(p.A) - ml));
            double den = fit.Sum(p => (p.T - mt) * (p.T - mt));
            rate = num / den;
        }

        double zeta = double.IsNaN(rate) ? double.NaN : -rate / (2 * Math.PI * freq);
        double speed = 0, sat = 0;
        for (int i = start; i < end; i++)
        {
            speed += rs[i].SpeedKmh;
            sat += Math.Abs(rs[i].FfbOutput) >= FfbGainAnalysis.SaturationThreshold ? 1 : 0;
        }

        return new HandsOffEpisode(rs[start].Time, rs[end - 1].Time, speed / len, freq, maxAbs, ratio, rate, zeta, sat / len, fit.Count);
    }

    private static (double Amp, double Freq) BandAmplitude(List<TelemetryFrame> rs, int start, int n)
    {
        double mean = 0;
        for (int i = 0; i < n; i++)
        {
            mean += rs[start + i].Steering;
        }

        mean /= n;
        double best = 0, bestF = 0;
        for (double f = 3; f <= 9.0001; f += 0.25)
        {
            double re = 0, im = 0, w = 2 * Math.PI * f / Rate;
            for (int i = 0; i < n; i++)
            {
                double v = rs[start + i].Steering - mean;
                re += v * Math.Cos(w * i);
                im += v * Math.Sin(w * i);
            }

            double amp = 2 * Math.Sqrt(re * re + im * im) / n;
            if (amp > best)
            {
                best = amp;
                bestF = f;
            }
        }

        return (best, bestF);
    }

    /// <summary>Resamples to a uniform 100 Hz grid on game time (linear for steering, hold for the rest).</summary>
    public static List<TelemetryFrame> Resample(IReadOnlyList<TelemetryFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var outp = new List<TelemetryFrame>();
        if (frames.Count < 2)
        {
            return outp;
        }

        double t0 = frames[0].Time, t1 = frames[^1].Time;
        int j = 0;
        for (double t = t0; t <= t1; t += 1 / Rate)
        {
            while (j < frames.Count - 2 && frames[j + 1].Time < t)
            {
                j++;
            }

            var a = frames[j];
            var b = frames[j + 1];
            double u = b.Time > a.Time ? Math.Clamp((t - a.Time) / (b.Time - a.Time), 0, 1) : 0;
            outp.Add(a with { Time = t, Steering = a.Steering + (b.Steering - a.Steering) * u });
        }

        return outp;
    }
}
