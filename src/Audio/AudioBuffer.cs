namespace OpenTone;

/// <summary>
/// Carries audio from a capture device to a playback device that runs on a different clock.
///
/// Single producer (the capture callback) and single consumer (the playback callback), lock-free. The two
/// devices' clocks drift apart, so a plain FIFO slowly fills up (latency grows, then samples are dropped)
/// or runs dry (gaps). Here the latency is set by <see cref="TargetFrames"/>, not by the capacity:
/// the reader resamples by a tiny ratio (at most ±0.2%, about 3.5 cents) so that the average fill level
/// stays at the target, interpolating with a 4-point cubic Hermite for clean sound.
///
/// If playback still runs dry (a scheduling hiccup), it outputs silence, waits for the target to refill and
/// raises the target a step, so the buffer settles at the smallest latency the system sustains.
/// </summary>
public class AudioBuffer
{
    public const int Channels = 2;

    // Ring size in frames (power of two). Only a ceiling: about 170 ms at 48 kHz.
    private const int CapacityFrames = 8192;
    private const int Mask = CapacityFrames - 1;

    private const int MaxTargetFrames = 4096;

    // Drift control (playback thread). The fill level is low-pass filtered (it jumps by a whole capture
    // period at every capture callback), then a PI controller sets the read ratio.
    private const double FillSmoothingSeconds = 1.0;
    private const double Kp = 5e-6;                 // ratio per frame of error: about a 4 s time constant
    private const double Ki = 3e-7;                 // ratio per frame-second of error: critically damped with Kp
    private const double MaxRatioOffset = 0.002;    // ±2000 ppm; real clock drift is usually < 200 ppm

    // Step handling. Besides slow drift, the capture side can deliver a whole device buffer extra in one go
    // (seen on the LT25: +384 frames, 3 x 128, at random moments). Resampling that away bends the pitch for
    // ~10 s and winds up the integral, so it is detected as a jump in the fill level's floor (its minimum over
    // half a second) and skipped at once with a short equal-power crossfade instead.
    private const int CrossfadeFrames = 128;
    private const double FloorWindowSeconds = 0.5;

    private readonly short[] ring = new short[CapacityFrames * Channels];
    private readonly int sampleRate;

    private long writeFrame;        // owned by the capture thread
    private long readFrame;         // owned by the playback thread: integer part of the read position

    // Playback thread only.
    private double fraction;        // fractional part of the read position, 0..1
    private double smoothedFill;
    private double integral;
    private double ratio = 1.0;
    private bool primed;

    private int targetFrames;
    private int growStep;
    private int stepThreshold;      // a floor rise above this many frames is a step, not drift

    // Step detection and the crossfade that skips a step (playback thread only).
    private double floorMin = double.PositiveInfinity;
    private double lastFloor = double.NaN;
    private double risenFloor = double.NaN;     // floor of a window that rose; a step if the next one agrees
    private double windowSum;       // fill summed over the window (per callback), for its mean
    private int windowCount;
    private int floorElapsed;
    private long fadeSkip;          // frames being skipped
    private int fadeLeft;           // crossfade frames still to produce

    // Statistics (read from any thread).
    private long underruns;
    private long droppedFrames;
    private long skips;
    private long steps;

    public AudioBuffer(int sampleRate = 48000)
    {
        this.sampleRate = sampleRate;
        targetFrames = 512;
        growStep = 64;
        stepThreshold = 128;
    }

    /// <summary>
    /// Sets the starting latency from what the devices really do (known once both are open). The capture
    /// side delivers <paramref name="captureBurstFrames"/> at a time (its whole buffer, period x periods,
    /// since callbacks are not re-chunked), so the fill swings by that much: hold half of it on average,
    /// plus 1.5 playback periods and a margin. 3 x 128 capture and 128 playback gives 448 frames (9.3 ms),
    /// the level the LT25 settled at on hardware. Call before the devices start.
    /// </summary>
    public void Configure(int captureBurstFrames, int playbackPeriodFrames)
    {
        targetFrames = Math.Clamp(captureBurstFrames / 2 + playbackPeriodFrames * 3 / 2 + 64, 64, MaxTargetFrames);
        growStep = Math.Max(16, playbackPeriodFrames / 2);
        // Drift moves the floor by at most MaxRatioOffset * window (48 frames), scheduling jitter by up to
        // about 100 frames in one window; steps seen on hardware are a whole burst (384).
        stepThreshold = Math.Max(192, captureBurstFrames / 2);
    }

    /// <summary>Capture callback: appends interleaved frames. Frames that don't fit are dropped.</summary>
    public unsafe void Write(short* samples, int frameCount)
    {
        long write = writeFrame;
        long read = Volatile.Read(ref readFrame);

        // Keep one frame behind the reader intact: the interpolator reads one frame of history.
        int free = (int)(CapacityFrames - 2 - (write - read));
        int count = Math.Clamp(frameCount, 0, Math.Max(free, 0));

        var source = new ReadOnlySpan<short>(samples, count * Channels);
        int start = (int)(write & Mask);
        int first = Math.Min(count, CapacityFrames - start);
        source[..(first * Channels)].CopyTo(ring.AsSpan(start * Channels));
        source[(first * Channels)..].CopyTo(ring);

        Volatile.Write(ref writeFrame, write + count);

        if (count < frameCount)
            Interlocked.Add(ref droppedFrames, frameCount - count);
    }

    /// <summary>Playback callback: fills <paramref name="frameCount"/> interleaved frames.</summary>
    public unsafe void Read(short* destination, int frameCount)
    {
        long write = Volatile.Read(ref writeFrame);
        long read = readFrame;
        double fill = write - read - fraction;

        if (!primed)
        {
            if (fill < targetFrames)
            {
                new Span<short>(destination, frameCount * Channels).Clear();
                return;
            }
            // Start at the target exactly, so the controller begins with no error.
            read = write - targetFrames;
            fraction = 0;
            fill = targetFrames;
            smoothedFill = fill;
            integral = 0;
            ratio = 1.0;
            primed = true;
            ResetStepDetection();
        }
        else if (fill > targetFrames * 2 + 1024)
        {
            // Far too much buffered (playback stalled, or capture burst): jump back to the target.
            read = write - targetFrames;
            fraction = 0;
            fill = targetFrames;
            smoothedFill = fill;
            integral = 0;
            ResetStepDetection();
            Interlocked.Increment(ref skips);
        }

        DetectStep(fill - fadeSkip, frameCount);
        UpdateRatio(fill - fadeSkip, frameCount);

        short* output = destination;
        int produced = 0;
        for (; produced < frameCount; produced++)
        {
            // The interpolator needs frames read-1 .. read+2 (and the same past the skip while fading).
            if (read + fadeSkip + 2 >= write)
                break;

            float t = (float)fraction;
            if (fadeLeft == 0)
            {
                for (int ch = 0; ch < Channels; ch++)
                    *output++ = ToShort(Interpolate(read, ch, t));
            }
            else
            {
                // Equal-power crossfade from the current position to the one past the skipped frames.
                float x = (CrossfadeFrames - fadeLeft + 0.5f) / CrossfadeFrames * (MathF.PI / 2);
                float gOld = MathF.Cos(x), gNew = MathF.Sin(x);
                for (int ch = 0; ch < Channels; ch++)
                    *output++ = ToShort(gOld * Interpolate(read, ch, t) + gNew * Interpolate(read + fadeSkip, ch, t));
                if (--fadeLeft == 0)
                {
                    read += fadeSkip;
                    fadeSkip = 0;
                }
            }

            fraction += ratio;
            int whole = (int)fraction;
            fraction -= whole;
            read += whole;
        }

        if (produced < frameCount)
        {
            // Ran dry: silence for the rest, refill to a larger target before playing again.
            new Span<short>(output, (frameCount - produced) * Channels).Clear();
            read += fadeSkip;               // abandon any crossfade; repriming restarts cleanly
            fadeSkip = 0;
            fadeLeft = 0;
            primed = false;
            targetFrames = Math.Min(targetFrames + growStep, MaxTargetFrames);
            Interlocked.Increment(ref underruns);
        }

        Volatile.Write(ref readFrame, read);
    }

    private void UpdateRatio(double fill, int frameCount)
    {
        double dt = (double)frameCount / sampleRate;
        double alpha = Math.Min(1.0, dt / FillSmoothingSeconds);
        smoothedFill += (fill - smoothedFill) * alpha;

        double error = smoothedFill - targetFrames;          // > 0: too much buffered, read faster
        // The integral learns the clock drift only. Large errors are transients (a step not yet detected,
        // the fill settling after priming); integrating them would overshoot for tens of seconds.
        if (Math.Abs(error) < stepThreshold)
            integral = Math.Clamp(integral + error * dt, -MaxRatioOffset / Ki, MaxRatioOffset / Ki);
        ratio = 1.0 + Math.Clamp(Kp * error + Ki * integral, -MaxRatioOffset, MaxRatioOffset);
    }

    // Tracks the fill level's floor per window. A rise between windows larger than drift or jitter can
    // explain is extra audio from the capture side: schedule a crossfaded skip of it.
    private void DetectStep(double fill, int frameCount)
    {
        floorMin = Math.Min(floorMin, fill);
        windowSum += fill;
        windowCount++;
        floorElapsed += frameCount;
        if (floorElapsed < sampleRate * FloorWindowSeconds)
            return;

        // A step must raise the floor in two windows running: one window can rise by chance (jitter).
        double floor = floorMin;
        if (!double.IsNaN(lastFloor) && fadeLeft == 0 && floor - lastFloor > stepThreshold)
        {
            if (double.IsNaN(risenFloor))
            {
                risenFloor = floor;         // wait for the next window; keep the old floor as the reference
                floor = lastFloor;
            }
            else
            {
                long excess = (long)(Math.Min(floor, risenFloor) - lastFloor);
                fadeSkip = excess;
                fadeLeft = CrossfadeFrames;
                // Its floor rose, so this whole window came after the step: its mean less the skip is where
                // the fill will sit. The smoothed value had only partly followed the step, so re-seed it.
                smoothedFill = windowSum / windowCount - excess;
                floor -= excess;
                risenFloor = double.NaN;
                Interlocked.Increment(ref steps);
            }
        }
        else
        {
            risenFloor = double.NaN;
        }
        lastFloor = floor;
        floorMin = double.PositiveInfinity;
        windowSum = 0;
        windowCount = 0;
        floorElapsed = 0;
    }

    private void ResetStepDetection()
    {
        floorMin = double.PositiveInfinity;
        lastFloor = double.NaN;
        risenFloor = double.NaN;
        windowSum = 0;
        windowCount = 0;
        floorElapsed = 0;
        fadeSkip = 0;
        fadeLeft = 0;
    }

    // 4-point, 3rd-order Hermite (Catmull-Rom) between frames `read` and `read + 1`.
    private float Interpolate(long read, int ch, float t)
    {
        float xm1 = ring[(int)((read - 1) & Mask) * Channels + ch];
        float x0 = ring[(int)(read & Mask) * Channels + ch];
        float x1 = ring[(int)((read + 1) & Mask) * Channels + ch];
        float x2 = ring[(int)((read + 2) & Mask) * Channels + ch];
        float c1 = 0.5f * (x1 - xm1);
        float c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2;
        float c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
        return ((c3 * t + c2) * t + c1) * t + x0;
    }

    private static short ToShort(float y) => (short)Math.Clamp(MathF.Round(y), short.MinValue, short.MaxValue);

    /// <summary>Frames waiting to be played.</summary>
    public int BufferedFrames => (int)Math.Max(0, Volatile.Read(ref writeFrame) - Volatile.Read(ref readFrame));

    public int AvailableSamples => BufferedFrames * Channels;

    /// <summary>The fill level the reader holds, in frames. Grows a step after each underrun.</summary>
    public int TargetFrames => Volatile.Read(ref targetFrames);

    /// <summary>Times playback ran dry and output silence.</summary>
    public long Underruns => Interlocked.Read(ref underruns);

    /// <summary>Captured frames dropped because the buffer was full.</summary>
    public long DroppedFrames => Interlocked.Read(ref droppedFrames);

    /// <summary>Times the reader jumped forward because far too much was buffered.</summary>
    public long Skips => Interlocked.Read(ref skips);

    /// <summary>Steps of extra captured audio detected and skipped with a crossfade.</summary>
    public long Steps => Interlocked.Read(ref steps);

    /// <summary>Current resampling correction in parts per million (positive: playing faster than capture).</summary>
    public double DriftPpm => (Volatile.Read(ref ratio) - 1.0) * 1e6;

    public short PeakAmplitude()
    {
        long read = Volatile.Read(ref readFrame);
        long write = Volatile.Read(ref writeFrame);

        int peak = 0;
        for (long i = Math.Max(read, write - CapacityFrames + 2) * Channels; i < write * Channels; i++)
            peak = Math.Max(peak, Math.Abs((int)ring[(int)(i & (CapacityFrames * Channels - 1))]));

        return (short)Math.Min(peak, short.MaxValue);
    }
}
