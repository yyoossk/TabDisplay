using System.Drawing.Drawing2D;
using System.Text.Json.Nodes;

namespace TabDisplay;

/// <summary>
/// タブレットの設定をまとめて配る。あるタブレットの設定（またはタブレットで書き出したファイル）を PC に預け、
/// つないでいる全部のタブレットと、あとでつないだタブレットに配る。
/// </summary>
internal static class TabletSettings
{
    private static string FilePath => Path.Combine(AppSettings.Dir, "tablet-settings.json");

    private static (long v, string json)? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var j = JsonNode.Parse(File.ReadAllText(FilePath));
            return ((long?)j?["v"] ?? 0, (string?)j?["settings"] ?? "");
        }
        catch { return null; }
    }

    public static bool HasStored => Load() != null;

    /// <summary>配る設定を預ける（版は今の時刻）。つないでいるタブレットにすぐ配る</summary>
    public static void Store(string json, Server server)
    {
        if (json.Length == 0) return;
        try
        {
            var v = DateTime.UtcNow.Ticks;
            Directory.CreateDirectory(AppSettings.Dir);
            File.WriteAllText(FilePath, new JsonObject { ["v"] = v, ["settings"] = json }.ToJsonString());
            Log.Write($"tablet settings stored v{v}");
            foreach (var s in server.Sessions) SendIfNewer(s);
        }
        catch (Exception e) { Log.Write("tablet settings: " + e.Message); }
    }

    public static bool StoreFromFile(string path, Server server)
    {
        try
        {
            var text = File.ReadAllText(path);
            var j = JsonNode.Parse(text);
            if ((string?)j?["app"] != "tabdisplay" || j?["settings"] == null) return false;
            Store(text, server);
            return true;
        }
        catch { return false; }
    }

    public static void Clear()
    {
        try { File.Delete(FilePath); } catch { }
    }

    public static void SendIfNewer(Session s)
    {
        if (s.GuestUntil != null) return;
        var st = Load();
        if (st == null) return;
        if (KnownTablets.SettingsVersionOf(s.Id) >= st.Value.v) return;
        s.Send(Protocol.Pack(Protocol.P_SETTINGS, new JsonObject { ["v"] = st.Value.v, ["settings"] = st.Value.json }));
    }

    /// <summary>このタブレットの今の設定を送ってもらう（届いたら Store で配る）</summary>
    public static void RequestFrom(Session s) => s.Send(Protocol.Pack(Protocol.P_GETSET, Array.Empty<byte>()));
}

/// <summary>
/// 画面に書き込み（注釈ペン）。タブレットで描いた線を、PC の画面のタブレット側にも重ねて出す。
/// 線はクリックを通す透明な窓に描くので、下のソフトの操作のじゃまにならない。
/// </summary>
internal static class Annotation
{
    private static readonly Dictionary<string, AnnotationForm> Forms = new();
    private static readonly object Lock = new();

    public static void Handle(Session s, JsonNode? j)
    {
        var a = (string?)j?["a"] ?? "";
        var t = s.LastTarget;
        if (t == null) return;
        AnnotationForm? f;
        lock (Lock)
        {
            Forms.TryGetValue(s.Id, out f);
            if (f == null && a == "stroke")
            {
                f = AnnotationForm.Start(new Rectangle(t.X, t.Y, t.Width, t.Height));
                Forms[s.Id] = f;
            }
        }
        if (f == null) return;
        switch (a)
        {
            case "stroke":
            {
                var pts = j!["pts"]?.AsArray().Select(n => (float)(double)n!).ToArray() ?? Array.Empty<float>();
                var color = ColorTranslator.FromHtml((string?)j["c"] ?? "#FF1744");
                var width = (float)((double?)j["w"] ?? 0.004);
                f.AddStroke(pts, color, width);
                break;
            }
            case "clear":
                f.ClearStrokes();
                break;
            case "end":
                lock (Lock) Forms.Remove(s.Id);
                f.Finish();
                break;
        }
    }

    public static void EndFor(Session s) => Handle(s, new JsonObject { ["a"] = "end" });
}

public class AnnotationForm : Form
{
    private readonly List<(PointF[] pts, Color c, float w)> _strokes = new();
    private readonly Rectangle _area;

    private AnnotationForm(Rectangle area)
    {
        _area = area;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = area;
        BackColor = Color.Magenta;
        TransparencyKey = Color.Magenta;
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // クリックを通す・前に出ても入力を奪わない・Alt+Tab に出さない
            cp.ExStyle |= 0x20 /*TRANSPARENT*/ | 0x80000 /*LAYERED*/ | 0x80 /*TOOLWINDOW*/ | 0x08000000 /*NOACTIVATE*/;
            return cp;
        }
    }

    public static AnnotationForm Start(Rectangle area)
    {
        AnnotationForm? f = null;
        var ready = new ManualResetEventSlim();
        var th = new Thread(() =>
        {
            f = new AnnotationForm(area);
            f.Load += (_, _) => ready.Set();
            Application.Run(f);
        }) { IsBackground = true, Name = "annotation" };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        ready.Wait(3000);
        return f!;
    }

    public void AddStroke(float[] pts, Color c, float w)
    {
        if (pts.Length < 4) return;
        var list = new PointF[pts.Length / 2];
        for (int i = 0; i < list.Length; i++)
            list[i] = new PointF(pts[i * 2] * _area.Width, pts[i * 2 + 1] * _area.Height);
        var width = Math.Max(2f, w * Math.Max(_area.Width, _area.Height));
        try { BeginInvoke(() => { _strokes.Add((list, c, width)); Invalidate(); }); } catch { }
    }

    public void ClearStrokes()
    {
        try { BeginInvoke(() => { _strokes.Clear(); Invalidate(); }); } catch { }
    }

    public void Finish()
    {
        try { BeginInvoke(Close); } catch { }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        foreach (var (pts, c, w) in _strokes)
        {
            // 透明色（マゼンタ）とまざらないよう、ふちを少し濃くした線にする
            using var pen = new Pen(c, w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            if (pts.Length == 1) e.Graphics.FillEllipse(new SolidBrush(c), pts[0].X - w / 2, pts[0].Y - w / 2, w, w);
            else e.Graphics.DrawLines(pen, pts);
        }
    }
}
