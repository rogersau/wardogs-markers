namespace WardogsMarkers;

internal sealed class MainForm : Form
{
    private readonly ListBox recordings = new() { Dock = DockStyle.Fill, SelectionMode = SelectionMode.MultiExtended, HorizontalScrollbar = true };
    private readonly ListView timeline = new() { View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true, HideSelection = false, ShowItemToolTips = true };
    private readonly ProgressBar progress = new() { Dock = DockStyle.Fill };
    private readonly Label status = new() { Text = "Add recordings or drop video files here.", Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ComboBox speed = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 185 };
    private EventSelection selection = new();
    private readonly Button pickEvents;
    private readonly CheckBox dark = new() { Text = "Dark mode", AutoSize = true, Margin = new(12, 8, 4, 0) };
    private readonly Dictionary<string, ScanResult> results = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Control> idle = [];
    private readonly Button stop;
    private CancellationTokenSource? job;
    private bool closing;

    public MainForm(string[] args)
    {
        Text = "Wardogs Markers";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Font = new Font("Segoe UI", 10);
        Size = new(1100, 780);
        MinimumSize = new(820, 650);
        AutoScaleMode = AutoScaleMode.Dpi;
        AllowDrop = true;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(14), ColumnCount = 1, RowCount = 9 };
        Controls.Add(layout);
        foreach (int h in new[] { 38, 0, 48, 48, 22, 48, 0, 46, 32 })
            layout.RowStyles.Add(h == 0 ? new RowStyle(SizeType.Percent, layout.RowStyles.Count == 1 ? 28 : 72) : new RowStyle(SizeType.Absolute, h));
        layout.Controls.Add(new Label { Text = "Recordings", Font = new(Font, FontStyle.Bold), AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        layout.Controls.Add(recordings, 0, 1);
        var queue = Bar();
        layout.Controls.Add(queue, 0, 2);
        Add(queue, "Add files…", (_, _) =>
        {
            using var d = new OpenFileDialog { Multiselect = true, Filter = "Recordings|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.m4v;*.ts|All files|*.*" };
            if (d.ShowDialog(this) == DialogResult.OK) AddFiles(d.FileNames);
        });
        Add(queue, "Remove selected", (_, _) =>
        {
            foreach (string path in recordings.SelectedItems.Cast<string>().ToArray()) { recordings.Items.Remove(path); results.Remove(path); }
            RefreshTimeline();
        });
        Add(queue, "Reset", (_, _) => { recordings.Items.Clear(); results.Clear(); RefreshTimeline(); progress.Value = 0; });
        Add(queue, "Import Steam events…", async (_, _) => await ImportSteam());
        queue.Controls.Add(dark);
        dark.CheckedChanged += (_, _) => Theme(this);
        var actions = Bar();
        layout.Controls.Add(actions, 0, 3);
        speed.Items.AddRange(["Fast · 1 fps", "Adaptive · 3–6 fps", "Detailed · 6 fps"]);
        speed.SelectedIndex = 1;
        speed.AccessibleName = "Scan speed";
        actions.Controls.Add(speed);
        idle.Add(speed);
        Add(actions, "Scan recordings", async (_, _) => await Scan(null));
        Add(actions, "Scan + create highlights…", async (_, _) => { if (Folder() is string dir) await Scan(dir); });
        stop = Add(actions, "Stop", (_, _) => { job?.Cancel(); status.Text = "Stopping…"; }, false);
        stop.Enabled = false;
        layout.Controls.Add(progress, 0, 4);
        var heading = Bar();
        heading.Controls.Add(new Label { Text = "Event timeline", Font = new(Font, FontStyle.Bold), AutoSize = true, Margin = new(4, 11, 14, 0) });
        layout.Controls.Add(heading, 0, 5);
        foreach (var (name, width) in new[] { ("Recording", 270), ("Start", 140), ("End", 140), ("Cash", 95), ("XP", 85), ("Source", 100) })
            timeline.Columns.Add(name, width);
        timeline.Resize += (_, _) =>
        {
            int timeWidth = TextRenderer.MeasureText("00:00:00.000", timeline.Font).Width + 20;
            timeline.Columns[1].Width = timeline.Columns[2].Width = timeWidth;
            timeline.Columns[0].Width = Math.Max(180, timeline.ClientSize.Width - timeline.Columns.Cast<ColumnHeader>().Skip(1).Sum(c => c.Width) - 24);
        };
        layout.Controls.Add(timeline, 0, 6);
        var exports = Bar();
        layout.Controls.Add(exports, 0, 7);
        Add(exports, "Export CSV…", (_, _) =>
        {
            if (results.Count == 0) return;
            using var d = new SaveFileDialog { Filter = "Timeline CSV|*.csv", FileName = "wardogs_timeline.csv" };
            if (d.ShowDialog(this) == DialogResult.OK) FileAction(() => Export.Csv(d.FileName, SelectedResults()));
        });
        Add(exports, "Export editor markers…", (_, _) =>
        {
            if (results.Count == 0 || Folder() is not string dir) return;
            FileAction(() => { foreach (var s in SelectedResults()) Export.Srt(Path.Combine(dir, Program.Stem(s.Video.Path, Paths()) + ".srt"), s); });
        });
        Add(exports, "Create highlights…", async (_, _) =>
        {
            if (results.Count == 0 || Folder() is not string dir) return;
            await Work(async token => { foreach (var s in SelectedResults()) await MakeReel(s, dir, token); });
        });
        pickEvents = Add(heading, "Event types · Kills…", (_, _) =>
        {
            using var picker = new EventPicker(selection, results.Values.SelectMany(r => r.Events));
            if (dark.Checked) Theme(picker);
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            selection = picker.Selection;
            pickEvents!.Text = $"Event types · {selection.Summary}…";
            RefreshTimeline();
        });
        Add(heading, "Session money…", (_,_) =>
        {
            var scans = Paths().Where(results.ContainsKey).Select(file => results[file]).ToArray();
            if (scans.Length == 0) { status.Text = "Scan a recording to view its wallet balance."; return; }
            using var money = new MoneyTimeline(scans,recordings.SelectedItem as string);
            if (dark.Checked) Theme(money);
            money.ShowDialog(this);
        });
        layout.Controls.Add(status, 0, 8);
        DragEnter += (_, e) => e.Effect = job == null && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (job == null && e.Data?.GetData(DataFormats.FileDrop) is string[] files) AddFiles(files); };
        FormClosing += (_, e) => { if (job != null) { closing = true; e.Cancel = true; job.Cancel(); } };
        AddFiles(args);
    }

    private FlowLayoutPanel Bar() => new() { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
    private Button Add(FlowLayoutPanel bar, string name, EventHandler handler, bool lockWhileBusy = true)
    {
        var button = new Button { Text = name, AutoSize = true, Height = 32, Padding = new(5, 0, 5, 0) };
        button.Click += handler;
        bar.Controls.Add(button);
        if (lockWhileBusy) idle.Add(button);
        return button;
    }
    private void Theme(Control c)
    {
        bool field = c is ListBox or ListView or ComboBox;
        c.BackColor = dark.Checked ? (field ? Color.FromArgb(31, 34, 38) : Color.FromArgb(48, 51, 55)) : (field ? SystemColors.Window : SystemColors.Control);
        c.ForeColor = dark.Checked ? Color.WhiteSmoke : SystemColors.ControlText;
        foreach (Control child in c.Controls) Theme(child);
    }
    private void AddFiles(IEnumerable<string> files)
    {
        foreach (string path in files.Where(File.Exists).Select(Path.GetFullPath))
            if (!Paths().Contains(path, StringComparer.OrdinalIgnoreCase)) recordings.Items.Add(path);
    }
    private string[] Paths() => recordings.Items.Cast<string>().ToArray();
    private ScanResult Filter(ScanResult s) => selection.Apply(s);
    private IEnumerable<ScanResult> SelectedResults() => Paths().Where(results.ContainsKey).Select(p => Filter(results[p]));
    private string? Folder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Choose output folder", UseDescriptionForTitle = true };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
    }
    private void FileAction(Action action)
    {
        try { action(); status.Text = "Export complete."; }
        catch (Exception e) { MessageBox.Show(this, e.Message, Text); }
    }
    private void RefreshTimeline(string? hide = null)
    {
        timeline.BeginUpdate();
        timeline.Items.Clear();
        timeline.Groups.Clear();
        foreach (var s in SelectedResults().Where(s => s.Video.Path != hide))
            foreach (var e in s.Events) AppendEvent(s.Video.Path, e);
        timeline.EndUpdate();
        status.Text = $"Recordings {recordings.Items.Count} · {timeline.Items.Count} shown of {results.Values.Sum(s => s.Events.Count)} events";
    }
    private void AppendEvent(string path, HudEvent e) => AppendRow(path, e.Start, Export.Timestamp(e.End), e.First.Label, e.Cash, e.Xp, e.Source);
    private void AppendRow(string path, double start, string end, string type, string cash, string xp, string source)
    {
        string key = type.ToUpperInvariant();
        var group = timeline.Groups[key];
        if (group == null)
        {
            group = new ListViewGroup(key, $"{Catalogue.Group(type)} · {type}");
            group.CollapsedState = ListViewGroupCollapsedState.Expanded;
            int position = 0;
            while (position < timeline.Groups.Count && string.Compare(timeline.Groups[position].Header, group.Header, StringComparison.OrdinalIgnoreCase) < 0) position++;
            timeline.Groups.Insert(position, group);
        }
        timeline.Items.Add(new ListViewItem([Path.GetFileName(path), Export.Timestamp(start), end, cash, xp, source], group) { ToolTipText = path + Environment.NewLine + type });
        group.Header = $"{Catalogue.Group(type)} · {type} ({group.Items.Count})";
    }
    private async Task Work(Func<CancellationToken, Task> task)
    {
        if (job != null) return;
        job = new();
        foreach (var c in idle) c.Enabled = false;
        stop.Enabled = true;
        try { await task(job.Token); status.Text = $"Complete · {timeline.Items.Count} shown of {results.Values.Sum(s => s.Events.Count)} events"; }
        catch (OperationCanceledException) { RefreshTimeline(); status.Text = "Stopped. Completed recordings are available for export."; }
        catch (Exception e) { RefreshTimeline(); status.Text = e.Message; MessageBox.Show(this, e.Message, Text); }
        finally
        {
            job.Dispose(); job = null;
            stop.Enabled = false;
            foreach (var c in idle) c.Enabled = true;
            if (closing) Close();
        }
    }
    private async Task ImportSteam()
    {
        if (recordings.SelectedItems.Count != 1) { status.Text = "Select the recording that matches the Steam timeline."; return; }
        string file = (string)recordings.SelectedItems[0]!;
        using var open = new OpenFileDialog { Title = "Choose the matching Steam timeline", Filter = "Steam timeline|*.json" };
        if (open.ShowDialog(this) != DialogResult.OK) return;
        using var align = new Form
        {
            Text = "Align Steam events",
            ClientSize = new(450, 130),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false,
            MinimizeBox = false
        };
        var seconds = new NumericUpDown { Minimum = -999999, Maximum = 999999, DecimalPlaces = 3, Width = 135, Location = new(15, 76) };
        align.Controls.Add(new Label
        {
            Text = "Seconds to add to each Steam event time. Use zero when the recording and Steam timeline start together.",
            Location = new(15, 14),
            Size = new(420, 54)
        });
        align.Controls.Add(seconds);
        var ok = new Button { Text = "Import", DialogResult = DialogResult.OK, Location = new(340, 73), AutoSize = true };
        align.Controls.Add(ok); align.AcceptButton = ok;
        if (align.ShowDialog(this) != DialogResult.OK) return;
        await Work(async token =>
        {
            var v = await Media.Probe(file, token);
            var scan = results.GetValueOrDefault(file) ?? new ScanResult(v, [], 0, 0, "Steam");
            var events = SteamEvents.Read(open.FileName, v, (double)seconds.Value);
            if (events.Count == 0) throw new InvalidDataException("No titled Steam events fall within this recording at that offset.");
            results[file] = SteamEvents.Combine(scan, events);
            RefreshTimeline();
        });
    }
    private async Task MakeReel(ScanResult s, string dir, CancellationToken token)
    {
        status.Text = "Creating highlights · " + Path.GetFileName(s.Video.Path);
        await Export.Reel(Program.ReelPath(dir, Program.Stem(s.Video.Path, Paths()), Paths()), s, token);
    }
    private async Task Scan(string? dir)
    {
        var paths = Paths();
        if (paths.Length == 0) { status.Text = "Add a recording to scan."; return; }
        int fps = new[] { 1, 3, 6 }[speed.SelectedIndex];
        await Work(async token =>
        {
            var errors = new List<string>();
            for (int i = 0; i < paths.Length; i++)
            {
                string file = paths[i];
                token.ThrowIfCancellationRequested();
                string prefix = $"{i + 1}/{paths.Length} · {Path.GetFileName(file)}";
                RefreshTimeline(file);
                status.Text = prefix;
                progress.Value = 0;
                try
                {
                    int shown = 0;
                    var report = new Progress<ScanUpdate>(u =>
                    {
                        if (u.Restarted)
                        {
                            RefreshTimeline(file);
                            shown = 0;
                        }
                        foreach (var row in u.Added)
                            if (selection.Includes(row.Label))
                            {
                                AppendRow(file, row.Time, "", row.Label, "", "", "HUD");
                                shown++;
                            }
                        status.Text = $"{prefix} · {Export.Timestamp(u.Time)} · {shown} shown of {u.Count} detections";
                        progress.Value = Math.Clamp((int)(100 * u.Time / u.Duration), 0, 100);
                    });
                    var v = await Media.Probe(file, token);
                    var s = await Task.Run(() => Scanner.Scan(v, fps, report, token), token);
                    if (results.TryGetValue(file, out var previous)) s = SteamEvents.Combine(s, previous.Events.Where(e => e.Source == SteamEvents.Source));
                    results[file] = s;
                    RefreshTimeline();
                    progress.Value = 100;
                    if (dir != null) await MakeReel(Filter(s), dir, token);
                }
                catch (Exception e) when (!token.IsCancellationRequested) { errors.Add(Path.GetFileName(file) + " · " + e.Message); }
            }
            if (errors.Count > 0) throw new IOException(string.Join(Environment.NewLine, errors));
        });
    }
}
