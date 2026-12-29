// RustyBlock Server Panel. Arayüz exe içine gömülüdür.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Web.WebView2.Core;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.7.2")]
[assembly: AssemblyTitle("RustyBlock Server Panel")]
[assembly: AssemblyVersion("2.2.0.0")]

static partial class Program
{
    static int Port = 8765;
    const string Manifest = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    static string Url { get { return "http://localhost:" + Port + "/"; } }
    static readonly string AppRoot = AppDomain.CurrentDomain.BaseDirectory;
    static string Base = AppRoot, ProfileName = "Ana sunucu", ProfileId = "root";
    static bool IsRoot = true;
    static string Dir { get { return Path.Combine(Base, "server"); } }
    static string Jar { get { return Path.Combine(Dir, ServerType == "Fabric" ? "fabric-server-launch.jar" : "server.jar"); } }
    static string ServerType { get { return cfg.ContainsKey("type") ? Convert.ToString(cfg["type"]) : "Vanilla"; } }
    static string CfgFile { get { return Path.Combine(Base, "config.json"); } }
    static readonly Dictionary<string, Process> Children = new Dictionary<string, Process>();
    static readonly Dictionary<string, EventWaitHandle> ChildStops = new Dictionary<string, EventWaitHandle>();
    static readonly Dictionary<string, EventWaitHandle> ChildReady = new Dictionary<string, EventWaitHandle>();
    static readonly Dictionary<string, EventWaitHandle> ChildDelete = new Dictionary<string, EventWaitHandle>();
    static readonly Dictionary<string, EventWaitHandle> ChildDeleteAccepted = new Dictionary<string, EventWaitHandle>();
    static bool closingForDelete;
    static readonly string Token = Guid.NewGuid().ToString("N"); // başka web sitelerinin paneli kontrol etmesini engeller
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly object L = new object();
    static readonly ManualResetEvent Quit = new ManualResetEvent(false);

    const string JavaInfoUrl = "https://api.adoptium.net/v3/info/available_releases";
    const string JavaZipUrl = "https://api.adoptium.net/v3/binary/latest/{0}/ga/windows/x64/jre/hotspot/normal/eclipse";

    static Process proc;
    static DateTime started;
    static string status = "offline", message = "";
    static readonly List<string> logs = new List<string>();
    static readonly List<object> events = new List<object>();
    static readonly List<object[]> history = new List<object[]>();
    static readonly SortedSet<string> players = new SortedSet<string>();
    static int cpu;
    static double used;
    static Dictionary<string, object> cfg = new Dictionary<string, object>
        { { "version", "1.20.4" }, { "ram", 4 }, { "max_players", 20 }, { "java", 17 }, { "address", "" } };

    // İş nesnesi uygulamanın alt süreçlerini birlikte kapatır.
    [StructLayout(LayoutKind.Sequential)]
    struct JobBasic { public long PerProcess, PerJob; public uint Flags; public UIntPtr MinWs, MaxWs; public uint ActiveLimit; public UIntPtr Affinity; public uint Priority, Scheduling; }
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters { public ulong A, B, C, D, E, F; }
    [StructLayout(LayoutKind.Sequential)]
    struct JobExtended { public JobBasic Basic; public IoCounters Io; public UIntPtr ProcessLimit, JobLimit, PeakProcess, PeakJob; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int type, IntPtr info, uint size);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    static IntPtr job;

    static void JoinKillJob()
    {
        try
        {
            job = CreateJobObject(IntPtr.Zero, null);
            var info = new JobExtended();
            info.Basic.Flags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            var size = Marshal.SizeOf(typeof(JobExtended));
            var ptr = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(info, ptr, false);
            var ok = SetInformationJobObject(job, 9, ptr, (uint)size);
            Marshal.FreeHGlobal(ptr);
            if (ok) AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle);
        }
        catch (Exception) { } // Windows dışında ya da izin yoksa sadece diğer önlemler geçerli
    }

    // 2) Süreci alt süreçleriyle birlikte kapatır.
    static void KillTree(Process p)
    {
        try
        {
            if (p == null || p.HasExited) return;
            try
            {
                var k = Process.Start(new ProcessStartInfo("taskkill", "/PID " + p.Id + " /T /F")
                    { UseShellExecute = false, CreateNoWindow = true });
                if (k != null) k.WaitForExit(5000);
            }
            catch (Exception) { }
            if (!p.HasExited) p.Kill();
        }
        catch (Exception) { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBox(IntPtr window, string text, string title, uint type);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);

    static string LogoData()
    {
        using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png"))
        using (var buffer = new MemoryStream()) { input.CopyTo(buffer); return "data:image/png;base64," + Convert.ToBase64String(buffer.ToArray()); }
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--profile")
        {
            Guid id;
            if (!Guid.TryParseExact(args[1], "N", out id)) return;
            Base = Path.Combine(AppRoot, "profiles", id.ToString("N"));
            ProfileId = id.ToString("N");
            var file = Path.Combine(Base, "profile.json");
            if (!File.Exists(file)) return;
            var profile = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
            Port = Convert.ToInt32(profile["panel_port"]); ProfileName = Convert.ToString(profile["name"]); IsRoot = false;
            var signal = EventWaitHandle.OpenExisting("Local\\RustyBlockStop_" + id.ToString("N"));
            Background(() => { signal.WaitOne(); Quit.Set(); });
            var delete = EventWaitHandle.OpenExisting("Local\\RustyBlockDelete_" + id.ToString("N"));
            var accepted = EventWaitHandle.OpenExisting("Local\\RustyBlockDeleteAccepted_" + id.ToString("N"));
            Background(() =>
            {
                while (true)
                {
                    delete.WaitOne();
                    lock (L)
                    {
                        if (status != "offline" || (proc != null && !proc.HasExited)) continue;
                        closingForDelete = true;
                        accepted.Set();
                        Quit.Set();
                        return;
                    }
                }
            });
        }
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        var web = new HttpListener();
        web.Prefixes.Add(Url);
        try { web.Start(); }
        catch (HttpListenerException) { System.Windows.Forms.MessageBox.Show("RustyBlock paneli zaten açık olabilir.", "RustyBlock"); return; }
        try
        {
            if (File.Exists(CfgFile))
                foreach (var kv in Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(CfgFile)))
                    cfg[kv.Key] = kv.Value;
        }
        catch (Exception e) { message = "config.json could not be read: " + e.Message; }
        SyncFromProps();
        if (!IsRoot && cfg.ContainsKey("pending_install"))
        {
            var pending = cfg["pending_install"] as Dictionary<string, object>;
            cfg.Remove("pending_install");
            if (pending != null)
            {
                try
                {
                    ValidateInstall(pending);
                    File.WriteAllText(CfgFile, Json.Serialize(cfg));
                    status = "installing";
                    Background(() => Install(Convert.ToString(Get(pending, "version")),
                        Convert.ToInt32(Get(pending, "ram")), Convert.ToInt32(Get(pending, "max_players")),
                        Convert.ToString(Get(pending, "type")), Convert.ToString(Get(pending, "contact"))));
                }
                catch (Exception e) { message = e.Message; }
            }
        }

        Background(() => { while (true) { var c = web.GetContext(); ThreadPool.QueueUserWorkItem(_ => Handle(c)); } });
        JoinKillJob();
        Background(Sample);
        if (!IsRoot)
        {
            using (var ready = EventWaitHandle.OpenExisting("Local\\RustyBlockReady_" + args[1])) ready.Set();
            Quit.WaitOne();
            Shutdown();
            return;
        }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var form = new Form { Text = "RustyBlock · Server Panel", Width = 1500, Height = 940, MinimumSize = new System.Drawing.Size(800, 540), StartPosition = FormStartPosition.CenterScreen })
        using (var view = new WebView2 { Dock = DockStyle.Fill })
        using (var timer = new System.Windows.Forms.Timer { Interval = 250 })
        {
            using (var icon = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.ico"))
                if (icon != null) form.Icon = new System.Drawing.Icon(icon);
            form.Controls.Add(view);
            form.Shown += async (s, e) => {
                try {
                    var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Base, "window"));
                    await view.EnsureCoreWebView2Async(environment);
                    view.CoreWebView2.DocumentTitleChanged += (sender, ev) => {
                        var title = view.CoreWebView2.DocumentTitle;
                        if (!string.IsNullOrWhiteSpace(title)) form.Text = title;
                    };
                    view.CoreWebView2.WebMessageReceived += async (sender, ev) => {
                        try
                        {
                            var command = ev.TryGetWebMessageAsString();
                            if (command == "exit") { form.Close(); return; }
                            var parts = (command ?? "").Split(':');
                            if (parts[0] == "servers" || parts[0] == "create")
                            {
                                view.CoreWebView2.Navigate(Url + "?page=" + (parts[0] == "servers" ? "serversPage" : "installPage") + "&lang=" + (parts.Length > 1 && parts[1] == "tr" ? "tr" : "en"));
                                return;
                            }
                            if (command == null || !command.StartsWith("open:")) return;
                            var id = parts[1];
                            lock (L) OpenProfile(id);
                            if (id == "root") { view.CoreWebView2.Navigate(Url); return; }
                            var ready = ChildReady[id];
                            bool started = await System.Threading.Tasks.Task.Run(() => ready.WaitOne(15000));
                            if (!started) { System.Windows.Forms.MessageBox.Show(form, "Sunucu paneli başlatılamadı.", "RustyBlock"); return; }
                            var profile = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(AppRoot, "profiles", id, "profile.json")));
                            view.CoreWebView2.Navigate("http://localhost:" + Convert.ToInt32(profile["panel_port"]) + "/?lang=" + (parts.Length > 2 && parts[2] == "tr" ? "tr" : "en"));
                        }
                        catch (Exception ex) { System.Windows.Forms.MessageBox.Show(form, ex.Message, "RustyBlock"); }
                    };
                    view.CoreWebView2.Navigate(Url);
                } catch (Exception ex) {
                    System.Windows.Forms.MessageBox.Show(form, "Windows WebView2 Runtime gerekli.\n" + ex.Message, "RustyBlock"); form.Close();
                }
            };
            bool shutdownStarted = false, shutdownFinished = false;
            timer.Tick += (s, e) => { if (Quit.WaitOne(0)) form.Close(); };
            form.FormClosing += async (s, e) =>
            {
                if (shutdownFinished) return;
                e.Cancel = true;
                if (shutdownStarted) return;
                shutdownStarted = true;
                timer.Stop();
                Quit.Set();
                using (var progress = new Form {
                    Text = "RustyBlock", ClientSize = new System.Drawing.Size(380, 108),
                    StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog,
                    ControlBox = false, ShowInTaskbar = true
                })
                {
                    var label = new Label {
                        Text = "Sunucular kaydediliyor, kapanıyor...\nSaving servers, closing...",
                        Left = 20, Top = 14, Width = 340, Height = 42
                    };
                    var bar = new ProgressBar {
                        Left = 20, Top = 70, Width = 340, Height = 18,
                        Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30
                    };
                    progress.Controls.Add(label);
                    progress.Controls.Add(bar);
                    progress.Show();
                    form.Hide();
                    try { await System.Threading.Tasks.Task.Run(() => Shutdown()); }
                    catch (Exception ex) { System.Windows.Forms.MessageBox.Show(progress, ex.Message, "RustyBlock"); }
                    finally
                    {
                        shutdownFinished = true;
                        progress.Close();
                        form.Close();
                    }
                }
            };
            timer.Start(); Application.Run(form);
        }
    }

    static void Background(ThreadStart work)
    {
        new Thread(work) { IsBackground = true }.Start();
    }


    static string PropsFile { get { return Path.Combine(Dir, "server.properties"); } }
    static readonly string[] Modes = { "survival", "creative", "adventure", "spectator" };

    static Dictionary<string, string> ReadProps()
    {
        var map = new Dictionary<string, string>();
        try
        {
            if (File.Exists(PropsFile))
                foreach (var line in File.ReadAllLines(PropsFile))
                {
                    var i = line.IndexOf('=');
                    if (i > 0 && !line.StartsWith("#")) map[line.Substring(0, i)] = line.Substring(i + 1).Trim();
                }
        }
        catch (IOException) { }
        return map;
    }

    // Diğer satırlara dokunmadan sadece verilen anahtarları günceller.
    static void SetProps(Dictionary<string, string> values)
    {
        Directory.CreateDirectory(Dir);
        var lines = File.Exists(PropsFile) ? File.ReadAllLines(PropsFile).ToList() : new List<string>();
        foreach (var kv in values)
        {
            var i = lines.FindIndex(l => l.StartsWith(kv.Key + "="));
            if (i >= 0) lines[i] = kv.Key + "=" + kv.Value; else lines.Add(kv.Key + "=" + kv.Value);
        }
        File.WriteAllLines(PropsFile, lines, new UTF8Encoding(false));
    }

    static string ModeOf(string v)
    {
        int n;
        if (int.TryParse(v, out n) && n >= 0 && n < Modes.Length) return Modes[n]; // eski sürümler sayı kullanır
        return string.IsNullOrEmpty(v) ? "survival" : v.ToLowerInvariant();
    }

    static void SyncFromProps()
    {
        var p = ReadProps();
        int max;
        if (p.ContainsKey("server-port") && int.TryParse(p["server-port"], out max)) cfg["game_port"] = max;
        if (p.ContainsKey("max-players") && int.TryParse(p["max-players"], out max)) cfg["max_players"] = max;
        cfg["gamemode"] = ModeOf(p.ContainsKey("gamemode") ? p["gamemode"] : "");
        cfg["cracked"] = p.ContainsKey("online-mode") && p["online-mode"] == "false";
        cfg["difficulty"] = p.ContainsKey("difficulty") ? p["difficulty"] : "normal";
        cfg["view_distance"] = p.ContainsKey("view-distance") && int.TryParse(p["view-distance"], out max) ? max : 10;
        cfg["pvp"] = !p.ContainsKey("pvp") || p["pvp"] != "false";
    }

    static string[] Ops()
    {
        try
        {
            var file = Path.Combine(Dir, "ops.json");
            if (!File.Exists(file)) return new string[0];
            return ((System.Collections.IEnumerable)Json.DeserializeObject(File.ReadAllText(file))).Cast<object>()
                .Select(o => Convert.ToString(Get(o, "name"))).Where(n => !string.IsNullOrEmpty(n))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception) { return new string[0]; } // dosya o anda yazılıyor olabilir
    }

    static void Event(string title, string detail, string tag = "Success")
    {
        lock (L)
        {
            events.Insert(0, new { time = DateTime.Now.ToString("HH:mm"), title, detail, tag });
            if (events.Count > 5) events.RemoveAt(5);
        }
    }

    static string CheckJava(int required)
    {
        var home = Environment.GetEnvironmentVariable("JAVA_HOME");
        var exe = string.IsNullOrEmpty(home) ? "java" : Path.Combine(home, "bin", "java.exe");
        if (exe != "java" && !File.Exists(exe)) exe = "java";
        var found = 0;
        try
        {
            var info = new ProcessStartInfo(exe, "-version")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            using (var p = Process.Start(info))
            {
                var m = Regex.Match(p.StandardError.ReadToEnd(), "version \"(\\d+)(?:\\.(\\d+))?");
                if (m.Success) found = int.Parse(m.Groups[1].Value == "1" ? m.Groups[2].Value : m.Groups[1].Value);
            }
        }
        catch (System.ComponentModel.Win32Exception) { }
        if (found < required) throw new Exception("Java " + required + "+ is required: https://adoptium.net");
        return exe;
    }

    // Uygulama klasörüne (runtime\java-N) Temurin JRE indirir. 17+ isteyen sürümler için en son Java, eski sürümler için istenen Java.
    static string EnsureJava(WebClient web, int required)
    {
        var feature = required;
        var rel = Path.Combine("runtime", "java-" + feature, "bin", "java.exe");
        if (File.Exists(Path.Combine(Base, rel))) return rel;

        var root = Path.Combine(Base, "runtime");
        var zip = Path.Combine(root, "java.zip.part");
        var tmp = Path.Combine(root, "extract");
        var target = Path.Combine(root, "java-" + feature);
        Directory.CreateDirectory(root);
        lock (L) message = "Downloading Java " + feature + "...";
        web.DownloadFile(JavaZipUrl.Replace("{0}", feature.ToString()), zip);
        lock (L) message = "Extracting Java " + feature + "...";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        ZipFile.ExtractToDirectory(zip, tmp);
        var inner = Directory.GetDirectories(tmp).FirstOrDefault();
        if (inner == null) throw new Exception("Java download is incomplete, try again");
        Directory.Move(inner, target);
        Directory.Delete(tmp, true);
        File.Delete(zip);
        if (!File.Exists(Path.Combine(Base, rel))) throw new Exception("Java download is incomplete, try again");
        return rel;
    }

    static string JavaPath()
    {
        var own = cfg.ContainsKey("java_exe") ? Path.Combine(Base, Convert.ToString(cfg["java_exe"])) : "";
        return File.Exists(own) ? own : CheckJava(Convert.ToInt32(cfg["java"]));
    }

    static Dictionary<string, object> Fetch(WebClient web, string url)
    {
        return Json.Deserialize<Dictionary<string, object>>(web.DownloadString(url));
    }

    static object Get(object map, string key)
    {
        object value = null;
        var d = map as Dictionary<string, object>;
        if (d != null) d.TryGetValue(key, out value);
        return value;
    }

    // 1.7.2 öncesinin günlük biçimi farklı olduğu için listeye alınmıyor.
    static string Versions()
    {
        using (var web = new WebClient { Encoding = Encoding.UTF8 })
        {
            var list = new List<string>();
            foreach (var v in (System.Collections.IEnumerable)Fetch(web, Manifest)["versions"])
            {
                if ((string)Get(v, "type") != "release") continue;
                list.Add((string)Get(v, "id"));
                if (list[list.Count - 1] == "1.7.2") break;
            }
            return Json.Serialize(list);
        }
    }

    static void Install(string version, int ram, int maxPlayers, string kind, string contact)
    {
        try
        {
            using (var web = new WebClient { Encoding = Encoding.UTF8 })
            {
                lock (L) message = "Reading version list...";
                var entry = ((System.Collections.IEnumerable)Fetch(web, Manifest)["versions"]).Cast<object>()
                    .FirstOrDefault(v => (string)Get(v, "id") == version);
                if (entry == null) throw new Exception("Unknown version: " + version);
                var meta = Fetch(web, (string)Get(entry, "url"));
                var server = Get(Get(meta, "downloads"), "server");
                if (server == null) throw new Exception("No server file for this version");
                var java = Convert.ToInt32(Get(Get(meta, "javaVersion"), "majorVersion") ?? 8);
                var javaExe = EnsureJava(web, java);

                Directory.CreateDirectory(Dir);
                var target = Path.Combine(Dir, "server.jar");
                var part = target + ".part";
                lock (L) message = "Downloading " + version + "...";
                if (kind == "Paper")
                {
                    web.Headers[HttpRequestHeader.UserAgent] = "RustyBlock/2.0 (" + contact + ")";
                    var builds = Json.DeserializeObject(web.DownloadString("https://fill.papermc.io/v3/projects/paper/versions/" + version + "/builds"));
                    var build = ((System.Collections.IEnumerable)builds).Cast<object>()
                        .Where(b => {
                            long number;
                            return Convert.ToString(Get(b, "channel")) == "STABLE" &&
                                long.TryParse(Convert.ToString(Get(b, "id")), out number) && number >= 0;
                        })
                        .OrderByDescending(b => Convert.ToInt64(Get(b, "id")))
                        .FirstOrDefault();
                    var dl = Get(Get(build, "downloads"), "server:default");
                    if (dl == null) throw new Exception("No stable Paper build for this version");
                    web.DownloadFile(Convert.ToString(Get(dl, "url")), part);
                    using (var sha = SHA256.Create()) using (var file = File.OpenRead(part))
                        if (!BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").Equals(Convert.ToString(Get(Get(dl, "checksums"), "sha256")), StringComparison.OrdinalIgnoreCase))
                            throw new Exception("Downloaded file is corrupted, try again");
                }
                else
                {
                    web.DownloadFile((string)Get(server, "url"), part);
                    using (var sha = SHA1.Create()) using (var file = File.OpenRead(part))
                        if (!BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").Equals((string)Get(server, "sha1"), StringComparison.OrdinalIgnoreCase))
                            throw new Exception("Downloaded file is corrupted, try again");
                }
                if (kind == "Fabric")
                {
                    var loaders = Json.DeserializeObject(web.DownloadString("https://meta.fabricmc.net/v2/versions/loader/" + version));
                    var loader = ((System.Collections.IEnumerable)loaders).Cast<object>().Select(x => Get(x, "loader")).FirstOrDefault(x => true.Equals(Get(x, "stable")));
                    var installers = Json.DeserializeObject(web.DownloadString("https://meta.fabricmc.net/v2/versions/installer"));
                    var installer = ((System.Collections.IEnumerable)installers).Cast<object>().FirstOrDefault(x => true.Equals(Get(x, "stable")));
                    if (loader == null || installer == null) throw new Exception("Fabric version unavailable");
                    var launcher = Path.Combine(Dir, "fabric-server-launch.jar");
                    web.DownloadFile("https://meta.fabricmc.net/v2/versions/loader/" + version + "/" + Get(loader, "version") + "/" + Get(installer, "version") + "/server/jar", launcher + ".part");
                    if (File.Exists(launcher)) File.Replace(launcher + ".part", launcher, null); else File.Move(launcher + ".part", launcher);
                }
                if (File.Exists(target)) File.Replace(part, target, null); else File.Move(part, target);

                File.WriteAllText(Path.Combine(Dir, "eula.txt"), "eula=true\n");
                SetProps(new Dictionary<string, string> { { "max-players", maxPlayers.ToString() } });

                lock (L)
                {
                    cfg["version"] = version; cfg["type"] = kind; cfg["ram"] = ram; cfg["max_players"] = maxPlayers; cfg["java"] = java; cfg["java_exe"] = javaExe;
                    File.WriteAllText(CfgFile, Json.Serialize(cfg));
                    message = "Installed. You can start the server.";
                }
                Event("Server installed", version);
            }
        }
        catch (Exception e)
        {
            lock (L) message = "Error: " + e.Message;
            Event("Installation failed", e.Message, "Error");
        }
        lock (L) status = "offline";
    }

    static void Line(string line)
    {
        if (line == null) return;
        lock (L)
        {
            logs.Add(line);
            if (logs.Count > 300) logs.RemoveAt(0);
            if (status == "starting" && line.Contains("]: Done ("))
            {
                status = "online"; message = "";
                Event("Server started", "Version " + cfg["version"]);
            }
            var m = Regex.Match(line, @"\]: (\w{1,16}) (joined|left) the game$");
            if (!m.Success) return;
            var joined = m.Groups[2].Value == "joined";
            if (joined) players.Add(m.Groups[1].Value); else players.Remove(m.Groups[1].Value);
            Event("Player " + m.Groups[2].Value, m.Groups[1].Value, joined ? "+1 player" : "-1 player");
        }
    }

    static void Start()
    {
        if (!File.Exists(Jar)) throw new Exception("Install the server first");
        if (cfg.ContainsKey("game_port")) SetProps(new Dictionary<string, string> { { "server-port", Convert.ToString(cfg["game_port"]) } });
        var info = new ProcessStartInfo(JavaPath(),
            "-Dfile.encoding=UTF-8 -Dstdout.encoding=UTF-8 -Dstderr.encoding=UTF-8 -Xms1G -Xmx" +
            Convert.ToInt32(cfg["ram"]) + "G -jar " + Path.GetFileName(Jar) + " nogui")
        {
            WorkingDirectory = Dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        var p = new Process { StartInfo = info };
        p.OutputDataReceived += (s, e) => Line(e.Data);
        p.ErrorDataReceived += (s, e) => Line(e.Data);
        history.Clear();
        status = "starting"; message = "";
        try { p.Start(); }
        catch { status = "offline"; throw; }
        proc = p;
        started = DateTime.UtcNow;
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        Background(() =>
        {
            p.WaitForExit();
            var code = p.ExitCode;
            lock (L)
            {
                if (code != 0) message = "Server exited with code " + code + ". See Console.";
                Event("Server stopped", "Exit code " + code, code != 0 ? "Error" : "Success");
                players.Clear();
                status = "offline";
            }
        });
    }

    static void Send(string command)
    {
        if (proc == null || proc.HasExited) throw new Exception("Server is not running");
        var bytes = Encoding.UTF8.GetBytes(command.Replace("\r", " ").Replace("\n", " ") + "\n");
        proc.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
        proc.StandardInput.BaseStream.Flush();
    }

    static void Sample()
    {
        var last = TimeSpan.Zero;
        var id = 0;
        var clock = Stopwatch.StartNew();
        while (true)
        {
            lock (L)
            {
                try
                {
                    if (ProfileName != null && !IsRoot)
                    {
                        try
                        {
                            var profile = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(Base, "profile.json")));
                            ProfileName = Convert.ToString(profile["name"]);
                        }
                        catch (Exception) { } // Dosya yeniden yazılıyor olabilir.
                    }
                    if (proc != null && !proc.HasExited)
                    {
                        proc.Refresh();
                        var total = proc.TotalProcessorTime;
                        cpu = id == proc.Id ? (int)Math.Min(100, Math.Max(0, (total - last).TotalMilliseconds /
                            clock.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100)) : 0;
                        last = total; id = proc.Id;
                        used = proc.WorkingSet64 / 1073741824.0;
                        history.Add(new object[] { DateTime.Now.ToString("HH:mm"),
                            Math.Min(100, used / Convert.ToInt32(cfg["ram"]) * 100) });
                        if (history.Count > 180) history.RemoveAt(0);
                    }
                    else { cpu = 0; used = 0; }
                }
                catch (InvalidOperationException) { } // süreç tam o anda kapandı
                clock.Restart();
            }
            Thread.Sleep(2000);
        }
    }

    static object[] Profiles()
    {
        var result = new List<object> { new Dictionary<string, object> {
            { "id", "root" }, { "name", ProfileName }, { "panel_port", 8765 },
            { "game_port", cfg.ContainsKey("game_port") ? cfg["game_port"] : 25565 },
            { "version", cfg["version"] }, { "type", ServerType },
            { "description", cfg.ContainsKey("description") ? cfg["description"] : "" } } };
        var root = Path.Combine(AppRoot, "profiles");
        if (Directory.Exists(root)) foreach (var dir in Directory.GetDirectories(root))
        {
            var file = Path.Combine(dir, "profile.json");
            if (!File.Exists(file)) continue;
            try
            {
                var entry = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
                var config = Path.Combine(dir, "config.json");
                if (File.Exists(config))
                {
                    var saved = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(config));
                    foreach (var key in new[] { "version", "type", "game_port" })
                        if (saved.ContainsKey(key)) entry[key] = saved[key];
                }
                if (!entry.ContainsKey("description")) entry["description"] = "";
                result.Add(entry);
            }
            catch { }
        }
        return result.ToArray();
    }

    static void OpenProfile(string id)
    {
        if (!IsRoot) throw new Exception("Profilleri ana panelden aç.");
        if (id == "root") return;
        Guid parsed;
        if (!Guid.TryParseExact(id, "N", out parsed)) throw new Exception("Geçersiz profil.");
        var file = Path.Combine(AppRoot, "profiles", parsed.ToString("N"), "profile.json");
        if (!File.Exists(file)) throw new Exception("Profil bulunamadı.");
        Process child;
        if (Children.TryGetValue(id, out child) && !child.HasExited) return;
        if (!ChildStops.ContainsKey(id)) ChildStops[id] = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\RustyBlockStop_" + id);
        if (!ChildReady.ContainsKey(id)) ChildReady[id] = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\RustyBlockReady_" + id);
        if (!ChildDelete.ContainsKey(id)) ChildDelete[id] = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\RustyBlockDelete_" + id);
        if (!ChildDeleteAccepted.ContainsKey(id)) ChildDeleteAccepted[id] = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\RustyBlockDeleteAccepted_" + id);
        ChildReady[id].Reset();
        Children[id] = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--profile " + id) { UseShellExecute = false });
    }

    static string ServerDirectory(string id)
    {
        Guid parsed;
        if (!IsRoot || !Guid.TryParseExact(id, "N", out parsed)) throw new Exception("Invalid server.");
        var dir = Path.Combine(AppRoot, "profiles", parsed.ToString("N"));
        if (!File.Exists(Path.Combine(dir, "profile.json"))) throw new Exception("Server not found.");
        return dir;
    }

    static void RenameServer(string id, string name)
    {
        var dir = ServerDirectory(id);
        name = name.Trim();
        if (name.Length < 1 || name.Length > 48) throw new Exception("Server name must be 1-48 characters.");
        if (Profiles().Any(p => Convert.ToString(Get(p, "id")) != id &&
            string.Equals(Convert.ToString(Get(p, "name")), name, StringComparison.OrdinalIgnoreCase)))
            throw new Exception("This server name is already used.");
        var file = Path.Combine(dir, "profile.json");
        var profile = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
        profile["name"] = name;
        File.WriteAllText(file, Json.Serialize(profile));
    }

    static void SetServerDescription(string id, string description)
    {
        description = (description ?? "").Trim();
        if (description.Length > 120) throw new Exception("Description must be 120 characters or fewer.");
        if (description.Any(char.IsControl)) throw new Exception("Description cannot contain control characters.");
        if (id == "root" && IsRoot)
        {
            cfg["description"] = description;
            File.WriteAllText(CfgFile, Json.Serialize(cfg));
            return;
        }
        var dir = !IsRoot && id == ProfileId ? Base : ServerDirectory(id);
        var file = Path.Combine(dir, "profile.json");
        var profile = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
        profile["description"] = description;
        File.WriteAllText(file, Json.Serialize(profile));
    }

    static void DeleteServer(string id, bool confirmed)
    {
        var dir = ServerDirectory(id);
        if (!confirmed) throw new Exception("Deletion must be confirmed.");
        OpenProfile(id);
        if (!ChildReady[id].WaitOne(15000)) throw new Exception("Server panel could not be started.");
        ChildDeleteAccepted[id].Reset();
        ChildDelete[id].Set();
        if (!ChildDeleteAccepted[id].WaitOne(5000)) throw new Exception("Stop the server before deleting it.");
        if (!Children[id].WaitForExit(20000)) throw new Exception("Server panel did not close.");
        Directory.Delete(dir, true);
        Children[id].Dispose(); Children.Remove(id);
        ChildStops[id].Dispose(); ChildStops.Remove(id);
        ChildReady[id].Dispose(); ChildReady.Remove(id);
        ChildDelete[id].Dispose(); ChildDelete.Remove(id);
        ChildDeleteAccepted[id].Dispose(); ChildDeleteAccepted.Remove(id);
    }

    static void CreateProfile(Dictionary<string, object> data)
    {
        if (!IsRoot) throw new Exception("Sunucuyu ana panelden oluştur.");
        var name = Convert.ToString(Get(data, "name")).Trim();
        if (name.Length < 1 || name.Length > 48) throw new Exception("Sunucu adı 1–48 karakter olmalı.");
        ValidateInstall(data);
        var servers = Profiles();
        if (servers.Any(p => string.Equals(Convert.ToString(Get(p, "name")), name, StringComparison.OrdinalIgnoreCase)))
            throw new Exception("Bu sunucu adı zaten kullanılıyor.");
        var gamePorts = new HashSet<int>();
        foreach (var p in servers)
        {
            if (Get(p, "game_port") != null) gamePorts.Add(Convert.ToInt32(Get(p, "game_port")));
            else
            {
                var oldDir = Path.Combine(AppRoot, "profiles", Convert.ToString(Get(p, "id")));
                var oldProps = Path.Combine(oldDir, "server", "server.properties");
                if (File.Exists(oldProps))
                    foreach (var line in File.ReadAllLines(oldProps))
                        if (line.StartsWith("server-port=")) { int n; if (int.TryParse(line.Substring(12), out n)) gamePorts.Add(n); }
            }
        }
        int gamePort = 25565; while (gamePorts.Contains(gamePort)) gamePort++;
        if (gamePort > 65535) throw new Exception("Boş oyun portu bulunamadı.");
        var ports = servers.Select(p => Convert.ToInt32(Get(p, "panel_port"))).ToList();
        int port = 8766; while (ports.Contains(port)) port++;
        if (port > 65535) throw new Exception("Profil sınırına ulaşıldı.");
        var id = Guid.NewGuid().ToString("N");
        var dir = Path.Combine(AppRoot, "profiles", id); Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "profile.json"), Json.Serialize(new { id, name, description = "", panel_port = port, game_port = gamePort,
            version = Get(data, "version"), type = Get(data, "type") }));
        File.WriteAllText(Path.Combine(dir, "config.json"), Json.Serialize(new { game_port = gamePort, pending_install = data }));
        OpenProfile(id);
    }

    static void ValidateInstall(Dictionary<string, object> data)
    {
        if (!true.Equals(Get(data, "eula"))) throw new Exception("You must accept the Minecraft EULA");
        int ram = Convert.ToInt32(Get(data, "ram")), max = Convert.ToInt32(Get(data, "max_players"));
        if (ram < 1 || ram > 64 || max < 1 || max > 1000) throw new Exception("RAM must be 1-64 GB, players 1-1000");
        var version = Convert.ToString(Get(data, "version")).Trim();
        var kind = Convert.ToString(Get(data, "type"));
        if (kind != "Vanilla" && kind != "Fabric" && kind != "Paper") throw new Exception("Unknown server type");
        var contact = Convert.ToString(Get(data, "contact")).Trim();
        if (kind == "Paper" && !contact.Contains("@") && !contact.StartsWith("https://")) throw new Exception("Paper requires a contact email or URL");
        if (!Regex.IsMatch(version, @"^\d+(\.\d+){1,2}$")) throw new Exception("Invalid version");
    }

    static void Action(string name, Dictionary<string, object> data)
    {
        lock (L)
        {
            if (closingForDelete) throw new Exception("Server is closing.");
            if (name == "quit") Quit.Set();
            else if (name == "server-rename") RenameServer(Convert.ToString(Get(data, "id")), Convert.ToString(Get(data, "name")));
            else if (name == "server-description") SetServerDescription(Convert.ToString(Get(data, "id")), Convert.ToString(Get(data, "description")));
            else if (name == "server-delete") DeleteServer(Convert.ToString(Get(data, "id")), true.Equals(Get(data, "confirmed")));
            else if (name == "profile-create") CreateProfile(data);
            else if (name == "profile-open") OpenProfile(Convert.ToString(Get(data, "id")));
            else if (name == "address")
            {
                cfg["address"] = Convert.ToString(Get(data, "address")).Trim();
                File.WriteAllText(CfgFile, Json.Serialize(cfg));
            }
            else if (name == "op" || name == "deop")
            {
                var who = Convert.ToString(Get(data, "name")).Trim();
                if (!Regex.IsMatch(who, "^[A-Za-z0-9_]{1,16}$")) throw new Exception("Invalid player name");
                Send(name + " " + who);
            }
            else if (name == "command") Send(Convert.ToString(Get(data, "command")));
            else if (name == "stop") { Send("stop"); status = "stopping"; }
            else if (status != "offline") throw new Exception("Stop the server or wait for the current task first");
            else if (name == "plugin-delete") DeleteInstalledPlugin(Convert.ToString(Get(data, "jar")), true.Equals(Get(data, "confirmed")));
            else if (name == "plugin-config-save") SavePluginConfig(Convert.ToString(Get(data, "folder")),
                Convert.ToString(Get(data, "file")), Convert.ToString(Get(data, "content")));
            else if (name == "plugin-install") InstallPlugin(Convert.ToString(Get(data, "id")));
            else if (name == "start") Start();
            else if (name == "settings")
            {
                if (!File.Exists(Jar)) throw new Exception("Install the server first");
                var max = Convert.ToInt32(Get(data, "max_players"));
                var mode = Convert.ToString(Get(data, "gamemode"));
                var cracked = true.Equals(Get(data, "cracked"));
                if (max < 1 || max > 1000) throw new Exception("Max players must be 1-1000");
                if (Array.IndexOf(Modes, mode) < 0) throw new Exception("Unknown game mode");
                var difficulty = Convert.ToString(Get(data, "difficulty"));
                int view;
                if (!new[] { "peaceful", "easy", "normal", "hard" }.Contains(difficulty) || !int.TryParse(Convert.ToString(Get(data, "view_distance")), out view) || view < 2 || view > 32)
                    throw new Exception("Invalid gameplay settings");
                var pvp = true.Equals(Get(data, "pvp"));
                var old = ReadProps();
                var numeric = old.ContainsKey("gamemode") && old["gamemode"].Length > 0 && char.IsDigit(old["gamemode"][0]);
                SetProps(new Dictionary<string, string> {
                    { "max-players", max.ToString() },
                    { "gamemode", numeric ? Array.IndexOf(Modes, mode).ToString() : mode },
                    { "force-gamemode", "true" },
                    { "online-mode", cracked ? "false" : "true" }, { "difficulty", difficulty },
                    { "view-distance", view.ToString() }, { "pvp", pvp ? "true" : "false" } });
                cfg["max_players"] = max; cfg["gamemode"] = mode; cfg["cracked"] = cracked;
                cfg["difficulty"] = difficulty; cfg["view_distance"] = view; cfg["pvp"] = pvp;
                File.WriteAllText(CfgFile, Json.Serialize(cfg));
                message = "Settings saved. They apply the next time the server starts.";
            }
            else if (name == "server-icon")
            {
                if (!File.Exists(Jar)) throw new Exception("Install the server first");
                var encoded = Convert.ToString(Get(data, "image"));
                if (string.IsNullOrEmpty(encoded) || encoded.Length > 350000) throw new Exception("Server icon must be a PNG file under 256 KB.");
                byte[] bytes;
                try { bytes = Convert.FromBase64String(encoded); }
                catch (FormatException) { throw new Exception("Invalid PNG image."); }
                if (bytes.Length < 8 || bytes.Length > 262144 || bytes[0] != 137 || bytes[1] != 80 || bytes[2] != 78 || bytes[3] != 71 || bytes[4] != 13 || bytes[5] != 10 || bytes[6] != 26 || bytes[7] != 10)
                    throw new Exception("Server icon must be a PNG file under 256 KB.");
                using (var stream = new MemoryStream(bytes))
                using (var image = System.Drawing.Image.FromStream(stream))
                    if (image.Width != 64 || image.Height != 64 || image.RawFormat.Guid != System.Drawing.Imaging.ImageFormat.Png.Guid)
                        throw new Exception("Server icon must be exactly 64×64 pixels in PNG format.");
                var iconPath = Path.Combine(Dir, "server-icon.png");
                var tempPath = iconPath + ".tmp";
                File.WriteAllBytes(tempPath, bytes);
                if (File.Exists(iconPath)) File.Replace(tempPath, iconPath, null); else File.Move(tempPath, iconPath);
                message = "Server icon saved. It applies the next time the server starts.";
            }
            else if (name == "server-icon-remove")
            {
                if (!File.Exists(Jar)) throw new Exception("Install the server first");
                var iconPath = Path.Combine(Dir, "server-icon.png");
                if (File.Exists(iconPath)) File.Delete(iconPath);
                message = "Server icon removed. It applies the next time the server starts.";
            }
            else if (name == "install")
            {
                if (!true.Equals(Get(data, "eula"))) throw new Exception("You must accept the Minecraft EULA");
                int ram = Convert.ToInt32(Get(data, "ram")), max = Convert.ToInt32(Get(data, "max_players"));
                if (ram < 1 || ram > 64 || max < 1 || max > 1000) throw new Exception("RAM must be 1-64 GB, players 1-1000");
                var version = Convert.ToString(Get(data, "version")).Trim();
                var kind = Convert.ToString(Get(data, "type"));
                if (kind != "Vanilla" && kind != "Fabric" && kind != "Paper") throw new Exception("Unknown server type");
                var contact = Convert.ToString(Get(data, "contact")).Trim();
                if (kind == "Paper" && !contact.Contains("@") && !contact.StartsWith("https://")) throw new Exception("Paper requires a contact email or URL");
                if (!Regex.IsMatch(version, @"^\d+(\.\d+){1,2}$")) throw new Exception("Invalid version");
                status = "installing";
                Background(() => Install(version, ram, max, kind, contact));
            }
            else throw new Exception("Unknown action");
        }
    }

    static string State()
    {
        lock (L)
        {
            var state = new Dictionary<string, object>(cfg);
            state["profiles"] = IsRoot ? Profiles().Where(p => Convert.ToString(Get(p, "id")) != "root" || File.Exists(Jar) || status == "installing").ToArray() : new object[0];
            state["is_root"] = IsRoot; state["profile_name"] = ProfileName;
            state["profile_id"] = ProfileId;
            if (!IsRoot)
            {
                var profileFile = Path.Combine(Base, "profile.json");
                if (File.Exists(profileFile))
                    try { state["description"] = Get(Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(profileFile)), "description") ?? ""; }
                    catch { state["description"] = ""; }
            }
            state["has_server_icon"] = File.Exists(Path.Combine(Dir, "server-icon.png"));
            state["status"] = status; state["message"] = message; state["installed"] = File.Exists(Jar);
            state["uptime"] = status == "online" || status == "stopping" ? (int)(DateTime.UtcNow - started).TotalSeconds : 0;
            state["players"] = players.ToArray(); state["events"] = events; state["logs"] = logs;
            state["cpu"] = cpu; state["cores"] = Environment.ProcessorCount; state["used"] = used; state["history"] = history; state["ops"] = Ops();
            return Json.Serialize(state);
        }
    }

    static void Reply(HttpListenerContext c, int code, string body, string type = "application/json")
    {
        var raw = Encoding.UTF8.GetBytes(body);
        c.Response.StatusCode = code;
        c.Response.ContentType = type + "; charset=utf-8";
        c.Response.ContentLength64 = raw.Length;
        c.Response.OutputStream.Write(raw, 0, raw.Length);
        c.Response.Close();
    }

    static void ReplyBytes(HttpListenerContext c, int code, byte[] raw, string type)
    {
        c.Response.StatusCode = code;
        c.Response.ContentType = type;
        c.Response.ContentLength64 = raw.Length;
        c.Response.OutputStream.Write(raw, 0, raw.Length);
        c.Response.Close();
    }

    static void Handle(HttpListenerContext c)
    {
        try
        {
            var req = c.Request;
            var path = req.Url.AbsolutePath;
            var home = req.HttpMethod == "GET" && path == "/";
            var local = req.UserHostName == "localhost:" + Port;
            if (!local || (!home && req.Headers["X-Token"] != Token))
                Reply(c, 403, "{\"error\":\"Forbidden. Reload the page.\"}");
            else if (home)
                using (var page = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")))
                    Reply(c, 200, page.ReadToEnd().Replace("__TOKEN__", Token).Replace("__LOGO__", LogoData()), "text/html");
            else if (req.HttpMethod == "GET" && path == "/api/state") Reply(c, 200, State());
            else if (req.HttpMethod == "GET" && path == "/api/server-icon")
            {
                var iconPath = Path.Combine(Dir, "server-icon.png");
                if (File.Exists(iconPath)) ReplyBytes(c, 200, File.ReadAllBytes(iconPath), "image/png");
                else Reply(c, 404, "{\"error\":\"Server icon not found.\"}");
            }
            else if (req.HttpMethod == "GET" && path == "/api/plugin-files")
            {
                try { Reply(c, 200, InstalledPlugins()); }
                catch (Exception e) { Reply(c, 400, Json.Serialize(new { error = e.Message })); }
            }
            else if (req.HttpMethod == "GET" && path == "/api/plugin-config")
            {
                try { Reply(c, 200, Json.Serialize(new { content = File.ReadAllText(PluginConfigFile(req.QueryString["folder"], req.QueryString["file"])) })); }
                catch (Exception e) { Reply(c, 400, Json.Serialize(new { error = e.Message })); }
            }
            else if (req.HttpMethod == "GET" && path == "/api/plugins")
            {
                try { Reply(c, 200, SearchPlugins(req.QueryString["q"] ?? "", req.QueryString["offset"] ?? "0", req.QueryString["sort"] ?? "relevance")); }
                catch (Exception e) { Reply(c, 400, Json.Serialize(new { error = e.Message })); }
            }
            else if (req.HttpMethod == "GET" && path == "/api/versions")
            {
                try { Reply(c, 200, Versions()); }
                catch (Exception e) { Reply(c, 502, Json.Serialize(new { error = e.Message })); }
            }
            else if (req.HttpMethod == "POST")
            {
                try
                {
                    string body;
                    using (var reader = new StreamReader(req.InputStream, Encoding.UTF8)) body = reader.ReadToEnd();
                    Action(path.Substring(path.LastIndexOf('/') + 1), Json.Deserialize<Dictionary<string, object>>(body));
                    Reply(c, 200, "{\"ok\":true}");
                }
                catch (Exception e) { Reply(c, 400, Json.Serialize(new { error = e.Message })); }
            }
            else Reply(c, 404, "{\"error\":\"Not found\"}");
        }
        catch (Exception) { } // tarayıcı bağlantıyı kesti
    }

    static void Shutdown()
    {
        if (IsRoot)
        {
            foreach (var signal in ChildStops.Values) signal.Set();
            foreach (var child in Children.Values) { try { child.WaitForExit(35000); } catch { } }
        }
        Process p;
        lock (L)
        {
            p = proc;
        }
        try
        {
            if (p == null || p.HasExited) return;
            lock (L) Send("stop"); // dünya kaydedilsin
            if (!p.WaitForExit(30000)) KillTree(p);
        }
        catch (Exception) { }
    }
}

