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
        if (args.Length >= 1 && args[0] == "--list") return SelfTest.ListDevices();

        using var mutex = new Mutex(true, @"Local\MonitorSpeakers.Single", out bool first);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MonitorSpeakers.Show");
        if (!first) { showEvent.Set(); return 0; }

        ApplicationConfiguration.Initialize();
        var app = new TrayApp();
        // 두 번째 실행 시 싱크 창을 띄운다
        var ctx = SynchronizationContext.Current!;
        var waiter = new Thread(() => { while (showEvent.WaitOne()) ctx.Post(_ => app.ShowSync(), null); }) { IsBackground = true };
        waiter.Start();
        Application.Run(app);
        return 0;
    }
}
