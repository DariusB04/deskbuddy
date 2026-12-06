using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DeskBuddy;

/// Serverul de Minecraft de pe PC-ul ăsta (ecranul MINECRAFT de pe placă). Comun pentru Windows și Linux.
///  - ping (protocolul de status, ca lista de servere din joc): jucători online / maxim, numele, versiunea
///  - RCON (doar local, parola din server.properties): TPS, MSPT, ziua și ora din lume
///  - procesul Java: RAM, CPU, de când rulează
///  - logs/latest.log: cine intră / iese / moare (anunțuri pe placă)
/// Folderul serverului: din setări, altfel ghicit după procesul Java (java portabil din folderul serverului / cwd pe Linux).
sealed partial class MinecraftWatcher : IDisposable
{
    public sealed record Snap(
        bool Online, int Players, int Max, IReadOnlyList<string> Names, int Bedrock, string Version, int PingMs,
        double? Tps, double? Mspt, long? Day, int? DayTime, bool Rcon, string? RconError,
        double? RamGb, double? Cpu, long? UptimeS, string Dir);

    /// Kind: 'j' a intrat, 'l' a ieșit, 'd' a murit
    public sealed record Event(char Kind, string Player, string Text);

    readonly CancellationTokenSource cts = new();
    readonly ConcurrentQueue<Event> events = new();
    volatile Snap? current;
    public Func<string> FolderSetting { get; set; } = () => "";
    public Snap? Current => current;
    public string? Error { get; private set; }
    public string? DetectedDir { get; private set; }
    long aliveAt;
    /// serverul a mers pe PC-ul ăsta în ultimele 10 minute (proces Java sau ping). Altfel nu trimitem „oprit” plăcii:
    /// cu serverul mutat pe alt PC (folderul vechi rămas în setări), „oprit”-ul de aici se bătea cu „pornit”-ul de acolo
    public bool RecentlyAlive => aliveAt != 0 && Environment.TickCount64 - aliveAt < 600_000;

    public MinecraftWatcher() => _ = Task.Run(LoopAsync);

    public bool TryDequeue(out Event e) => events.TryDequeue(out e!);

    // ------------------------------------------------------------ bucla
    RconClient? rcon;
    long rconRetryAt;
    string? rconKey;
    (double? Tps, double? Mspt, long? Day, int? DayTime, string[]? List) rconData;
    long rconAt;
    string? logPath;
    long logPos = -1;
    int javaPid;
    TimeSpan lastCpu;
    DateTime lastCpuAt;

    async Task LoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            try { current = await ReadAsync(); Error = null; }
            catch (Exception e) when (e is not OperationCanceledException) { Error = e.Message; }
            try { await Task.Delay(2000, cts.Token); } catch (OperationCanceledException) { return; }
        }
    }

    async Task<Snap?> ReadAsync()
    {
        string dir = FolderSetting().Trim();
        var proc = FindJava(dir);
        if (dir.Length == 0) dir = DetectedDir ?? "";
        if (dir.Length == 0 || !File.Exists(Path.Combine(dir, "server.properties"))) { DropRcon(); return null; }
        var props = ReadProps(Path.Combine(dir, "server.properties"));
        int port = int.TryParse(props.GetValueOrDefault("server-port"), out int p) ? p : 25565;
        string host = props.GetValueOrDefault("server-ip") is { Length: > 0 } ip ? ip : "127.0.0.1";

        // ping
        bool online = false;
        int players = 0, max = 0, ping = 0;
        string version = "";
        List<string> names = [];
        try
        {
            var sw = Stopwatch.StartNew();
            var st = await PingAsync(host, port, cts.Token);
            ping = (int)sw.ElapsedMilliseconds;
            online = true;
            players = (int?)st?["players"]?["online"] ?? 0;
            max = (int?)st?["players"]?["max"] ?? 0;
            version = (string?)st?["version"]?["name"] ?? "";
            foreach (var s in st?["players"]?["sample"]?.AsArray() ?? [])
                if ((string?)s?["name"] is { Length: > 0 } n && !n.Contains(' ')) names.Add(n);
        }
        catch (Exception e) when (e is SocketException or IOException or TimeoutException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException) { }

        // RCON (la 5 s; conexiunea rămâne deschisă: fiecare conectare nouă apare în log-ul serverului)
        string? rconError = null;
        bool rconOn = props.GetValueOrDefault("enable-rcon") == "true" && props.GetValueOrDefault("rcon.password") is { Length: > 0 };
        if (!online || !rconOn) { DropRcon(); rconData = default; if (online && !rconOn) rconError = L.T("RCON e oprit în server.properties", "RCON is off in server.properties"); }
        else
        {
            int rport = int.TryParse(props.GetValueOrDefault("rcon.port"), out int rp) ? rp : 25575;
            string key = $"{host}:{rport}:{props["rcon.password"]}";
            if (key != rconKey) { DropRcon(); rconKey = key; }
            long now = Environment.TickCount64;
            if (now - rconAt >= 5000)
            {
                rconAt = now;
                try
                {
                    if (rcon == null && now >= rconRetryAt) rcon = await RconClient.ConnectAsync(host, rport, props["rcon.password"], cts.Token);
                    if (rcon != null) rconData = await QueryRconAsync(rcon);
                    else rconError = L.T("RCON nu răspunde (repornește serverul după ce îl activezi)", "RCON isn't answering (restart the server after enabling it)");
                }
                catch (Exception e) when (e is SocketException or IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
                {
                    DropRcon();
                    rconRetryAt = now + 30_000;
                    rconData = default;
                    rconError = e is UnauthorizedAccessException ? L.T("parola RCON greșită", "wrong RCON password")
                                                                 : L.T("RCON nu răspunde (repornește serverul după ce îl activezi)", "RCON isn't answering (restart the server after enabling it)");
                }
            }
            else if (rcon == null) rconError = L.T("RCON nu răspunde (repornește serverul după ce îl activezi)", "RCON isn't answering (restart the server after enabling it)");
        }
        if (rconData.List is { } full) names = [.. full];   // lista din RCON are toți jucătorii (ping-ul dă maxim 12)

        // procesul
        double? ram = null, cpu = null;
        long? up = null;
        if (proc != null)
        {
            try
            {
                proc.Refresh();
                ram = proc.WorkingSet64 / 1073741824.0;
                up = (long)(DateTime.Now - proc.StartTime).TotalSeconds;
                var t = proc.TotalProcessorTime;
                var at = DateTime.UtcNow;
                if (proc.Id == javaPid && lastCpuAt != default)
                    cpu = Math.Clamp((t - lastCpu).TotalSeconds / Math.Max(0.1, (at - lastCpuAt).TotalSeconds) / Environment.ProcessorCount * 100, 0, 100);
                javaPid = proc.Id; lastCpu = t; lastCpuAt = at;
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            finally { proc.Dispose(); }
        }

        if (online || proc != null) aliveAt = Environment.TickCount64;
        ReadLog(dir, names);
        int bedrock = names.Count(n => n.StartsWith('.'));
        if (!online) { names.Clear(); players = 0; }
        return new Snap(online, players, max, names, bedrock, version, ping, rconData.Tps, rconData.Mspt, rconData.Day, rconData.DayTime,
                        rcon != null, rconError, ram, cpu, up, dir);
    }

    void DropRcon() { rcon?.Dispose(); rcon = null; }

    static async Task<(double?, double?, long?, int?, string[]?)> QueryRconAsync(RconClient r)
    {
        double? tps = null, mspt = null;
        long? day = null;
        int? dt = null;
        string[]? list = null;
        var m = Num().Match(Clean(await r.CommandAsync("tps")).Split(':', 2).ElementAtOrDefault(1) ?? "");
        if (m.Success) tps = Math.Min(20, double.Parse(m.Value, CultureInfo.InvariantCulture));
        var ms = Clean(await r.CommandAsync("mspt")).Split('\n');
        if (ms.Length > 1 && Num().Match(ms[1]) is { Success: true } mm) mspt = double.Parse(mm.Value, CultureInfo.InvariantCulture);
        // ora și ziua din lume. Până la 1.21: "time query daytime" / "day" -> "The time is N".
        // Din 26.x timpul e pe „timeline”-uri: "time query day" -> "Timeline minecraft:day is at N tick(s)" (poziția în zi),
        // iar numărul zilei îl luăm din gametime / 24000.
        static long? First(string s) => Num().Match(s) is { Success: true } m ? (long)double.Parse(m.Value, CultureInfo.InvariantCulture) : null;
        string dayOut = Clean(await r.CommandAsync("minecraft:time query day"));
        if (dayOut.StartsWith("Timeline", StringComparison.Ordinal))
        {
            var tl = Regex.Match(dayOut, @"is at (\d+)");
            if (tl.Success) dt = (int)(long.Parse(tl.Groups[1].Value, CultureInfo.InvariantCulture) % 24000);
            if (First(Clean(await r.CommandAsync("minecraft:time query gametime"))) is long gt) day = gt / 24000;
        }
        else
        {
            day = First(dayOut);
            if (First(Clean(await r.CommandAsync("minecraft:time query daytime"))) is long t) dt = (int)(t % 24000);
        }
        string l = Clean(await r.CommandAsync("minecraft:list"));
        int colon = l.IndexOf(':');
        if (colon >= 0) list = l[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(n => !n.Contains(' ')).ToArray();
        return (tps, mspt, day, dt, list);
    }

    static string Clean(string s) => ColorCode().Replace(s, "").Replace("\r", "");

    [GeneratedRegex(@"\d+(\.\d+)?")]
    private static partial Regex Num();
    [GeneratedRegex("§.")]
    private static partial Regex ColorCode();

    // ------------------------------------------------------------ log-ul: intrări / ieșiri / morți
    [GeneratedRegex(@"^\[[\d:]+\] \[[^\]]*INFO\]: (?:System chat: )?(?<n>[.\w]{2,20}) (?<rest>.+)$")]
    private static partial Regex LogLine();
    static readonly string[] DeathStarts =
    [
        "was ", "drowned", "died", "fell ", "burned", "blew up", "hit the ground", "went up in flames", "walked into", "tried to swim",
        "starved", "suffocated", "froze", "experienced kinetic", "withered", "discovered the floor", "didn't want to live", "left the confines",
        "went off with", "was squashed", "was struck",
    ];

    void ReadLog(string dir, List<string> online)
    {
        string path = Path.Combine(dir, "logs", "latest.log");
        if (path != logPath) { logPath = path; logPos = -1; }
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (logPos < 0 || f.Length < logPos) { logPos = logPos < 0 ? f.Length : 0; if (logPos == f.Length) return; }   // pornire: doar ce vine de acum
            if (f.Length == logPos) return;
            f.Seek(logPos, SeekOrigin.Begin);
            var buf = new byte[Math.Min(f.Length - logPos, 256 * 1024)];
            int n = f.Read(buf, 0, buf.Length);
            int last = Array.LastIndexOf(buf, (byte)'\n', n - 1);
            if (last < 0) return;
            logPos += last + 1;
            foreach (var line in Encoding.UTF8.GetString(buf, 0, last).Split('\n'))
            {
                var m = LogLine().Match(line.TrimEnd('\r'));
                if (!m.Success) continue;
                string who = m.Groups["n"].Value, rest = m.Groups["rest"].Value;
                if (rest == "joined the game") events.Enqueue(new('j', who, rest));
                else if (rest == "left the game") events.Enqueue(new('l', who, rest));
                else if (DeathStarts.Any(rest.StartsWith) && (online.Count == 0 || online.Contains(who)))
                    events.Enqueue(new('d', who, rest));
            }
            while (events.Count > 20) events.TryDequeue(out _);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------ procesul Java și folderul serverului
    Process? FindJava(string dir)
    {
        Process? pick = null;
        foreach (var p in Process.GetProcessesByName("java"))
        {
            string? d = null;
            try
            {
                if (OperatingSystem.IsLinux())
                {
                    var cwd = new DirectoryInfo($"/proc/{p.Id}/cwd").LinkTarget;
                    if (cwd != null && File.Exists(Path.Combine(cwd, "server.properties"))) d = cwd;
                }
                else if (p.MainModule?.FileName is { } exe)
                {
                    for (var di = Path.GetDirectoryName(exe); di != null; di = Path.GetDirectoryName(di))
                        if (File.Exists(Path.Combine(di, "server.properties"))) { d = di; break; }
                }
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { }
            bool match = dir.Length > 0 ? d != null && Path.GetFullPath(d).TrimEnd('\\', '/').Equals(Path.GetFullPath(dir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) : d != null;
            if (match && pick == null) { pick = p; if (d != null) DetectedDir = d; }
            else p.Dispose();
        }
        return pick;
    }

    static Dictionary<string, string> ReadProps(string path)
    {
        var d = new Dictionary<string, string>();
        foreach (var l in File.ReadLines(path))
        {
            if (l.StartsWith('#')) continue;
            int i = l.IndexOf('=');
            if (i > 0) d[l[..i].Trim()] = l[(i + 1)..].Trim();
        }
        return d;
    }

    // ------------------------------------------------------------ ping (Server List Ping)
    static async Task<JsonNode?> PingAsync(string host, int port, CancellationToken ct)
    {
        using var to = CancellationTokenSource.CreateLinkedTokenSource(ct);
        to.CancelAfter(1500);
        using var c = new TcpClient();
        await c.ConnectAsync(host, port, to.Token);
        var s = c.GetStream();
        var hs = new List<byte>();
        VarInt(hs, 0); VarInt(hs, 767);
        var hb = Encoding.UTF8.GetBytes(host);
        VarInt(hs, hb.Length); hs.AddRange(hb);
        hs.Add((byte)(port >> 8)); hs.Add((byte)port);
        VarInt(hs, 1);
        var pkt = new List<byte>();
        VarInt(pkt, hs.Count); pkt.AddRange(hs);
        pkt.AddRange([1, 0]);                                  // cererea de status
        await s.WriteAsync(pkt.ToArray(), to.Token);
        int len = await ReadVarInt(s, to.Token);
        if (len <= 0 || len > 1 << 20) throw new InvalidDataException();
        var body = new byte[len];
        await s.ReadExactlyAsync(body, to.Token);
        int pos = 0;
        ReadVarInt(body, ref pos);                             // id-ul pachetului
        int sl = ReadVarInt(body, ref pos);
        return JsonNode.Parse(Encoding.UTF8.GetString(body, pos, sl));
    }

    static void VarInt(List<byte> b, int v)
    {
        uint u = (uint)v;
        do { byte x = (byte)(u & 0x7F); u >>= 7; if (u != 0) x |= 0x80; b.Add(x); } while (u != 0);
    }

    static async Task<int> ReadVarInt(Stream s, CancellationToken ct)
    {
        int v = 0, shift = 0;
        var one = new byte[1];
        while (true)
        {
            await s.ReadExactlyAsync(one, ct);
            v |= (one[0] & 0x7F) << shift;
            if ((one[0] & 0x80) == 0) return v;
            shift += 7;
            if (shift > 28) throw new InvalidDataException();
        }
    }

    static int ReadVarInt(byte[] b, ref int pos)
    {
        int v = 0, shift = 0;
        while (true)
        {
            byte x = b[pos++];
            v |= (x & 0x7F) << shift;
            if ((x & 0x80) == 0) return v;
            shift += 7;
        }
    }

    // ------------------------------------------------------------ pachetele pentru placă
    /// starea ({"t":"mc",...}); null = niciun server găsit
    public static byte[]? Packet(Snap s)
    {
        var o = new JsonObject { ["t"] = "mc", ["on"] = s.Online ? 1 : 0 };
        if (s.Online)
        {
            o["n"] = s.Players; o["mx"] = s.Max; o["bd"] = s.Bedrock;
            if (s.Tps is double t) o["tps"] = Math.Round(t, 1);
            if (s.Mspt is double m) o["ms"] = Math.Round(m, 1);
            if (s.Day is long d) o["day"] = d;
            if (s.DayTime is int dt) o["dt"] = dt;
            var sb = new StringBuilder();
            foreach (var n in s.Names) { if (sb.Length + n.Length + 1 > 120) break; if (sb.Length > 0) sb.Append(','); sb.Append(MediaWatcher.Ascii(n, 20)); }
            o["pl"] = sb.ToString();
        }
        if (s.RamGb is double r) o["ram"] = Math.Round(r, 1);
        if (s.Cpu is double c) o["cpu"] = Math.Round(c);
        if (s.UptimeS is long u) o["up"] = u;
        return Encoding.UTF8.GetBytes(o.ToJsonString());
    }

    public static byte[] EventPacket(Event e) =>
        Encoding.UTF8.GetBytes(new JsonObject { ["t"] = "mce", ["e"] = e.Kind.ToString(), ["p"] = MediaWatcher.Ascii(e.Player, 20) }.ToJsonString());

    // ------------------------------------------------------------ texte pentru pagina din aplicație (comune Windows / Linux)
    public static string StatusText(Snap? s, string? error)
    {
        if (s == null) return error != null ? L.T("Eroare: ", "Error: ") + error
            : L.T("Nu găsesc niciun server: pornește-l sau alege-i folderul mai jos.", "No server found: start it or pick its folder below.");
        if (!s.Online) return L.T("Serverul e oprit (nu răspunde la ping).", "The server is off (no ping reply).");
        return $"Online · {s.Version} · ping {s.PingMs} ms";
    }

    public static string PlayersText(Snap s)
    {
        if (!s.Online) return "";
        string head = $"{s.Players}/{s.Max}" + (s.Bedrock > 0 ? L.T($" ({s.Bedrock} Bedrock)", $" ({s.Bedrock} Bedrock)") : "");
        return s.Names.Count > 0 ? head + ": " + string.Join(", ", s.Names) : head;
    }

    public static string WorldText(Snap s)
    {
        var parts = new List<string>();
        if (s.Day is long d) parts.Add(L.T($"ziua {d}", $"day {d}"));
        if (s.DayTime is int t) { int m = (t + 6000) % 24000 * 60 / 1000; parts.Add($"{m / 60:00}:{m % 60:00}" + (t is >= 13000 and < 23000 ? L.T(" (noapte)", " (night)") : "")); }
        if (s.UptimeS is long u) parts.Add(L.T("pornit de ", "up ") + (u >= 86400 ? $"{u / 86400}{L.T("z", "d")} {u / 3600 % 24}h" : $"{u / 3600}h {u / 60 % 60}m"));
        return string.Join(" · ", parts);
    }

    public static string RconText(Snap? s) => s == null ? "" : s.RconError ?? (s.Rcon ? L.T("RCON conectat: TPS, MSPT și ora din lume.", "RCON connected: TPS, MSPT and world time.") : "");

    public void Dispose()
    {
        cts.Cancel();
        DropRcon();
    }

    // ------------------------------------------------------------ RCON (protocolul Source)
    sealed class RconClient : IDisposable
    {
        readonly TcpClient tcp;
        readonly NetworkStream s;
        int id = 10;

        RconClient(TcpClient t) { tcp = t; s = t.GetStream(); }

        public static async Task<RconClient> ConnectAsync(string host, int port, string password, CancellationToken ct)
        {
            using var to = CancellationTokenSource.CreateLinkedTokenSource(ct);
            to.CancelAfter(2000);
            var t = new TcpClient();
            try
            {
                await t.ConnectAsync(host, port, to.Token);
                var r = new RconClient(t);
                int rid = await r.SendAsync(3, password, to.Token);
                var (gotId, _, _) = await r.ReadAsync(to.Token);
                if (gotId == -1 || gotId != rid) throw new UnauthorizedAccessException();
                return r;
            }
            catch { t.Dispose(); throw; }
        }

        public async Task<string> CommandAsync(string cmd)
        {
            using var to = new CancellationTokenSource(3000);
            int rid = await SendAsync(2, cmd, to.Token);
            while (true)
            {
                var (gotId, _, body) = await ReadAsync(to.Token);
                if (gotId == rid) return body;
            }
        }

        async Task<int> SendAsync(int type, string body, CancellationToken ct)
        {
            int rid = ++id;
            var b = Encoding.UTF8.GetBytes(body);
            var p = new byte[14 + b.Length];
            BitConverter.TryWriteBytes(p.AsSpan(0), 10 + b.Length);
            BitConverter.TryWriteBytes(p.AsSpan(4), rid);
            BitConverter.TryWriteBytes(p.AsSpan(8), type);
            b.CopyTo(p, 12);
            await s.WriteAsync(p, ct);
            return rid;
        }

        async Task<(int Id, int Type, string Body)> ReadAsync(CancellationToken ct)
        {
            var h = new byte[4];
            await s.ReadExactlyAsync(h, ct);
            int len = BitConverter.ToInt32(h);
            if (len < 10 || len > 1 << 20) throw new IOException("RCON: pachet invalid");
            var p = new byte[len];
            await s.ReadExactlyAsync(p, ct);
            return (BitConverter.ToInt32(p, 0), BitConverter.ToInt32(p, 4), Encoding.UTF8.GetString(p, 8, len - 10));
        }

        public void Dispose() => tcp.Dispose();
    }
}
