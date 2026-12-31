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

/// <summary>
/// 소리 스레드를 Windows의 '전문 오디오' 등급(MMCSS)으로 올린다. 일반 등급이면 다른 프로그램이 CPU를 많이 쓸 때
/// 스레드가 최대 70ms까지 늦게 깨어나 소리가 끊기고 좌우 시간차가 수십 ms까지 벌어졌다(2026-12-25 측정).
/// </summary>
static class AudioThread
{
    [ThreadStatic] static bool done;
    public static bool Enabled = true; // 시험에서 끄고 비교할 수 있게 함
    public static void Boost()
    {
        if (done) return;
        done = true;
        if (!Enabled) return;
        uint idx = 0;
        if (AvSetMmThreadCharacteristicsW("Pro Audio", ref idx) == IntPtr.Zero)
        {
            Log.Write("audio thread boost failed: " + Marshal.GetLastWin32Error());
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
        }
    }
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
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
        AudioThread.Boost();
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
/// 두 출력이 함께 쓰는 입력 시간표: '어느 시각에 입력이 몇 번째 프레임까지 와 있는가'. 입력 묶음이 조금 늦거나 빨리 와도
/// 천천히 평균 내어 흔들리지 않게 한다. 두 출력이 같은 시간표를 기준으로 삼으므로 여기의 오차는 좌우 시간차가 되지 않는다.
/// </summary>
public sealed class SourceClock(int rate)
{
    double refEma = double.NaN; int n; int off;
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    /// <summary>프레임 번호 - 시각*속도. 아직 모르면 NaN.</summary>
    public double Ref => Volatile.Read(ref n) < 20 ? double.NaN : Volatile.Read(ref refEma);
    public void Update(long framesWritten)
    {
        double raw = framesWritten - Now * rate;
        // 입력이 끊겼다 이어진 경우(20ms 넘게 계속 어긋남): 새 시간표로 갈아탄다
        if (n > 0 && Math.Abs(raw - refEma) > rate * 0.020) { if (++off >= 20) { Volatile.Write(ref refEma, raw); n = 1; off = 0; } return; }
        off = 0;
        double k = n == 0 ? 1 : Math.Max(0.005, 1.0 / (n + 1)); // 처음엔 빨리, 나중엔 약 2초 평균
        Volatile.Write(ref refEma, n == 0 ? raw : refEma + (raw - refEma) * k);
        Volatile.Write(ref n, Math.Min(n + 1, 1_000_000));
    }
}

/// <summary>
/// 출력 장치 하나. 입력 프레임을 링 버퍼에 쌓고, '지금 스피커로 나가는 소리가 입력보다 얼마나 늦는가'(링 버퍼 + Windows 출력 대기열)를
/// 장치 시계로 재서 목표 지연에 맞춘다. 평소에는 아주 조금 빠르게/느리게 재생해 맞추고, 켤 때나 끊긴 뒤에는 정확한 위치로 바로 옮긴다.
/// 두 출력이 같은 입력 시간표에 맞추므로 대기열 크기가 달라져도 좌우 시간차는 설정한 싱크 값으로 유지된다.
/// </summary>
public sealed class OutputChannel : IWaveProvider
{
    public WaveFormat WaveFormat { get; }
    public string Name { get; }
    readonly int srcRate, outCh;
    readonly float[] ring; readonly int cap; // frames
    long wAbs, rAbs; double frac; // 지금까지 쓴/읽은 입력 프레임 번호 (guarded by gate)
    readonly object gate = new();
    readonly SourceClock clock;

    /// <summary>(L, R) → 이 장치의 왼쪽/오른쪽 스피커 값.</summary>
    public Func<float, float, (float, float)> Map = (l, r) => (l, r);
    public volatile float Gain = 1f;
    float curGain = 1f;

    double extraMs, baseMs = double.NaN;
    /// <summary>이 출력만 더 늦추는 양(ms). 좌우 싱크.</summary>
    public double ExtraMs { get => Volatile.Read(ref extraMs); set => Volatile.Write(ref extraMs, value); }
    /// <summary>두 출력에 똑같이 주는 전체 지연(ms). 엔진이 정한다. NaN이면 아직 소리를 내지 않는다.</summary>
    public double BaseMs { get => Volatile.Read(ref baseMs); set => Volatile.Write(ref baseMs, value); }
    /// <summary>입력에서 스피커까지 목표 지연(ms).</summary>
    public double TargetMs => double.IsNaN(BaseMs) ? 0 : BaseMs + ExtraMs;
    double appliedTarget = double.NaN; // 마지막 Read에서 쓴 목표(프레임)

    public double FillMs { get { lock (gate) return (wAbs - rAbs) * 1000.0 / srcRate; } }
    double errEma, errMs;
    /// <summary>실제 지연이 목표에서 벗어난 정도(ms). 두 출력의 이 값 차이가 그대로 싱크 오차가 된다.</summary>
    public double ErrMs => Volatile.Read(ref errMs);
    /// <summary>속도 보정의 세기(초당 비율). 시험용으로 바꿀 수 있다.</summary>
    public static double Kp = 0.5;
    public double Adjust { get; private set; }
    public int Underruns { get; private set; }
    /// <summary>1ms 넘게 어긋나 읽는 위치를 바로 옮긴 횟수(싱크 값을 바꾼 것은 세지 않음).</summary>
    public int HardCorrections { get; private set; }

    /// <summary>장치가 지금까지 재생한 양(바이트).</summary>
    public Func<long>? PositionBytes;
    long bytesOut; double qEma; int qN;
    /// <summary>Windows 출력 대기열에 있어 아직 재생되지 않은 양(ms).</summary>
    public double QueuedMs => Volatile.Read(ref qEma);
    public bool QueuedReady => Volatile.Read(ref qN) >= 15;

    /// <summary>지금 스피커로 나가는 소리의 입력 프레임 번호 - 시각*속도(프레임). 두 출력의 차이 = 실제로 나가는 소리의 시간차.</summary>
    public double PlayRef { get; private set; } = double.NaN;
    /// <summary>출력 스레드가 불린 간격 중 가장 긴 것(ms). 읽으면 0으로 돌아간다.</summary>
    public double MaxReadGapMs { get { var v = maxGap; maxGap = 0; return v; } }
    double maxGap, lastRead;

    /// <summary>처음 몇 번 끊긴 순간의 상태(진단용).</summary>
    public string UnderrunInfo = "";
    /// <summary>시험용: 다음 Read를 이만큼(ms) 늦춰 출력 끊김을 흉내 낸다.</summary>
    public int StallMs;
    bool primed; int settle, bad;
    // 읽는 위치를 옮길 때 '틱' 소리가 나지 않게 옛 위치와 새 위치의 소리를 짧게 겹친다
    long oldAbs; double oldFrac; int fade; readonly int fadeLen;

    public OutputChannel(string name, int srcRate, int outRate, int outChannels, SourceClock clock, double periodMs = 10)
    {
        Name = name; this.srcRate = srcRate; outCh = outChannels; this.clock = clock; this.periodMs = periodMs;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(outRate, outChannels);
        cap = srcRate * 2; ring = new float[cap * 2];
        fadeLen = outRate / 200; // 5ms
    }

    public void Write(float[] src, int frames)
    {
        lock (gate)
        {
            for (int i = 0; i < frames; i++)
            {
                int w = (int)((wAbs + i) % cap);
                ring[2 * w] = src[2 * i]; ring[2 * w + 1] = src[2 * i + 1];
            }
            wAbs += frames;
        }
    }

    (float, float) Sample(long abs, float t)
    {
        int r = (int)(abs % cap), r1 = (r + 1) % cap;
        float l = ring[2 * r] + (ring[2 * r1] - ring[2 * r]) * t;
        float rr = ring[2 * r + 1] + (ring[2 * r1 + 1] - ring[2 * r + 1]) * t;
        return Map(l, rr);
    }

    /// <summary>
    /// 버퍼를 채우라는 신호가 온 때부터 그 소리가 나가기까지의 시간(ms). 장치마다 한 번 정해 두고 계속 쓴다. 0이면 아직 소리를 내지 않는다.
    /// Windows가 알려 주는 재생 위치로 계속 재면 안 된다. 켤 때마다 ±0.35ms 어긋나고(2026-12-25), 컴퓨터가 잠깐 밀리면
    /// 실제 소리는 그대로인데 잰 값만 한쪽에서 10~20ms 달라져, 그대로 믿으면 좌우가 그만큼 벌어진다(2026-12-31 마이크로 확인, --glitch).
    /// </summary>
    public double QueueRefMs { get => Volatile.Read(ref queueRef); set => Volatile.Write(ref queueRef, value); }
    double queueRef; readonly double periodMs;

    /// <summary>
    /// 지금 채우는 첫 샘플이 나가기까지의 시간(ms). 늘 버퍼를 가득 채우므로 한 주기치를 채울 때는 기준값과 같고,
    /// 신호를 놓쳐 더 많이 채울 때는 그만큼 짧다.
    /// </summary>
    double QueueFor(int frames) => queueRef - (frames * 1000.0 / WaveFormat.SampleRate - periodMs);

    /// <summary>대기열을 재서 QueuedMs를 새로 고친다(기준값을 처음 정할 때와 기록에만 쓴다). 기준값이 정해졌으면 true.</summary>
    bool UpdateQueue()
    {
        if (PositionBytes != null && bytesOut > 0)
        {
            try
            {
                double t0 = SourceClock.Now; long pos = PositionBytes(); double t1 = SourceClock.Now;
                if (pos > 0 && t1 - t0 <= 0.0005) // 더 걸렸으면 재는 도중 방해받은 것
                {
                    double q = Math.Max(0, bytesOut - pos) * 1000.0 / WaveFormat.BlockAlign / WaveFormat.SampleRate;
                    qEma = qN == 0 ? q : qEma + (q - qEma) * 0.05; if (qN < 1000) Volatile.Write(ref qN, qN + 1);
                }
            }
            catch { }
        }
        return queueRef > 0;
    }

    public int Read(Span<byte> buffer)
    {
        AudioThread.Boost();
        int stall = Interlocked.Exchange(ref StallMs, 0); if (stall > 0) Thread.Sleep(stall);
        double now = SourceClock.Now;
        if (lastRead != 0) maxGap = Math.Max(maxGap, (now - lastRead) * 1000);
        lastRead = now;
        bool ready = UpdateQueue();
        bytesOut += buffer.Length;
        var outF = MemoryMarshal.Cast<byte, float>(buffer);
        int frames = outF.Length / outCh;
        double play = (now + QueueFor(frames) / 1000) * srcRate; // 지금 채우는 첫 샘플이 나갈 시각(프레임)
        double nominal = (double)srcRate / WaveFormat.SampleRate;
        float g0 = curGain, g1 = Gain; curGain = g1;
        double target = TargetMs / 1000 * srcRate, src = clock.Ref;
        lock (gate)
        {
            bool known = ready && !double.IsNaN(src) && target > 0;
            // 지금 채우는 첫 샘플이 스피커로 나갈 시각에 맞는, 읽어야 할 입력 위치
            double ideal = known ? src + play - target : 0;
            if (!primed)
            {
                // 켤 때·끊긴 뒤: 제자리에서 바로 시작한다. 아직 입력이 모자라면 무음으로 기다린다.
                if (!known || ideal < 1 || ideal < wAbs - cap + srcRate / 10 || ideal + frames * nominal + 2 > wAbs) { outF.Clear(); return buffer.Length; }
                rAbs = (long)ideal; frac = ideal - rAbs;
                primed = true; errEma = 0; settle = 0; bad = 0; fade = 0; appliedTarget = target; PlayRef = double.NaN;
            }
            double shift = 0;
            // 싱크 값을 바꿨으면 바뀐 양만큼 정확히 옮긴다
            if (target > 0 && target != appliedTarget) { shift = appliedTarget - target; appliedTarget = target; }
            if (known)
            {
                double pos = rAbs + frac;
                double err = ideal - (pos + shift); // +: 늦음(앞으로 가야 함)
                settle++;
                errEma += (err - errEma) * Math.Max(0.03, 1.0 / settle); // 약 0.3초 평균
                bad = Math.Abs(errEma) > srcRate * 0.001 ? bad + 1 : 0;
                if (bad >= 10) { shift += errEma; errEma = 0; settle = 0; bad = 0; HardCorrections++; }
                double pr = pos + shift - play;
                PlayRef = double.IsNaN(PlayRef) || Math.Abs(pr - PlayRef) > srcRate * 0.001 ? pr : PlayRef + (pr - PlayRef) * 0.1;
                Volatile.Write(ref errMs, errEma * 1000 / srcRate);
            }
            if (shift != 0)
            {
                double p = Math.Clamp(rAbs + frac + shift, Math.Max(0, wAbs - cap + srcRate / 10), Math.Max(0, wAbs - 3));
                oldAbs = rAbs; oldFrac = frac; fade = fadeLen;
                rAbs = (long)p; frac = p - rAbs;
            }
            // 오차 1ms → 0.05% 속도 보정(귀로 구별되지 않는 수준). 최대 ±0.2%
            double adj = Math.Clamp(errEma / srcRate * Kp, -0.002, 0.002);
            Adjust = adj;
            double step = nominal * (1 + adj);
            for (int i = 0; i < frames; i++)
            {
                if (wAbs - rAbs < 2) { if (Underruns < 3) UnderrunInfo += $"[입력 {(src + now * srcRate - wAbs) * 1000 / srcRate:0.0}ms 늦음, 목표 {TargetMs:0.0}, 대기열 {qEma:0.0}] "; Underruns++; primed = false; outF[(i * outCh)..].Clear(); break; }
                var (a, b) = Sample(rAbs, (float)frac);
                if (fade > 0)
                {
                    if (wAbs - oldAbs >= 2)
                    {
                        var (oa, ob) = Sample(oldAbs, (float)oldFrac);
                        float k = (float)fade / fadeLen; a += (oa - a) * k; b += (ob - b) * k;
                    }
                    fade--; oldFrac += step; while (oldFrac >= 1) { oldFrac -= 1; oldAbs++; }
                }
                float g = g0 + (g1 - g0) * i / frames;
                int o = i * outCh;
                outF[o] = a * g;
                if (outCh > 1) outF[o + 1] = b * g;
                for (int k = 2; k < outCh; k++) outF[o + k] = 0;
                frac += step;
                while (frac >= 1) { frac -= 1; rAbs++; }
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
    readonly SourceClock clock;
    double bufferMs;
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
        clock = new SourceClock(source.Rate);
        try
        {
            Left = Make(left, source.Rate, s.OutputLatencyMs, clock, out outL);
            try { Right = Make(right, source.Rate, s.OutputLatencyMs, clock, out outR); }
            catch { outL.Dispose(); throw; }
        }
        catch { source.Dispose(); throw; } // 정리하지 않으면 3초마다 다시 시도할 때 장치 연결이 쌓인다
        settings = s; leftId = left.ID; rightId = right.ID;
        Apply(s);
        source.Frames += OnFrames;
        source.Stopped += ex => { if (ex != null) Fail("입력 장치 멈춤: " + ex.Message); };
        outL.PlaybackStopped += (_, e) => { if (e.Exception != null) Fail("왼쪽 출력 멈춤: " + e.Exception.Message); };
        outR.PlaybackStopped += (_, e) => { if (e.Exception != null) Fail("오른쪽 출력 멈춤: " + e.Exception.Message); };
    }

    static OutputChannel Make(MMDevice dev, int srcRate, int latMs, SourceClock clock, out WasapiOut w)
    {
        var mix = dev.AudioClient.MixFormat;
        var ch = new OutputChannel(dev.FriendlyName, srcRate, mix.SampleRate, mix.Channels, clock, dev.AudioClient.DefaultDevicePeriod / 10000.0);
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
        Left.ExtraMs = Math.Max(0, s.SyncMs);
        Right.ExtraMs = Math.Max(0, -s.SyncMs);
        if (bufferMs != s.BufferMs) { bufferMs = s.BufferMs; if (!double.IsNaN(baseMs)) SetBase(); }
    }

    readonly Settings settings; readonly string leftId, rightId;
    double baseMs = double.NaN; int lastUnder; double raisedAt, lastDrop = double.NegativeInfinity;
    /// <summary>저장할 값(대기열 기준값, 늘린 여유)이 바뀌었으면 true. 화면 쪽에서 저장하고 false로 돌린다.</summary>
    public volatile bool SettingsDirty;
    /// <summary>스스로 바꾼 것을 기록에 남길 문장. 소리 스레드에서 파일을 쓰지 않으려고 화면 쪽이 가져가 쓴다.</summary>
    public readonly System.Collections.Concurrent.ConcurrentQueue<string> Notes = new();

    /// <summary>
    /// 두 출력의 대기열 기준값을 정한다. 저장된 값이 맞으면 그대로 써서 켤 때마다 좌우 시간차가 같게 하고,
    /// 처음이거나 드라이버가 바뀌어 맞지 않으면 새로 정한다(같은 종류로 보이면 두 출력에 같은 값).
    /// </summary>
    void InitQueueRefs()
    {
        double l = settings.QueueRefs.GetValueOrDefault(leftId), r = settings.QueueRefs.GetValueOrDefault(rightId);
        if (l <= 0 || r <= 0) // 처음 쓰는 장치. 한 번 정하면 바꾸지 않는다(바꾸면 맞춰 둔 싱크가 틀어진다)
        {
            l = Left.QueuedMs; r = Right.QueuedMs;
            r -= Math.Round((r - l) / 10) * 10; // 재는 값이 출력 주기(10ms) 몇 개만큼 다른 것은 컴퓨터가 밀려 잘못 잰 것(실제 소리는 그대로)
            if (Math.Abs(l - r) < 1) l = r = (l + r) / 2;
            l = Math.Round(l, 2); r = Math.Round(r, 2);
            settings.QueueRefs = new(settings.QueueRefs) { [leftId] = l, [rightId] = r };
            SettingsDirty = true;
            Notes.Enqueue($"queue reference L {l:0.00} R {r:0.00} ms");
        }
        Left.QueueRefMs = l; Right.QueueRefMs = r;
    }
    void SetBase()
    {
        // 두 출력 가운데 대기열이 긴 쪽에 맞춘다. 두 출력에 늘 같은 값을 주므로 좌우 시간차에는 영향이 없다.
        baseMs = bufferMs + settings.AutoBufferMs + Math.Max(Left.QueueRefMs, Right.QueueRefMs);
        Left.BaseMs = baseMs; Right.BaseMs = baseMs;
    }
    /// <summary>전체 지연을 정한다. 입력이 올 때마다 부른다. 소리가 끊겼을 때만 다시 정한다.</summary>
    void UpdateBase()
    {
        if (!Left.QueuedReady || !Right.QueuedReady) return;
        int u = Left.Underruns + Right.Underruns;
        if (double.IsNaN(baseMs)) { InitQueueRefs(); SetBase(); lastUnder = u; return; }
        if (u == lastUnder || SourceClock.Now - raisedAt < 0.5) return;
        lastUnder = u; raisedAt = SourceClock.Now;
        // 10분 안에 또 끊겼을 때만 여유를 5ms 늘린다(30ms까지). 어쩌다 한 번은 컴퓨터가 크게 밀린 것이라 여유를 늘려도 막지 못하고 지연만 길어진다.
        double t = SourceClock.Now, since = t - lastDrop;
        if (since > 5) lastDrop = t; // 5초 안에 이어진 끊김은 한 번으로 본다
        if (since > 5 && since < 600 && settings.AutoBufferMs < 30) { settings.AutoBufferAt = DateTime.Now; settings.AutoBufferMs = Math.Min(30, settings.AutoBufferMs + 5); SettingsDirty = true; }
        SetBase();
        Notes.Enqueue($"dropout {u}: base delay {baseMs:0.0} ms, auto buffer {settings.AutoBufferMs} ms, queue L {Left.QueuedMs:0.0} R {Right.QueuedMs:0.0}, 왼쪽 {Left.UnderrunInfo} 오른쪽 {Right.UnderrunInfo}");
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
        clock.Update(pos + n);
        UpdateBase();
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
