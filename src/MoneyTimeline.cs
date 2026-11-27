using System.Drawing.Drawing2D;
using System.Globalization;

namespace WardogsMarkers;

internal sealed class MoneyTimeline : Form
{
    private readonly ScanResult[] scans;
    private readonly ComboBox recordings = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Recording" };
    private readonly Label summary = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly BalanceChart chart = new() { Dock = DockStyle.Fill, AccessibleName = "Wallet balance over recording time" };
    private readonly ListView changes = new() { View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true, MultiSelect = false, HideSelection = false };
    private readonly Button export = new() { Text = "Export money CSV…", AutoSize = true };

    public MoneyTimeline(ScanResult[] scans, string? selected)
    {
        this.scans = scans;
        Text = "Session money";
        Size = new(860, 640);
        MinimumSize = new(640, 460);
        StartPosition = FormStartPosition.CenterParent;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new(12) };
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Absolute, 44));
        layout.RowStyles.Add(new(SizeType.Percent, 44));
        layout.RowStyles.Add(new(SizeType.Percent, 56));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        Controls.Add(layout);
        foreach (var (title, width) in new[] { ("First seen", 150), ("Last seen", 150), ("Wallet balance", 150), ("Change", 125), ("Since opening", 150) })
            changes.Columns.Add(title, width);
        layout.Controls.Add(recordings, 0, 0); layout.Controls.Add(summary, 0, 1);
        layout.Controls.Add(chart, 0, 2); layout.Controls.Add(changes, 0, 3); layout.Controls.Add(export, 0, 4);
        recordings.Items.AddRange(scans.Select(s => s.Video.Path).ToArray());
        recordings.SelectedIndexChanged += (_, _) => ShowRecording();
        changes.SelectedIndexChanged += (_, _) =>
        {
            chart.Selection = changes.SelectedIndices.Count == 0 ? -1 : changes.SelectedIndices[0];
            chart.Invalidate();
        };
        chart.Picked += i => { changes.Items[i].Selected = true; changes.EnsureVisible(i); };
        export.Click += (_, _) =>
        {
            var s = scans[recordings.SelectedIndex];
            using var dialog = new SaveFileDialog { Filter = "Wallet timeline CSV|*.csv", FileName = Path.GetFileNameWithoutExtension(s.Video.Path) + "_money.csv" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try { Export.MoneyCsv(dialog.FileName, s); }
            catch (Exception e) { MessageBox.Show(this, e.Message, Text); }
        };
        recordings.SelectedIndex = Math.Max(0, Array.FindIndex(scans, s => s.Video.Path == selected));
    }

    internal static string Dollars(long value) => value.ToString("'$'#,0;'−$'#,0;'$'0", CultureInfo.InvariantCulture);
    private static string Change(long value) => value == 0 ? "$0" : (value > 0 ? "+" : "−") + Dollars(Math.Abs(value));

    private void ShowRecording()
    {
        var scan = scans[recordings.SelectedIndex];
        var points = scan.Money;
        changes.BeginUpdate();
        changes.Items.Clear();
        long opening = points.Count > 0 ? points[0].Balance : 0;
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            changes.Items.Add(new ListViewItem([Export.Timestamp(p.Time),Export.Timestamp(p.LastSeen),Dollars(p.Balance),
                i==0 ? "—" : Change(p.Balance-points[i-1].Balance),Change(p.Balance-opening)]));
        }
        changes.EndUpdate();
        summary.Text = points.Count == 0 ? "No confirmed wallet balance in this recording." :
            $"First observed   {Dollars(opening)}       Last observed   {Dollars(points[^1].Balance)}       Net change   {Change(points[^1].Balance - opening)}";
        export.Enabled = points.Count > 0;
        chart.ShowScan(scan);
    }
}

internal sealed class BalanceChart : Control
{
    private ScanResult? scan;
    [System.ComponentModel.DefaultValue(-1)]
    internal int Selection { get; set; } = -1;
    public event Action<int>? Picked;
    public BalanceChart() { DoubleBuffered = true; ResizeRedraw = true; }
    public void ShowScan(ScanResult value) { scan = value; Selection = -1; Invalidate(); }
    private Rectangle Plot => Rectangle.FromLTRB(TextRenderer.MeasureText("$999,999,999", Font).Width + 5, 12, ClientSize.Width - 20, ClientSize.Height - Font.Height - 10);
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (scan == null || scan.Money.Count == 0) return;
        var bounds = Plot;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var points = scan.Money;
        long bottom = points.Min(p => p.Balance), top = points.Max(p => p.Balance);
        float X(double t) => bounds.Left + (float)(t / scan.Video.Duration * bounds.Width);
        float Y(long b) => top == bottom ? bounds.Top + bounds.Height / 2 : bounds.Bottom - (float)((b - bottom) / (double)(top - bottom) * bounds.Height);
        var g = e.Graphics;
        using var grid = new Pen(Color.FromArgb(65, ForeColor));
        using var line = new Pen(BackColor.GetBrightness() < 0.45 ? Color.LightSkyBlue : Color.SteelBlue, 2);
        foreach (long level in new[] { bottom, top }.Distinct())
        {
            float y = Y(level);
            g.DrawLine(grid, bounds.Left, y, bounds.Right, y);
            TextRenderer.DrawText(g, MoneyTimeline.Dollars(level), Font, new Rectangle(0, (int)y - Font.Height / 2, bounds.Left - 4, Font.Height + 4),
                ForeColor, TextFormatFlags.Right | TextFormatFlags.NoPadding);
        }
        TextRenderer.DrawText(g, "0:00", Font, new Point(bounds.Left, bounds.Bottom + 3), ForeColor);
        var duration = Export.Timestamp(scan.Video.Duration)[..8];
        TextRenderer.DrawText(g, duration, Font, new Rectangle(bounds.Left, bounds.Bottom + 3, bounds.Width, Font.Height + 3), ForeColor, TextFormatFlags.Right);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            float x = X(p.Time), y = Y(p.Balance);
            g.DrawLine(line, x, y, Math.Max(x + 1, X(p.LastSeen)), y);
            if (i > 0 && p.Time - points[i - 1].LastSeen <= 3)
            {
                var prev = points[i - 1];
                g.DrawLine(line, X(prev.LastSeen), Y(prev.Balance), x, Y(prev.Balance));
                g.DrawLine(line, x, Y(prev.Balance), x, y);
            }
        }
        if (Selection >= 0 && Selection < points.Count)
        {
            float x = X(points[Selection].Time);
            g.DrawLine(grid, x, bounds.Top, x, bounds.Bottom);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (scan == null || scan.Money.Count == 0 || !Plot.Contains(e.Location)) return;
        double t = (e.X - Plot.Left) / (double)Plot.Width * scan.Video.Duration;
        double Distance(BalancePoint p) => Math.Max(0, Math.Max(p.Time - t, t - p.LastSeen));
        int closest = 0;
        for (int i = 1; i < scan.Money.Count; i++)
            if (Distance(scan.Money[i]) < Distance(scan.Money[closest])) closest = i;
        Picked?.Invoke(closest);
    }
}
