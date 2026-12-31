using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MonitorSpeakers;

/// <summary>
/// 소리가 실제로 나지 않는 장치 두 개로 엔진을 돌려 보고, 각 장치의 소리를 루프백으로 다시 녹음해
/// 신호 경로·채널 나눔·싱크 지연 반영·버퍼 안정성을 확인한다. 결과는 selftest.txt.
/// 사용: --selftest "왼쪽장치" "오른쪽장치" 초
/// </summary>
static class SelfTest
{
    public static int ListDevices()
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "devices.txt");
        File.WriteAllText(Log.FilePath, "");
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
            foreach (var d in Devices.List(flow))
            {
                var mf = d.AudioClient.MixFormat;
                Log.Write($"{flow} | {d.FriendlyName} | {mf.SampleRate}Hz {mf.Channels}ch | hwvol={d.AudioEndpointVolume.HardwareSupport} vol={d.AudioEndpointVolume.MasterVolumeLevelScalar:0.00} mute={d.AudioEndpointVolume.Mute}");
            }
        var defId = Devices.DefaultRenderId();
        Log.Write("기본 재생 장치: " + (Devices.List(DataFlow.Render).FirstOrDefault(x => x.ID == defId)?.FriendlyName ?? defId));
        return 0;
    }

    sealed class Probe
    {
        public readonly string Name; public double SumSq, SumDiffSq; public long N;
        public readonly List<double> Onsets = new(); double lastOnset = -1;
        public Probe(string n) => Name = n;
        public void Add(WaveInEventArgs e, WaveFormat f, double arrivalMs)
        {
            int ch = f.Channels; int frames = e.BytesRecorded / (4 * ch);
            for (int i = 0; i < frames; i++)
            {
                float a = BitConverter.ToSingle(e.Buffer, (i * ch) * 4);
                float b = ch > 1 ? BitConverter.ToSingle(e.Buffer, (i * ch + 1) * 4) : a;
                SumSq += a * a + b * b; SumDiffSq += (a - b) * (a - b); N++;
                if (Math.Abs(a) > 0.2 || Math.Abs(b) > 0.2)
                {
                    double t = arrivalMs - (frames - i) * 1000.0 / f.SampleRate;
                    if (lastOnset < 0 || t - lastOnset > 200) { Onsets.Add(t); }
                    lastOnset = t;
                }
            }
        }
        public string Summary() => N == 0 ? $"{Name}: 데이터 없음" :
            $"{Name}: RMS={Math.Sqrt(SumSq / (2 * N)):0.0000}, 좌우차 RMS={Math.Sqrt(SumDiffSq / N):0.0000}, 딸깍 {Onsets.Count}회";
        public void Reset() { SumSq = SumDiffSq = 0; N = 0; Onsets.Clear(); lastOnset = -1; }
    }

    static double MeanOffset(Probe a, Probe b)
    {
        var diffs = new List<double>();
        foreach (var t in a.Onsets)
        {
            var near = b.Onsets.OrderBy(x => Math.Abs(x - t)).FirstOrDefault(double.NaN);
            if (!double.IsNaN(near) && Math.Abs(near - t) < 200) diffs.Add(t - near);
        }
        if (diffs.Count == 0) return double.NaN;
        diffs.Sort();
        return diffs[diffs.Count / 2];
    }

    public static int Run(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "selftest.txt");
        File.WriteAllText(Log.FilePath, "");
        string ln = args.Length > 1 ? args[1] : "Realtek Digital Output";
        string rn = args.Length > 2 ? args[2] : "Voicemeeter In 5";
        int secs = args.Length > 3 ? int.Parse(args[3]) : 20;
        try
        {
            var left = Devices.Find(DataFlow.Render, ln) ?? throw new Exception("no " + ln);
            var right = Devices.Find(DataFlow.Render, rn) ?? throw new Exception("no " + rn);
            var s = new Settings { Mode = RouteMode.WideStereo, SyncMs = 0, BufferMs = 25 };
            var gen = new GeneratorSource();
            using var eng = new Engine(gen, left, right, s);
            eng.TestClick = true;

            var sw = Stopwatch.StartNew();
            var pl = new Probe("왼쪽 장치"); var pr = new Probe("오른쪽 장치");
            var gate = new object();
            using var capL = new WasapiLoopbackCapture(Devices.Find(DataFlow.Render, ln)!);
            using var capR = new WasapiLoopbackCapture(Devices.Find(DataFlow.Render, rn)!);
            capL.DataAvailable += (_, e) => { var t = sw.Elapsed.TotalMilliseconds; lock (gate) pl.Add(e, capL.WaveFormat, t); };
            capR.DataAvailable += (_, e) => { var t = sw.Elapsed.TotalMilliseconds; lock (gate) pr.Add(e, capR.WaveFormat, t); };
            capL.StartRecording(); capR.StartRecording();
            eng.Start();

            void Phase(string title, int seconds)
            {
                lock (gate) { pl.Reset(); pr.Reset(); }
                for (int i = 0; i < seconds; i++)
                {
                    Thread.Sleep(1000);
                    Log.Write($"  [{title}] fill L={eng.Left.FillMs:0.0}ms R={eng.Right.FillMs:0.0}ms adj L={eng.Left.Adjust * 100:+0.0000;-0.0000}% R={eng.Right.Adjust * 100:+0.0000;-0.0000}% underruns={eng.Left.Underruns}/{eng.Right.Underruns} hard={eng.Left.HardCorrections}/{eng.Right.HardCorrections}");
                }
                lock (gate)
                {
                    Log.Write($"{title}: {pl.Summary()} | {pr.Summary()} | 왼쪽-오른쪽 딸깍 시간차(중앙값) {MeanOffset(pl, pr):0.0} ms");
                }
            }

            int ph = Math.Max(4, secs / 4);
            Phase("넓은 스테레오, 싱크 0", ph);
            s.SyncMs = 30; eng.Apply(s);
            Phase("넓은 스테레오, 왼쪽 +30ms", ph);
            s.SyncMs = -20; eng.Apply(s);
            Phase("넓은 스테레오, 오른쪽 +20ms", ph);
            s.SyncMs = 0; s.Mode = RouteMode.Same; eng.Apply(s);
            Phase("같은 소리, 싱크 0", ph);
            capL.StopRecording(); capR.StopRecording();
            Log.Write("done. failed=" + eng.Failed + " " + eng.FailReason);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Write("selftest error: " + ex);
            return 1;
        }
    }
    /// <summary>
    /// 같은 장치에 출력 두 개를 내보내되 한쪽은 왼쪽 채널, 다른 쪽은 오른쪽 채널에만 쓰게 하고,
    /// 그 장치를 루프백으로 녹음해 두 채널의 딸깍 시간차를 샘플 단위로 잰다. 싱크 설정이 정확히 반영되는지 확인한다.
    /// </summary>
    public static int RunSingle(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "selftest_single.txt");
        File.WriteAllText(Log.FilePath, "");
        string dn = args.Length > 1 ? args[1] : "Realtek Digital Output";
        try
        {
            var dev = Devices.Find(DataFlow.Render, dn) ?? throw new Exception("no " + dn);
            var s = new Settings { Mode = RouteMode.WideStereo, SyncMs = 0, BufferMs = 25 };
            var gen = new GeneratorSource();
            using var eng = new Engine(gen, Devices.Find(DataFlow.Render, dn)!, Devices.Find(DataFlow.Render, dn)!, s);
            void Maps() { eng.Left.Map = (l, r) => (l, 0); eng.Right.Map = (l, r) => (0, r); }
            Maps();
            eng.TestClick = true;
            var onsL = new List<long>(); var onsR = new List<long>();
            long pos = 0, lastL = -100000, lastR = -100000; var gate = new object();
            using var cap = new WasapiLoopbackCapture(dev);
            int rate = cap.WaveFormat.SampleRate, ch = cap.WaveFormat.Channels;
            cap.DataAvailable += (_, e) =>
            {
                lock (gate)
                {
                    int frames = e.BytesRecorded / (4 * ch);
                    for (int i = 0; i < frames; i++, pos++)
                    {
                        float a = BitConverter.ToSingle(e.Buffer, i * ch * 4), b = BitConverter.ToSingle(e.Buffer, (i * ch + 1) * 4);
                        if (Math.Abs(a) > 0.2) { if (pos - lastL > rate / 5) onsL.Add(pos); lastL = pos; }
                        if (Math.Abs(b) > 0.2) { if (pos - lastR > rate / 5) onsR.Add(pos); lastR = pos; }
                    }
                }
            };
            cap.StartRecording(); eng.Start();
            void Phase(string title, double sync, int seconds)
            {
                s.SyncMs = sync; eng.Apply(s); Maps();
                Thread.Sleep(1500); // 맞춤 직후 안정 시간
                lock (gate) { onsL.Clear(); onsR.Clear(); }
                Thread.Sleep(seconds * 1000);
                List<double> d = new();
                lock (gate)
                    foreach (var t in onsL)
                    {
                        long near = onsR.OrderBy(x => Math.Abs(x - t)).DefaultIfEmpty(long.MinValue).First();
                        if (near != long.MinValue && Math.Abs(near - t) < rate / 5) d.Add((t - near) * 1000.0 / rate);
                    }
                d.Sort();
                string med = d.Count > 0 ? $"{d[d.Count / 2]:0.000}" : "n/a";
                string rng = d.Count > 0 ? $"{d[0]:0.000}~{d[^1]:0.000}" : "";
                Log.Write($"{title}: 설정 {sync:+0;-0;0}ms → 측정 (왼쪽-오른쪽) 중앙값 {med} ms, 범위 {rng}, 표본 {d.Count} | fill L={eng.Left.FillMs:0.0} R={eng.Right.FillMs:0.0} underruns={eng.Left.Underruns}/{eng.Right.Underruns}");
            }
            Phase("기준", 0, 4);
            Phase("왼쪽 늦춤", 30, 4);
            Phase("오른쪽 늦춤", -20, 4);
            Phase("미세", 3, 4);
            Phase("0.01ms 단위", 3.37, 4);
            Phase("0.01ms 단위 2", -1.23, 4);
            Phase("다시 0", 0, 4);
            cap.StopRecording();
            Log.Write("done. failed=" + eng.Failed);
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }
    /// <summary>
    /// 실제 확인: 기본 장치로 작은 소리(왼쪽만→오른쪽만)를 내고 두 모니터를 루프백으로 녹음해 소리가 어디로 갔는지,
    /// 가상 장치 볼륨을 절반으로 내렸을 때 줄어드는지 잰다. 결과는 probe.txt.
    /// </summary>
    public static int LiveProbe(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "probe.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var st = Settings.Load();
            using var en = new MMDeviceEnumerator();
            var def = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            Log.Write("기본 장치: " + def.FriendlyName);
            var L = Devices.Find(DataFlow.Render, st.LeftName)!; var R = Devices.Find(DataFlow.Render, st.RightName)!;
            long nl = 0, nr = 0; var gate = new object();
            using var cl = new WasapiLoopbackCapture(L); using var cr = new WasapiLoopbackCapture(R);
            double sl = 0, cl2 = 0, sr = 0, cr2 = 0; long il = 0, ir = 0;
            void Acc(WaveInEventArgs e, ref double s, ref double c, ref long n, ref long idx)
            {
                for (int i = 0; i + 8 <= e.BytesRecorded; i += 8, idx++, n++)
                {
                    double v = (BitConverter.ToSingle(e.Buffer, i) + BitConverter.ToSingle(e.Buffer, i + 4)) / 2;
                    double w = 2 * Math.PI * 1000 * idx / 48000.0; s += v * Math.Sin(w); c += v * Math.Cos(w);
                }
            }
            cl.DataAvailable += (_, e) => { lock (gate) Acc(e, ref sl, ref cl2, ref nl, ref il); };
            cr.DataAvailable += (_, e) => { lock (gate) Acc(e, ref sr, ref cr2, ref nr, ref ir); };
            cl.StartRecording(); cr.StartRecording();
            var vol = def.AudioEndpointVolume; float orig = vol.MasterVolumeLevelScalar; bool origMute = vol.Mute;
            (double, double) Play(bool left, bool right)
            {
                var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
                var buf = new NAudio.Wave.BufferedWaveProvider(fmt);
                var samples = new float[48000 * 2 * 6 / 10];
                for (int i = 0; i < samples.Length / 2; i++) { float s = 0.05f * (float)Math.Sin(2 * Math.PI * 1000 * i / 48000.0); samples[2 * i] = left ? s : 0; samples[2 * i + 1] = right ? s : 0; }
                var bytes = new byte[samples.Length * 4]; Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length); buf.AddSamples(bytes, 0, bytes.Length);
                using var o = new WasapiOut(def, AudioClientShareMode.Shared, true, 30); o.Init(buf); o.Play();
                Thread.Sleep(250); lock (gate) { sl = cl2 = sr = cr2 = 0; nl = nr = 0; }
                Thread.Sleep(300);
                double a, b; lock (gate) { a = nl > 0 ? 2 * Math.Sqrt(sl * sl + cl2 * cl2) / nl : 0; b = nr > 0 ? 2 * Math.Sqrt(sr * sr + cr2 * cr2) / nr : 0; }
                Thread.Sleep(300); o.Stop(); Thread.Sleep(300);
                return (a, b);
            }
            vol.Mute = false;
            var p1 = Play(true, false); Log.Write($"왼쪽 소리만: 왼쪽 모니터 RMS {p1.Item1:0.0000}, 오른쪽 모니터 {p1.Item2:0.0000} (볼륨 {orig:0.00})");
            var p2 = Play(false, true); Log.Write($"오른쪽 소리만: 왼쪽 모니터 {p2.Item1:0.0000}, 오른쪽 모니터 {p2.Item2:0.0000}");
            vol.MasterVolumeLevelScalar = orig * 0.5f; Thread.Sleep(300);
            var p3 = Play(true, false); Log.Write($"볼륨 절반({vol.MasterVolumeLevelScalar:0.00}, {vol.MasterVolumeLevel:0.0}dB): 왼쪽 모니터 {p3.Item1:0.0000} → 비율 {p3.Item1 / Math.Max(1e-9, p1.Item1):0.000}");
            vol.Mute = true; Thread.Sleep(300);
            var p4 = Play(true, false); Log.Write($"음소거: 왼쪽 모니터 {p4.Item1:0.0000}");
            vol.MasterVolumeLevelScalar = orig; vol.Mute = origMute;
            cl.StopRecording(); cr.StopRecording();
            Log.Write($"볼륨 원래대로 {orig:0.00}");
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }
    /// <summary>실제 모니터와 마이크로 자동 싱크를 돌려 본다(설정은 저장하지 않음). 결과는 autosync.txt.</summary>
    public static int AutoSyncTest(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "autosync.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load();
            if (args.Length > 1) s.SyncMs = double.Parse(args[1]);
            var target = args.Length > 2 ? Enum.Parse<AutoTarget>(args[2], true) : AutoTarget.Both;
            if (args.Length > 3) s.BalanceDb = double.Parse(args[3]);
            var mic = AutoSync.DefaultMic() ?? throw new Exception("마이크 없음");
            Log.Write($"마이크: {mic.FriendlyName}, 시작 싱크 {s.SyncMs:0.00}");
            var gen = new GeneratorSource { Level = 0 };
            using var eng = new Engine(gen, Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, s);
            void Apply() { eng.Apply(s); eng.Left.Gain = s.LeftTrim; eng.Right.Gain = s.RightTrim; }
            Apply(); eng.Start(); Thread.Sleep(2500);
            var (ok, msg) = AutoSync.Calibrate(eng, s, mic, Apply, m => Log.Write(m), target);
            Log.Write($"결과 {target} ok={ok} 싱크 {s.SyncMs:0.00} 크기 {s.BalanceDb:0.0}: {msg}");
            // 한 번 더 재서 반복성 확인
            var r = AutoSync.Measure(eng, mic);
            Log.Write($"확인 측정: ok={r.Ok} 남은 차이 {r.DeltaMs:0.000} ms, 흔들림 {r.SpreadMs:0.000} ms, SNR {r.Snr:0}");
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }
    /// <summary>
    /// 앱이 더하는 지연을 마이크로 잰다: 같은 방식으로 (가) 가상 장치(앱 경유)와 (나) 왼쪽 모니터에 직접 처프를 내고
    /// 재생 시작부터 마이크 도착까지의 시간을 비교한다. 결과는 latency.txt.
    /// </summary>
    public static int Latency(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "latency.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load();
            var mic = AutoSync.DefaultMic()!;
            var virt = Devices.Find(DataFlow.Render, s.VirtualRenderName)!;
            var left = Devices.Find(DataFlow.Render, s.LeftName)!;
            double One(MMDevice dev) => ChirpDelay(mic, dev);
            var a = new List<double>(); var b2 = new List<double>();
            for (int i = 0; i < 4; i++) { a.Add(One(virt)); b2.Add(One(left)); }
            a.Sort(); b2.Sort();
            Log.Write($"앱 경유: {string.Join(", ", a.Select(x => x.ToString("0.0")))} ms");
            Log.Write($"모니터 직접: {string.Join(", ", b2.Select(x => x.ToString("0.0")))} ms");
            Log.Write($"앱이 더하는 지연(중앙값 차) ≈ {(a[1] + a[2]) / 2 - (b2[1] + b2[2]) / 2:0.0} ms");
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }
    static double ChirpDelay(MMDevice mic, MMDevice dev)
    {
        var rec = new List<(long tick, float v)>(); var gate = new object();
        using var src = new CaptureSource(mic);
        int rate = src.Rate;
        src.Frames += (b, n) => { long now = System.Diagnostics.Stopwatch.GetTimestamp(); lock (gate) for (int i = 0; i < n; i++) rec.Add((now - (long)((n - i) * (double)System.Diagnostics.Stopwatch.Frequency / rate), (b[2 * i] + b[2 * i + 1]) / 2)); };
        src.Start(); Thread.Sleep(500);
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var buf = new BufferedWaveProvider(fmt);
        int n0 = (int)(48000 * 0.03);
        var tplSrc = new float[n0];
        for (int i = 0; i < n0; i++) { double t = (double)i / 48000; tplSrc[i] = (float)(0.5 * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n0 - 1))) * Math.Sin(2 * Math.PI * (800 * t + 4200 * t * t / 0.06))); }
        var st = new float[48000 * 2]; // 0.5초 무음 뒤 처프
        for (int i = 0; i < n0; i++) { st[(24000 + i) * 2] = tplSrc[i]; st[(24000 + i) * 2 + 1] = tplSrc[i]; }
        var bytes = new byte[st.Length * 4]; Buffer.BlockCopy(st, 0, bytes, 0, bytes.Length); buf.AddSamples(bytes, 0, bytes.Length);
        using var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 20); o.Init(buf);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        o.Play(); Thread.Sleep(1500); o.Stop();
        (long tick, float v)[] r; lock (gate) r = rec.ToArray();
        // 정합 필터
        int m = n0; double best = 0; int bi = -1;
        for (int k = 0; k + m < r.Length; k++)
        {
            double acc = 0; for (int j = 0; j < m; j += 1) acc += r[k + j].v * tplSrc[j];
            if (Math.Abs(acc) > best) { best = Math.Abs(acc); bi = k; }
        }
        double ms = (r[bi].tick - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency - 500; // 처프는 0.5초 뒤
        return ms;
    }

    /// <summary>
    /// 지연 조합 시험: 앱 안에서 엔진을 직접 돌리며 (입력 단위, 출력 버퍼, 링 버퍼)를 바꿔 마이크로 지연을 잰다.
    /// 실행 중인 앱은 미리 꺼 둬야 한다. 결과는 latency_matrix.txt.
    /// </summary>
    public static int LatencyMatrix(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "latency_matrix.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load();
            var mic = AutoSync.DefaultMic()!;
            var virt = Devices.Find(DataFlow.Render, s.VirtualRenderName)!;
            var vcap = Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!;
            var left = Devices.Find(DataFlow.Render, s.LeftName)!;
            var right = Devices.Find(DataFlow.Render, s.RightName)!;
            double Med(List<double> x) { x.Sort(); return x.Count % 2 == 1 ? x[x.Count / 2] : (x[x.Count / 2 - 1] + x[x.Count / 2]) / 2; }
            var d = new List<double>(); for (int i = 0; i < 3; i++) d.Add(ChirpDelay(mic, left));
            double direct = Med(d);
            Log.Write($"모니터 직접 {direct:0.0} ms");
            var combos = new List<(int cap, int outMs, double buf)>();
            foreach (var a in args.Skip(1)) { var p = a.Split(','); combos.Add((int.Parse(p[0]), int.Parse(p[1]), double.Parse(p[2]))); }
            if (combos.Count == 0) combos.AddRange(new[] { (10, 20, 25.0), (10, 20, 15.0), (10, 10, 15.0), (5, 10, 10.0), (3, 6, 8.0), (3, 3, 6.0) });
            foreach (var (capMs, outMs, buf) in combos)
            {
                var t = new Settings { Mode = s.Mode, SyncMs = 0, BufferMs = buf, OutputLatencyMs = outMs, CaptureMs = capMs };
                using var eng = new Engine(new CaptureSource(vcap, capMs), left, right, t);
                eng.Start(); Thread.Sleep(1500);
                long u0 = eng.Left.Underruns + eng.Right.Underruns;
                var v = new List<double>(); for (int i = 0; i < 3; i++) v.Add(ChirpDelay(mic, virt));
                Thread.Sleep(3000);
                long u = eng.Left.Underruns + eng.Right.Underruns - u0;
                double m = Med(v);
                Log.Write($"입력 {capMs}ms 출력 {outMs}ms 버퍼 {buf}ms: 전체 {m:0.0} ms, 앱이 더함 {m - direct:0.0} ms, 끊김 {u}회 (재기 {string.Join("/", v.Select(x => x.ToString("0.0")))})");
            }
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    /// <summary>VB-CABLE만의 지연: CABLE Input에 처프를 내고 같은 프로세스에서 CABLE Output 도착 시각을 잰다(실행 중 앱과 함께 돌려도 됨).</summary>
    public static int CableDelay(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "cable.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load();
            var vin = Devices.Find(DataFlow.Render, s.VirtualRenderName)!;
            var vout = Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!;
            var v = new List<double>();
            int reps = args.Length > 1 ? int.Parse(args[1]) : 5;
            for (int i = 0; i < reps; i++) v.Add(ChirpDelay(vout, vin));
            Log.Write($"CABLE 지연(재생 시작→CABLE Output 도착): {string.Join(", ", v.Select(x => x.ToString("0.0")))} ms");
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    sealed class Rec
    {
        readonly List<(long tick, float v)> r = new(); readonly object g = new(); readonly int rate;
        public Rec(ISource s) { rate = s.Rate; s.Frames += (b, n) => { long now = System.Diagnostics.Stopwatch.GetTimestamp(); lock (g) for (int i = 0; i < n; i++) r.Add((now - (long)((n - i) * (double)System.Diagnostics.Stopwatch.Frequency / rate), (b[2 * i] + b[2 * i + 1]) / 2)); }; }
        public void Clear() { lock (g) r.Clear(); }
        public double Find(float[] tpl, long t0)
        {
            (long tick, float v)[] a; lock (g) a = r.ToArray();
            double best = 0; int bi = 0;
            for (int k = 0; k + tpl.Length < a.Length; k++) { double acc = 0; for (int j = 0; j < tpl.Length; j++) acc += a[k + j].v * tpl[j]; if (Math.Abs(acc) > best) { best = Math.Abs(acc); bi = k; } }
            return (a[bi].tick - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency - 500;
        }
    }
    static float[] Tpl() { int n0 = 1440; var t = new float[n0]; for (int i = 0; i < n0; i++) { double x = (double)i / 48000; t[i] = (float)(0.5 * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n0 - 1))) * Math.Sin(2 * Math.PI * (800 * x + 4200 * x * x / 0.06))); } return t; }
    static long PlayChirp(MMDevice dev, float[] tpl)
    {
        var buf = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2));
        var st = new float[48000 * 2]; for (int i = 0; i < tpl.Length; i++) { st[(24000 + i) * 2] = tpl[i]; st[(24000 + i) * 2 + 1] = tpl[i]; }
        var bytes = new byte[st.Length * 4]; Buffer.BlockCopy(st, 0, bytes, 0, bytes.Length); buf.AddSamples(bytes, 0, bytes.Length);
        using var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, 20); o.Init(buf);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp(); o.Play(); Thread.Sleep(1300); o.Stop(); return t0;
    }

    /// <summary>지연을 나눠 잰다: 재생→CABLE Output 도착(가상 장치 몫), →마이크 도착(전체). 앱은 꺼 두고 돌린다. 결과 split.txt.</summary>
    public static int Split(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "split.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load();
            var mic = AutoSync.DefaultMic()!;
            var virt = Devices.Find(DataFlow.Render, s.VirtualRenderName)!;
            var vcap = Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!;
            var left = Devices.Find(DataFlow.Render, s.LeftName)!;
            var right = Devices.Find(DataFlow.Render, s.RightName)!;
            var tpl = Tpl();
            using var micSrc = new CaptureSource(mic); var mr = new Rec(micSrc); micSrc.Start(); Thread.Sleep(300);
            var dl = new List<double>();
            for (int i = 0; i < 3; i++) { mr.Clear(); long t0 = PlayChirp(left, tpl); dl.Add(mr.Find(tpl, t0)); }
            dl.Sort(); Log.Write($"모니터 직접(재생→마이크): {string.Join("/", dl.Select(x => x.ToString("0.0")))} ms");
            var combos = new List<(int cap, int outMs, double buf)>();
            foreach (var a in args.Skip(1)) { var p = a.Split(','); combos.Add((int.Parse(p[0]), int.Parse(p[1]), double.Parse(p[2]))); }
            if (combos.Count == 0) combos.AddRange(new[] { (10, 20, 25.0), (10, 10, 15.0) });
            foreach (var (capMs, outMs, buf) in combos)
            {
                var t = new Settings { Mode = RouteMode.Same, SyncMs = 0, BufferMs = buf, OutputLatencyMs = outMs, CaptureMs = capMs };
                using var eng = new Engine(new CaptureSource(vcap, capMs), left, right, t);
                var cr = new Rec(eng.Source);
                eng.Start(); Thread.Sleep(1500);
                for (int i = 0; i < 3; i++)
                {
                    cr.Clear(); mr.Clear(); long t0 = PlayChirp(virt, tpl);
                    double c1 = cr.Find(tpl, t0), m1 = mr.Find(tpl, t0);
                    Log.Write($"입력 {capMs} 출력 {outMs} 버퍼 {buf}: CABLE 도착 {c1:0.0} ms, 마이크 도착 {m1:0.0} ms → 앱 안+출력 {m1 - c1:0.0} ms, 채움 {eng.Left.FillMs:0.0}ms");
                }
            }
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    /// <summary>실제 CABLE 입력으로 엔진을 오래 돌려 끊김을 센다. 앱은 꺼 둔다. 인자: cap,out,buf 초. 결과 stability.txt.</summary>
    /// <summary>두 출력의 상대 지연이 시간에 따라 얼마나 흔들리는지 잰다. --drift 초 [보정세기,보정세기,...]</summary>
    public static int Drift(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "drift.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load(); int secs = int.Parse(args[1]);
            var kps = args.Length > 2 ? args[2].Split(',').Select(double.Parse).ToArray() : new[] { 0.2 };
            foreach (var kp in kps)
            {
                OutputChannel.Kp = kp;
                using var eng = new Engine(new CaptureSource(Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!, s.CaptureMs), Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, s);
                eng.Start(); Thread.Sleep(3000);
                var d = new List<double>(); var q = new List<double>();
                for (int i = 0; i < secs * 10; i++)
                {
                    Thread.Sleep(100);
                    if (i < 50) continue; // 처음 5초는 자리 잡는 시간
                    d.Add(eng.Left.ErrMs - eng.Right.ErrMs);
                    if (eng.Left.QueuedReady && eng.Right.QueuedReady) q.Add(eng.Left.QueuedMs - eng.Right.QueuedMs);
                }
                double mean = d.Average(), sd = Math.Sqrt(d.Average(x => (x - mean) * (x - mean)));
                // 6초 구간 평균끼리의 차이: 자동 맞추기 한 회차(약 6초)들 사이에 생기는 차이를 흉내 냄
                var blocks = d.Chunk(60).Select(b => b.Average()).ToList();
                Log.Write($"보정 세기 {kp}: 버퍼 오차 차이(L-R) 평균 {mean:+0.000;-0.000} ms, 흔들림 {sd:0.000} ms, 6초 평균끼리 범위 {blocks.Max() - blocks.Min():0.000} ms, " +
                          $"속도 보정 L {eng.Left.Adjust * 100:+0.0000;-0.0000}% R {eng.Right.Adjust * 100:+0.0000;-0.0000}%, 장치 대기 차이 {(q.Count > 0 ? q.Average() : double.NaN):0.000} ms, 끊김 {eng.Left.Underruns + eng.Right.Underruns}");
            }
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    /// <summary>싱크 값을 바꾸지 않고 마이크 측정만 여러 번 해서, 회차 사이 차이가 측정 오차인지 실제로 움직이는 것인지 본다.</summary>
    public static int Repeat(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "repeat.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load(); int n = int.Parse(args[1]);
            var mic = AutoSync.DefaultMic()!;
            using var eng = new Engine(new CaptureSource(Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!, s.CaptureMs), Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, s);
            eng.Start(); Thread.Sleep(5000);
            for (int i = 1; i <= n; i++)
            {
                var r = AutoSync.Measure(eng, mic);
                Log.Write($"{i}회: 차이 {r.DeltaMs:+0.000;-0.000} ms (회차 안 흔들림 {r.SpreadMs:0.000}, 잡음 대비 {r.Snr:0}배), 크기 {r.LevelDb:+0.00;-0.00} dB, 버퍼 오차 차이 {eng.Left.ErrMs - eng.Right.ErrMs:+0.000;-0.000} ms {r.Message}");
                Thread.Sleep(800);
            }
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    /// <summary>싱크 값을 바꾼 만큼 실제 소리가 움직이는지 마이크로 확인한다. --steps +0.5,-0.97,+0.19,...</summary>
    public static int Steps(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "steps.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load();
            var mic = AutoSync.DefaultMic()!;
            using var eng = new Engine(new CaptureSource(Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!, s.CaptureMs), Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, s);
            eng.Start(); Thread.Sleep(6000);
            AutoSync.Measure(eng, mic); // 첫 회는 버림(자리 잡는 중)
            var prev = AutoSync.Measure(eng, mic);
            Log.Write($"시작: 싱크 {s.SyncMs:+0.00;-0.00} ms, 측정 차이 {prev.DeltaMs:+0.000;-0.000} ms");
            foreach (var st in args[1].Split(',').Select(double.Parse))
            {
                s.SyncMs = Math.Round(s.SyncMs + st, 2); eng.Apply(s); Thread.Sleep(800);
                var r = AutoSync.Measure(eng, mic);
                // 자동 맞추기는 '측정 차이'만큼 싱크를 더한다. 그래서 싱크를 st 바꾸면 측정 차이는 st만큼 줄어야 한다.
                Log.Write($"싱크 {st:+0.00;-0.00} → {s.SyncMs:+0.00;-0.00} ms: 측정 차이 {prev.DeltaMs:+0.000;-0.000} → {r.DeltaMs:+0.000;-0.000} (기대 {prev.DeltaMs - st:+0.000;-0.000}, 어긋남 {r.DeltaMs - (prev.DeltaMs - st):+0.000;-0.000}) 흔들림 {r.SpreadMs:0.000} 잡음 대비 {r.Snr:0}배");
                prev = r;
            }
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    public static int Stability(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "stability.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load();
            var p = args[1].Split(','); int secs = int.Parse(args[2]);
            var t = new Settings { Mode = s.Mode, SyncMs = s.SyncMs, BufferMs = double.Parse(p[2]), OutputLatencyMs = int.Parse(p[1]), CaptureMs = int.Parse(p[0]) };
            using var eng = new Engine(new CaptureSource(Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!, t.CaptureMs), Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, t);
            eng.Start(); Thread.Sleep(2000);
            long u0 = eng.Left.Underruns + eng.Right.Underruns, h0 = eng.Left.HardCorrections + eng.Right.HardCorrections;
            double minL = 1e9, minR = 1e9;
            for (int i = 0; i < secs * 20; i++) { Thread.Sleep(50); minL = Math.Min(minL, eng.Left.FillMs); minR = Math.Min(minR, eng.Right.FillMs); }
            Log.Write($"입력 {p[0]} 출력 {p[1]} 버퍼 {p[2]} {secs}초: 끊김 {eng.Left.Underruns + eng.Right.Underruns - u0}회, 강제 보정 {eng.Left.HardCorrections + eng.Right.HardCorrections - h0}회, 최소 채움 L {minL:0.0} / R {minR:0.0} ms");
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    /// <summary>
    /// 컴퓨터가 바쁠 때 좌우 시간차가 얼마나 흔들리는지 잰다(앱은 꺼 둔다). 인자: 구간 초, mic(마이크로도 잼).
    /// 한가함 → CPU 전부 사용 → 한가함 순서. 설정한 싱크 값에서 벗어난 양을 보여 준다. 결과 load.txt.
    /// </summary>
    public static int Load(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "load.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load(); int secs = args.Length > 1 ? int.Parse(args[1]) : 20; bool useMic = args.Contains("mic"); AudioThread.Enabled = !args.Contains("noboost");
            var mic = useMic ? AutoSync.DefaultMic() : null;
            using var eng = new Engine(new CaptureSource(Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!, s.CaptureMs), Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, s);
            eng.Left.Gain = s.LeftTrim; eng.Right.Gain = s.RightTrim;
            eng.Start(); Thread.Sleep(5000);
            // 측정 스레드가 부하에 밀리지 않도록 이 스레드만 우선순위를 높인다
            Thread.CurrentThread.Priority = ThreadPriority.Highest;
            foreach (var busy in new[] { false, true, false })
            {
                bool run = true; var ths = new List<Thread>();
                if (busy) for (int i = 0; i < Environment.ProcessorCount * 2; i++) { var th = new Thread(() => { double z = 1; while (Volatile.Read(ref run)) z = Math.Sqrt(z + 1); }) { IsBackground = true }; th.Start(); ths.Add(th); }
                Thread.Sleep(1000); _ = eng.Left.MaxReadGapMs; _ = eng.Right.MaxReadGapMs;
                int u0 = eng.Left.Underruns + eng.Right.Underruns, h0 = eng.Left.HardCorrections + eng.Right.HardCorrections;
                var d = new List<double>(); var ml = new List<string>();
                var stop = DateTime.Now.AddSeconds(secs);
                Thread? mt = null;
                if (mic != null) { mt = new Thread(() => { while (DateTime.Now < stop) { var r = AutoSync.Measure(eng, mic); ml.Add($"{r.DeltaMs:+0.00;-0.00}(±{r.SpreadMs:0.00},x{r.Snr:0})"); } }) { IsBackground = true, Priority = ThreadPriority.Highest }; mt.Start(); }
                while (DateTime.Now < stop) { Thread.Sleep(50); var v = (eng.Right.PlayRef - eng.Left.PlayRef) * 1000.0 / eng.Source.Rate - s.SyncMs; if (!double.IsNaN(v)) d.Add(v); }
                mt?.Join();
                Volatile.Write(ref run, false); foreach (var th in ths) th.Join();
                var o = d.OrderBy(x => x).ToList();
                Log.Write($"{(busy ? "CPU 바쁨" : "한가함  ")}: 좌우 시간차 오차 중앙 {o[o.Count / 2]:+0.000;-0.000} ms, 5~95% {o[o.Count / 20]:+0.000;-0.000}~{o[o.Count * 19 / 20]:+0.000;-0.000}, 최소~최대 {o[0]:+0.00;-0.00}~{o[^1]:+0.00;-0.00}, " +
                          $"스레드 최대 지각 L {eng.Left.MaxReadGapMs:0.0} R {eng.Right.MaxReadGapMs:0.0} ms, 끊김 {eng.Left.Underruns + eng.Right.Underruns - u0}, 강제 보정 {eng.Left.HardCorrections + eng.Right.HardCorrections - h0}, 대기 L {eng.Left.QueuedMs:0.00} R {eng.Right.QueuedMs:0.00}" + (ml.Count > 0 ? "\n      마이크: " + string.Join(" ", ml) : ""));
            }
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    /// <summary>
    /// 엔진을 여러 번 새로 켜며(모니터가 꺼졌다 켜질 때와 같음) 좌우 시간차가 매번 같은지 잰다(앱은 꺼 둔다).
    /// 인자: 횟수, mic(마이크로도 잼). 켠 뒤 0.7·2·5초의 오차를 보여 준다. 결과 starts.txt.
    /// </summary>
    public static int Starts(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "starts.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load(); int n = int.Parse(args[1]);
            var mic = args.Contains("mic") ? AutoSync.DefaultMic() : null;
            for (int i = 1; i <= n; i++)
            {
                using var eng = new Engine(new CaptureSource(Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!, s.CaptureMs), Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, s);
                eng.Left.Gain = s.LeftTrim; eng.Right.Gain = s.RightTrim;
                double Off() => (eng.Right.PlayRef - eng.Left.PlayRef) * 1000.0 / eng.Source.Rate - s.SyncMs;
                eng.Start(); Thread.Sleep(700); double a = Off(); Thread.Sleep(1300); double b = Off(); Thread.Sleep(mic != null ? 500 : 1000);
                while (eng.Notes.TryDequeue(out var note)) Log.Write("  " + note);
                if (eng.Left.Underruns + eng.Right.Underruns > 0) Log.Write("  끊김: " + eng.Left.UnderrunInfo + eng.Right.UnderrunInfo);
                string m = "";
                if (mic != null) { var r = AutoSync.Measure(eng, mic); m = $", 마이크 {r.DeltaMs:+0.000;-0.000} (±{r.SpreadMs:0.00}, x{r.Snr:0})"; }
                Log.Write($"{i}번째 시작: 오차 0.7초 {a:+0.000;-0.000}, 2초 {b:+0.000;-0.000}, 끝 {Off():+0.000;-0.000} ms, 대기 L {eng.Left.QueuedMs:0.00} R {eng.Right.QueuedMs:0.00}, 끊김 {eng.Left.Underruns + eng.Right.Underruns}{m}");
            }
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    /// <summary>켜 둔 채로 좌우 시간차가 시간이 지나며 움직이는지 마이크로 잰다(앱은 꺼 둔다). 인자: 횟수(한 번에 약 5초), 사이 쉬는 초. 결과 hold.txt.</summary>
    public static int Hold(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "hold.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load(); int n = int.Parse(args[1]); int gap = args.Length > 2 ? int.Parse(args[2]) : 0;
            var mic = AutoSync.DefaultMic()!;
            using var eng = new Engine(new CaptureSource(Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!, s.CaptureMs), Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, s);
            eng.Left.Gain = s.LeftTrim; eng.Right.Gain = s.RightTrim;
            eng.Start(); Thread.Sleep(2500);
            for (int i = 1; i <= n; i++)
            {
                var r = AutoSync.Measure(eng, mic);
                Log.Write($"{i}회: 마이크 {r.DeltaMs:+0.000;-0.000} (±{r.SpreadMs:0.00}, x{r.Snr:0}), 프로그램 계산 {(eng.Right.PlayRef - eng.Left.PlayRef) * 1000.0 / eng.Source.Rate - s.SyncMs:+0.000;-0.000}, 대기 L {eng.Left.QueuedMs:0.00} R {eng.Right.QueuedMs:0.00}, 끊김 {eng.Left.Underruns + eng.Right.Underruns} 보정 {eng.Left.HardCorrections + eng.Right.HardCorrections}, 속도 {eng.Left.Adjust * 100:+0.000;-0.000}/{eng.Right.Adjust * 100:+0.000;-0.000}%");
                Thread.Sleep(gap * 1000);
            }
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    /// <summary>켜져 있는 앱의 좌우 시간차를 마이크로 지켜본다(앱을 켠 채 실행). 인자: 횟수, 사이 쉬는 초. 결과 watch.txt.</summary>
    public static int Watch(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "watch.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load(); int n = int.Parse(args[1]), gap = args.Length > 2 ? int.Parse(args[2]) : 60;
            var mic = AutoSync.DefaultMic()!;
            if (args.Length > 3) { Directory.CreateDirectory(args[3]); AutoSync.DumpDir = args[3]; }
            for (int i = 1; i <= n; i++)
            {
                if (i > 1) Thread.Sleep(gap * 1000);
                var r = AutoSync.MeasureThrough(Devices.Find(DataFlow.Render, s.VirtualRenderName)!, mic);
                Log.Write($"{i}회: {r.DeltaMs:+0.000;-0.000} ms (±{r.SpreadMs:0.00}, x{r.Snr:0}) 크기 {r.LevelDb:+0.0;-0.0} dB {r.Message}");
            }
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    [System.Runtime.InteropServices.DllImport("avrt.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [System.Runtime.InteropServices.DllImport("avrt.dll")] static extern bool AvSetMmThreadPriority(IntPtr h, int priority);
    static void Burst(int ms)
    {
        ms = Math.Min(ms, 150);
        var go = new ManualResetEventSlim(); 
        var ths = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => new Thread(() =>
        {
            uint idx = 0; var h = AvSetMmThreadCharacteristicsW("Pro Audio", ref idx);
            if (h != IntPtr.Zero) AvSetMmThreadPriority(h, 2);
            go.Wait(); var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) { }
        }) { IsBackground = true }).ToList();
        ths.ForEach(t => t.Start()); Thread.Sleep(100); go.Set(); ths.ForEach(t => t.Join());
    }

    /// <summary>
    /// 한쪽 출력이 끊긴 뒤에도 좌우 시간차가 그대로인지 마이크로 잰다(앱은 꺼 둔다). 인자: 멈출 시간들(ms, 쉼표로).
    /// 숫자는 왼쪽 출력 스레드만 멈추고, b를 앞에 붙이면(b60) 모든 CPU를 소리 등급으로 그만큼 붙잡아 Windows 소리 처리까지 밀리게 한다.
    /// 결과 glitch.txt.
    /// </summary>
    public static int Glitch(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "glitch.txt");
        File.WriteAllText(Log.FilePath, "");
        try
        {
            var s = Settings.Load(); var mic = AutoSync.DefaultMic()!;
            using var eng = new Engine(new CaptureSource(Devices.Find(DataFlow.Capture, s.VirtualCaptureName)!, s.CaptureMs), Devices.Find(DataFlow.Render, s.LeftName)!, Devices.Find(DataFlow.Render, s.RightName)!, s);
            eng.Left.Gain = s.LeftTrim; eng.Right.Gain = s.RightTrim;
            eng.Start(); Thread.Sleep(2500);
            void M(string what)
            {
                var r = AutoSync.Measure(eng, mic);
                Log.Write($"{what}: 마이크 {r.DeltaMs:+0.00;-0.00} ms (±{r.SpreadMs:0.00}, x{r.Snr:0}) 크기 {r.LevelDb:+0.0;-0.0}, 잰 대기열 L {eng.Left.QueuedMs:0.0} R {eng.Right.QueuedMs:0.0}, 바로잡은 횟수 {eng.Left.HardCorrections}/{eng.Right.HardCorrections}, 끊김 {eng.Left.Underruns}/{eng.Right.Underruns} {r.Message}");
            }
            M("처음");
            foreach (var a in args[1].Split(','))
            {
                if (a[0] == 'u') // 좌우 대기열이 서로 달라질 때까지(최대 n번) 짧게 붙잡는다
                {
                    var rnd = new Random(); int k = 0, n = int.Parse(a[1..]);
                    double D() => eng.Left.QueuedMs - eng.Right.QueuedMs;
                    double d0 = D();
                    while (k < n && Math.Abs(D() - d0) < 5) { Burst(rnd.Next(8, 60)); Thread.Sleep(900); k++; }
                    Thread.Sleep(1000); M($"{k}번 붙잡아 대기열 차이 {d0:0.0} → {D():0.0}");
                }
                else if (a[0] == 'b') { Burst(int.Parse(a[1..])); Thread.Sleep(1500); M($"CPU 전체 {a[1..]} ms 붙잡은 뒤"); }
                else { eng.Left.StallMs = int.Parse(a); Thread.Sleep(1500); M($"왼쪽 {a} ms 멈춘 뒤"); }
            }
            while (eng.Notes.TryDequeue(out var note)) Log.Write("  " + note);
            return 0;
        }
        catch (Exception ex) { Log.Write("error: " + ex); return 1; }
    }

    /// <summary>
    /// 켜져 있는 앱이 상황 변화에 제대로 대응하는지 본다(소리는 내지 않음). 결과 situation.txt.
    /// off 이름 초: 그 재생 장치를 잠깐 숨겨 모니터가 꺼진 것처럼 만들고, 기본 장치와 볼륨을 적은 뒤 되돌린다.
    /// vol 이름 값: 그 장치의 Windows 볼륨을 바꾼다. cancelshutdown: Windows 종료를 시작했다가 취소했을 때 오는 신호를 앱에 보낸다.
    /// </summary>
    public static int Situation(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "situation.txt");
        File.WriteAllText(Log.FilePath, "");
        void State(string what)
        {
            var id = Devices.DefaultRenderId();
            var all = Devices.List(DataFlow.Render);
            Log.Write($"{what}: 기본 장치 = {all.FirstOrDefault(d => d.ID == id)?.FriendlyName}; " +
                string.Join(", ", all.Where(d => d.FriendlyName.StartsWith("LG")).Select(d => $"{DevShort(d.FriendlyName)} {d.AudioEndpointVolume.MasterVolumeLevelScalar * 100:0}")));
        }
        State("처음");
        if (args[1] == "vol") { Devices.Find(DataFlow.Render, args[2])!.AudioEndpointVolume.MasterVolumeLevelScalar = int.Parse(args[3]) / 100f; State("바꾼 뒤"); return 0; }
        if (args[1] == "off")
        {
            var d = Devices.Find(DataFlow.Render, args[2])!; var id = d.ID;
            try
            {
                Log.Write("숨김 결과 " + Devices.SetVisible(id, false));
                for (int i = 0, n = int.Parse(args[3]); i < n; i += 4) { Thread.Sleep(4000); State($"숨기고 {i + 4}초"); }
            }
            finally { Log.Write("되돌림 결과 " + Devices.SetVisible(id, true)); }
            Thread.Sleep(7000); State("다시 나타나고 7초");
        }
        else
        {
            var pids = System.Diagnostics.Process.GetProcessesByName("MonitorSpeakers").Where(p => p.Id != Environment.ProcessId).Select(p => (uint)p.Id).ToHashSet();
            var hs = new List<IntPtr>();
            EnumWindows((h, _) => { GetWindowThreadProcessId(h, out var pid); if (pids.Contains(pid)) hs.Add(h); return true; }, 0);
            foreach (var h in hs) SendMessageTimeoutW(h, 0x11, 0, 0, 2, 5000, out _);  // WM_QUERYENDSESSION
            Thread.Sleep(1500); State("종료 신호 뒤");
            foreach (var h in hs) SendMessageTimeoutW(h, 0x16, 0, 0, 2, 5000, out _);  // WM_ENDSESSION, wParam 0 = 취소됨
            Thread.Sleep(5000); State("취소 신호 뒤 5초");
        }
        return 0;
    }
    static string DevShort(string n) { int i = n.IndexOf('('); return i > 0 ? n[..i] : n; }
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr l);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr r);

    /// <summary>폴더에 저장한 마이크 녹음을 지금 방식으로 다시 분석한다. 결과 analyze.txt.</summary>
    public static int AnalyzeDir(string[] args)
    {
        Log.FilePath = Path.Combine(AppContext.BaseDirectory, "analyze.txt");
        File.WriteAllText(Log.FilePath, "");
        foreach (var f in Directory.GetFiles(args[1], "*.f32").Order())
        {
            var sw = Stopwatch.StartNew(); var r = AutoSync.AnalyzeFile(f);
            Log.Write($"{Path.GetFileName(f)}: ok={r.Ok} {r.DeltaMs:+0.000;-0.000} ms (±{r.SpreadMs:0.00}, {r.Pairs}/6, x{r.Snr:0}) 크기 {r.LevelDb:+0.0;-0.0} (±{r.LevelSpreadDb:0.0}) {sw.ElapsedMilliseconds}ms {r.Message}");
        }
        return 0;
    }
}
