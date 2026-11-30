using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json.Nodes;

namespace TabDisplay;

/// <summary>
/// タブレットからの接続を待つ（Wi-Fi も USB も同じ口。USB は adb reverse で 127.0.0.1 から来る）。
/// タブレットは同時に 4 台まで。画面の並べ替え（仮想ディスプレイの枚数・解像度）は 1 本の作業スレッドで順番に行う。
/// </summary>
public sealed class Server : IDisposable
{
    public const int MaxTablets = 4;

    private readonly AppSettings _settings;
    private TcpListener? _listener;
    private readonly List<Session> _sessions = new();
    private readonly object _lock = new();
    private Beacon? _beacon;

    // 画面の並べ替えの依頼
    private readonly AutoResetEvent _layoutEvent = new(false);
    private volatile bool _fullLayout;
    private readonly ConcurrentQueue<Session> _partial = new();
    private ShowMode _lastMode;
    private volatile bool _disposed;

    public event Action<string>? Status;
    public event Action<string>? Stats;
    public event Action<bool>? ConnectedChanged;
    /// <summary>タブレットでコピーされた文字</summary>
    public event Action<string>? ClipReceived;
    /// <summary>タブレットから届いたファイル（保存した場所）</summary>
    public event Action<string>? FileReceived;

    internal void RaiseClip(string s) => ClipReceived?.Invoke(s);
    internal void RaiseFile(string path) => FileReceived?.Invoke(path);

    /// <summary>カメラ・マイクを使うタブレット（いちばん先につないだもの）に、オン／オフを知らせる</summary>
    public void ApplyDevices()
    {
        var list = Snapshot();
        for (int i = 0; i < list.Count; i++) list[i].SetDevices(i == 0);
    }

    /// <summary>ミニ画面などで、通知をほしがっているタブレットがある</summary>
    public bool AnyWantsNotify => Snapshot().Any(s => s.WantsNotify);

    private bool _asleep;
    private volatile bool _locked;
    private string _lastFgProcess = "";

    /// <summary>PC をロックした／解いた（ロック中はタブレットの画面を隠す）</summary>
    public void SetLocked(bool on)
    {
        if (!_settings.HideOnLock && on) return;
        _locked = on;
        foreach (var s in Snapshot()) s.SendSleep(on);
        if (!on) _asleep = false;
    }

    /// <summary>前に出ているソフトに合わせて画質を切り替える（決まりがあるソフトだけ）</summary>
    private void AppQualityTick(List<Session> list)
    {
        if (list.Count == 0 || _settings.AppQualityRules.Count == 0) return;
        var name = Win.ProcessOf(Win.GetForegroundWindow());
        if (name.Length == 0 || name == _lastFgProcess) return;
        _lastFgProcess = name;
        QualityMode? q = null;
        foreach (var rule in _settings.AppQualityRules)
        {
            var kv = rule.Split('=', 2);
            if (kv.Length != 2 || !kv[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            q = kv[1].Trim().ToLowerInvariant() switch { "text" => QualityMode.Text, "motion" => QualityMode.Motion, _ => null };
        }
        foreach (var s in list)
        {
            if (s.AppQuality == q) continue;
            s.AppQuality = q;
            if (s.QualityFromTablet == null)
            {
                Log.Write($"{s.TabletName}: app {name} -> quality {q?.ToString() ?? "default"}");
                RequestLayout(s);
            }
        }
    }

    /// <summary>PC が使われていない間は、タブレットの画面を消す</summary>
    private void SleepTick(List<Session> list)
    {
        if (list.Count == 0) { _asleep = false; return; }
        var idle = Idle.Time;
        if (!_asleep && _settings.SleepMinutes > 0 && idle.TotalMinutes >= _settings.SleepMinutes)
        {
            _asleep = true;
            foreach (var s in list) s.SendSleep(true);
        }
        else if (_asleep && !_locked && idle.TotalSeconds < 3)
        {
            _asleep = false;
            foreach (var s in list) s.SendSleep(false);
        }
    }

    /// <summary>PC の通知を全部のタブレットへ</summary>
    public void BroadcastNotify(string app, string title, string body)
    {
        foreach (var s in Snapshot()) s.SendNotify(app, title, body);
    }

    /// <summary>PC でコピーした文字を、つないでいる全部のタブレットへ</summary>
    public void BroadcastClip(string text)
    {
        foreach (var s in Snapshot()) s.SendClip(text);
    }

    /// <summary>ファイルを全部のタブレットへ送る。送り先がなければ false</summary>
    public bool SendFiles(IEnumerable<string> paths)
    {
        var list = Snapshot();
        if (list.Count == 0) return false;
        var files = paths.Where(File.Exists).ToList();
        foreach (var s in list) s.SendFiles(files);
        return files.Count > 0;
    }

    public bool Connected { get { lock (_lock) return _sessions.Count > 0; } }
    public bool Listening => _listener != null;
    internal AppSettings Settings => _settings;

    public Server(AppSettings settings) => _settings = settings;

    public bool Start()
    {
        try
        {
            _listener = new TcpListener(IPAddress.Any, _settings.Port);
            _listener.Start();
            new Thread(AcceptLoop) { IsBackground = true, Name = "accept" }.Start();
            try
            {
                _web = new TcpListener(IPAddress.Any, WebServer.Port);
                _web.Start();
                new Thread(WebAcceptLoop) { IsBackground = true, Name = "web-accept" }.Start();
            }
            catch (Exception e) { Log.Write("web listen: " + e.Message); _web = null; }
            new Thread(LayoutLoop) { IsBackground = true, Name = "layout" }.Start();
            new Thread(StatsLoop) { IsBackground = true, Name = "stats" }.Start();
            _beacon = new Beacon(_settings);
            return true;
        }
        catch (Exception e)
        {
            Log.Write("listen: " + e.Message);
            return false;
        }
    }

    private void AcceptLoop()
    {
        while (_listener != null)
        {
            TcpClient c;
            try { c = _listener.AcceptTcpClient(); }
            catch { break; }
            new Thread(() => Handle(c)) { IsBackground = true, Name = "session" }.Start();
        }
    }

    private TcpListener? _web;

    /// <summary>ブラウザーからの接続（ページか WebSocket）</summary>
    private void WebAcceptLoop()
    {
        while (_web != null)
        {
            TcpClient c;
            try { c = _web.AcceptTcpClient(); }
            catch { break; }
            new Thread(() =>
            {
                try
                {
                    c.NoDelay = true;
                    c.ReceiveTimeout = 10000;
                    var ws = WebServer.Accept(c);
                    if (ws == null) { c.Close(); return; }
                    Handle(c, ws);
                }
                catch (Exception e)
                {
                    Log.Write("web: " + e.Message);
                    try { c.Close(); } catch { }
                }
            }) { IsBackground = true, Name = "web-session" }.Start();
        }
    }

    private void Handle(TcpClient c, Stream? already = null)
    {
        Session? s = null;
        try
        {
            c.NoDelay = true;
            c.SendBufferSize = 1024 * 1024;
            c.ReceiveTimeout = 5000;
            Stream stream;
            if (already != null)
            {
                stream = already;
            }
            else
            {
                // 通信は全部暗号化する（TLS）。タブレットは証明書の指紋で本物の PC か確かめる
                var ssl = new SslStream(c.GetStream(), false);
                ssl.AuthenticateAsServer(CertStore.Cert, false, SslProtocols.Tls12 | SslProtocols.Tls13, false);
                stream = ssl;
            }
            var (type, data) = Protocol.Read(stream);
            if (type != Protocol.T_HELLO) return;
            var hello = Protocol.Json(data);
            var guestUntil = GuestPass.Expiry((string?)hello["token"]);
            if ((string?)hello["token"] != _settings.Token && guestUntil == null)
            {
                Log.Write("token mismatch from " + c.Client.RemoteEndPoint);
                stream.Write(Protocol.Pack(Protocol.P_ERROR, new JsonObject { ["e"] = "token" }));
                return;
            }
            // PIN（設定したときだけ）
            if (_settings.Pin.Length > 0 && (string?)hello["pin"] != _settings.Pin)
            {
                Log.Write("pin mismatch from " + c.Client.RemoteEndPoint);
                stream.Write(Protocol.Pack(Protocol.P_ERROR, new JsonObject { ["e"] = "pin" }));
                return;
            }
            // 締め出したタブレット
            var helloId = (string?)hello["id"] ?? "";
            if (helloId.Length > 0 && KnownTablets.IsBlocked(helloId))
            {
                Log.Write("blocked tablet " + helloId);
                stream.Write(Protocol.Pack(Protocol.P_ERROR, new JsonObject { ["e"] = "blocked" }));
                return;
            }
            c.ReceiveTimeout = 0;

            s = new Session(this, c, stream, hello);
            s.GuestUntil = guestUntil;
            if (guestUntil == null) KnownTablets.Seen(s.Id, s.TabletName, s.IsUsb);
            List<Session> replaced;
            lock (_lock)
            {
                // 同じタブレットのつなぎ直しなら古いほうを閉じる。多すぎたらいちばん古いものを閉じる
                replaced = _sessions.Where(x => x.Id == s.Id).ToList();
                foreach (var r in replaced) _sessions.Remove(r);
                if (_sessions.Count >= MaxTablets)
                {
                    replaced.Add(_sessions[0]);
                    _sessions.RemoveAt(0);
                }
                _sessions.Add(s);
            }
            foreach (var r in replaced) r.Close();
            ConnectedChanged?.Invoke(true);
            RequestLayout(null);
            ApplyDevices();
            s.Run();
        }
        catch (Exception e)
        {
            Log.Write("session: " + e.Message);
        }
        finally
        {
            try { c.Close(); } catch { }
            if (s != null)
            {
                s.Close();
                // つないだ時間の記録
                if ((DateTime.Now - s.StartedAt).TotalSeconds >= 3)
                    ConnLog.Add(new ConnLog.Entry
                    {
                        Name = s.TabletName, Start = s.StartedAt, End = DateTime.Now, Usb = s.IsUsb,
                        AvgLatencyMs = s.AvgLatency, Guest = s.GuestUntil != null,
                    });
                bool removed;
                int left;
                lock (_lock)
                {
                    removed = _sessions.Remove(s);
                    left = _sessions.Count;
                }
                try { Annotation.EndFor(s); } catch { }
                s.StopCapture();
                s.StopAudio();
                s.StopDevices();
                if (removed)
                {
                    // 「広げる」のとき：タブレット側の窓を覚えて、PC のメイン画面へ戻す（画面が消える前に）
                    var t = s.LastTarget;
                    if (t != null && _settings.Mode == ShowMode.Extend && !s.InputOnly)
                    {
                        try { WindowKeeper.OnDisconnect(s.Id, t, _settings.RememberWindows, _settings.RescueWindows); }
                        catch (Exception e) { Log.Write("windows: " + e.Message); }
                    }
                    RequestLayout(null);
                    ApplyDevices();
                    if (left == 0)
                    {
                        ConnectedChanged?.Invoke(false);
                        RaiseStatus("st_disconnected");
                    }
                }
            }
        }
    }

    /// <summary>表示のしかた・回転などの設定を変えたとき</summary>
    public void ApplySettings()
    {
        foreach (var s in Snapshot()) s.UpdateAudio();
        RequestLayout(null);
    }

    public void Disconnect()
    {
        foreach (var s in Snapshot()) s.Close();
    }

    /// <summary>つないでいるタブレット（画面に出す用）</summary>
    internal List<Session> Sessions => Snapshot();

    private List<Session> Snapshot()
    {
        lock (_lock) return _sessions.ToList();
    }

    // ---------- 画面の並べ替え ----------

    /// <summary>only = そのタブレットだけ（回したとき・画質を変えたとき）。null = 全部</summary>
    internal void RequestLayout(Session? only)
    {
        if (only == null) _fullLayout = true;
        else _partial.Enqueue(only);
        _layoutEvent.Set();
    }

    private void LayoutLoop()
    {
        while (!_disposed)
        {
            _layoutEvent.WaitOne();
            if (_disposed) break;
            try
            {
                if (_fullLayout)
                {
                    _fullLayout = false;
                    while (_partial.TryDequeue(out _)) { }
                    LayoutAll();
                }
                else
                {
                    while (_partial.TryDequeue(out var s)) LayoutOne(s);
                }
            }
            catch (Exception e)
            {
                Log.Write("layout: " + e);
            }
        }
    }

    private void LayoutAll()
    {
        var everyone = Snapshot().Where(s => !s.Closed).ToList();
        foreach (var s in everyone) s.StopCapture();
        var mode = _settings.Mode;

        // 入力専用（ペンタブレットとして使う）タブレットには映さず、PC の主画面に入力を当てる
        var primaryForInput = Displays.Primary();
        foreach (var s in everyone.Where(x => x.InputOnly))
            if (primaryForInput != null) s.SetInputOnly(primaryForInput);
        var list = everyone.Where(x => !x.InputOnly).ToList();

        if (_lastMode == ShowMode.TabletOnly && (mode != ShowMode.TabletOnly || list.Count == 0))
            Displays.RestoreIfNeeded();
        _lastMode = mode;

        if (list.Count == 0)
        {
            VirtualDisplay.Disable();
            return;
        }

        // 2 台以上を 1 つの大きな画面に：横に並べた大きさの仮想ディスプレイを 1 枚作り、左から順に分けて映す
        if (mode == ShowMode.Span && list.Count >= 2 && VirtualDisplay.IsInstalled)
        {
            RaiseStatus("st_preparing");
            var parts = list.Select(x => { var (w, h) = (x.TabW, x.TabH); if (h > w) (w, h) = (h, w); return (w: Even(w), h: Even(h)); }).ToList();
            int total = parts.Sum(x => x.w), height = parts.Max(x => x.h);
            var ds = VirtualDisplay.EnableMany(new[] { (total, height) }, _settings.Fps);
            var d = ds?.FirstOrDefault();
            if (d == null)
            {
                foreach (var x in list) x.SetOff("no_driver");
                RaiseStatus("st_vdd_failed");
                return;
            }
            Displays.PlaceVirtuals(new[] { d.DeviceName }, _settings.Side);
            if (_settings.AutoDpi) DpiScale.Set(d.DeviceName, DpiScale.PercentForTablet(list[0].Dpi));
            d = VirtualDisplay.Refetch(new[] { d.DeviceName })?.FirstOrDefault() ?? d;
            int off = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var (w, h) = parts[i];
                var target = d with { X = d.X + off, Width = w, Height = Math.Min(h, d.Height) };
                list[i].VirtualName = d.DeviceName;
                list[i].StartCapture(target, w, target.Height, off, 0, region: true);
                off += w;
            }
            return;
        }

        switch (mode)
        {
            case ShowMode.PcOnly:
                VirtualDisplay.Disable();
                foreach (var s in list)
                {
                    s.SetOff("pc_only");
                    RaiseStatus("st_pc_only", s.TabletName);
                }
                return;

            case ShowMode.Duplicate:
            {
                VirtualDisplay.Disable();
                var p = Displays.Primary();
                if (p == null) return;
                foreach (var s in list)
                {
                    var (w, h) = FitInto(p.Width, p.Height, s.TabW, s.TabH);
                    s.StartCapture(p, w, h);
                }
                return;
            }

            case ShowMode.Region:
                VirtualDisplay.Disable();
                foreach (var s in list) StartRegion(s);
                return;

            default: // 広げる・タブレットのみ
            {
                if (!VirtualDisplay.IsInstalled)
                {
                    foreach (var s in list) s.SetOff("no_driver");
                    RaiseStatus("st_no_driver");
                    return;
                }
                RaiseStatus("st_preparing");
                var sizes = list.Select(s => s.WantedSize()).ToList();
                var displays = VirtualDisplay.EnableMany(sizes, _settings.Fps);
                if (displays == null)
                {
                    foreach (var s in list) s.SetOff("no_driver");
                    RaiseStatus("st_vdd_failed");
                    return;
                }
                var names = displays.Select(d => d.DeviceName).ToList();
                if (mode == ShowMode.TabletOnly)
                {
                    Displays.MakeOnlyDisplay(names);
                    Thread.Sleep(500);
                }
                else
                {
                    Displays.PlaceVirtuals(names, _settings.Side);
                }
                for (int i = 0; i < list.Count; i++)
                {
                    if (_settings.AutoDpi) DpiScale.Set(names[i], DpiScale.PercentForTablet(list[i].Dpi));
                    list[i].VirtualName = names[i];
                }
                displays = VirtualDisplay.Refetch(names) ?? displays;
                for (int i = 0; i < list.Count; i++)
                    list[i].StartCapture(displays[i], Even(displays[i].Width), Even(displays[i].Height));
                // つないだら開くソフト（そのタブレットの画面で、最大化して開く）
                foreach (var s in list.Where(x => !x.AppsLaunched && x.VirtualName != null))
                {
                    s.AppsLaunched = true;
                    var name = s.VirtualName!;
                    foreach (var app in _settings.LaunchApps.Where(a => a.Trim().Length > 0))
                        Task.Run(() => Win.LaunchOn(app, name));
                }
                return;
            }
        }
    }

    /// <summary>1 台だけ直す（回したとき・画質の自動調整）。ほかのタブレットは止めない</summary>
    private void LayoutOne(Session s)
    {
        if (s.Closed || s.InputOnly) return;
        if (_settings.Mode == ShowMode.Span) { RequestLayout(null); return; }
        switch (_settings.Mode)
        {
            case ShowMode.Region:
                StartRegion(s);
                return;
            case ShowMode.Duplicate:
            {
                var p = Displays.Primary();
                if (p == null) return;
                var (w, h) = FitInto(p.Width, p.Height, s.TabW, s.TabH);
                s.StartCapture(p, w, h); // 新しいほうが動き出してから古いほうを止める
                return;
            }
            case ShowMode.Extend:
            case ShowMode.TabletOnly:
            {
                var name = s.VirtualName;
                if (name == null) { RequestLayout(null); return; }
                var (w, h) = s.WantedSize();
                // 解像度は縦横とも最初から用意してあるので、切り替えるだけ（ドライバーの再起動なし）
                Displays.SetMode(name, w, h, _settings.Fps);
                if (_settings.Mode == ShowMode.Extend)
                    Displays.PlaceVirtuals(Displays.FindVirtuals().Select(x => x.DeviceName).ToList(), _settings.Side);
                var d = VirtualDisplay.Refetch(new[] { name })?.FirstOrDefault();
                if (d == null) { RequestLayout(null); return; }
                s.StartCapture(d, Even(d.Width), Even(d.Height));
                return;
            }
        }
    }

    // ---------- 一部だけ映す ----------

    private IntPtr _regionHwnd;
    private Rectangle? _lastRegion;

    /// <summary>映す範囲（ウィンドウなら今の位置）と、それがある画面</summary>
    private (DisplayInfo monitor, Rectangle rect)? ResolveRegion()
    {
        Rectangle? r = null;
        var title = _settings.RegionWindowTitle;
        if (!string.IsNullOrEmpty(title))
        {
            if (_regionHwnd == IntPtr.Zero || !Win.IsWindow(_regionHwnd) || Win.Title(_regionHwnd) != title)
            {
                var all = Win.List();
                _regionHwnd = (all.FirstOrDefault(w => w.Title == title) ?? all.FirstOrDefault(w => w.Title.Contains(title)))?.Handle ?? IntPtr.Zero;
            }
            if (_regionHwnd != IntPtr.Zero) r = Win.Bounds(_regionHwnd);
        }
        else if (_settings.RegionRect.Length == 4)
        {
            var a = _settings.RegionRect;
            r = new Rectangle(a[0], a[1], a[2], a[3]);
        }
        if (r == null) return null;
        var rect = r.Value;
        var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        var mons = Displays.Attached();
        var mon = mons.FirstOrDefault(m => new Rectangle(m.X, m.Y, m.Width, m.Height).Contains(center)) ?? mons.FirstOrDefault();
        if (mon == null) return null;
        // 画面からはみ出す分は切る。大きさは偶数・64 以上
        rect.Intersect(new Rectangle(mon.X, mon.Y, mon.Width, mon.Height));
        if (rect.Width < 64 || rect.Height < 64) return null;
        rect.Width &= ~1;
        rect.Height &= ~1;
        return (mon, rect);
    }

    private void StartRegion(Session s)
    {
        var reg = ResolveRegion();
        _lastRegion = reg?.rect;
        if (reg == null)
        {
            s.SetOff("no_region");
            RaiseStatus("st_no_region");
            return;
        }
        var (mon, rect) = reg.Value;
        // 入力の当て先は、映している範囲そのもの
        var target = mon with { X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height };
        var (w, h) = FitInto(rect.Width, rect.Height, s.TabW, s.TabH);
        s.StartCapture(target, w, h, rect.X - mon.X, rect.Y - mon.Y, region: true);
    }

    internal static int Even(int v) => Math.Max(2, v & ~1);

    /// <summary>(sw, sh) を (bw, bh) の箱（向きは画面に合わせる）に入るように縮める</summary>
    private static (int, int) FitInto(int sw, int sh, int bw, int bh)
    {
        if ((sw >= sh) != (bw >= bh)) (bw, bh) = (bh, bw);
        double s = Math.Min(1.0, Math.Min((double)bw / sw, (double)bh / sh));
        return (Even((int)(sw * s)), Even((int)(sh * s)));
    }

    // ---------- 表示 ----------

    private void StatsLoop()
    {
        while (!_disposed)
        {
            Thread.Sleep(1000);
            var list = Snapshot();
            // 一部だけ映す（ウィンドウ）：ウィンドウが動いたり大きさが変わったら映し直す
            if (_settings.Mode == ShowMode.Region && !string.IsNullOrEmpty(_settings.RegionWindowTitle) && list.Count > 0)
            {
                try
                {
                    var now = ResolveRegion()?.rect;
                    if (now != _lastRegion) RequestLayout(null);
                }
                catch { }
            }
            var sb = new StringBuilder();
            SleepTick(list);
            AppQualityTick(list);
            // 使用時間・通信量の記録（つないでいる間）
            if (list.Count > 0)
            {
                long bytes = 0;
                foreach (var x in list)
                {
                    var now = Interlocked.Read(ref x.BytesSent);
                    bytes += now - x.BytesCounted;
                    x.BytesCounted = now;
                }
                Usage.Add(1, bytes);
            }
            foreach (var s in list)
            {
                s.AdaptTick();
                if (s.Fps == 0 && s.Lat == 0) continue;
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(s.TabletName).Append(": ")
                  .Append(string.Format(L.T("stats_fmt"), s.Fps, s.Lat, s.Rtt))
                  .Append($" / {s.CurrentMbps} Mbps");
            }
            Stats?.Invoke(sb.ToString());
        }
    }

    internal void RaiseStatus(string key, params object[] args) =>
        Status?.Invoke(args.Length == 0 ? L.T(key) : string.Format(L.T(key), args));

    public void Dispose()
    {
        _disposed = true;
        _layoutEvent.Set();
        _beacon?.Dispose();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        try { _web?.Stop(); } catch { }
        _web = null;
        foreach (var s in Snapshot())
        {
            s.Close();
            s.StopCapture();
            s.StopAudio();
        }
    }
}

/// <summary>つながっているタブレット 1 台分</summary>
internal sealed class Session
{
    private readonly Server _server;
    private readonly AppSettings _settings;
    private readonly TcpClient _client;
    private readonly Stream _stream;
    private readonly object _writeLock = new();
    private readonly object _capLock = new();
    private volatile bool _closed;

    public string Id { get; }
    public string TabletName { get; }
    public int TabW { get; private set; }
    public int TabH { get; private set; }
    public int Dpi { get; }
    /// <summary>このタブレット用の仮想ディスプレイの名前（広げる・タブレットのみのとき）</summary>
    public volatile string? VirtualName;
    public bool Closed => _closed;
    /// <summary>入力専用（映像なし・ペンタブレットとして使う）</summary>
    public volatile bool InputOnly;
    /// <summary>通知がほしい（ミニ画面）</summary>
    public bool WantsNotify;
    private bool _devicesOn;
    /// <summary>タブレットが H.265 を再生できる</summary>
    public bool CanHevc;
    /// <summary>コントラスト（1.0 = そのまま）。タブレットの設定</summary>
    public double Contrast = 1.0;
    /// <summary>ゲスト用 QR でつないだときの期限</summary>
    public DateTime? GuestUntil;
    /// <summary>回線が細いときに下げる解像度の割合（1.0 / 0.75 / 0.5）</summary>
    public double ResScale = 1.0;
    private long _resChangedAt, _resTroubleTicks, _resGoodSince;
    /// <summary>タブレットで大きな矢印を出す（絵には矢印を入れず、位置だけ送る）</summary>
    public volatile bool BigCursor;
    /// <summary>色の見分けを助ける（0 なし / 1 赤 / 2 緑 / 3 青）</summary>
    public int Cvd;
    /// <summary>遅れ最優先モード</summary>
    public bool LowLatency;
    /// <summary>前に出ているソフトに合わせた画質（null = 決まりなし）</summary>
    public QualityMode? AppQuality;
    public readonly DateTime StartedAt = DateTime.Now;
    public bool IsUsb;
    /// <summary>タブレットの電池（-1 = 分からない）</summary>
    public volatile int Battery = -1;
    public volatile bool Charging;
    private long _latSum, _latCount;
    public int AvgLatency => _latCount == 0 ? 0 : (int)(_latSum / _latCount);
    /// <summary>省電力モード（タブレットの電池が少ない・熱いとき、タブレットで「はい」を選んだら）</summary>
    public volatile bool PowerSave;
    /// <summary>タブレットから選んだ画質の方針（null = PC の設定のまま）</summary>
    public QualityMode? QualityFromTablet;
    /// <summary>最後に映していた画面（外したときに窓を戻すため）</summary>
    public DisplayInfo? LastTarget;
    private bool _windowsRestored;
    private int FpsNow => PowerSave ? Math.Min(_settings.Fps, 30) : _settings.Fps;
    private int MaxMbps => PowerSave ? Math.Max(2, _settings.BitrateMbps / 2) : _settings.BitrateMbps;
    /// <summary>つないだら開くソフトをもう開いたか</summary>
    public bool AppsLaunched;
    // 画質の方針（自動のとき）
    private volatile bool _autoText;
    private int _lowFpsTicks, _highFpsTicks;
    private long _lastProfileChange;

    // 映像
    private volatile Capture? _capture;
    private volatile DisplayInfo? _target;
    private readonly BlockingCollection<byte[]> _queue = new(new ConcurrentQueue<byte[]>());
    private volatile bool _dropUntilKey;

    // 統計と画質の自動調整
    public int Fps, Lat, Rtt;
    public int CurrentMbps;
    /// <summary>送った量（使用記録のため）</summary>
    public long BytesSent;
    public long BytesCounted;
    private int _drops;
    private long _lastRateChange;
    private long _lastTrouble;

    // 音
    private Action<byte[]>? _audioSink;

    public Session(Server server, TcpClient client, Stream stream, JsonObject hello)
    {
        _server = server;
        _settings = server.Settings;
        _client = client;
        _stream = stream;
        TabletName = (string?)hello["name"] ?? "Tablet";
        Id = (string?)hello["id"] ?? Guid.NewGuid().ToString();
        IsUsb = client.Client.RemoteEndPoint is System.Net.IPEndPoint ep && System.Net.IPAddress.IsLoopback(ep.Address);
        TabW = Server.Even((int?)hello["w"] ?? 1920);
        TabH = Server.Even((int?)hello["h"] ?? 1080);
        Dpi = (int?)hello["dpi"] ?? 160;
        InputOnly = (bool?)hello["inputOnly"] ?? false;
        CanHevc = (bool?)hello["hevc"] ?? false;
        Contrast = (double?)hello["contrast"] ?? 1.0;
        BigCursor = (bool?)hello["bigCursor"] ?? false;
        Cvd = (int?)hello["cvd"] ?? 0;
        LowLatency = (bool?)hello["lowLatency"] ?? false;
        WantsNotify = (bool?)hello["notify"] ?? false;
        CurrentMbps = _settings.BitrateMbps;
        _lastRateChange = Environment.TickCount64;
        Log.Write($"tablet {TabletName} {TabW}x{TabH} dpi {Dpi} from {client.Client.RemoteEndPoint}");
    }

    /// <summary>仮想ディスプレイにしてほしい大きさ（回転に合わせないときは横長のまま）</summary>
    public (int w, int h) WantedSize()
    {
        int w = TabW, h = TabH;
        if (!_settings.FollowRotation && h > w) (w, h) = (h, w);
        return (w, h);
    }

    public void Run()
    {
        _server.RaiseStatus("st_connected", TabletName);
        new Thread(SendLoop) { IsBackground = true, Name = "send", Priority = ThreadPriority.AboveNormal }.Start();
        UpdateAudio();
        if (BigCursor) StartCursorLoop();
        // PC を起こすための情報（Wake-on-LAN）
        Send(Protocol.Pack(Protocol.P_PCINFO, new JsonObject
        {
            ["name"] = Environment.MachineName,
            ["macs"] = new JsonArray(NetInfo.Macs().Select(m => (JsonNode)m).ToArray()),
        }));
        // 配った設定がまだ届いていなければ送る（ゲストには送らない）
        if (GuestUntil == null) TabletSettings.SendIfNewer(this);

        while (!_closed)
        {
            var (type, data) = Protocol.Read(_stream);
            switch (type)
            {
                case Protocol.T_INPUT:
                {
                    var j = Protocol.Json(data);
                    var k = (string?)j["k"];
                    // 窓の行き来（タブレットのボタンから）
                    if (k == "win_to_pc" || k == "win_to_tab")
                    {
                        var fg = Win.GetForegroundWindow();
                        var dest = k == "win_to_pc"
                            ? Screen.PrimaryScreen
                            : Screen.AllScreens.FirstOrDefault(x => x.DeviceName == _target?.DeviceName);
                        if (fg != IntPtr.Zero && dest != null) Win.MoveTo(fg, dest);
                        break;
                    }
                    InputInjector.Handle(_target, j);
                    break;
                }
                case Protocol.T_SETTINGS:
                {
                    // 「このタブレットの設定を配る」で届いた設定
                    var j = Protocol.Json(data);
                    TabletSettings.Store((string?)j["settings"] ?? "", _server);
                    break;
                }
                case Protocol.T_SETTINGS_OK:
                {
                    var j = Protocol.Json(data);
                    KnownTablets.SetSettingsVersion(Id, (long?)j["v"] ?? 0);
                    Log.Write($"{TabletName}: settings v{(long?)j["v"]} applied");
                    break;
                }
                case Protocol.T_ANNOT:
                    Annotation.Handle(this, Protocol.Json(data));
                    break;
                case Protocol.T_SIZE:
                {
                    var j = Protocol.Json(data);
                    var w = Server.Even((int?)j["w"] ?? TabW);
                    var h = Server.Even((int?)j["h"] ?? TabH);
                    if (w != TabW || h != TabH)
                    {
                        TabW = w;
                        TabH = h;
                        Log.Write($"{TabletName} rotated: {w}x{h}");
                        // 回転に合わせない設定なら、PC 側はそのまま（タブレット側で縦横比を保って表示する）
                        if (_settings.FollowRotation || _settings.Mode == ShowMode.Duplicate)
                            _server.RequestLayout(this);
                    }
                    break;
                }
                case Protocol.T_PING:
                {
                    var j = Protocol.Json(data);
                    Send(Protocol.Pack(Protocol.P_PONG, new JsonObject
                    {
                        ["tab"] = (long?)j["tab"] ?? 0,
                        ["pc"] = Clock.NowUs(),
                    }));
                    break;
                }
                case Protocol.T_IDR:
                    _capture?.RequestKeyFrame();
                    break;
                case Protocol.T_STATS:
                {
                    var j = Protocol.Json(data);
                    Fps = (int?)j["fps"] ?? 0;
                    Lat = (int?)j["lat"] ?? 0;
                    Rtt = (int?)j["rtt"] ?? 0;
                    if (Lat > 0) { _latSum += Lat; _latCount++; }
                    if (j["bat"] != null) { Battery = (int?)j["bat"] ?? -1; Charging = (bool?)j["chg"] ?? false; }
                    // ゲストの期限が来たら切る
                    if (GuestUntil != null && DateTime.Now > GuestUntil)
                    {
                        Log.Write($"guest {TabletName}: expired");
                        Send(Protocol.Pack(Protocol.P_ERROR, new JsonObject { ["e"] = "guest_expired" }));
                        Close();
                    }
                    break;
                }
                case Protocol.T_OPTS:
                {
                    var j = Protocol.Json(data);
                    var io = (bool?)j["inputOnly"] ?? InputOnly;
                    if (io != InputOnly)
                    {
                        InputOnly = io;
                        _server.RequestLayout(null); // 仮想ディスプレイの枚数が変わる
                    }
                    // 省電力モード・タブレットから選んだ画質
                    var restart = false;
                    if (j["power"] != null)
                    {
                        var ps = (bool?)j["power"] ?? false;
                        if (ps != PowerSave) { PowerSave = ps; restart = true; Log.Write($"{TabletName}: power save {ps}"); }
                    }
                    if (j["quality"] != null)
                    {
                        QualityMode? q = (string?)j["quality"] switch
                        {
                            "text" => QualityMode.Text,
                            "motion" => QualityMode.Motion,
                            "auto" => QualityMode.Auto,
                            _ => null,
                        };
                        if (q != QualityFromTablet) { QualityFromTablet = q; restart = true; }
                    }
                    if (j["bigCursor"] != null && (bool?)j["bigCursor"] != BigCursor)
                    {
                        BigCursor = (bool?)j["bigCursor"] ?? false;
                        restart = true;
                        if (BigCursor) StartCursorLoop();
                    }
                    if (j["cvd"] != null && (int?)j["cvd"] != Cvd) { Cvd = (int?)j["cvd"] ?? 0; restart = true; }
                    if (j["lowLatency"] != null && (bool?)j["lowLatency"] != LowLatency) { LowLatency = (bool?)j["lowLatency"] ?? false; restart = true; }
                    if (restart)
                    {
                        if (PowerSave) CurrentMbps = Math.Min(CurrentMbps, MaxMbps);
                        _server.RequestLayout(this);
                    }
                    var ct = (double?)j["contrast"] ?? Contrast;
                    if (Math.Abs(ct - Contrast) > 0.01)
                    {
                        Contrast = ct;
                        _server.RequestLayout(this);
                    }
                    break;
                }
                case Protocol.T_CLIP:
                {
                    var j = Protocol.Json(data);
                    var text = (string?)j["s"];
                    if (text != null && _settings.ShareClipboard) _server.RaiseClip(text);
                    break;
                }
                case Protocol.T_FILE_BEGIN:
                {
                    var j = Protocol.Json(data);
                    var id = (int?)j["id"] ?? 0;
                    try
                    {
                        _incoming[id] = new FileTransfer.Incoming((string?)j["name"] ?? "file");
                    }
                    catch (Exception e) { Log.Write("file begin: " + e.Message); }
                    break;
                }
                case Protocol.T_FILE_DATA:
                {
                    if (data.Length < 4) break;
                    var id = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data);
                    if (_incoming.TryGetValue(id, out var f)) f.Write(data, 4);
                    break;
                }
                case Protocol.T_FILE_END:
                {
                    var j = Protocol.Json(data);
                    var id = (int?)j["id"] ?? 0;
                    if (_incoming.Remove(id, out var f))
                    {
                        f.Dispose();
                        _server.RaiseFile(f.Path);
                    }
                    break;
                }
                case Protocol.T_CAM_CONFIG:
                {
                    var j = Protocol.Json(data);
                    var sps = Convert.FromBase64String((string?)j["sps"] ?? "");
                    var pps = Convert.FromBase64String((string?)j["pps"] ?? "");
                    if (sps.Length > 0 && pps.Length > 0) CameraBridge.Start(Id, sps, pps);
                    break;
                }
                case Protocol.T_CAM_VIDEO:
                    if (data.Length > 9) CameraBridge.Feed(Id, data.AsSpan(9).ToArray());
                    break;
                case Protocol.T_MIC_CFG:
                {
                    var j = Protocol.Json(data);
                    MicBridge.Start(Id, (int?)j["rate"] ?? 48000, (int?)j["ch"] ?? 1, _settings.MicOutput);
                    break;
                }
                case Protocol.T_MIC:
                    MicBridge.Feed(Id, data);
                    break;
                case Protocol.T_CHECK:
                {
                    // 動作チェック：タブレットからの問い合わせに答える
                    var j = Protocol.Json(data);
                    var step = (string?)j["step"] ?? "";
                    if (step == "sound")
                    {
                        // PC で音を鳴らす（タブレットに音が届くか確かめる）
                        try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                    }
                    Send(Protocol.Pack(Protocol.P_CHECK, new JsonObject
                    {
                        ["step"] = step,
                        ["ok"] = true,
                        ["audio"] = _settings.AudioToTablet,
                        ["video"] = _capture != null,
                    }));
                    break;
                }
                case Protocol.T_CRASH:
                {
                    // タブレットのアプリが前に落ちたときの原因：PC のログと tablet-crashes フォルダーに残す
                    var j = Protocol.Json(data);
                    var text = $"{TabletName} build {(int?)j["build"] ?? 0} Android {(string?)j["android"]} {(string?)j["device"]}\n{(string?)j["text"]}";
                    Log.Write("tablet crash: " + text);
                    try
                    {
                        var dir = Path.Combine(AppSettings.Dir, "tablet-crashes");
                        Directory.CreateDirectory(dir);
                        File.WriteAllText(Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}.txt"), text);
                    }
                    catch { }
                    break;
                }
                case Protocol.T_APPS_REQ:
                    SendApps();
                    break;
                case Protocol.T_LAUNCH:
                {
                    var j = Protocol.Json(data);
                    var items = Launcher.Items(_settings);
                    var i = (int?)j["id"] ?? -1;
                    if (i >= 0 && i < items.Count)
                    {
                        var cmd = items[i];
                        var name = VirtualName;
                        Task.Run(() =>
                        {
                            if (name != null) Win.LaunchOn(cmd, name);
                            else
                            {
                                var (exe, args) = Win.SplitCommand(cmd);
                                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args) { UseShellExecute = true }); }
                                catch (Exception e) { Log.Write("launch: " + e.Message); }
                            }
                        });
                    }
                    break;
                }
                case Protocol.T_BYE:
                    return;
            }
        }
    }

    // ---------- カメラ・マイク・ランチャー・スリープ ----------

    /// <summary>このタブレットのカメラ・マイクを使うかどうかを知らせる（use = いちばん先につないだタブレット）</summary>
    public void SetDevices(bool use)
    {
        bool cam = use && _settings.TabletCamera && CameraBridge.Available;
        bool mic = use && _settings.TabletMic;
        Send(Protocol.Pack(Protocol.P_CAM, new JsonObject { ["on"] = cam, ["facing"] = _settings.CameraFacing }));
        Send(Protocol.Pack(Protocol.P_MIC, new JsonObject { ["on"] = mic }));
        if (!cam) CameraBridge.Stop(Id);
        if (!mic) MicBridge.Stop(Id);
        _devicesOn = cam || mic;
    }

    public void StopDevices()
    {
        CameraBridge.Stop(Id);
        MicBridge.Stop(Id);
    }

    public void SendSleep(bool on) => Send(Protocol.Pack(Protocol.P_SLEEP, new JsonObject { ["on"] = on }));

    private void SendApps()
    {
        Task.Run(() =>
        {
            var arr = new JsonArray();
            var items = Launcher.Items(_settings);
            for (int i = 0; i < items.Count && i < 60; i++)
            {
                var (name, icon) = Launcher.Describe(items[i]);
                arr.Add(new JsonObject { ["id"] = i, ["name"] = name, ["icon"] = icon != null ? Convert.ToBase64String(icon) : null });
            }
            Send(Protocol.Pack(Protocol.P_APPS, new JsonObject { ["items"] = arr }));
        });
    }

    // ---------- クリップボード・ファイル ----------

    private readonly Dictionary<int, FileTransfer.Incoming> _incoming = new();
    private int _nextFileId = 1;
    private int _captureRetries;

    public void SendNotify(string app, string title, string body) =>
        Send(Protocol.Pack(Protocol.P_NOTIFY, new JsonObject { ["app"] = app, ["title"] = title, ["body"] = body }));

    public void SendClip(string text)
    {
        if (!_settings.ShareClipboard || text.Length > 512 * 1024) return;
        Send(Protocol.Pack(Protocol.P_CLIP, new JsonObject { ["s"] = text }));
    }

    public void SendFiles(List<string> paths)
    {
        new Thread(() =>
        {
            foreach (var p in paths)
            {
                if (_closed) return;
                try { FileTransfer.Send(p, Interlocked.Increment(ref _nextFileId), Send, () => _closed); }
                catch (Exception e) { Log.Write($"send file {p}: {e.Message}"); }
            }
        }) { IsBackground = true, Name = "send-file" }.Start();
    }

    /// <summary>入力専用：映像は送らず、タブレットの面を PC の画面 target に当てる</summary>
    public void SetInputOnly(DisplayInfo target)
    {
        StopCapture();
        _target = target;
        Send(Protocol.Pack(Protocol.P_AREA, new JsonObject { ["w"] = target.Width, ["h"] = target.Height }));
        SendStatus("input_only");
    }

    /// <summary>文字をくっきりにするか（画質の方針）</summary>
    private bool TextQualityNow => (QualityFromTablet ?? AppQuality ?? _settings.Quality) switch
    {
        QualityMode.Text => true,
        QualityMode.Motion => false,
        _ => _autoText,
    };

    // ---------- 映像 ----------

    public void SetOff(string status)
    {
        StopCapture();
        _target = null;
        SendStatus(status);
    }

    /// <summary>
    /// 撮り始める。前のものが動いていれば、新しいほうが絵を出せるようになってから止める（切り替えの止まりを短く）。
    /// </summary>
    public void StartCapture(DisplayInfo target, int outW, int outH, int offX = 0, int offY = 0, bool region = false)
    {
        if (_closed) return;
        lock (_capLock)
        {
            var old = _capture;
            _target = target;
            LastTarget = target;
            SendStatus("ok");
            // 前にこのタブレットに置いていた窓を戻す（初めて映したときだけ）
            if (!_windowsRestored && _settings.Mode == ShowMode.Extend && _settings.RememberWindows && !region)
            {
                _windowsRestored = true;
                Task.Delay(2000).ContinueWith(_ =>
                {
                    try { if (!_closed) WindowKeeper.Restore(Id, target); }
                    catch (Exception e) { Log.Write("windows: " + e.Message); }
                });
            }
            if (ResScale < 0.99)
            {
                outW = Server.Even((int)(outW * ResScale));
                outH = Server.Even((int)(outH * ResScale));
            }
            var spec = new CaptureSpec(target.DeviceName, target.Width, target.Height, outW, outH,
                FpsNow, Math.Clamp(CurrentMbps, 1, MaxMbps), _settings.SkipStatic,
                offX, offY, region, TextQualityNow, _settings.UseHevc && CanHevc, Contrast,
                !BigCursor, Cvd, LowLatency);
            var cap = new Capture(spec, _settings);
            cap.Config += (w, h, codec, vps, sps, pps) =>
            {
                // 新しい絵の設定が来たら、古いほうの絵はもう送らない
                if (!ReferenceEquals(_capture, cap))
                {
                    var o = _capture;
                    _capture = cap;
                    o?.Dispose();
                    while (_queue.TryTake(out _)) { }
                }
                Send(Protocol.Pack(Protocol.P_CONFIG, new JsonObject
                {
                    ["w"] = w,
                    ["h"] = h,
                    ["fps"] = FpsNow,
                    ["codec"] = codec,
                    ["vps"] = vps != null ? Convert.ToBase64String(vps) : null,
                    ["sps"] = Convert.ToBase64String(sps),
                    ["pps"] = Convert.ToBase64String(pps),
                }));
                _dropUntilKey = true;
            };
            cap.Frame += (data, key, t) =>
            {
                if (ReferenceEquals(_capture, cap)) OnFrame(data, key, t);
            };
            cap.Failed += reason =>
            {
                if (_closed || !ReferenceEquals(_capture, cap)) return;
                Log.Write("capture failed: " + reason);
                _server.RaiseStatus("st_capture_failed");
                // 画面のロック・スリープ明け・解像度の変更などで撮れなくなったら、少し待って撮り直す
                var wait = Math.Min(10000, 2000 * (1 << Math.Min(3, _captureRetries++)));
                Task.Delay(wait).ContinueWith(_ => { if (!_closed) _server.RequestLayout(this); });
            };
            if (old == null) _capture = cap;
            if (cap.Start())
            {
                _captureRetries = 0;
                _server.RaiseStatus("st_streaming", TabletName, outW, outH, cap.EncoderName ?? "");
                if (!ReferenceEquals(_capture, cap))
                {
                    _capture = cap;
                    old?.Dispose();
                }
            }
            else if (old != null && !ReferenceEquals(_capture, cap))
            {
                // 新しいほうが動かなかった：古いほうも画面が変わって使えないので止める
                _capture = null;
                old.Dispose();
                cap.Dispose();
            }
        }
    }

    public void StopCapture()
    {
        lock (_capLock)
        {
            var c = _capture;
            _capture = null;
            c?.Dispose();
            while (_queue.TryTake(out _)) { }
        }
    }

    private void OnFrame(byte[] annexB, bool key, long t)
    {
        if (_closed) return;
        if (_dropUntilKey)
        {
            if (!key) return;
            _dropUntilKey = false;
        }
        // 送りきれずにたまってきたら（Wi-Fi が混んでいるなど）、古い絵を捨ててキーフレームから出し直す
        if (_queue.Count > 6)
        {
            while (_queue.TryTake(out _)) { }
            Interlocked.Increment(ref _drops);
            if (!key)
            {
                _dropUntilKey = true;
                _capture?.RequestKeyFrame();
                return;
            }
        }
        try { _queue.Add(Protocol.PackVideo(annexB, key, t)); }
        catch (InvalidOperationException) { } // 切断と同時に来たとき
    }

    /// <summary>
    /// 画質の自動調整（1 秒ごと）。
    /// 絵を捨てた・遅れが大きい → 7 割に下げる。10 秒問題がなければ 1.25 倍に上げる（設定の値まで）。
    /// 変えるときは圧縮をやり直すので、6 秒に 1 回まで。
    /// </summary>
    public void AdaptTick()
    {
        if (_capture == null || _closed) return;
        if (!_settings.AdaptiveBitrate) CurrentMbps = _settings.BitrateMbps;
        var now = Environment.TickCount64;

        // 画質の方針「自動」：絵がほとんど変わらない（1 秒 15 枚未満が 3 秒）→ 文字をくっきり、
        // よく動く（1 秒 30 枚より多いのが 2 秒）→ 動きをなめらか。切り替えは 10 秒に 1 回まで
        if (_settings.Quality == QualityMode.Auto && _settings.SkipStatic)
        {
            if (Fps < 15) { _lowFpsTicks++; _highFpsTicks = 0; }
            else if (Fps > 30) { _highFpsTicks++; _lowFpsTicks = 0; }
            else { _lowFpsTicks = 0; _highFpsTicks = 0; }
            bool want = _autoText;
            if (!_autoText && _lowFpsTicks >= 3) want = true;
            if (_autoText && _highFpsTicks >= 2) want = false;
            if (want != _autoText && now - _lastProfileChange > 10000)
            {
                _autoText = want;
                _lastProfileChange = now;
                Log.Write($"{TabletName}: quality -> {(want ? "text" : "motion")}");
                _server.RequestLayout(this);
                return;
            }
        }

        var drops = Interlocked.Exchange(ref _drops, 0);
        if (!_settings.AdaptiveBitrate) return;
        bool trouble = drops > 0 || Lat > 120;
        if (trouble) _lastTrouble = now;
        if (now - _lastRateChange < 6000) return;

        // ビットレートを下げきっても苦しいときは、解像度も下げる（1.0 → 0.75 → 0.5）。30 秒問題がなければ戻す
        if (trouble && CurrentMbps <= 2) _resTroubleTicks++; else if (!trouble) _resTroubleTicks = 0;
        if (!trouble && _resGoodSince == 0) _resGoodSince = now;
        if (trouble) _resGoodSince = 0;
        if (_resTroubleTicks >= 1 && ResScale > 0.5 && now - _resChangedAt > 10000)
        {
            ResScale = ResScale > 0.8 ? 0.75 : 0.5;
            _resChangedAt = now;
            _lastRateChange = now;
            _resTroubleTicks = 0;
            Log.Write($"{TabletName}: resolution scale -> {ResScale}");
            _server.RequestLayout(this);
            return;
        }
        if (ResScale < 0.99 && _resGoodSince != 0 && now - _resGoodSince > 30000 && now - _resChangedAt > 30000)
        {
            ResScale = ResScale < 0.6 ? 0.75 : 1.0;
            _resChangedAt = now;
            _lastRateChange = now;
            Log.Write($"{TabletName}: resolution scale -> {ResScale}");
            _server.RequestLayout(this);
            return;
        }

        int next = CurrentMbps;
        if (trouble) next = Math.Max(2, CurrentMbps * 7 / 10);
        else if (now - _lastTrouble > 10000 && Lat < 60 && CurrentMbps < _settings.BitrateMbps)
            next = Math.Min(_settings.BitrateMbps, Math.Max(CurrentMbps + 1, CurrentMbps * 5 / 4));
        if (next == CurrentMbps) return;

        Log.Write($"{TabletName}: bitrate {CurrentMbps} -> {next} Mbps (drops {drops}, lat {Lat})");
        CurrentMbps = next;
        _lastRateChange = now;
        _server.RequestLayout(this);
    }

    private Thread? _cursorThread;

    /// <summary>大きな矢印用：PC の矢印の位置を送る（変わったときだけ、1 秒 60 回まで）</summary>
    private void StartCursorLoop()
    {
        if (_cursorThread != null) return;
        _cursorThread = new Thread(() =>
        {
            double lx = -2, ly = -2;
            while (!_closed && BigCursor)
            {
                Thread.Sleep(16);
                var t = _target;
                if (t == null) continue;
                var p = Cursor.Position;
                double x = -1, y = -1;
                if (p.X >= t.X && p.Y >= t.Y && p.X < t.X + t.Width && p.Y < t.Y + t.Height)
                {
                    x = (double)(p.X - t.X) / t.Width;
                    y = (double)(p.Y - t.Y) / t.Height;
                }
                if (Math.Abs(x - lx) < 0.0005 && Math.Abs(y - ly) < 0.0005) continue;
                lx = x; ly = y;
                Send(Protocol.Pack(Protocol.P_CURSOR, new JsonObject { ["x"] = Math.Round(x, 4), ["y"] = Math.Round(y, 4) }));
            }
            _cursorThread = null;
        }) { IsBackground = true, Name = "cursor" };
        _cursorThread.Start();
    }

    private void SendLoop()
    {
        try
        {
            foreach (var buf in _queue.GetConsumingEnumerable())
            {
                if (_closed) break;
                Send(buf);
            }
        }
        catch { }
    }

    // ---------- 音 ----------

    public void UpdateAudio()
    {
        if (_settings.AudioToTablet && !_closed)
        {
            if (_audioSink != null) return;
            _audioSink = pcm => Send(Protocol.Pack(Protocol.P_AUDIO, pcm));
            AudioHub.Subscribe(_audioSink);
            Send(Protocol.Pack(Protocol.P_AUDIO_CFG, new JsonObject { ["rate"] = AudioHub.Rate, ["ch"] = AudioHub.Channels }));
        }
        else
        {
            StopAudio();
        }
    }

    public void StopAudio()
    {
        var a = _audioSink;
        _audioSink = null;
        if (a != null) AudioHub.Unsubscribe(a);
    }

    // ---------- 送る ----------

    private void SendStatus(string s) => Send(Protocol.Pack(Protocol.P_STATUS, new JsonObject { ["s"] = s }));

    internal void Send(byte[] buf)
    {
        if (_closed) return;
        try
        {
            lock (_writeLock) _stream.Write(buf, 0, buf.Length);
            Interlocked.Add(ref BytesSent, buf.Length);
        }
        catch
        {
            Close();
        }
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _queue.CompleteAdding();
        try { _stream.Dispose(); } catch { }
        try { _client.Close(); } catch { }
        foreach (var f in _incoming.Values) try { f.Dispose(); } catch { }
    }
}
