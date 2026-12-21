namespace MonitorSpeakers;

/// <summary>두 모니터의 시간차를 귀로 맞추는 작은 창.</summary>
public sealed class SyncForm : Form
{
    readonly TrayApp app;
    readonly TrackBar bar;
    readonly Label value, stats;
    readonly CheckBox click;
    readonly ComboBox buffer;
    readonly System.Windows.Forms.Timer t = new() { Interval = 500 };

    public SyncForm(TrayApp app)
    {
        this.app = app;
        Text = "모니터 스피커 · 싱크 맞추기";
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("맑은 고딕", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(520, 330);
        ShowInTaskbar = true;

        var help = new Label
        {
            Text = "1. '딸깍 소리'를 켭니다.\n2. 딸깍이 한 번으로, 가운데에서 들릴 때까지 막대를 옮깁니다.\n    소리가 왼쪽에서 먼저 들리면 → 오른쪽으로, 오른쪽에서 먼저면 → 왼쪽으로.",
            Location = new Point(16, 12), Size = new Size(490, 70)
        };
        click = new CheckBox { Text = "딸깍 소리 (0.5초마다)", Location = new Point(16, 88), AutoSize = true };
        click.CheckedChanged += (_, _) => { if (app.CurrentEngine is { } e) e.TestClick = click.Checked; };

        bar = new TrackBar { Minimum = -100, Maximum = 100, TickFrequency = 10, Location = new Point(16, 120), Size = new Size(490, 45), Value = (int)Math.Round(Math.Clamp(app.Settings.SyncMs, -100, 100)) };
        bar.ValueChanged += (_, _) => SetSync(bar.Value);
        var lblL = new Label { Text = "오른쪽 늦춤", Location = new Point(16, 165), AutoSize = true, ForeColor = Color.DimGray };
        var lblR = new Label { Text = "왼쪽 늦춤", Location = new Point(430, 165), AutoSize = true, ForeColor = Color.DimGray };
        value = new Label { Location = new Point(150, 162), Size = new Size(220, 26), TextAlign = ContentAlignment.MiddleCenter, Font = new Font("맑은 고딕", 11f, FontStyle.Bold) };

        var minus = new Button { Text = "◀ 1ms", Location = new Point(16, 195), Size = new Size(90, 32) };
        minus.Click += (_, _) => bar.Value = Math.Max(bar.Minimum, bar.Value - 1);
        var zero = new Button { Text = "0으로", Location = new Point(215, 195), Size = new Size(90, 32) };
        zero.Click += (_, _) => bar.Value = 0;
        var plus = new Button { Text = "1ms ▶", Location = new Point(416, 195), Size = new Size(90, 32) };
        plus.Click += (_, _) => bar.Value = Math.Min(bar.Maximum, bar.Value + 1);

        var bl = new Label { Text = "소리가 끊기면 버퍼를 늘리세요:", Location = new Point(16, 243), AutoSize = true };
        buffer = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(250, 240), Size = new Size(120, 28) };
        foreach (var v in new[] { 15, 25, 40, 60, 100 }) buffer.Items.Add($"{v} ms");
        buffer.SelectedItem = $"{(int)app.Settings.BufferMs} ms";
        if (buffer.SelectedIndex < 0) buffer.SelectedIndex = 1;
        buffer.SelectedIndexChanged += (_, _) => { app.Settings.BufferMs = int.Parse(((string)buffer.SelectedItem!).Split(' ')[0]); app.ApplyLive(); };

        stats = new Label { Location = new Point(16, 280), Size = new Size(490, 40), ForeColor = Color.DimGray, Font = new Font("맑은 고딕", 8.5f) };

        Controls.AddRange([help, click, bar, lblL, lblR, value, minus, zero, plus, bl, buffer, stats]);
        UpdateValue();
        t.Tick += (_, _) => UpdateStats();
        t.Start();
        FormClosing += (_, _) => { click.Checked = false; if (app.CurrentEngine is { } e) e.TestClick = false; t.Stop(); };
    }

    void SetSync(int ms)
    {
        app.Settings.SyncMs = ms;
        app.ApplyLive();
        UpdateValue();
    }

    void UpdateValue()
    {
        int v = bar.Value;
        value.Text = v == 0 ? "맞춤 없음 (0 ms)" : v > 0 ? $"왼쪽 모니터 {v} ms 늦춤" : $"오른쪽 모니터 {-v} ms 늦춤";
    }

    void UpdateStats()
    {
        var e = app.CurrentEngine;
        if (e == null) { stats.Text = "엔진이 동작하지 않습니다. 트레이 아이콘의 상태를 확인하세요."; return; }
        if (click.Checked) e.TestClick = true;
        stats.Text = $"버퍼  왼쪽 {e.Left.FillMs:0}ms · 오른쪽 {e.Right.FillMs:0}ms   " +
                     $"속도 보정 {e.Left.Adjust * 100:+0.000;-0.000}% / {e.Right.Adjust * 100:+0.000;-0.000}%   " +
                     $"끊김 {e.Left.Underruns + e.Right.Underruns}회";
    }
}
