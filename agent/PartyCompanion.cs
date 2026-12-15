// party-companion · 电脑这头的小程序（Windows）
// 跑在玩游戏的那台电脑上，主动连你自己的中转（relay），AI 经它看屏幕、按键、动鼠标，坐在你旁边一起玩。
// 只走系统正常的键鼠输入（SendInput），不碰游戏进程、内存和文件，不做任何躲检测、装成真人的事。
// 安全：一串动作做完自动松开所有键；断线、中转说停、这台电脑上按 F9，立刻全松开。F9 再按一次才继续。
// 账号密码、验证码由人自己输，这个程序不碰登录。
// 用 Windows 自带的 csc（.NET Framework 4，C# 5 语法）编译，不用装任何东西。
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

public static class PartyCompanion
{
    const string VER = "8";
    static bool fake;                       // 假手假眼：没有 Windows 也能把连中转这条路跑通（测试用）
    static string baseUrl, key;
    static ClientWebSocket ws;
    static readonly object sendLock = new object();
    static volatile bool cancel;            // 让正在跑的那串动作停下
    static volatile bool paused;            // 这台电脑上按了 F9：不接动作，直到再按一次
    static volatile bool busy;
    static readonly HashSet<string> held = new HashSet<string>();
    public static readonly List<string> FakeLog = new List<string>();
    static JavaScriptSerializer json;

    // 最外面兜一层：出了没想到的错，把错是什么一行行打出来、也写进旁边的 party-companion-error.txt，窗口留着等她截图
    public static int Main(string[] args)
    {
        try { Init(); return Run(args); } // Main 自己不碰任何别的库里的类型：缺库的错也要落进下面这个 catch
        catch (Exception e)
        {
            var sb = new StringBuilder("party-companion " + VER + " crashed\r\n");
            for (Exception x = e; x != null; x = x.InnerException)
            {
                try { sb.Append(x.GetType().FullName).Append("\r\n"); } catch { }
                try { sb.Append("  ").Append(x.Message).Append("\r\n"); } catch { sb.Append("  (no message)\r\n"); }
                try { sb.Append(x.StackTrace).Append("\r\n"); } catch { }
            }
            try { Console.WriteLine(sb.ToString()); } catch { }
            try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "party-companion-error.txt"), sb.ToString(), Encoding.UTF8); } catch { }
            try { Console.WriteLine("Keep a screenshot of this window for debugging. Press Enter to close."); Console.ReadLine(); } catch { }
            return 7;
        }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void Init() { json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }; }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static int Run(string[] args)
    {
        string dir = AppDomain.CurrentDomain.BaseDirectory;
        string conf = Path.Combine(dir, "config.json");
        foreach (string a in args) { if (a == "--fake") fake = true; else if (a.StartsWith("--config=")) conf = a.Substring(9); }
        // 配置两种来法：旁边的 config.json；或者中转把配置接在 exe 文件尾巴上（命令行被禁用的云电脑：浏览器下载一个文件双击就行）
        string confText = File.Exists(conf) ? File.ReadAllText(conf, Encoding.UTF8) : TailConfig();
        if (confText == null) { Console.WriteLine("No config found. Run install.ps1 again."); Console.ReadLine(); return 7; }
        var c = json.Deserialize<Dictionary<string, object>>(confText);
        baseUrl = Convert.ToString(c["base"]).TrimEnd('/'); key = Convert.ToString(c["key"]);
        try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
        try { ServicePointManager.CheckCertificateRevocationList = false; } catch { }
        if (!fake) { try { SetProcessDPIAware(); } catch { } }
        Console.WriteLine("party-companion " + VER + (fake ? " (fake)" : "") + "  F9 = stop / continue.  Close this window to take the AI's hands away.");
        if (!fake) { var hk = new Thread(HotkeyLoop); hk.IsBackground = true; hk.Start(); }
        int fails = 0;
        while (true)
        {
            int code = Session();
            ReleaseAll("disconnect");
            if (code == 401) { Console.WriteLine("Key refused. Check AGENT_KEY in config.json matches the relay. Press Enter to close."); if (!fake) Console.ReadLine(); return 7; }
            fails = code == 0 ? 0 : fails + 1;
            Thread.Sleep(Math.Min(15000, 2000 + fails * 1500));
        }
    }

    static string TailConfig()
    {
        try
        {
            byte[] all = File.ReadAllBytes(System.Reflection.Assembly.GetExecutingAssembly().Location);
            int n = Math.Min(800, all.Length); string tail = Encoding.ASCII.GetString(all, all.Length - n, n);
            int i = tail.LastIndexOf("\nLANPC:"); return i < 0 ? null : tail.Substring(i + 7).Trim();
        }
        catch { return null; }
    }

    // 一次连接：连上、收指令，断了就返回
    static int Session()
    {
        cancel = true; // 上一串没做完的先停
        ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ws.Options.SetRequestHeader("X-LanPc-Key", key);
        string url = (baseUrl.StartsWith("https") ? "wss" + baseUrl.Substring(5) : "ws" + baseUrl.Substring(4)) + "/api/lan-pc/ws";
        try { ws.ConnectAsync(new Uri(url), CancellationToken.None).Wait(20000); }
        catch (Exception e) { Console.WriteLine(Now() + " cannot connect: " + Flat(e)); return KeyRefused() ? 401 : 1; }
        if (ws.State != WebSocketState.Open) { Console.WriteLine(Now() + " cannot connect (timeout)"); return 1; }
        Console.WriteLine(Now() + " connected");
        int sw = 0, sh = 0; if (!fake) { sw = GetSystemMetrics(0); sh = GetSystemMetrics(1); }
        Send(new Dictionary<string, object> { { "type", "hello" }, { "info", new Dictionary<string, object> { { "host", Environment.MachineName }, { "screen", new int[] { sw, sh } }, { "ver", VER }, { "fake", fake } } } });
        var beat = new Timer(delegate { try { Send(new Dictionary<string, object> { { "type", "beat" }, { "paused", paused } }); } catch { } }, null, 10000, 10000);
        var buf = new byte[64 * 1024]; var ms = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None).Result;
                if (r.MessageType == WebSocketMessageType.Close) break;
                ms.Write(buf, 0, r.Count);
                if (!r.EndOfMessage) continue;
                string text = Encoding.UTF8.GetString(ms.ToArray()); ms.SetLength(0);
                Dictionary<string, object> m;
                try { m = json.Deserialize<Dictionary<string, object>>(text); } catch { continue; }
                Handle(m);
            }
        }
        catch (Exception e) { Console.WriteLine(Now() + " disconnected: " + Flat(e)); }
        finally { beat.Dispose(); try { ws.Abort(); } catch { } }
        return 0;
    }

    // 连不上时问一句中转：是线不通，还是钥匙作废了（重新配对过）。只有明确回 401 才算作废
    static bool KeyRefused()
    {
        try
        {
            var q = (HttpWebRequest)WebRequest.Create(baseUrl + "/api/lan-pc/check");
            q.Headers["X-LanPc-Key"] = key; q.Timeout = 10000;
            using (q.GetResponse()) { return false; }
        }
        catch (WebException e) { var r = e.Response as HttpWebResponse; return r != null && (int)r.StatusCode == 401; }
        catch { return false; }
    }

    static void Handle(Dictionary<string, object> m)
    {
        object id = m.ContainsKey("id") ? m["id"] : null;
        string op = m.ContainsKey("op") ? Convert.ToString(m["op"]) : "";
        try
        {
            if (op == "stop") { ReleaseAll("stop"); Reply(id, true, null, null); }
            else if (op == "info") Reply(id, true, null, new Dictionary<string, object> { { "paused", paused }, { "busy", busy }, { "title", fake ? "fake" : ForegroundTitle() }, { "held", new List<string>(held).ToArray() } });
            else if (op == "shot") { int width = m.ContainsKey("width") ? Convert.ToInt32(m["width"]) : 960; int[] rg = Region(m); int n = m.ContainsKey("n") ? Math.Max(1, Math.Min(12, Convert.ToInt32(m["n"]))) : 1; int gap = m.ContainsKey("gap") ? Math.Max(30, Math.Min(2000, Convert.ToInt32(m["gap"]))) : 300; int q = m.ContainsKey("q") ? Math.Max(30, Math.Min(90, Convert.ToInt32(m["q"]))) : 62; ThreadPool.QueueUserWorkItem(delegate { try { Reply(id, true, null, Shot(width, rg, n, gap, q)); } catch (Exception e) { Reply(id, false, "shot failed: " + Flat(e), null); } }); }
            else if (op == "seq")
            {
                if (paused) { Reply(id, false, "这台电脑上按了 F9 停着，再按一次 F9 才继续", null); return; }
                if (busy) { Reply(id, false, "上一串动作还没做完", null); return; }
                var steps = m["steps"] as ArrayList; if (steps == null) { var arr = m["steps"] as object[]; steps = arr == null ? new ArrayList() : new ArrayList(arr); }
                busy = true; cancel = false;
                var t = new Thread(delegate () { int done = 0; bool stopped = false; try { done = RunSeq(steps, out stopped); Reply(id, true, null, new Dictionary<string, object> { { "done", done }, { "stopped", stopped } }); } catch (Exception e) { Reply(id, false, Flat(e), null); } finally { ReleaseHeld(); busy = false; } });
                t.IsBackground = true; t.Start();
            }
            else if (op == "fish")
            {
                if (paused) { Reply(id, false, "这台电脑上按了 F9 停着，再按一次 F9 才继续", null); return; }
                if (busy) { Reply(id, false, "上一串动作还没做完", null); return; }
                busy = true; cancel = false;
                var t = new Thread(delegate () { try { Reply(id, true, null, Fish(m)); } catch (Exception e) { Reply(id, false, Flat(e), null); } finally { ReleaseHeld(); busy = false; } });
                t.IsBackground = true; t.Start();
            }
            else if (op == "follow")
            {
                if (paused) { Reply(id, false, "这台电脑上按了 F9 停着，再按一次 F9 才继续", null); return; }
                if (busy) { Reply(id, false, "上一串动作还没做完", null); return; }
                busy = true; cancel = false;
                var t = new Thread(delegate () { try { Reply(id, true, null, Follow(m)); } catch (Exception e) { Reply(id, false, Flat(e), null); } finally { ReleaseHeld(); busy = false; } });
                t.IsBackground = true; t.Start();
            }
            else Reply(id, false, "不认识的指令", null);
        }
        catch (Exception e) { Reply(id, false, Flat(e), null); }
    }

    // ── 动作 ──
    const int MAX_SEQ_MS = 21000; // 中转那头按 20 秒卡，这里再卡一道
    static int RunSeq(ArrayList steps, out bool stopped)
    {
        stopped = false; int done = 0; var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (object o in steps)
        {
            if (cancel || paused || sw.ElapsedMilliseconds > MAX_SEQ_MS) { stopped = true; break; }
            var s = (Dictionary<string, object>)o; string t = Convert.ToString(s["t"]);
            if (t == "tap") { string k = Convert.ToString(s["key"]); Key(k, true); bool cut = Nap(Num(s, "ms", 80)); Key(k, false); if (cut) { stopped = true; break; } Nap(30); }
            else if (t == "down") Key(Convert.ToString(s["key"]), true);
            else if (t == "up") Key(Convert.ToString(s["key"]), false);
            else if (t == "wait") { if (Nap(Num(s, "ms", 200))) { stopped = true; break; } }
            else if (t == "move") Mouse(0x0001, Num(s, "dx", 0), Num(s, "dy", 0), 0);
            else if (t == "moveto") { if (fake) FakeLog.Add("moveto " + Num(s, "x", 0) + "," + Num(s, "y", 0)); else SetCursorPos(Num(s, "x", 0), Num(s, "y", 0)); }
            else if (t == "wheel") Mouse(0x0800, 0, 0, Num(s, "d", 0) * 120);
            else if (t == "text") { if (TypeText(Convert.ToString(s["s"]))) { stopped = true; break; } }
            else throw new Exception("不认识的动作：" + t);
            done++;
        }
        return done;
    }
    // 睡一会儿；中途被叫停就提前醒，返回 true
    static bool Nap(int ms) { int left = ms; while (left > 0) { if (cancel || paused) return true; int step = Math.Min(20, left); Thread.Sleep(step); left -= step; } return cancel || paused; }
    static int Num(Dictionary<string, object> s, string k, int d) { return s.ContainsKey(k) && s[k] != null ? Convert.ToInt32(Convert.ToDouble(s[k])) : d; }

    static void ReleaseHeld() { string[] ks; lock (held) { ks = new List<string>(held).ToArray(); } foreach (string k in ks) Key(k, false); }
    static void ReleaseAll(string why)
    {
        cancel = true;
        ReleaseHeld();
        if (why != "disconnect" || busy) Console.WriteLine(Now() + " released all keys (" + why + ")");
    }

    static readonly Dictionary<string, int> VK = new Dictionary<string, int> {
        { "space", 0x20 }, { "enter", 0x0D }, { "esc", 0x1B }, { "tab", 0x09 }, { "shift", 0xA0 }, { "ctrl", 0xA2 }, { "alt", 0xA4 }, { "backspace", 0x08 },
        { "left", 0x25 }, { "up", 0x26 }, { "right", 0x27 }, { "down", 0x28 } };
    static void Key(string k, bool down)
    {
        lock (held) { if (down) held.Add(k); else held.Remove(k); }
        if (fake) { lock (FakeLog) FakeLog.Add((down ? "down " : "up ") + k); Console.WriteLine("  " + (down ? "down " : "up ") + k); return; }
        if (k == "mouse_left") { Mouse(down ? 0x0002u : 0x0004u, 0, 0, 0); return; }
        if (k == "mouse_right") { Mouse(down ? 0x0008u : 0x0010u, 0, 0, 0); return; }
        if (k == "mouse_middle") { Mouse(down ? 0x0020u : 0x0040u, 0, 0, 0); return; }
        int vk;
        if (k.Length == 1 && ((k[0] >= 'a' && k[0] <= 'z') || (k[0] >= '0' && k[0] <= '9'))) vk = char.ToUpper(k[0]);
        else if (k.Length >= 2 && k[0] == 'f' && char.IsDigit(k[1])) vk = 0x6F + int.Parse(k.Substring(1));
        else if (!VK.TryGetValue(k, out vk)) throw new Exception("不认识的键：" + k);
        bool ext = vk >= 0x25 && vk <= 0x28;
        var inp = new INPUT[1]; inp[0].type = 1;
        inp[0].U.ki.wScan = (ushort)MapVirtualKey((uint)vk, 0);
        inp[0].U.ki.dwFlags = 0x0008u | (down ? 0u : 0x0002u) | (ext ? 0x0001u : 0u); // 扫描码，游戏认这个
        SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
    }
    // 打字（中文也行）：12/15 在她微信里一个字一个字送，中文输入法把标点后面那个字吞了；改成跟她自己一样「复制 + Ctrl+V」，
    // 先记下她剪贴板里原来的字，粘完放回去。没有回车，所以打完不会自己发出去
    static bool TypeText(string text)
    {
        var sb = new StringBuilder(); foreach (char ch in text) if (ch >= 0x20) sb.Append(ch);
        string clean = sb.ToString(); if (clean.Length == 0) return false;
        if (cancel || paused) return true;
        if (fake) { lock (FakeLog) FakeLog.Add("paste " + clean); Console.WriteLine("  paste " + clean.Length + " chars"); return false; }
        // 陈老二提醒的三件事：剪贴板里是图片、文件这些不是纯文字的东西就不动（放不回去）；粘完等微信读走再放回；放回前确认剪贴板还是我写的那段，没被她新复制的东西换掉
        string old = null; bool hadText = false, other = false;
        OnSta(delegate { try { var d = System.Windows.Forms.Clipboard.GetDataObject(); hadText = System.Windows.Forms.Clipboard.ContainsText(); other = !hadText && d != null && d.GetFormats().Length > 0; if (hadText) old = System.Windows.Forms.Clipboard.GetText(); } catch { } });
        if (other) throw new Exception("她剪贴板里现在是图片或文件，怕盖掉放不回去，这次没打字；请她先随便复制一段字再叫我");
        // 写进去以后再读一遍确认是这段，写不进去就不按 Ctrl+V（不然会把她剪贴板里原来的东西，可能是口令，粘进聊天框；发布审查查出来的）
        bool ready = false;
        OnSta(delegate { try { System.Windows.Forms.Clipboard.SetText(clean); ready = System.Windows.Forms.Clipboard.ContainsText() && System.Windows.Forms.Clipboard.GetText() == clean; } catch { ready = false; } });
        if (!ready) throw new Exception("写剪贴板没成功，怕把她原来复制的东西粘出去，这次没打字");
        Thread.Sleep(80);
        Key("ctrl", true); Thread.Sleep(40); Key("v", true); Thread.Sleep(50); Key("v", false); Thread.Sleep(30); Key("ctrl", false);
        Thread.Sleep(700);
        OnSta(delegate { try { bool mine = System.Windows.Forms.Clipboard.ContainsText() && System.Windows.Forms.Clipboard.GetText() == clean; if (mine) { if (hadText && old != null) System.Windows.Forms.Clipboard.SetText(old); else System.Windows.Forms.Clipboard.Clear(); } } catch { } });
        return cancel || paused;
    }
    // 剪贴板只能在 STA 线程上碰
    static void OnSta(ThreadStart f) { var t = new Thread(f); t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start(); t.Join(3000); }
    static void Mouse(uint flags, int dx, int dy, int data)
    {
        if (fake) { lock (FakeLog) FakeLog.Add("mouse " + flags + " " + dx + "," + dy + " " + data); return; }
        var inp = new INPUT[1]; inp[0].type = 0;
        inp[0].U.mi.dx = dx; inp[0].U.mi.dy = dy; inp[0].U.mi.mouseData = (uint)data; inp[0].U.mi.dwFlags = flags;
        SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    // F9：这台电脑上的急停。按一下全松开并停住，再按一下继续
    static void HotkeyLoop()
    {
        bool was = false;
        while (true)
        {
            bool now = (GetAsyncKeyState(0x78) & 0x8000) != 0;
            if (now && !was) { paused = !paused; if (paused) ReleaseAll("F9"); Console.WriteLine(Now() + (paused ? " PAUSED by F9 (press F9 again to continue)" : " continue")); }
            was = now; Thread.Sleep(40);
        }
    }

    // ── 眼睛 ──
    const string TINY_JPEG = "/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////wgALCAABAAEBAREA/8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxA=";
    // 区域 [x,y,w,h]，屏幕像素；不给就是整屏
    static int[] Region(Dictionary<string, object> m)
    {
        var a = m.ContainsKey("region") ? (m["region"] as ArrayList) : null; if (a == null && m.ContainsKey("region") && m["region"] is object[]) a = new ArrayList((object[])m["region"]);
        if (a == null || a.Count != 4) return null;
        return new int[] { Convert.ToInt32(a[0]), Convert.ToInt32(a[1]), Convert.ToInt32(a[2]), Convert.ToInt32(a[3]) };
    }
    // n 张连拍（间隔 gap 毫秒）拼成一张格子图，只传一次；省得每张都走一趟网
    static Dictionary<string, object> Shot(int width, int[] rg, int n, int gap, int q)
    {
        if (fake) return new Dictionary<string, object> { { "data", TINY_JPEG + new string('A', 200) }, { "w", 1920 }, { "h", 1080 }, { "sw", width }, { "sh", width * 9 / 16 }, { "n", n }, { "cols", 1 }, { "title", "fake" } };
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        int rx = 0, ry = 0, rw = w, rh = h;
        if (rg != null) { rx = Math.Max(0, Math.Min(w - 8, rg[0])); ry = Math.Max(0, Math.Min(h - 8, rg[1])); rw = Math.Max(8, Math.Min(w - rx, rg[2])); rh = Math.Max(8, Math.Min(h - ry, rg[3])); }
        int sw = Math.Min(width, rw), sh = Math.Max(1, (int)Math.Round(rh * (double)sw / rw));
        int cols = n <= 1 ? 1 : (n <= 4 ? 2 : (n <= 9 ? 3 : 4)), rows = (n + cols - 1) / cols;
        using (var sheet = new System.Drawing.Bitmap(sw * cols, sh * rows))
        using (var gs = System.Drawing.Graphics.FromImage(sheet))
        using (var grab = new System.Drawing.Bitmap(rw, rh))
        using (var gg = System.Drawing.Graphics.FromImage(grab))
        {
            gs.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            var sw0 = System.Diagnostics.Stopwatch.StartNew();
            for (int k = 0; k < n; k++)
            {
                if (k > 0) { int due = k * gap - (int)sw0.ElapsedMilliseconds; if (due > 0) Thread.Sleep(due); }
                gg.CopyFromScreen(rx, ry, 0, 0, new System.Drawing.Size(rw, rh));
                gs.DrawImage(grab, (k % cols) * sw, (k / cols) * sh, sw, sh);
            }
            long capMs = sw0.ElapsedMilliseconds; var enc = System.Diagnostics.Stopwatch.StartNew();
            string data = Jpeg(sheet, q);
            // 几段各花多久（截+缩、压成图），中转再减出路上花的时间，好比较多大的图最划算
            return new Dictionary<string, object> { { "data", data }, { "w", w }, { "h", h }, { "sw", sw }, { "sh", sh }, { "n", n }, { "cols", cols }, { "region", new int[] { rx, ry, rw, rh } }, { "title", ForegroundTitle() }, { "cap_ms", (int)capMs }, { "enc_ms", (int)enc.ElapsedMilliseconds }, { "q", q } };
        }
    }
    static string Jpeg(System.Drawing.Bitmap bmp, long q)
    {
        System.Drawing.Imaging.ImageCodecInfo codec = null;
        foreach (var ci in System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()) if (ci.MimeType == "image/jpeg") codec = ci;
        var ep = new System.Drawing.Imaging.EncoderParameters(1);
        ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, q);
        using (var ms = new MemoryStream()) { bmp.Save(ms, codec, ep); return Convert.ToBase64String(ms.ToArray()); }
    }
    // 截一块屏幕缩到 outW 宽，压成 JPEG（钓上来的卡、没钓上时看一眼）
    static string JpegOf(int x, int y, int w, int h, int outW)
    {
        int ow = Math.Min(outW, w), oh = Math.Max(1, h * ow / w);
        using (var grab = new System.Drawing.Bitmap(w, h)) using (var gg = System.Drawing.Graphics.FromImage(grab))
        using (var outb = new System.Drawing.Bitmap(ow, oh)) using (var go = System.Drawing.Graphics.FromImage(outb))
        {
            gg.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(w, h));
            go.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            go.DrawImage(grab, 0, 0, ow, oh);
            return Jpeg(outb, 70L);
        }
    }
    // 屏幕上一块的像素（BGRA），bmp 的大小就是这块的大小
    static byte[] Grab(System.Drawing.Bitmap bmp, System.Drawing.Graphics g, int x, int y, out int stride)
    {
        g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(bmp.Width, bmp.Height));
        var d = bmp.LockBits(new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try { stride = d.Stride; var buf = new byte[d.Stride * d.Height]; Marshal.Copy(d.Scan0, buf, 0, buf.Length); return buf; }
        finally { bmp.UnlockBits(d); }
    }
    // ── 钓鱼反射：在这台电脑上自己盯，不用每一眼都传回中转 ──
    // 一竿：（可选）按住左键蓄力甩竿 → 盯头顶那块等黄色「!」→ 一出现就收线（按 hold/gap 一下一下按）→ 张力表（绿色）出现过又消失就算这一竿完了
    static int CountPix(System.Drawing.Bitmap bmp, System.Drawing.Graphics g, int x, int y, int kind)
    {
        g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(bmp.Width, bmp.Height));
        var rect = new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height);
        var d = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        int n = 0;
        try
        {
            var buf = new byte[d.Stride * d.Height]; Marshal.Copy(d.Scan0, buf, 0, buf.Length);
            for (int row = 0; row < d.Height; row += 2)
                for (int col = 0; col < d.Width; col += 2)
                {
                    int o = row * d.Stride + col * 4; int b = buf[o], gg = buf[o + 1], r = buf[o + 2];
                    if (kind == 0 ? (r > 200 && gg > 160 && b < 90 && r - b > 130) : (gg > 140 && r < 150 && b < 110 && gg - b > 60)) n++;
                }
        }
        finally { bmp.UnlockBits(d); }
        return n;
    }
    static double Dbl(Dictionary<string, object> s, string k, double d) { return s.ContainsKey(k) && s[k] != null ? Convert.ToDouble(s[k]) : d; }
    // 张力表：数绿色（表在不在），找橙色小三角在表里横向的位置（0 最左，1 最右）；第一次看到表时记下本来就是橙色的像素（黄区边上），之后不算它们
    static double Pointer(System.Drawing.Bitmap bmp, System.Drawing.Graphics g, int x, int y, ref bool[] baseMask, out int green)
    {
        g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(bmp.Width, bmp.Height));
        var d = bmp.LockBits(new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        green = 0; int W = bmp.Width / 2, H = bmp.Height / 2; var mask = new bool[W * H]; int minX = int.MaxValue, maxX = -1, gx0 = int.MaxValue, gx1 = -1, n = 0; long sx = 0;
        try
        {
            var buf = new byte[d.Stride * d.Height]; Marshal.Copy(d.Scan0, buf, 0, buf.Length);
            for (int row = 0; row < H; row++)
                for (int col = 0; col < W; col++)
                {
                    int o = row * 2 * d.Stride + col * 2 * 4; int b = buf[o], gg = buf[o + 1], r = buf[o + 2];
                    if (gg > 140 && r < 150 && b < 110 && gg - b > 60) { green++; if (col < gx0) gx0 = col; }
                    if ((r > 140 && gg > 120 && b < 100) || (r > 200 && b < 110)) { if (col > gx1) gx1 = col; }
                    if (r > 190 && gg > 90 && gg < 175 && b < 90 && r - gg > 60) mask[row * W + col] = true;
                }
        }
        finally { bmp.UnlockBits(d); }
        if (green < 4) return -1;
        if (baseMask == null) { baseMask = mask; return 0; }
        for (int i = 0; i < mask.Length; i++) if (mask[i] && !baseMask[i]) { int c = i % W; sx += c; n++; if (c < minX) minX = c; if (c > maxX) maxX = c; }
        if (gx1 <= gx0) return 0;
        if (n < 3) return -2; // 表在，三角没找到
        return Math.Max(0, Math.Min(1, ((double)sx / n - gx0) / (gx1 - gx0)));
    }
    static Dictionary<string, object> Fish(Dictionary<string, object> m)
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        // 没给 bite 就自己找「!」：屏幕中间一大块（v8）；给了就照旧盯那块，数黄色够数也算（v5～7 真钓上来过的办法）
        bool autoBite = !m.ContainsKey("bite") || m["bite"] == null;
        int[] bite = Box(m, "bite", new int[] { w * 30 / 100, h * 12 / 100, w * 40 / 100, h * 60 / 100 }, w, h);
        int[] gauge = Box(m, "gauge", new int[] { w / 2 - 240, h * 78 / 100, 480, h * 20 / 100 }, w, h);
        int castMs = Math.Max(0, Math.Min(3000, Num(m, "cast_ms", 0)));
        int waitMs = Math.Max(1000, Math.Min(90000, Num(m, "wait_ms", 45000)));
        int reelMax = Math.Max(1000, Math.Min(20000, Num(m, "reel_ms", 15000)));
        int yellowNeed = Math.Max(4, Num(m, "yellow", 25)), greenNeed = Math.Max(4, Num(m, "green", 60));
        int bangMin = Math.Max(3, Math.Min(400, Num(m, "bang_min", 8)));
        var r = new Dictionary<string, object>();
        r["bite_mode"] = autoBite ? "auto" : "box";
        if (fake) { r["result"] = "fake"; return r; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (castMs > 0) { Key("mouse_left", true); bool cut = Nap(castMs); Key("mouse_left", false); if (cut) { r["result"] = "stopped"; return r; } Nap(1200); }
        using (var bb = new System.Drawing.Bitmap(bite[2], bite[3]))
        using (var bg = System.Drawing.Graphics.FromImage(bb))
        using (var gaugeBmp = new System.Drawing.Bitmap(gauge[2], gauge[3])) using (var gg = System.Drawing.Graphics.FromImage(gaugeBmp))
        {
            int peak = 0, peakNew = 0; long bitAt = -1; var wait = System.Diagnostics.Stopwatch.StartNew();
            bool[] calm = null; long lastCalm = 0;
            while (wait.ElapsedMilliseconds < waitMs)
            {
                if (cancel || paused) { r["result"] = "stopped"; r["peak_yellow"] = peak; return r; }
                int stride; byte[] px = Grab(bb, bg, bite[0], bite[1], out stride);
                int mw, mh; bool[] mask = LanVision.YellowMask(px, stride, bite[2], bite[3], 2, out mw, out mh);
                int y = 0; foreach (bool v in mask) if (v) y++;
                if (y > peak) peak = y;
                long t = wait.ElapsedMilliseconds;
                if (!autoBite && y >= yellowNeed) { bitAt = sw.ElapsedMilliseconds; r["bite_how"] = "count"; break; }
                // 前 0.6 秒记下本来就黄的东西（灯、叶子、招牌），之后只看新冒出来的
                if (calm == null || t < 600) { calm = Or(calm, mask); lastCalm = t; Thread.Sleep(30); continue; }
                int fresh; int[] bang = LanVision.FindBang(mask, calm, mw, mh, bangMin, 1500, out fresh);
                if (fresh > peakNew) peakNew = fresh;
                if (bang != null)
                {
                    bitAt = sw.ElapsedMilliseconds; r["bite_how"] = "bang";
                    r["bite_box"] = new int[] { bite[0] + bang[0] * 2, bite[1] + bang[1] * 2, bang[2] * 2, bang[3] * 2 };
                    break;
                }
                // 每 2 秒把晃来晃去的零碎黄点并进底图，免得风吹叶子越攒越多
                if (t - lastCalm > 2000) { calm = Or(calm, mask); lastCalm = t; }
                Thread.Sleep(30);
            }
            r["peak_yellow"] = peak; r["peak_new"] = peakNew; r["waited_ms"] = (int)wait.ElapsedMilliseconds;
            if (bitAt < 0) { r["result"] = "no_bite"; r["why"] = "no_bite"; r["after_img"] = JpegOf(0, 0, w, h, 640); return r; }
            r["bite_at_ms"] = (int)bitAt;
            // 收线：张力表上橙色小三角从左往右走，绿→黄→红；走到 hi（黄区中间，她定）就松手，退回 lo 以下或歇满 rest 再拉——到红区线会断
            double hi = Math.Max(0.2, Math.Min(0.95, Dbl(m, "hi", 0.78))), lo = Math.Max(0.0, Math.Min(hi - 0.05, Dbl(m, "lo", 0.55)));
            int restMax = Math.Max(200, Math.Min(5000, Num(m, "rest", 2500)));
            bool seen = false, pulling = true; int peakGreen = 0, presses = 1; long goneSince = -1, stateSince = 0; double peakFrac = 0, lastFrac = 0;
            bool[] baseMask = null; var trace = new List<string>(); long lastTrace = -1000;
            var hist = new List<long>(); var histF = new List<double>();
            var reel = System.Diagnostics.Stopwatch.StartNew();
            Key("mouse_left", true);
            while (reel.ElapsedMilliseconds < reelMax)
            {
                if (cancel || paused) { r["result"] = "stopped"; break; }
                int gq; double frac = Pointer(gaugeBmp, gg, gauge[0], gauge[1], ref baseMask, out gq);
                if (gq > peakGreen) peakGreen = gq;
                long t = reel.ElapsedMilliseconds;
                if (gq >= greenNeed) { seen = true; goneSince = -1; } else if (seen && goneSince < 0) goneSince = t;
                if (seen && goneSince >= 0 && t - goneSince > 700) { r["result"] = "done"; break; }
                if (!seen && t > 4000) { r["result"] = "no_gauge"; break; }
                // 三角丢了（陈老二提醒）：上一次已经过了 lo 就当它还在往右，松手；还在左边就接着拉
                bool lost = frac == -2;
                if (lost) frac = lastFrac >= lo ? 1.0 : lastFrac;
                if (frac >= 0) lastFrac = frac;
                if (frac > peakFrac && frac < 1.0) peakFrac = frac;
                if (!lost && frac >= 0) { hist.Add(t); histF.Add(frac); }
                if (pulling && frac >= hi) { Key("mouse_left", false); pulling = false; stateSince = t; }
                else if (!pulling && (frac <= lo || t - stateSince > restMax)) { Key("mouse_left", true); pulling = true; stateSince = t; presses++; }
                if (t - lastTrace >= 250) { trace.Add(t + ":" + (frac < 0 ? "-" : frac.ToString("0.00")) + (pulling ? "P" : "r")); lastTrace = t; }
                Thread.Sleep(20);
            }
            Key("mouse_left", false);
            // 张力表消失前 1.5 秒里三角最远到哪：冲进红区多半是线断了
            double endMax = 0; long endAt = goneSince >= 0 ? goneSince : reel.ElapsedMilliseconds;
            for (int i = 0; i < hist.Count; i++) if (hist[i] >= endAt - 1500 && hist[i] <= endAt && histF[i] > endMax) endMax = histF[i];
            r["presses"] = presses; r["gauge_seen"] = seen; r["peak_green"] = peakGreen; r["peak_frac"] = Math.Round(peakFrac, 2); r["end_max"] = Math.Round(endMax, 2);
            if (trace.Count > 80) trace = trace.GetRange(trace.Count - 80, 80);
            r["trace"] = string.Join(" ", trace.ToArray());
            if (!r.ContainsKey("result")) r["result"] = "reel_timeout";
            r["reel_ms"] = (int)reel.ElapsedMilliseconds;
            // 钓上来会在屏幕上方中间弹一张亮黄卡（鱼名、品质、几千克）：等它 3 秒，看到就截下来交回去
            bool caught = false; string res = Convert.ToString(r["result"]);
            if (res == "done")
            {
                int cx0 = w * 30 / 100, cw = w * 40 / 100, ch = h * 22 / 100;
                using (var cb = new System.Drawing.Bitmap(cw, ch)) using (var cg = System.Drawing.Graphics.FromImage(cb))
                {
                    var cwatch = System.Diagnostics.Stopwatch.StartNew();
                    while (cwatch.ElapsedMilliseconds < 3000 && !cancel && !paused)
                    {
                        int st; byte[] p = Grab(cb, cg, cx0, 0, out st);
                        if (LanVision.CardFrac(p, st, cw, ch, 4) >= 0.12) { caught = true; Nap(350); r["catch_img"] = JpegOf(cx0, 0, cw, ch, 640); break; }
                        Thread.Sleep(60);
                    }
                }
            }
            r["caught"] = caught;
            r["why"] = LanVision.Why(caught, res, endMax, (int)reel.ElapsedMilliseconds);
            if (!caught && res != "stopped") r["after_img"] = JpegOf(0, 0, w, h, 640);
        }
        return r;
    }
    static bool[] Or(bool[] a, bool[] b) { if (a == null || a.Length != b.Length) return (bool[])b.Clone(); for (int i = 0; i < a.Length; i++) a[i] = a[i] || b[i]; return a; }

    // ── 跟着她走（v8）：她的小动物框在 box（屏幕像素），本机每 0.12 秒看一眼、认出她在哪，偏了转视角、远了往前走；
    // 跟丢超过 lost_ms 就松开所有键停下，不乱找。只看屏幕、只按键鼠
    static Dictionary<string, object> Follow(Dictionary<string, object> m)
    {
        int W = GetSystemMetrics(0), H = GetSystemMetrics(1); const int S = 4;
        var r = new Dictionary<string, object>();
        int[] box = Box(m, "box", null, W, H);
        if (box == null) throw new Exception("follow 要带 box：她在屏幕上的框 [x,y,w,h]");
        int maxMs = Math.Max(1000, Math.Min(120000, Num(m, "ms", 30000)));
        int lostMs = Math.Max(300, Math.Min(5000, Num(m, "lost_ms", 1500)));
        double near = Math.Max(0.05, Math.Min(0.9, Dbl(m, "near", 0.30)));
        double gain = Math.Max(0, Math.Min(2, Dbl(m, "gain", 0.35))) * (Num(m, "turn", 1) < 0 ? -1 : 1);
        double thr = Math.Max(0.2, Math.Min(0.95, Dbl(m, "thr", 0.5)));
        string fwd = m.ContainsKey("key") && m["key"] != null ? Convert.ToString(m["key"]).ToLower() : "w";
        if (fake) { r["result"] = "fake"; return r; }
        using (var bmp = new System.Drawing.Bitmap(W, H)) using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            int stride, gw, gh;
            byte[] gray = LanVision.Gray(Grab(bmp, g, 0, 0, out stride), stride, W, H, S, out gw, out gh);
            int tx = Math.Max(0, Math.Min(gw - 6, box[0] / S)), ty = Math.Max(0, Math.Min(gh - 6, box[1] / S));
            int tw = Math.Max(6, Math.Min(gw - tx, box[2] / S)), th = Math.Max(6, Math.Min(gh - ty, box[3] / S));
            byte[] tpl = LanVision.Crop(gray, gw, tx, ty, tw, th);
            int cx = tx + tw / 2, cy = ty + th / 2, lastH = th, frames = 0, seenFrames = 0; bool walking = false;
            long lastSeen = 0, lastTrace = -1000; var trace = new List<string>(); var sw = System.Diagnostics.Stopwatch.StartNew();
            string result = "timeout";
            while (sw.ElapsedMilliseconds < maxMs)
            {
                if (cancel || paused) { result = "stopped"; break; }
                long t0 = sw.ElapsedMilliseconds;
                gray = LanVision.Gray(Grab(bmp, g, 0, 0, out stride), stride, W, H, S, out gw, out gh); frames++;
                int[] hit = LanVision.Track(gray, gw, gh, tpl, tw, th, cx, cy, Math.Max(tw, th) * 2 + 10);
                double score = hit == null ? 0 : hit[4] / 1000.0;
                long t = sw.ElapsedMilliseconds;
                if (hit != null && score >= thr)
                {
                    seenFrames++; lastSeen = t; cx = hit[0] + hit[2] / 2; cy = hit[1] + hit[3] / 2; lastH = hit[3];
                    int dx; bool walk;
                    LanVision.Steer((double)cx / gw - 0.5, (double)hit[3] / gh, near, gain, W, 140, out dx, out walk);
                    if (dx != 0) Mouse(0x0001, dx, 0, 0);
                    if (walk != walking) { Key(fwd, walk); walking = walk; }
                    // 认得很准时慢慢换成她现在的样子（转身、走近变大）
                    if (score > 0.8) { byte[] now = LanVision.Crop(gray, gw, hit[0], hit[1], hit[2], hit[3]); if (hit[2] != tw || hit[3] != th) now = LanVision.Resize(now, hit[2], hit[3], tw, th); for (int i = 0; i < tpl.Length; i++) tpl[i] = (byte)((tpl[i] * 85 + now[i] * 15) / 100); }
                }
                else
                {
                    if (walking) { Key(fwd, false); walking = false; }
                    if (t - lastSeen > lostMs) { result = "lost"; break; }
                }
                if (t - lastTrace >= 500) { trace.Add(t + ":" + (hit == null ? "-" : (cx * S) + "," + (cy * S) + "," + score.ToString("0.00")) + (walking ? "W" : "")); lastTrace = t; }
                int left = 120 - (int)(sw.ElapsedMilliseconds - t0); if (left > 0 && Nap(left)) { result = "stopped"; break; }
            }
            if (walking) Key(fwd, false);
            r["result"] = result; r["frames"] = frames; r["seen_frames"] = seenFrames; r["ms"] = (int)sw.ElapsedMilliseconds;
            r["frame_ms"] = frames > 0 ? (int)(sw.ElapsedMilliseconds / frames) : 0;
            r["last_box"] = new int[] { (cx - tw / 2) * S, (cy - lastH / 2) * S, tw * S, lastH * S };
            if (trace.Count > 80) trace = trace.GetRange(trace.Count - 80, 80);
            r["trace"] = string.Join(" ", trace.ToArray());
        }
        return r;
    }
    static int[] Box(Dictionary<string, object> m, string k, int[] d, int w, int h)
    {
        int[] a = null;
        if (m.ContainsKey(k)) { var tmp = new Dictionary<string, object>(); tmp["region"] = m[k]; a = Region(tmp); }
        if (a == null) a = d;
        if (a == null) return null;
        int x = Math.Max(0, Math.Min(w - 8, a[0])), y = Math.Max(0, Math.Min(h - 8, a[1]));
        return new int[] { x, y, Math.Max(8, Math.Min(w - x, a[2])), Math.Max(8, Math.Min(h - y, a[3])) };
    }
    static string ForegroundTitle() { var sb = new StringBuilder(200); GetWindowText(GetForegroundWindow(), sb, 200); return sb.ToString(); }

    // ── 线 ──
    static void Reply(object id, bool ok, string error, Dictionary<string, object> extra)
    {
        var d = extra ?? new Dictionary<string, object>();
        d["id"] = id; d["ok"] = ok; if (error != null) d["error"] = error;
        try { Send(d); } catch { }
    }
    static void Send(object o)
    {
        var bytes = Encoding.UTF8.GetBytes(json.Serialize(o));
        lock (sendLock) { ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None).Wait(30000); }
    }
    static string Flat(Exception e) { while (e.InnerException != null) e = e.InnerException; return e.Message; }
    static string Now() { return DateTime.Now.ToString("HH:mm:ss"); }

    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public InputUnion U; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
}

// ==VISION BEGIN==（这一段只用 System，中转那边能单独拿出来拿真截图测）
// 看画面的小算法：都吃 BGRA 像素（stride 是一行多少字节），不碰屏幕、不碰键鼠
public static class LanVision
{
    // 头顶「!」那种黄（v5 起一直用的）
    public static bool Yellow(int r, int g, int b) { return r > 200 && g > 160 && b < 90 && r - b > 130; }
    // 钓上来那张卡的亮黄（12/15 真截图量的：255,232,80 上下）；设置菜单那种暗一点的黄（g 200～210）不算
    public static bool CardYellow(int r, int g, int b) { return r > 235 && g > 218 && b < 125 && r - b > 120; }

    // 一块图里亮黄卡的颜色占多少（隔 step 取一点）
    public static double CardFrac(byte[] px, int stride, int w, int h, int step)
    {
        int n = 0, tot = 0;
        for (int y = 0; y < h; y += step)
            for (int x = 0; x < w; x += step) { int o = y * stride + x * 4; tot++; if (CardYellow(px[o + 2], px[o + 1], px[o])) n++; }
        return tot == 0 ? 0 : (double)n / tot;
    }

    // 黄色掩码（隔 step 取一点），mw/mh 是掩码的宽高
    public static bool[] YellowMask(byte[] px, int stride, int w, int h, int step, out int mw, out int mh)
    {
        mw = (w + step - 1) / step; mh = (h + step - 1) / step; var m = new bool[mw * mh];
        for (int y = 0, my = 0; y < h; y += step, my++)
            for (int x = 0, mx = 0; x < w; x += step, mx++) { int o = y * stride + x * 4; m[my * mw + mx] = Yellow(px[o + 2], px[o + 1], px[o]); }
        return m;
    }

    // 找「!」：底图里没有的新黄色连成一块，大小在 minPix..maxPix（掩码点数），竖着长（高 ≥ 1.2 宽：NPC 头顶圆圆的黄色说话泡泡不算，12/15 截图里见过）。
    // 找到返回 [x,y,w,h,点数]（掩码坐标），没有返回 null；newCount 是新黄色一共多少点（调阈值用）
    public static int[] FindBang(bool[] mask, bool[] baseMask, int mw, int mh, int minPix, int maxPix, out int newCount)
    {
        newCount = 0; int n = mw * mh; var fresh = new bool[n];
        for (int i = 0; i < n; i++) if (mask[i] && (baseMask == null || !Near(baseMask, mw, mh, i))) { fresh[i] = true; newCount++; }
        if (newCount < minPix) return null;
        var seen = new bool[n]; var stack = new int[n]; int[] best = null;
        for (int i = 0; i < n; i++)
        {
            if (!fresh[i] || seen[i]) continue;
            int sp = 0, cnt = 0, x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1; stack[sp++] = i; seen[i] = true;
            while (sp > 0)
            {
                int p = stack[--sp]; int px = p % mw, py = p / mw; cnt++;
                if (px < x0) x0 = px; if (px > x1) x1 = px; if (py < y0) y0 = py; if (py > y1) y1 = py;
                for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++)
                {
                    int qx = px + dx, qy = py + dy; if (qx < 0 || qy < 0 || qx >= mw || qy >= mh) continue;
                    int q = qy * mw + qx; if (fresh[q] && !seen[q]) { seen[q] = true; stack[sp++] = q; }
                }
            }
            int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
            if (cnt < minPix || cnt > maxPix || bh < bw * 1.2) continue;
            if (best == null || cnt > best[4]) best = new int[] { x0, y0, bw, bh, cnt };
        }
        return best;
    }
    // 底图里这一点或旁边一点是黄的（画面抖一个像素不算新东西）
    static bool Near(bool[] b, int mw, int mh, int i)
    {
        int x = i % mw, y = i / mw;
        for (int dy = -1; dy <= 1; dy++) for (int dx = -1; dx <= 1; dx++) { int qx = x + dx, qy = y + dy; if (qx >= 0 && qy >= 0 && qx < mw && qy < mh && b[qy * mw + qx]) return true; }
        return false;
    }

    // 灰度缩小图：每 s×s 一格取平均（跟人用的，1920 屏 s=4 → 480×270）
    public static byte[] Gray(byte[] px, int stride, int w, int h, int s, out int gw, out int gh)
    {
        gw = w / s; gh = h / s; var g = new byte[gw * gh]; int area = s * s;
        for (int gy = 0; gy < gh; gy++)
            for (int gx = 0; gx < gw; gx++)
            {
                int sum = 0;
                for (int yy = 0; yy < s; yy++) { int o = (gy * s + yy) * stride + gx * s * 4; for (int xx = 0; xx < s; xx++, o += 4) sum += (px[o + 2] * 77 + px[o + 1] * 150 + px[o] * 29) >> 8; }
                g[gy * gw + gx] = (byte)(sum / area);
            }
        return g;
    }
    public static byte[] Crop(byte[] g, int gw, int x, int y, int w, int h)
    {
        var t = new byte[w * h]; for (int yy = 0; yy < h; yy++) Array.Copy(g, (y + yy) * gw + x, t, yy * w, w); return t;
    }
    public static byte[] Resize(byte[] t, int tw, int th, int nw, int nh)
    {
        var o = new byte[nw * nh];
        for (int y = 0; y < nh; y++) for (int x = 0; x < nw; x++) o[y * nw + x] = t[Math.Min(th - 1, y * th / nh) * tw + Math.Min(tw - 1, x * tw / nw)];
        return o;
    }
    // 模板在 (x,y) 处的相似度（归一化互相关，-1..1；画面平的地方给 0）
    public static double Ncc(byte[] g, int gw, byte[] t, int tw, int th, int x, int y)
    {
        double st = 0, sg = 0, stt = 0, sgg = 0, stg = 0; int n = tw * th;
        for (int yy = 0; yy < th; yy++)
        {
            int go = (y + yy) * gw + x, to = yy * tw;
            for (int xx = 0; xx < tw; xx++) { int a = t[to + xx], b = g[go + xx]; st += a; sg += b; stt += a * a; sgg += b * b; stg += a * b; }
        }
        double vt = stt - st * st / n, vg = sgg - sg * sg / n; if (vt < n * 4 || vg < n * 4) return 0;
        return (stg - st * sg / n) / Math.Sqrt(vt * vg);
    }
    // 在上一次位置附近找模板（大小 0.85/1/1.15 三档），先隔 2 粗找再细找；返回 [x,y,w,h,分数×1000]
    public static int[] Track(byte[] g, int gw, int gh, byte[] t, int tw, int th, int cx, int cy, int radius)
    {
        int[] best = null; double bs = -2;
        foreach (double sc in new double[] { 1.0, 0.85, 1.15 })
        {
            int nw = Math.Max(6, (int)Math.Round(tw * sc)), nh = Math.Max(6, (int)Math.Round(th * sc));
            if (nw >= gw || nh >= gh) continue;
            byte[] st = sc == 1.0 ? t : Resize(t, tw, th, nw, nh);
            int xa = Math.Max(0, cx - nw / 2 - radius), xb = Math.Min(gw - nw, cx - nw / 2 + radius);
            int ya = Math.Max(0, cy - nh / 2 - radius), yb = Math.Min(gh - nh, cy - nh / 2 + radius);
            int bx = -1, by = -1; double s0 = -2;
            for (int y = ya; y <= yb; y += 2) for (int x = xa; x <= xb; x += 2) { double s = Ncc(g, gw, st, nw, nh, x, y); if (s > s0) { s0 = s; bx = x; by = y; } }
            if (bx < 0) continue;
            for (int y = Math.Max(ya, by - 1); y <= Math.Min(yb, by + 1); y++) for (int x = Math.Max(xa, bx - 1); x <= Math.Min(xb, bx + 1); x++) { double s = Ncc(g, gw, st, nw, nh, x, y); if (s > s0) { s0 = s; bx = x; by = y; } }
            if (s0 > bs + (sc == 1.0 ? 0 : 0.02)) { bs = s0; best = new int[] { bx, by, nw, nh, (int)Math.Round(s0 * 1000) }; }
        }
        return best;
    }
    // 怎么跟：cx 是她相对屏幕中心的横向位置（-0.5..0.5），hFrac 是她占屏幕多高。
    // 偏了就转视角（dx 鼠标像素），离得远又基本对着她就往前走；够近了就站住
    public static void Steer(double cx, double hFrac, double near, double gain, int screenW, int turnMax, out int dx, out bool walk)
    {
        double raw = cx * screenW * gain; if (Math.Abs(cx) < 0.03) raw = 0;
        dx = (int)Math.Round(Math.Max(-turnMax, Math.Min(turnMax, raw)));
        walk = hFrac < near && Math.Abs(cx) < 0.22;
    }
    // 这一竿为什么没上来：看张力表消失前那一小段三角冲到哪
    public static string Why(bool caught, string result, double endMax, int reelMs)
    {
        if (caught) return "caught";
        if (result == "no_bite") return "no_bite";
        if (result == "no_gauge") return "no_gauge";
        if (result == "stopped") return "stopped";
        if (result == "reel_timeout") return "reel_timeout";
        if (endMax >= 0.92) return "line_snap";
        return "escaped";
    }
}
// ==VISION END==
