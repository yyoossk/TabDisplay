using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text.Json;

namespace TabDisplay;

/// <summary>つないだことのあるタブレット。1台ずつ締め出せる</summary>
public static class KnownTablets
{
    public class Entry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTime LastSeen { get; set; }
        public bool Usb { get; set; }
        public bool Blocked { get; set; }
        /// <summary>配った設定のうち、このタブレットが受け取った版</summary>
        public long SettingsVersion { get; set; }
    }

    private static readonly object Lock = new();
    private static List<Entry>? _list;
    private static string FilePath => Path.Combine(AppSettings.Dir, "tablets.json");

    private static List<Entry> Data()
    {
        if (_list != null) return _list;
        try
        {
            _list = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(FilePath)) ?? new()
                : new();
        }
        catch { _list = new(); }
        return _list;
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_list));
        }
        catch (Exception e) { Log.Write("tablets: " + e.Message); }
    }

    public static List<Entry> All()
    {
        lock (Lock) return Data().OrderByDescending(e => e.LastSeen).Select(e => e).ToList();
    }

    public static bool IsBlocked(string id)
    {
        lock (Lock) return Data().Any(e => e.Id == id && e.Blocked);
    }

    public static Entry Seen(string id, string name, bool usb)
    {
        lock (Lock)
        {
            var e = Data().FirstOrDefault(x => x.Id == id);
            if (e == null) { e = new Entry { Id = id }; Data().Add(e); }
            e.Name = name;
            e.Usb = usb;
            e.LastSeen = DateTime.Now;
            Save();
            return e;
        }
    }

    public static void SetBlocked(string id, bool blocked)
    {
        lock (Lock)
        {
            var e = Data().FirstOrDefault(x => x.Id == id);
            if (e == null) return;
            e.Blocked = blocked;
            Save();
        }
    }

    public static void Remove(string id)
    {
        lock (Lock)
        {
            Data().RemoveAll(x => x.Id == id);
            Save();
        }
    }

    public static void SetSettingsVersion(string id, long v)
    {
        lock (Lock)
        {
            var e = Data().FirstOrDefault(x => x.Id == id);
            if (e == null) return;
            e.SettingsVersion = v;
            Save();
        }
    }

    public static long SettingsVersionOf(string id)
    {
        lock (Lock) return Data().FirstOrDefault(x => x.Id == id)?.SettingsVersion ?? 0;
    }
}

/// <summary>つないだ時間の記録（いつ・どれくらい・USB か Wi-Fi か・平均の遅れ）</summary>
public static class ConnLog
{
    public class Entry
    {
        public string Name { get; set; } = "";
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public bool Usb { get; set; }
        public int AvgLatencyMs { get; set; }
        public bool Guest { get; set; }
    }

    private static readonly object Lock = new();
    private static string FilePath => Path.Combine(AppSettings.Dir, "connections.jsonl");

    public static void Add(Entry e)
    {
        lock (Lock)
        {
            try
            {
                Directory.CreateDirectory(AppSettings.Dir);
                File.AppendAllText(FilePath, JsonSerializer.Serialize(e) + Environment.NewLine);
                // 多くなりすぎたら古いものを消す（最近 2000 件）
                var lines = File.ReadAllLines(FilePath);
                if (lines.Length > 2500) File.WriteAllLines(FilePath, lines.Skip(lines.Length - 2000));
            }
            catch (Exception ex) { Log.Write("connlog: " + ex.Message); }
        }
    }

    public static List<Entry> Recent(int n = 300)
    {
        lock (Lock)
        {
            try
            {
                if (!File.Exists(FilePath)) return new();
                return File.ReadLines(FilePath).Reverse().Take(n)
                    .Select(l => { try { return JsonSerializer.Deserialize<Entry>(l); } catch { return null; } })
                    .Where(e => e != null).Select(e => e!).ToList();
            }
            catch { return new(); }
        }
    }
}

/// <summary>期限つきのゲスト用の合言葉（PC ソフトを閉じると全部消える）</summary>
public static class GuestPass
{
    private static readonly object Lock = new();
    private static readonly Dictionary<string, DateTime> Passes = new();

    public static string Create(TimeSpan valid)
    {
        var token = "g" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        lock (Lock)
        {
            Passes[token] = DateTime.Now + valid;
            foreach (var k in Passes.Where(p => p.Value < DateTime.Now).Select(p => p.Key).ToList()) Passes.Remove(k);
        }
        return token;
    }

    /// <summary>使えるならその期限。使えないなら null</summary>
    public static DateTime? Expiry(string? token)
    {
        if (token == null) return null;
        lock (Lock)
            return Passes.TryGetValue(token, out var t) && t > DateTime.Now ? t : null;
    }
}

/// <summary>この PC の LAN のアドレス（タブレットから PC を起こすため）</summary>
public static class NetInfo
{
    public static List<string> Macs()
    {
        var list = new List<string>();
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                if (n.GetIPProperties().UnicastAddresses.All(a => a.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)) continue;
                var b = n.GetPhysicalAddress().GetAddressBytes();
                if (b.Length != 6) continue;
                list.Add(Convert.ToHexString(b));
            }
        }
        catch { }
        return list;
    }
}
