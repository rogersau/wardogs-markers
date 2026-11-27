using System.Reflection;

namespace WardogsScanner;

internal static class Catalogue
{
    private static readonly Dictionary<string, string> Families = new(StringComparer.OrdinalIgnoreCase);
    public static readonly string[] Groups;
    public static readonly string[] OcrLabels;
    static Catalogue()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("WardogsScanner.events.txt")!;
        using var reader = new StreamReader(stream);
        var groups = new List<string>();
        string group = "Other";
        while (reader.ReadLine() is string line)
        {
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('[')) { group = line.Trim('[', ']'); groups.Add(group); }
            else Families.Add(line, group);
        }
        OcrLabels = Families.Keys.ToArray();
        Groups = groups.ToArray();
        Families["Killed"] = Families["Double Kill"] = "Kills";
        Families["Killed by"] = "Combat";
        Families["Revived"] = "Medical";
    }

    public static IEnumerable<string> Types => Families.Keys;
    public static string Group(string label) => Families.GetValueOrDefault(label, "Other");
}

internal sealed class EventSelection
{
    private readonly HashSet<string> groups = new(StringComparer.OrdinalIgnoreCase) { "Kills" };
    private readonly Dictionary<string, bool> choices = new(StringComparer.OrdinalIgnoreCase);
    public bool Includes(string type) => choices.GetValueOrDefault(type, groups.Contains(Catalogue.Group(type)));
    public void SetGroup(string group, bool selected)
    {
        foreach (var type in choices.Keys.Where(t => Catalogue.Group(t).Equals(group, StringComparison.OrdinalIgnoreCase)).ToArray())
            choices.Remove(type);
        if (selected) groups.Add(group); else groups.Remove(group);
    }
    public void SetType(string type, bool selected)
    {
        if (groups.Contains(Catalogue.Group(type)) == selected) choices.Remove(type);
        else choices[type] = selected;
    }
    public void Preset(string preset)
    {
        groups.Clear();
        choices.Clear();
        if (preset == "All") groups.UnionWith(Catalogue.Groups);
        if (preset == "Kills") groups.Add("Kills");
    }
    public EventSelection Copy()
    {
        var copy = new EventSelection();
        copy.groups.Clear();
        copy.groups.UnionWith(groups);
        foreach (var pair in choices) copy.choices.Add(pair.Key, pair.Value);
        return copy;
    }
    public string Summary => choices.Count > 0 ? "Custom selection" : groups.Count switch
    {
        0 => "No events",
        1 => groups.First(),
        2 => string.Join(" + ", Catalogue.Groups.Where(groups.Contains)),
        _ when groups.Count == Catalogue.Groups.Length => "All events",
        _ => $"{groups.Count} groups"
    };
    public ScanResult Apply(ScanResult s) => s with { Events = s.Events.Where(e => Includes(e.First.Label)).ToList() };
}

internal sealed class EventPicker : Form
{
    public EventSelection Selection { get; }
    private readonly TreeView tree = new() { Dock = DockStyle.Fill, CheckBoxes = true, HideSelection = false };
    private bool syncing;
    public EventPicker(EventSelection selection, IEnumerable<HudEvent> events)
    {
        Selection = selection.Copy();
        Text = "Choose event types";
        Size = new(490, 610);
        MinimumSize = new(455, 400);
        StartPosition = FormStartPosition.CenterParent;
        var counts = events.GroupBy(e => e.First.Label, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var types = Catalogue.Types.Union(counts.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var group in Catalogue.Groups)
        {
            var parent = tree.Nodes.Add(group);
            parent.Tag = group;
            foreach (var type in types.Where(type => Catalogue.Group(type) == group))
            {
                int count = counts.GetValueOrDefault(type);
                var child = parent.Nodes.Add(count > 0 ? $"{type}  ({count})" : type);
                child.Tag = type;
            }
        }
        tree.AfterCheck += (_, e) =>
        {
            if (syncing || e.Node?.Tag is not string tag) return;
            if (e.Node.Parent == null) Selection.SetGroup(tag, e.Node.Checked);
            else Selection.SetType(tag, e.Node.Checked);
            Sync();
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1, Padding = new(10) };
        layout.RowStyles.Add(new(SizeType.Absolute, 42));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Absolute, 44));
        var presets = new FlowLayoutPanel { Dock = DockStyle.Fill };
        foreach (var (caption, value) in new[] { ("Kills only", "Kills"), ("All events", "All"), ("Clear", "None") })
        {
            var b = new Button { Text = caption, AutoSize = true };
            b.Click += (_, _) => { Selection.Preset(value); Sync(); };
            presets.Controls.Add(b);
        }
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var ok = new Button { Text = "Apply", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        actions.Controls.AddRange([ok, cancel]);
        AcceptButton = ok; CancelButton = cancel;
        layout.Controls.Add(presets, 0, 0); layout.Controls.Add(tree, 0, 1); layout.Controls.Add(actions, 0, 2);
        Controls.Add(layout); Sync();
    }
    private void Sync()
    {
        syncing = true;
        tree.BeginUpdate();
        foreach (TreeNode parent in tree.Nodes)
        {
            int selected = 0;
            foreach (TreeNode child in parent.Nodes)
            {
                child.Checked = Selection.Includes((string)child.Tag!);
                if (child.Checked) selected++;
            }
            parent.Checked = selected == parent.Nodes.Count;
            parent.Text = $"{parent.Tag}  ({selected}/{parent.Nodes.Count})";
        }
        tree.EndUpdate();
        syncing = false;
    }
}
