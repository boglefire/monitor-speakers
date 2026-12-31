using NAudio.CoreAudioApi;

namespace MonitorSpeakers;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--selftest") return SelfTest.Run(args);
        if (args.Length >= 1 && args[0] == "--selftest-single") return SelfTest.RunSingle(args);
        if (args.Length >= 1 && args[0] == "--probe") return SelfTest.LiveProbe(args);
        if (args.Length >= 1 && args[0] == "--autosync") return SelfTest.AutoSyncTest(args);
        if (args.Length >= 1 && args[0] == "--latency") return SelfTest.Latency(args);
        if (args.Length >= 1 && args[0] == "--stability") return SelfTest.Stability(args);
        if (args.Length >= 2 && args[0] == "--drift") return SelfTest.Drift(args);
        if (args.Length >= 2 && args[0] == "--repeat") return SelfTest.Repeat(args);
        if (args.Length >= 2 && args[0] == "--steps") return SelfTest.Steps(args);
        if (args.Length >= 1 && args[0] == "--split") return SelfTest.Split(args);
        if (args.Length >= 1 && args[0] == "--cable") return SelfTest.CableDelay(args);
        if (args.Length >= 1 && args[0] == "--latency-matrix") return SelfTest.LatencyMatrix(args);
        if (args.Length >= 2 && args[0] == "--starts") return SelfTest.Starts(args);
        if (args.Length >= 2 && args[0] == "--hold") return SelfTest.Hold(args);
        if (args.Length >= 2 && args[0] == "--watch") return SelfTest.Watch(args);
        if (args.Length >= 2 && args[0] == "--glitch") return SelfTest.Glitch(args);
        if (args.Length >= 2 && args[0] == "--situation") return SelfTest.Situation(args);
        if (args.Length >= 2 && args[0] == "--analyze") return SelfTest.AnalyzeDir(args);
        if (args.Length >= 1 && args[0] == "--load") return SelfTest.Load(args);
        if (args.Length >= 1 && args[0] == "--list") return SelfTest.ListDevices();

        using var mutex = new Mutex(true, @"Local\MonitorSpeakers.Single", out bool first);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MonitorSpeakers.Show");
        using var quitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MonitorSpeakers.Quit");
        bool quit = args.Length >= 1 && args[0] == "--quit";
        if (!first) { (quit ? quitEvent : showEvent).Set(); return 0; }
        if (quit) return 0; // 켜져 있지 않으면 할 일 없음

        ApplicationConfiguration.Initialize();
        var app = new TrayApp();
        // 두 번째 실행 시 싱크 창을 띄운다
        var ctx = SynchronizationContext.Current!;
        var waiter = new Thread(() => { while (showEvent.WaitOne()) ctx.Post(_ => app.ShowSync(), null); }) { IsBackground = true };
        waiter.Start();
        // --quit 으로 실행하면 켜져 있는 앱을 메뉴의 '종료'와 똑같이 끈다(기본 장치를 왼쪽 스피커로 되돌림)
        var quitter = new Thread(() => { if (quitEvent.WaitOne()) ctx.Post(_ => app.Quit(), null); }) { IsBackground = true };
        quitter.Start();
        Application.Run(app);
        return 0;
    }
}
