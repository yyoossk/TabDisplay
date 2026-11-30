using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace TabDisplay;

/// <summary>小さな窓に共通の作り</summary>
internal abstract class SmallForm : Form
{
    protected readonly FlowLayoutPanel Buttons = new() { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };

    protected SmallForm(string title, int w, int h)
    {
        Load += (_, _) => Theme.Apply(this);
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(w, h);
        MinimizeBox = false;
        Controls.Add(Buttons);
    }

    protected Button AddButton(string key, Action a)
    {
        var b = new Button { Text = L.T(key), AutoSize = true, Margin = new Padding(4) };
        b.Click += (_, _) => a();
        Buttons.Controls.Add(b);
        return b;
    }
}

/// <summary>つないだことのあるタブレットの一覧（締め出す・許可に戻す・消す）</summary>
internal sealed class TabletsForm : SmallForm
{
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false };
    private readonly Server _server;

    public TabletsForm(Server server) : base(L.T("tablets_title"), 640, 380)
    {
        _server = server;
        _list.Columns.Add(L.T("col_name"), 200);
        _list.Columns.Add(L.T("col_last"), 150);
        _list.Columns.Add(L.T("col_way"), 80);
        _list.Columns.Add(L.T("col_state"), 160);
        Controls.Add(_list);
        _list.BringToFront();
        AddButton("btn_close", Close);
        AddButton("btn_forget", () => Act(id => KnownTablets.Remove(id)));
        AddButton("btn_allow", () => Act(id => KnownTablets.SetBlocked(id, false)));
        AddButton("btn_block", () => Act(id =>
        {
            KnownTablets.SetBlocked(id, true);
            // つないでいれば、すぐ切る
            foreach (var s in _server.Sessions.Where(s => s.Id == id)) s.Close();
        }));
        Fill();
    }

    private void Act(Action<string> a)
    {
        if (_list.SelectedItems.Count == 0) return;
        a((string)_list.SelectedItems[0].Tag!);
        Fill();
    }

    private void Fill()
    {
        _list.Items.Clear();
        var now = _server.Sessions.Select(s => s.Id).ToHashSet();
        foreach (var e in KnownTablets.All())
        {
            var it = new ListViewItem(new[]
            {
                e.Name, e.LastSeen.ToString("yyyy-MM-dd HH:mm"), e.Usb ? "USB" : "Wi-Fi",
                e.Blocked ? L.T("state_blocked") : now.Contains(e.Id) ? L.T("state_connected") : L.T("state_allowed"),
            }) { Tag = e.Id };
            if (e.Blocked) it.ForeColor = Color.Firebrick;
            _list.Items.Add(it);
        }
    }
}

/// <summary>つないだ時間の記録</summary>
internal sealed class ConnLogForm : SmallForm
{
    public ConnLogForm() : base(L.T("connlog_title"), 720, 460)
    {
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
        list.Columns.Add(L.T("col_name"), 180);
        list.Columns.Add(L.T("col_start"), 140);
        list.Columns.Add(L.T("col_length"), 90);
        list.Columns.Add(L.T("col_way"), 70);
        list.Columns.Add(L.T("col_latency"), 100);
        var entries = ConnLog.Recent();
        foreach (var e in entries)
        {
            var len = e.End - e.Start;
            list.Items.Add(new ListViewItem(new[]
            {
                e.Name + (e.Guest ? " (" + L.T("guest") + ")" : ""), e.Start.ToString("MM-dd HH:mm"),
                len.TotalHours >= 1 ? $"{(int)len.TotalHours}:{len.Minutes:00}:{len.Seconds:00}" : $"{len.Minutes}:{len.Seconds:00}",
                e.Usb ? "USB" : "Wi-Fi", e.AvgLatencyMs > 0 ? e.AvgLatencyMs + " ms" : "-",
            }));
        }
        // 今月の合計（タブレットごと）
        var month = DateTime.Now.ToString("yyyy-MM");
        var sum = entries.Where(e => e.Start.ToString("yyyy-MM") == month)
            .GroupBy(e => e.Name)
            .Select(g => $"{g.Key}: {g.Sum(e => (e.End - e.Start).TotalHours):0.0} h");
        var summary = new Label
        {
            Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8),
            Text = L.T("connlog_month") + "  " + string.Join("   ", sum),
        };
        Controls.Add(list);
        Controls.Add(summary);
        list.BringToFront();
        AddButton("btn_close", Close);
    }
}

/// <summary>困ったとき：よくある困りごとと直し方</summary>
internal sealed class HelpForm : SmallForm
{
    public const int Count = 8;

    public HelpForm() : base(L.T("help_title"), 760, 460)
    {
        var split = new SplitContainer { Dock = DockStyle.Fill, SplitterDistance = 260 };
        var qs = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false };
        var answer = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font(Font.FontFamily, 10.5f) };
        for (int i = 1; i <= Count; i++) qs.Items.Add(L.T($"help_q{i}"));
        qs.SelectedIndexChanged += (_, _) =>
        {
            if (qs.SelectedIndex >= 0) answer.Text = L.T($"help_a{qs.SelectedIndex + 1}").Replace("\n", Environment.NewLine);
        };
        split.Panel1.Controls.Add(qs);
        split.Panel2.Controls.Add(answer);
        Controls.Add(split);
        split.BringToFront();
        AddButton("btn_close", Close);
        if (qs.Items.Count > 0) qs.SelectedIndex = 0;
    }
}

/// <summary>タブレットの設定をまとめて配る</summary>
internal sealed class DistributeForm : SmallForm
{
    public DistributeForm(Server server) : base(L.T("dist_title"), 560, 300)
    {
        var info = new Label { Dock = DockStyle.Fill, Padding = new Padding(12), Text = L.T("dist_help") };
        var pick = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        var sessions = server.Sessions;
        foreach (var s in sessions) pick.Items.Add(s.TabletName);
        if (pick.Items.Count > 0) pick.SelectedIndex = 0;
        Controls.Add(info);
        Controls.Add(pick);
        info.BringToFront();
        AddButton("btn_close", Close);
        AddButton("dist_stop", () =>
        {
            TabletSettings.Clear();
            MessageBox.Show(this, L.T("dist_stopped"), Text);
        });
        AddButton("dist_from_file", () =>
        {
            using var d = new OpenFileDialog { Filter = "JSON|*.json" };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            MessageBox.Show(this, L.T(TabletSettings.StoreFromFile(d.FileName, server) ? "dist_done" : "import_failed"), Text);
        });
        var from = AddButton("dist_from_tablet", () =>
        {
            if (pick.SelectedIndex < 0) return;
            TabletSettings.RequestFrom(sessions[pick.SelectedIndex]);
            MessageBox.Show(this, L.T("dist_done"), Text);
        });
        from.Enabled = sessions.Count > 0;
    }
}

/// <summary>Wi-Fi のタブレットを PC から呼ぶ（タブレットのアプリが開いていて、待っているとき）</summary>
internal static class TabletCaller
{
    public const int Port = 38503;

    public static void Call(AppSettings s)
    {
        try
        {
            var payload = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["app"] = "tabdisplay", ["call"] = Beacon.PcId(s.Token), ["n"] = Environment.MachineName,
            }.ToJsonString());
            using var u = new UdpClient { EnableBroadcast = true };
            for (int i = 0; i < 3; i++)
            {
                u.Send(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, Port));
                Thread.Sleep(150);
            }
        }
        catch (Exception e) { Log.Write("call: " + e.Message); }
    }
}
