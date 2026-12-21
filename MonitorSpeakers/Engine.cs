using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MonitorSpeakers;

/// <summary>스테레오 float 프레임을 내보내는 소리 출처.</summary>
public interface ISource : IDisposable
{
    int Rate { get; }
    /// <summary>(interleaved L/R float, frame count). 같은 배열이 재사용된다.</summary>
    event Action<float[], int>? Frames;
    event Action<Exception?>? Stopped;
    void Start();
}

/// <summary>가상 장치의 녹음 쪽(예: CABLE Output)에서 받는다.</summary>
public sealed class CaptureSource : ISource
{
    readonly WasapiCapture cap;
    readonly WaveFormat fmt;
    readonly bool isFloat;
    float[] buf = new float[4096];
    public int Rate => fmt.SampleRate;
    public event Action<float[], int>? Frames;
    public event Action<Exception?>? Stopped;

    public CaptureSource(MMDevice dev, int ms = 10)
    {
        cap = new WasapiCapture(dev, true, ms);
        fmt = cap.WaveFormat;
        isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                  (fmt is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));
        cap.DataAvailable += OnData;
        cap.RecordingStopped += (_, e) => Stopped?.Invoke(e.Exception);
        Log.Write($"capture '{dev.FriendlyName}' {fmt.SampleRate}Hz {fmt.Channels}ch {fmt.BitsPerSample}bit float={isFloat}");
    }

    void OnData(object? s, WaveInEventArgs e)
    {
        int ch = fmt.Channels, bps = fmt.BitsPerSample / 8;
        int frames = e.BytesRecorded / (ch * bps);
        if (frames == 0) return;
        if (buf.Length < frames * 2) buf = new float[frames * 2];
        ReadOnlySpan<byte> src = e.Buffer.AsSpan(0, e.BytesRecorded);
        for (int i = 0; i < frames; i++)
        {
            int b = i * ch * bps;
            float l = Sample(src, b), r = ch > 1 ? Sample(src, b + bps) : l;
            buf[2 * i] = l; buf[2 * i + 1] = r;
        }
        Frames?.Invoke(buf, frames);
    }

    float Sample(ReadOnlySpan<byte> s, int o)
    {
        if (isFloat) return BitConverter.ToSingle(s.Slice(o, 4));
        return fmt.BitsPerSample switch
        {
            16 => BitConverter.ToInt16(s.Slice(o, 2)) / 32768f,
            24 => ((s[o] << 8 | s[o + 1] << 16 | s[o + 2] << 24) >> 8) / 8388608f,
            32 => BitConverter.ToInt32(s.Slice(o, 4)) / 2147483648f,
            _ => 0f,
        };
    }

    public void Start() => cap.StartRecording();
    public void Dispose()
    {
        try { cap.StopRecording(); } catch { }
        cap.Dispose();
    }
}

/// <summary>시험용 소리 발생기(왼쪽 440Hz, 오른쪽 660Hz, 작은 음량).</summary>
public sealed class GeneratorSource : ISource
{
    public int Rate => 48000;
    public event Action<float[], int>? Frames;
    public event Action<Exception?>? Stopped;
    Thread? th; volatile bool run;
    public float Level = 0.05f;

    public void Start()
    {
        run = true;
        th = new Thread(() =>
        {
            timeBeginPeriod(1);
            var sw = Stopwatch.StartNew(); long made = 0; double ph1 = 0, ph2 = 0;
            var b = new float[48000];
            while (run)
            {
                long want = (long)(sw.Elapsed.TotalSeconds * Rate) - made;
                if (want > 0)
                {
                    int n = (int)Math.Min(want, b.Length / 2);
                    for (int i = 0; i < n; i++)
                    {
                        b[2 * i] = Level * (float)Math.Sin(ph1); b[2 * i + 1] = Level * (float)Math.Sin(ph2);
                        ph1 += 2 * Math.PI * 440 / Rate; ph2 += 2 * Math.PI * 660 / Rate;
                    }
                    made += n; Frames?.Invoke(b, n);
                }
                Thread.Sleep(5);
            }
            timeEndPeriod(1);
            Stopped?.Invoke(null);
        }) { IsBackground = true, Priority = ThreadPriority.Highest };
        th.Start();
    }

    public void Dispose() { run = false; th?.Join(500); }
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern int timeBeginPeriod(int ms);
    [System.Runtime.InteropServices.DllImport("winmm.dll")] static extern int timeEndPeriod(int ms);
}

/// <summary>
/// 출력 장치 하나. 입력 프레임을 링 버퍼에 쌓고, 장치 시계에 맞춰 아주 조금씩 빠르게/느리게 다시 샘플링해
/// 버퍼 양을 목표값(기본 버퍼 + 싱크 지연)으로 유지한다. 두 장치 시계가 미세하게 달라도 시간이 벌어지지 않는다.
/// </summary>
public sealed class OutputChannel : IWaveProvider
{
    public WaveFormat WaveFormat { get; }
    public string Name { get; }
    readonly int srcRate, outCh;
    readonly float[] ring; readonly int cap; // frames
    int w, r; long avail; // frames (guarded by gate)
    double frac;
    readonly object gate = new();

    /// <summary>(L, R) → 이 장치의 왼쪽/오른쪽 스피커 값.</summary>
    public Func<float, float, (float, float)> Map = (l, r) => (l, r);
    public volatile float Gain = 1f;
    float curGain = 1f;
    double targetFrames, fillEma, pendingShift; bool primed;
    public double TargetMs { set { lock (gate) { double t = value / 1000.0 * srcRate; if (primed) pendingShift += t - targetFrames; targetFrames = t; } } get => targetFrames * 1000.0 / srcRate; }
    public double FillMs { get { lock (gate) return avail * 1000.0 / srcRate; } }
    /// <summary>평균 버퍼 양이 목표에서 벗어난 정도(ms). 두 출력의 이 값 차이가 그대로 싱크 오차가 된다.</summary>
    public double ErrMs { get { lock (gate) return primed ? (fillEma - targetFrames) * 1000.0 / srcRate : 0; } }
    /// <summary>속도 보정의 세기(초당 비율). 시험용으로 바꿀 수 있다.</summary>
    public static double Kp = 0.2;
    public double Adjust { get; private set; }
    public int Underruns { get; private set; }
    public int HardCorrections { get; private set; }
    /// <summary>Windows 출력 버퍼에 쌓여 아직 재생되지 않은 양(ms). 시작할 때마다 달라져 싱크를 흔들므로 재서 보정한다.</summary>
    public Func<long>? PositionBytes;
    long bytesOut; double qEma; int qN;
    public double QueuedMs => qEma;
    public bool QueuedReady => qN > 150;

    public OutputChannel(string name, int srcRate, int outRate, int outChannels)
    {
        Name = name; this.srcRate = srcRate; outCh = outChannels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(outRate, outChannels);
        cap = srcRate * 2; ring = new float[cap * 2];
    }

    long lastWriteTicks;
    public void Write(float[] src, int frames)
    {
        lock (gate)
        {
            lastWriteTicks = Stopwatch.GetTimestamp();
            for (int i = 0; i < frames; i++)
            {
                ring[2 * w] = src[2 * i]; ring[2 * w + 1] = src[2 * i + 1];
                w = (w + 1) % cap;
            }
            avail += frames;
            if (avail > cap - 16) { long drop = avail - (long)targetFrames; r = (int)((r + drop) % cap); avail -= drop; HardCorrections++; }
        }
    }

    public int Read(Span<byte> buffer)
    {
        if (PositionBytes != null)
        {
            try
            {
                long pos = PositionBytes();
                if (pos >= 0 && bytesOut > 0)
                {
                    double q = (bytesOut - pos) / (double)WaveFormat.BlockAlign / WaveFormat.SampleRate * 1000;
                    qEma = qN == 0 ? q : qEma + (q - qEma) * 0.02; qN++;
                }
            }
            catch { }
        }
        bytesOut += buffer.Length;
        var outF = MemoryMarshal.Cast<byte, float>(buffer);
        int frames = outF.Length / outCh;
        double nominal = (double)srcRate / WaveFormat.SampleRate;
        float g0 = curGain, g1 = Gain; curGain = g1;
        lock (gate)
        {
            // 처음이거나 바닥났으면 목표치만큼 모일 때까지 무음
            if (!primed)
            {
                if (avail >= targetFrames) { primed = true; fillEma = avail - frac + srcRate * 0.005; }
                else { outF.Clear(); return buffer.Length; }
            }
            // 실제 지연 = 쌓인 양 + 마지막 입력 이후 흐른 시간. 입력·출력 박자가 엇갈려도 값이 흔들리지 않는다.
            double since = (Stopwatch.GetTimestamp() - lastWriteTicks) / (double)Stopwatch.Frequency * srcRate;
            fillEma += ((avail - frac + Math.Min(since, srcRate * 0.05)) - fillEma) * 0.05; // 약 0.2초 평균 (입력 묶음 단위의 톱니 모양을 걸러 냄)
            double err = fillEma - targetFrames;
            // 싱크 값을 바꾼 직후나 크게 어긋났을 때: 읽는 위치를 옮겨 한 번에 맞춘다.
            // 늦춰야 하면 이미 지나간 소리를 조금 되돌려 읽으므로 무음 구간이 생기지 않는다.
            // 싱크 값을 바꾸면 바뀐 양만큼 정확히(소수 샘플까지) 읽는 위치를 옮긴다.
            // 크게 어긋났을 때(40ms 이상)는 평균 버퍼 양 기준으로 다시 맞춘다.
            // 늦춰야 하면 이미 지나간 소리를 조금 되돌려 읽으므로 무음 구간이 생기지 않는다.
            double want = 0;
            if (pendingShift != 0) { want = -pendingShift; pendingShift = 0; }
            else if (Math.Abs(err) > srcRate * 0.040) want = err;
            if (want != 0)
            {
                long maxBack = cap - avail - srcRate / 10;
                if (want < -maxBack) want = -maxBack;
                if (want > avail - 3) want = avail - 3;
                double total = frac + want;
                long shift = (long)Math.Floor(total);
                frac = total - shift;
                r = (int)(((r + shift) % cap + cap) % cap);
                avail -= shift; fillEma -= want;
                HardCorrections++; err = fillEma - targetFrames;
            }
            // 오차 5ms → 0.1% 속도 보정(귀로 구별되지 않는 수준). 최대 ±0.5%
            double adj = Math.Clamp(err / srcRate * Kp, -0.005, 0.005);
            Adjust = adj;
            double step = nominal * (1 + adj);
            for (int i = 0; i < frames; i++)
            {
                if (avail < 2) { Underruns++; primed = false; for (int k = i * outCh; k < outF.Length; k++) outF[k] = 0; break; }
                int r1 = (r + 1) % cap;
                float t = (float)frac;
                float l = ring[2 * r] + (ring[2 * r1] - ring[2 * r]) * t;
                float rr = ring[2 * r + 1] + (ring[2 * r1 + 1] - ring[2 * r + 1]) * t;
                float g = g0 + (g1 - g0) * i / frames;
                var (a, b) = Map(l, rr);
                int o = i * outCh;
                outF[o] = a * g;
                if (outCh > 1) outF[o + 1] = b * g;
                for (int k = 2; k < outCh; k++) outF[o + k] = 0;
                frac += step;
                while (frac >= 1) { frac -= 1; r = r1; r1 = (r + 1) % cap; avail--; }
            }
        }
        return buffer.Length;
    }
}

/// <summary>입력 하나를 출력 두 개로 보내는 엔진.</summary>
public sealed class Engine : IDisposable
{
    public ISource Source { get; }
    public OutputChannel Left { get; }
    public OutputChannel Right { get; }
    readonly WasapiOut outL, outR;
    public volatile bool Failed;
    public string? FailReason;
    public volatile bool TestClick;
    long clickCounter;
    readonly object injGate = new();
    readonly List<(long at, bool left, float[] wave)> sched = new();
    float[] bl = [], br = [];
    /// <summary>지금까지 입력에서 받은 프레임 수(소리 시간축).</summary>
    public long SourcePos => Interlocked.Read(ref clickCounter);
    /// <summary>소리 시간축의 at 위치에 한쪽 모니터에서만 나갈 소리를 끼워 넣는다(자동 싱크용).</summary>
    public void Schedule(long at, bool left, float[] wave) { lock (injGate) sched.Add((at, left, wave)); }
    /// <summary>스피커 확인용 '띵-동' 소리(약 0.7초). 볼륨과 상관없이 잘 들리는 크기로 만든다.</summary>
    public static float[] Chime(int rate, float amp)
    {
        var notes = new[] { (f: 880.0, t0: 0.0, len: 0.35), (f: 660.0, t0: 0.3, len: 0.45) };
        var w = new float[(int)(rate * 0.8)];
        foreach (var (f, t0, len) in notes)
        {
            int s0 = (int)(t0 * rate), n = (int)(len * rate);
            for (int i = 0; i < n && s0 + i < w.Length; i++)
            {
                double t = (double)i / rate;
                double env = Math.Min(1, t / 0.005) * Math.Exp(-t * 6);
                w[s0 + i] += (float)(amp * env * (Math.Sin(2 * Math.PI * f * t) + 0.3 * Math.Sin(2 * Math.PI * 2 * f * t)) / 1.3);
            }
        }
        return w;
    }
    /// <summary>한쪽 스피커에서만 확인음을 낸다.</summary>
    public void TestSide(bool left)
    {
        float g = Math.Max(0.02f, left ? Left.Gain : Right.Gain);
        Schedule(SourcePos + Source.Rate / 20, left, Chime(Source.Rate, Math.Min(0.5f, 0.15f / g)));
    }
    /// <summary>아직 나가지 않은 시험음을 모두 지운다(자동 맞추기 멈춤).</summary>
    public void ClearSchedule() { lock (injGate) sched.Clear(); }

    public Engine(ISource source, MMDevice left, MMDevice right, Settings s)
    {
        Source = source;
        Left = Make(left, source.Rate, s.OutputLatencyMs, out outL);
        Right = Make(right, source.Rate, s.OutputLatencyMs, out outR);
        Apply(s);
        source.Frames += OnFrames;
        source.Stopped += ex => { if (ex != null) Fail("입력 장치 멈춤: " + ex.Message); };
        outL.PlaybackStopped += (_, e) => { if (e.Exception != null) Fail("왼쪽 출력 멈춤: " + e.Exception.Message); };
        outR.PlaybackStopped += (_, e) => { if (e.Exception != null) Fail("오른쪽 출력 멈춤: " + e.Exception.Message); };
    }

    static OutputChannel Make(MMDevice dev, int srcRate, int latMs, out WasapiOut w)
    {
        var mix = dev.AudioClient.MixFormat;
        var ch = new OutputChannel(dev.FriendlyName, srcRate, mix.SampleRate, mix.Channels);
        w = new WasapiOut(dev, AudioClientShareMode.Shared, true, latMs);
        w.Init(ch);
        var wo = w; ch.PositionBytes = () => wo.GetPosition();
        Log.Write($"output '{dev.FriendlyName}' {mix.SampleRate}Hz {mix.Channels}ch");
        return ch;
    }

    void Fail(string why) { FailReason = why; Failed = true; Log.Write(why); }

    public void Apply(Settings s)
    {
        if (s.Mode == RouteMode.WideStereo)
        {
            Left.Map = (l, r) => (l, l);
            Right.Map = (l, r) => (r, r);
        }
        else
        {
            Left.Map = (l, r) => (l, r);
            Right.Map = (l, r) => (l, r);
        }
        last = s;
        Left.TargetMs = s.BufferMs + Math.Max(0, s.SyncMs) + CompL;
        Right.TargetMs = s.BufferMs + Math.Max(0, -s.SyncMs) + CompR;
    }

    Settings? last;
    public bool CompensationEnabled = false; // 시험 결과(재시작 5회) 보정 없이도 ±0.1ms로 안정, 보정은 오히려 흔들림을 키워 꺼 둠
    /// <summary>두 출력의 Windows 버퍼 차이를 메우는 추가 지연(ms).</summary>
    public double CompL { get; private set; }
    public double CompR { get; private set; }
    /// <summary>두 출력의 버퍼 차이를 재서 링 버퍼 목표에 반영한다. 주기적으로 불러도 된다(0.1ms 넘게 바뀔 때만 적용).</summary>
    public void Compensate()
    {
        if (!CompensationEnabled || last == null || !Left.QueuedReady || !Right.QueuedReady) return;
        double ql = Left.QueuedMs, qr = Right.QueuedMs, m = Math.Max(ql, qr);
        double cl = m - ql, cr = m - qr;
        if (Math.Abs(cl - CompL) < 0.1 && Math.Abs(cr - CompR) < 0.1) return;
        CompL = cl; CompR = cr;
        Log.Write($"output buffer compensation: queued L {ql:0.00} R {qr:0.00} ms -> extra L {cl:0.00} R {cr:0.00} ms");
        Apply(last);
    }

    void OnFrames(float[] b, int n)
    {
        if (TestClick)
        {
            int rate = Source.Rate, period = rate / 2, len = rate / 500; // 0.5초마다 2ms
            for (int i = 0; i < n; i++)
            {
                long p = (clickCounter + i) % period;
                if (p < len)
                {
                    float v = 0.3f * (float)Math.Sin(2 * Math.PI * 2000 * p / rate);
                    b[2 * i] += v; b[2 * i + 1] += v;
                }
            }
        }
        long pos = clickCounter;
        lock (injGate)
        {
            if (sched.Count > 0)
            {
                if (bl.Length < n * 2) { bl = new float[n * 2]; br = new float[n * 2]; }
                Array.Copy(b, bl, n * 2); Array.Copy(b, br, n * 2);
                foreach (var (at, left, wave) in sched)
                {
                    var dst = left ? bl : br;
                    for (int i = 0; i < n; i++)
                    {
                        long k = pos + i - at;
                        if (k >= 0 && k < wave.Length) { dst[2 * i] += wave[k]; dst[2 * i + 1] += wave[k]; }
                    }
                }
                sched.RemoveAll(x => x.at + x.wave.Length <= pos + n);
                Interlocked.Add(ref clickCounter, n);
                Left.Write(bl, n);
                Right.Write(br, n);
                return;
            }
        }
        Interlocked.Add(ref clickCounter, n);
        Left.Write(b, n);
        Right.Write(b, n);
    }

    public void Start()
    {
        outL.Play(); outR.Play();
        Source.Start();
    }

    public void Dispose()
    {
        try { Source.Dispose(); } catch { }
        try { outL.Stop(); outL.Dispose(); } catch { }
        try { outR.Stop(); outR.Dispose(); } catch { }
    }
}
