// Bangla Voice Type: hold Win + Alt to type what you say in Bangla, or Win + Ctrl to type it translated into English.
// Audio is transcribed (and translated) by the Gemini API. Built with the C# compiler that ships with Windows (C# 5).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        ServicePointManager.Expect100Continue = false; // send the audio right away instead of waiting a round trip first
        ServicePointManager.UseNagleAlgorithm = false;

        // Test mode: BanglaVoice.exe --test file.wav [en]  writes the result to %APPDATA%\BanglaVoice\test.txt
        if (args.Length >= 2 && args[0] == "--test")
        {
            bool english = args.Length >= 3 && args[2] == "en";
            var app = new App(true);
            string result;
            try
            {
                byte[] wav = File.ReadAllBytes(args[1]);
                byte[] pcm = new byte[wav.Length - 44];
                Array.Copy(wav, 44, pcm, 0, pcm.Length);
                if (args.Length >= 4 && args[3] == "mulaw") wav = Recorder.ToMuLawWav(pcm, BitConverter.ToInt32(wav, 24));
                if (!Recorder.HasSpeech(pcm)) result = "NO SPEECH (not sent to Gemini)";
                else
                {
                    Result r = app.Transcribe(wav, english);
                    result = "BANGLA: " + r.Bangla + Environment.NewLine + "ENGLISH: " + r.English;
                }
            }
            catch (Exception ex) { result = "ERROR: " + ex.Message; }
            File.WriteAllText(Path.Combine(app.DataDir, "test.txt"), result, Encoding.UTF8);
            return;
        }

        // Mic check: BanglaVoice.exe --rectest  records 3 seconds and writes rectest.wav and rectest.txt
        if (args.Length == 1 && args[0] == "--rectest")
        {
            string dir = new App(true).DataDir;
            var rec = new Recorder();
            string err = rec.Start();
            DateTime started = DateTime.Now;
            Thread.Sleep(3000);
            byte[] pcm = err == null ? rec.Stop() : new byte[0];
            if (err == null) File.WriteAllBytes(Path.Combine(dir, "rectest.wav"), Recorder.ToWav(pcm));
            File.WriteAllText(Path.Combine(dir, "rectest.txt"), err ?? ("bytes=" + pcm.Length + " seconds=" + (pcm.Length / 32000.0) + " peak=" + Recorder.Peak(pcm)));
            return;
        }

        bool created;
        using (var mutex = new Mutex(true, "BanglaVoiceType_SingleInstance", out created))
        {
            if (!created)
            {
                MessageBox.Show("Bangla Voice আগে থেকেই চালু আছে। নিচে ডানদিকে tray তে icon টা দেখুন।", "Bangla Voice");
                return;
            }
            Application.EnableVisualStyles();
            Application.Run(new App(false));
        }
    }
}

class Result
{
    public string Bangla = "";
    public string English = "";
}

class App : ApplicationContext
{
    const string PromptIntro =
        "You will receive a voice recording. The speaker mostly speaks Bengali (Bangladesh), sometimes mixed with English, sometimes fully in English. " +
        "Return JSON with the fields below.\n";

    const string PromptBangla =
        "\"bangla\": an exact and complete transcript of everything that was said. Never skip, shorten, summarize or add words. " +
        "Write it in Bengali script. English loanwords used inside Bengali speech (like order, payment, delivery, office) are written in Bengali script (অর্ডার, পেমেন্ট, ডেলিভারি, অফিস). " +
        "If the speaker says a whole sentence in English, keep that sentence in English. " +
        "Keep names, brand names, numbers, prices and dates exactly as said. Add natural punctuation and end Bengali sentences with ।. " +
        "Remove only filler sounds such as um, uh, আ, উম.\n";

    const string PromptEnglish =
        "\"english\": the same message written in natural, fluent English, the way a native speaker would write it. Translate the meaning, not word by word. " +
        "Keep the speaker's tone: casual stays casual, polite or formal stays polite or formal. " +
        "Keep every detail: names, brands, numbers, prices and dates. Do not add or drop any information. " +
        "Keep Islamic greetings and phrases as they are said, in English letters (Assalamu Alaikum, Inshallah, Alhamdulillah).\n";

    const string PromptEnd =
        "Never include timestamps. Never guess or invent words: if the recording is silent, only noise, or has no clear speech, return every field as an empty string.";

    // Default words.txt: names and brands the speaker uses often, so Gemini spells them right.
    const string DefaultWords =
        "# One name or brand per line. Gemini will spell these exactly like this.\r\n" +
        "WhatsApp\r\nShopify\r\nAmazon\r\nbKash\r\nDaraz\r\n";

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "BanglaVoice";
    const int TailMs = 450;       // keep recording a little after the keys are released so the last word is not cut
    const int KeepRecordings = 5;
    const int KeepHistory = 20;

    readonly string dataDir;
    readonly Control ui;
    readonly Pill pill;
    readonly NotifyIcon tray;
    readonly Native.LowLevelKeyboardProc hookProc; // kept as a field so the GC does not collect it
    readonly List<Dictionary<string, object>> history = new List<Dictionary<string, object>>();
    ToolStripMenuItem historyMenu;
    IntPtr hook;

    string apiKey;
    string words = "";
    string model = "gemini-3.5-flash";
    // Used in order when the main model is busy or its free daily limit is used up. Each model has its own free limit.
    string[] fallbackModels = { "gemini-flash-lite-latest", "gemini-3.1-flash-lite" };

    // Hotkey state, touched only on the UI thread (the hook runs there too)
    bool winDown, altDown, ctrlDown, combo, cancelled;
    bool comboEnglish;

    // Recording state
    Recorder recorder;
    bool recEnglish;
    DateTime recStart;
    System.Windows.Forms.Timer tailTimer;

    string lastWav;
    bool lastEnglish;

    public string DataDir { get { return dataDir; } }

    public App(bool testOnly)
    {
        dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BanglaVoice");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(RecordingsDir);
        if (testOnly)
        {
            LoadSettings();
            return;
        }

        ui = new Control();
        ui.CreateControl();
        IntPtr unused = ui.Handle;

        pill = new Pill();
        LoadSettings();
        LoadHistory();

        tray = new NotifyIcon();
        tray.Icon = MakeIcon();
        tray.Text = "Bangla Voice (Win+Alt বাংলা, Win+Ctrl English)";
        tray.ContextMenuStrip = BuildMenu();
        tray.Visible = true;

        if (string.IsNullOrEmpty(apiKey))
        {
            AskKey();
            SetStartup(true);
        }

        hookProc = HookCallback;
        hook = Native.SetWindowsHookEx(13, hookProc, Native.GetModuleHandle(null), 0);

        After(3000, TrimMemory);

        if (!string.IsNullOrEmpty(apiKey))
            tray.ShowBalloonTip(3000, "Bangla Voice চালু হয়েছে",
                "Win + Alt চেপে ধরে বলুন: বাংলায় লিখবে।\nWin + Ctrl চেপে ধরে বলুন: ইংরেজিতে লিখবে।", ToolTipIcon.Info);
    }

    // ---------- settings, history ----------

    string KeyFile { get { return Path.Combine(dataDir, "key.dat"); } }
    string HistoryFile { get { return Path.Combine(dataDir, "history.json"); } }
    string RecordingsDir { get { return Path.Combine(dataDir, "recordings"); } }

    void LoadSettings()
    {
        try
        {
            if (File.Exists(KeyFile))
            {
                byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(KeyFile), null, DataProtectionScope.CurrentUser);
                apiKey = Encoding.UTF8.GetString(raw).Trim();
            }
        }
        catch (Exception ex) { Log("key load: " + ex.Message); }

        string wordsFile = Path.Combine(dataDir, "words.txt");
        try
        {
            if (!File.Exists(wordsFile)) File.WriteAllText(wordsFile, DefaultWords, Encoding.UTF8);
            var list = new List<string>();
            foreach (string line in File.ReadAllLines(wordsFile, Encoding.UTF8))
            {
                string l = line.Trim();
                if (l.Length > 0 && !l.StartsWith("#")) list.Add(l);
            }
            words = string.Join(", ", list.ToArray());
        }
        catch (Exception ex) { Log("words: " + ex.Message); }

        // Optional: settings.txt with lines like "model=gemini-3.5-flash" or "fallback=gemini-flash-lite-latest"
        string settings = Path.Combine(dataDir, "settings.txt");
        if (File.Exists(settings))
        {
            foreach (string line in File.ReadAllLines(settings))
            {
                string l = line.Trim();
                if (l.StartsWith("model=") && l.Length > 6) model = l.Substring(6).Trim();
                if (l.StartsWith("fallback=") && l.Length > 9)
                    fallbackModels = l.Substring(9).Replace(" ", "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            }
        }
    }

    void AskKey()
    {
        string key = Microsoft.VisualBasic.Interaction.InputBox(
            "Google AI Studio থেকে নেওয়া Gemini API key টা এখানে paste করে OK চাপুন:",
            "Bangla Voice", apiKey ?? "").Trim();
        if (key.Length == 0) return;
        apiKey = key;
        byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(KeyFile, enc);
    }

    void LoadHistory()
    {
        try
        {
            if (!File.Exists(HistoryFile)) return;
            var list = new JavaScriptSerializer().Deserialize<ArrayList>(File.ReadAllText(HistoryFile, Encoding.UTF8));
            foreach (object o in list) history.Add((Dictionary<string, object>)o);
        }
        catch (Exception ex) { Log("history load: " + ex.Message); }
    }

    void AddHistory(Result r)
    {
        var entry = new Dictionary<string, object>();
        entry["time"] = DateTime.Now.ToString("dd MMM, h:mm tt");
        entry["bangla"] = r.Bangla;
        entry["english"] = r.English;
        history.Insert(0, entry);
        while (history.Count > KeepHistory) history.RemoveAt(history.Count - 1);
        try { File.WriteAllText(HistoryFile, new JavaScriptSerializer().Serialize(history), Encoding.UTF8); }
        catch (Exception ex) { Log("history save: " + ex.Message); }
    }

    bool IsStartup()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && k.GetValue(RunName) != null;
    }

    void SetStartup(bool on)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
            else if (k.GetValue(RunName) != null) k.DeleteValue(RunName);
        }
    }

    ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        var hint1 = new ToolStripMenuItem("Win + Alt চেপে ধরে বলুন: বাংলা");
        var hint2 = new ToolStripMenuItem("Win + Ctrl চেপে ধরে বলুন: English");
        hint1.Enabled = false;
        hint2.Enabled = false;
        menu.Items.Add(hint1);
        menu.Items.Add(hint2);
        menu.Items.Add(new ToolStripSeparator());

        historyMenu = new ToolStripMenuItem("ইতিহাস (click করলে copy হবে)");
        menu.Items.Add(historyMenu);
        menu.Items.Add("শেষ recording আবার পাঠাও", null, delegate { RetryLast(); });
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add("API key বদলান", null, delegate { AskKey(); });
        var startup = new ToolStripMenuItem("Windows চালু হলে নিজে চালু হবে");
        startup.Click += delegate { SetStartup(!startup.Checked); startup.Checked = IsStartup(); };
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("বন্ধ করুন", null, delegate { ExitThread(); });

        menu.Opening += delegate
        {
            startup.Checked = IsStartup();
            RebuildHistoryMenu();
        };
        return menu;
    }

    void RebuildHistoryMenu()
    {
        historyMenu.DropDownItems.Clear();
        if (history.Count == 0)
        {
            var empty = new ToolStripMenuItem("এখনো কিছু নেই");
            empty.Enabled = false;
            historyMenu.DropDownItems.Add(empty);
            return;
        }
        foreach (var entry in history)
        {
            string bn = entry.ContainsKey("bangla") ? (string)entry["bangla"] : "";
            string en = entry.ContainsKey("english") ? (string)entry["english"] : "";
            string time = entry.ContainsKey("time") ? (string)entry["time"] : "";
            var item = new ToolStripMenuItem(time + "   " + Shorten(bn.Length > 0 ? bn : en, 45));
            if (bn.Length > 0) item.DropDownItems.Add("বাংলা copy:  " + Shorten(bn, 60), null, delegate { CopyText(bn); });
            if (en.Length > 0) item.DropDownItems.Add("English copy:  " + Shorten(en, 60), null, delegate { CopyText(en); });
            historyMenu.DropDownItems.Add(item);
        }
    }

    static string Shorten(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s.Substring(0, max) + "...";
    }

    void CopyText(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, true, 5, 100);
            pill.Flash("Copy হয়েছে, এখন Ctrl+V চাপুন", Pill.Green, 2500);
        }
        catch { pill.Flash("Clipboard ব্যস্ত ছিল, আবার চেষ্টা করুন", Pill.Red, 2500); }
    }

    protected override void ExitThreadCore()
    {
        if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        if (recorder != null) recorder.Stop();
        tray.Visible = false;
        tray.Dispose();
        base.ExitThreadCore();
    }

    // ---------- hotkey ----------

    IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                var k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                bool injected = (k.flags & 0x10) != 0;
                if (!injected)
                {
                    int msg = wParam.ToInt32();
                    bool down = msg == 0x100 || msg == 0x104;
                    bool up = msg == 0x101 || msg == 0x105;
                    uint vk = k.vkCode;
                    bool isWin = vk == 0x5B || vk == 0x5C;
                    bool isAlt = vk == 0xA4 || vk == 0xA5 || vk == 0x12;
                    bool isCtrl = vk == 0xA2 || vk == 0xA3 || vk == 0x11;

                    if (isWin) { if (down) winDown = true; else if (up) winDown = false; }
                    else if (isAlt) { if (down) altDown = true; else if (up) altDown = false; }
                    else if (isCtrl) { if (down) ctrlDown = true; else if (up) ctrlDown = false; }
                    else if (down && combo && !cancelled)
                    {
                        // Another key joined in (e.g. Win + Ctrl + D): that is a Windows shortcut, so drop the recording.
                        cancelled = true;
                    }

                    if (down && !combo && winDown && (altDown || ctrlDown))
                    {
                        combo = true;
                        comboEnglish = !altDown;
                        // Tap an unassigned key so releasing Win does not open Start and releasing Alt does not open menus.
                        Native.keybd_event(0xE8, 0, 0, UIntPtr.Zero);
                        Native.keybd_event(0xE8, 0, 2, UIntPtr.Zero);
                        bool english = comboEnglish;
                        ui.BeginInvoke((MethodInvoker)delegate { StartRec(english); });
                    }
                    else if (up && combo && (isWin || (comboEnglish ? isCtrl : isAlt)))
                    {
                        combo = false;
                        ui.BeginInvoke((MethodInvoker)StopRec);
                    }
                }
            }
        }
        catch { }
        return Native.CallNextHookEx(hook, nCode, wParam, lParam);
    }

    // ---------- recording ----------

    void StartRec(bool english)
    {
        // A previous recording may still be in its short tail; finish it first so nothing is lost.
        if (tailTimer != null) { tailTimer.Stop(); tailTimer.Dispose(); tailTimer = null; FinishRecording(); }
        if (recorder != null) return;

        cancelled = false;
        if (string.IsNullOrEmpty(apiKey))
        {
            pill.Flash("আগে API key দিন (tray icon এ right click)", Pill.Red, 3000);
            return;
        }
        var r = new Recorder();
        string err = r.Start();
        if (err != null)
        {
            pill.Flash(err, Pill.Red, 3000);
            return;
        }
        recorder = r;
        Warm();
        recEnglish = english;
        recStart = DateTime.Now;
        if (english) pill.ShowText("● Listening · English", Pill.Purple);
        else pill.ShowText("● শুনছি · বাংলা", Pill.Red);
    }

    void StopRec()
    {
        if (recorder == null || tailTimer != null) return;
        if (cancelled)
        {
            recorder.Stop();
            recorder = null;
            pill.Hide();
            return;
        }
        tailTimer = new System.Windows.Forms.Timer();
        tailTimer.Interval = TailMs;
        tailTimer.Tick += delegate
        {
            tailTimer.Stop(); tailTimer.Dispose(); tailTimer = null;
            FinishRecording();
        };
        tailTimer.Start();
    }

    void FinishRecording()
    {
        Recorder r = recorder;
        recorder = null;
        if (r == null) return;
        byte[] pcm = r.Stop();
        double secs = (DateTime.Now - recStart).TotalSeconds;
        if (cancelled || secs < 0.6 || pcm.Length < 8000)
        {
            pill.Hide();
            return;
        }
        if (Recorder.Peak(pcm) < 600)
        {
            pill.Flash("মাইকে আওয়াজ আসেনি, mic ঠিক আছে কিনা দেখুন", Pill.Red, 3500);
            return;
        }
        if (!Recorder.HasSpeech(pcm))
        {
            pill.Flash("কোনো কথা শোনা যায়নি", Pill.Gray, 2000);
            return;
        }

        string path = Path.Combine(RecordingsDir, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".wav");
        byte[] wav = Recorder.ToMuLawWav(pcm, 16000);
        try { File.WriteAllBytes(path, wav); PruneRecordings(); }
        catch (Exception ex) { Log("save wav: " + ex.Message); }
        lastWav = path;
        lastEnglish = recEnglish;

        Send(wav, recEnglish, true);
    }

    void PruneRecordings()
    {
        string[] files = Directory.GetFiles(RecordingsDir, "*.wav");
        Array.Sort(files);
        for (int i = 0; i < files.Length - KeepRecordings; i++)
        {
            try { File.Delete(files[i]); } catch { }
        }
    }

    void RetryLast()
    {
        if (lastWav == null || !File.Exists(lastWav))
        {
            pill.Flash("আবার পাঠানোর মতো কোনো recording নেই", Pill.Gray, 2500);
            return;
        }
        // The menu took focus away from the chat box, so the result goes to the clipboard instead of being typed.
        Send(File.ReadAllBytes(lastWav), lastEnglish, false);
    }

    void Send(byte[] wav, bool english, bool paste)
    {
        pill.ShowText(english ? "Translating..." : "লিখছি...", Pill.Blue);
        ThreadPool.QueueUserWorkItem(delegate
        {
            Result result = null;
            string error = null;
            try { result = Transcribe(wav, english); }
            catch (Exception ex) { error = ex.Message; Log(ex.ToString()); }
            ui.BeginInvoke((MethodInvoker)delegate { Finish(result, error, english, paste); });
        });
    }

    // Hand idle memory back to Windows so the app sits small between uses.
    static void TrimMemory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
    }

    static void After(int ms, MethodInvoker action)
    {
        var t = new System.Windows.Forms.Timer();
        t.Interval = ms;
        t.Tick += delegate { t.Stop(); t.Dispose(); action(); };
        t.Start();
    }

    void Finish(Result result, string error, bool english, bool paste)
    {
        After(2000, TrimMemory);
        if (error != null)
        {
            pill.Flash(error + " (tray থেকে আবার পাঠাতে পারবেন)", Pill.Red, 4500);
            return;
        }
        string text = english && result.English.Length > 0 ? result.English : result.Bangla;
        if (text.Length == 0) text = result.English;
        if (text.Length == 0) { pill.Flash("কোনো কথা বোঝা যায়নি", Pill.Gray, 2000); return; }

        AddHistory(result);
        if (paste)
        {
            pill.Hide();
            Paste(text, 0);
        }
        else CopyText(text);
    }

    // ---------- typing the result ----------

    void Paste(string text, int attempt)
    {
        // Wait until the hotkey is physically released, otherwise Ctrl+V becomes a different shortcut.
        if ((winDown || altDown || ctrlDown) && attempt < 60)
        {
            After(50, delegate { Paste(text, attempt + 1); });
            return;
        }

        string old = null;
        try { if (Clipboard.ContainsText()) old = Clipboard.GetText(); } catch { }
        try { Clipboard.SetDataObject(text, true, 5, 100); }
        catch (Exception ex)
        {
            pill.Flash("Clipboard ব্যস্ত ছিল, ইতিহাস থেকে copy করুন", Pill.Red, 3000);
            Log("clipboard: " + ex.Message);
            return;
        }

        Native.keybd_event(0x11, 0, 0, UIntPtr.Zero);  // Ctrl down
        Native.keybd_event(0x56, 0, 0, UIntPtr.Zero);  // V down
        Native.keybd_event(0x56, 0, 2, UIntPtr.Zero);  // V up
        Native.keybd_event(0x11, 0, 2, UIntPtr.Zero);  // Ctrl up

        if (old != null)
            After(700, delegate { try { Clipboard.SetDataObject(old, true, 5, 100); } catch { } });
    }

    // ---------- Gemini ----------

    // Models whose quota ran out, and when they can be used again. Skipped until then so no time is wasted.
    static readonly Dictionary<string, DateTime> exhaustedUntil = new Dictionary<string, DateTime>();

    static bool IsExhausted(string name)
    {
        lock (exhaustedUntil)
        {
            DateTime until;
            return exhaustedUntil.TryGetValue(name, out until) && DateTime.Now < until;
        }
    }

    static void MarkExhausted(string name, string body)
    {
        // The error says e.g. "retryDelay": "44616s". Google has been seen serving the model again well before that,
        // so skip it for at most 30 minutes and then give it another try.
        int seconds = 60;
        var m = System.Text.RegularExpressions.Regex.Match(body, "\"retryDelay\":\\s*\"(\\d+)");
        if (m.Success) seconds = int.Parse(m.Groups[1].Value);
        seconds = Math.Min(Math.Max(seconds, 10), 1800);
        lock (exhaustedUntil) exhaustedUntil[name] = DateTime.Now.AddSeconds(seconds);
    }

    // Opens the TLS connection to Google while the user is still speaking, so the real request starts without a handshake.
    void Warm()
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("https://generativelanguage.googleapis.com/v1beta/models?pageSize=1");
                req.Headers["x-goog-api-key"] = apiKey;
                req.Timeout = 10000;
                using (var resp = req.GetResponse())
                using (var s = resp.GetResponseStream()) s.CopyTo(Stream.Null);
            }
            catch { }
        });
    }

    // english = false asks only for the Bangla transcript, which is quicker to generate.
    public Result Transcribe(byte[] wav, bool english)
    {
        // Main model, then each fallback, then the main model once more after a short pause.
        var plan = new List<string>();
        plan.Add(model);
        plan.AddRange(fallbackModels);
        plan.Add(model);
        GeminiException last = null;
        for (int i = 0; i < plan.Count; i++)
        {
            if (IsExhausted(plan[i])) continue;
            if (i == plan.Count - 1) Thread.Sleep(2000);
            try { return CallModel(plan[i], wav, english); }
            catch (GeminiException ex)
            {
                bool retriable = ex.Status == 0 || ex.Status == 429 || ex.Status >= 500;
                if (!retriable) throw;
                if (ex.Status == 429) MarkExhausted(plan[i], ex.Body);
                last = ex;
            }
        }
        if (last == null) throw new GeminiException(429, "");
        throw last;
    }

    // Models that rejected thinkingConfig once; they are called without it from then on.
    static readonly HashSet<string> noThinkingConfig = new HashSet<string>();

    Result CallModel(string name, byte[] wav, bool english)
    {
        lock (noThinkingConfig)
        {
            if (noThinkingConfig.Contains(name)) return CallGemini(name, wav, english, false);
        }
        try { return CallGemini(name, wav, english, true); }
        catch (GeminiException ex)
        {
            // Some models reject thinkingConfig with a generic 400; retry once without it.
            if (ex.Status == 400 && ex.Body.IndexOf("API_KEY", StringComparison.Ordinal) < 0)
            {
                Result r = CallGemini(name, wav, english, false);
                lock (noThinkingConfig) noThinkingConfig.Add(name);
                return r;
            }
            throw;
        }
    }

    Result CallGemini(string name, byte[] wav, bool english, bool noThinking)
    {
        var ser = new JavaScriptSerializer();
        ser.MaxJsonLength = int.MaxValue;

        var inline = new Dictionary<string, object>();
        inline["mime_type"] = "audio/wav";
        inline["data"] = Convert.ToBase64String(wav);
        var audioPart = new Dictionary<string, object>();
        audioPart["inline_data"] = inline;
        string prompt = PromptIntro + PromptBangla + (english ? PromptEnglish : "") + PromptEnd;
        var textPart = new Dictionary<string, object>();
        textPart["text"] = words.Length == 0 ? prompt : prompt +
            "\nIMPORTANT exception to the Bengali script rule: these are names and brands the speaker often says. " +
            "When you hear one, write it exactly like this, in English letters, in BOTH the bangla and english fields " +
            "(for example \"Shopify এর নতুন অর্ডার\", never শপিফাই; other English loanwords still follow the Bengali script rule): " + words;
        var content = new Dictionary<string, object>();
        content["role"] = "user";
        content["parts"] = new object[] { audioPart, textPart };

        var stringType = new Dictionary<string, object>();
        stringType["type"] = "STRING";
        var props = new Dictionary<string, object>();
        props["bangla"] = stringType;
        if (english) props["english"] = stringType;
        // In English mode the Bangla transcript comes first so the translation is based on exactly what was said.
        string[] fields = english ? new[] { "bangla", "english" } : new[] { "bangla" };
        var schema = new Dictionary<string, object>();
        schema["type"] = "OBJECT";
        schema["properties"] = props;
        schema["required"] = fields;
        schema["propertyOrdering"] = fields;

        var gen = new Dictionary<string, object>();
        gen["temperature"] = 0;
        gen["responseMimeType"] = "application/json";
        gen["responseSchema"] = schema;
        if (noThinking)
        {
            var thinking = new Dictionary<string, object>();
            thinking["thinkingBudget"] = 0;
            gen["thinkingConfig"] = thinking;
        }

        var body = new Dictionary<string, object>();
        body["contents"] = new object[] { content };
        body["generationConfig"] = gen;
        byte[] payload = Encoding.UTF8.GetBytes(ser.Serialize(body));

        string json;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var req = (HttpWebRequest)WebRequest.Create(
                "https://generativelanguage.googleapis.com/v1beta/models/" + name + ":generateContent");
            req.Method = "POST";
            req.ContentType = "application/json";
            req.Headers["x-goog-api-key"] = apiKey;
            req.Timeout = 45000;
            req.ReadWriteTimeout = 45000;
            req.ContentLength = payload.Length;
            using (Stream s = req.GetRequestStream()) s.Write(payload, 0, payload.Length);
            long uploaded = timer.ElapsedMilliseconds;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                json = reader.ReadToEnd();
            Log("ok " + name + (english ? " EN" : " BN") + " audio=" + (wav.Length / 1024) + "KB upload=" + uploaded + "ms total=" + timer.ElapsedMilliseconds + "ms");
        }
        catch (WebException ex)
        {
            var resp = ex.Response as HttpWebResponse;
            if (resp == null)
            {
                Log(name + " network: " + ex.Message);
                throw new GeminiException(0, ex.Message);
            }
            string err;
            using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) err = reader.ReadToEnd();
            Log(name + " HTTP " + (int)resp.StatusCode + ": " + err);
            throw new GeminiException((int)resp.StatusCode, err);
        }

        var root = ser.Deserialize<Dictionary<string, object>>(json);
        var sb = new StringBuilder();
        object candidates;
        if (root.TryGetValue("candidates", out candidates) && ((ArrayList)candidates).Count > 0)
        {
            var cand = (Dictionary<string, object>)((ArrayList)candidates)[0];
            object c, parts;
            if (cand.TryGetValue("content", out c) && ((Dictionary<string, object>)c).TryGetValue("parts", out parts))
            {
                foreach (object p in (ArrayList)parts)
                {
                    var part = (Dictionary<string, object>)p;
                    if (part.ContainsKey("thought") && true.Equals(part["thought"])) continue;
                    object t;
                    if (part.TryGetValue("text", out t)) sb.Append((string)t);
                }
            }
        }

        var result = new Result();
        string text = sb.ToString().Trim();
        try
        {
            var obj = ser.Deserialize<Dictionary<string, object>>(text);
            object v;
            if (obj.TryGetValue("bangla", out v) && v != null) result.Bangla = Clean((string)v);
            if (obj.TryGetValue("english", out v) && v != null) result.English = Clean((string)v);
        }
        catch
        {
            // Not JSON for some reason: keep the raw text rather than losing it.
            result.Bangla = Clean(text);
        }
        return result;
    }

    static string Clean(string s)
    {
        return s.Trim().Trim('"', '“', '”').Trim();
    }

    class GeminiException : Exception
    {
        public readonly int Status;
        public readonly string Body;
        public GeminiException(int status, string body) : base(Friendly(status, body)) { Status = status; Body = body; }

        static string Friendly(int status, string body)
        {
            if (status == 0) return "ইন্টারনেট সংযোগ পাওয়া যায়নি";
            if (body.IndexOf("API_KEY_INVALID", StringComparison.Ordinal) >= 0 || body.IndexOf("API key not valid", StringComparison.Ordinal) >= 0)
                return "API key ঠিক নেই, tray থেকে বদলান";
            if (status == 429) return "লিমিট শেষ, একটু পরে চেষ্টা করুন";
            if (status == 404) return "model পাওয়া যায়নি (settings.txt দেখুন)";
            if (status >= 500) return "Gemini এখন ব্যস্ত";
            return "Gemini error " + status;
        }
    }

    // ---------- misc ----------

    void Log(string line)
    {
        try
        {
            string path = Path.Combine(dataDir, "log.txt");
            if (File.Exists(path) && new FileInfo(path).Length > 200000) File.Delete(path);
            File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine);
        }
        catch { }
    }

    static Icon MakeIcon()
    {
        var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (var bg = new SolidBrush(Color.FromArgb(0, 106, 78))) g.FillEllipse(bg, 0, 0, 31, 31);
            using (var dot = new SolidBrush(Color.FromArgb(244, 42, 65))) g.FillEllipse(dot, 11, 6, 10, 15);
            using (var pen = new Pen(Color.White, 2f))
            {
                g.DrawArc(pen, 8, 10, 16, 14, 0, 180);
                g.DrawLine(pen, 16, 24, 16, 27);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}

// Records 16 kHz mono 16-bit audio with the waveIn API. Opens in a few milliseconds, so the first word is not lost.
class Recorder
{
    const int BufferCount = 20;
    const int BufferBytes = 3200; // 100 ms per buffer
    static readonly int HeaderSize = Marshal.SizeOf(typeof(Native.WAVEHDR));
    static readonly int FlagsOffset = (int)Marshal.OffsetOf(typeof(Native.WAVEHDR), "dwFlags");

    IntPtr device;
    IntPtr[] headers;
    AutoResetEvent signal;
    Thread thread;
    volatile bool stopping;
    readonly MemoryStream pcm = new MemoryStream();
    int next;

    public string Start()
    {
        var fmt = new Native.WAVEFORMATEX();
        fmt.wFormatTag = 1;
        fmt.nChannels = 1;
        fmt.nSamplesPerSec = 16000;
        fmt.wBitsPerSample = 16;
        fmt.nBlockAlign = 2;
        fmt.nAvgBytesPerSec = 32000;

        signal = new AutoResetEvent(false);
        int rc = Native.waveInOpen(out device, -1, ref fmt, signal.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, 0x50000);
        if (rc != 0) return "মাইক পাওয়া যায়নি (Windows Sound settings দেখুন)";

        headers = new IntPtr[BufferCount];
        for (int i = 0; i < BufferCount; i++)
        {
            var h = new Native.WAVEHDR();
            h.lpData = Marshal.AllocHGlobal(BufferBytes);
            h.dwBufferLength = BufferBytes;
            headers[i] = Marshal.AllocHGlobal(HeaderSize);
            Marshal.StructureToPtr(h, headers[i], false);
            Native.waveInPrepareHeader(device, headers[i], HeaderSize);
            Native.waveInAddBuffer(device, headers[i], HeaderSize);
        }
        if (Native.waveInStart(device) != 0)
        {
            stopping = true;
            Cleanup();
            return "মাইক থেকে রেকর্ড করা যায়নি";
        }
        thread = new Thread(Loop);
        thread.IsBackground = true;
        thread.Start();
        return null;
    }

    public byte[] Stop()
    {
        if (thread != null)
        {
            stopping = true;
            signal.Set();
            thread.Join(3000);
            thread = null;
        }
        return pcm.ToArray();
    }

    void Loop()
    {
        while (!stopping)
        {
            signal.WaitOne(100);
            Harvest(true);
        }
        Native.waveInReset(device); // returns every queued buffer, including the partly filled one
        Harvest(false);
        Cleanup();
    }

    // Collect finished buffers in the order they were queued.
    void Harvest(bool requeue)
    {
        for (int n = 0; n < BufferCount; n++)
        {
            var h = (Native.WAVEHDR)Marshal.PtrToStructure(headers[next], typeof(Native.WAVEHDR));
            if ((h.dwFlags & 1) == 0) return; // WHDR_DONE not set yet
            if (h.dwBytesRecorded > 0)
            {
                var chunk = new byte[h.dwBytesRecorded];
                Marshal.Copy(h.lpData, chunk, 0, chunk.Length);
                pcm.Write(chunk, 0, chunk.Length);
            }
            Marshal.WriteInt32(headers[next], FlagsOffset, (int)(h.dwFlags & ~1u));
            if (requeue) Native.waveInAddBuffer(device, headers[next], HeaderSize);
            next = (next + 1) % BufferCount;
        }
    }

    void Cleanup()
    {
        for (int i = 0; i < BufferCount; i++)
        {
            if (headers[i] == IntPtr.Zero) continue;
            var h = (Native.WAVEHDR)Marshal.PtrToStructure(headers[i], typeof(Native.WAVEHDR));
            Native.waveInUnprepareHeader(device, headers[i], HeaderSize);
            Marshal.FreeHGlobal(h.lpData);
            Marshal.FreeHGlobal(headers[i]);
            headers[i] = IntPtr.Zero;
        }
        Native.waveInClose(device);
    }

    public static int Peak(byte[] pcm)
    {
        int peak = 0;
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            int v = Math.Abs((int)BitConverter.ToInt16(pcm, i));
            if (v > peak) peak = v;
        }
        return peak;
    }

    // Speech check: at least ~250 ms of 20 ms frames clearly louder than the room's background noise.
    // Stops Gemini from inventing text when the keys were held but nothing was said.
    public static bool HasSpeech(byte[] pcm)
    {
        const int frameSamples = 320;
        int frames = pcm.Length / 2 / frameSamples;
        if (frames < 10) return false;
        var rms = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            double sum = 0;
            for (int i = 0; i < frameSamples; i++)
            {
                double v = BitConverter.ToInt16(pcm, (f * frameSamples + i) * 2);
                sum += v * v;
            }
            rms[f] = Math.Sqrt(sum / frameSamples);
        }
        var sorted = (double[])rms.Clone();
        Array.Sort(sorted);
        double floor = sorted[frames / 10];
        double threshold = Math.Max(floor * 3.5, 300);
        int loud = 0;
        foreach (double r in rms) if (r > threshold) loud++;
        return loud >= 12;
    }

    // G.711 mu-law: 8 bits per sample instead of 16, so half the upload. Speech stays clear (phone-call codec).
    public static byte[] ToMuLawWav(byte[] pcm, int rate)
    {
        int samples = pcm.Length / 2;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(50 + samples);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(18);
        w.Write((short)7);   // mu-law
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate);
        w.Write((short)1);
        w.Write((short)8);
        w.Write((short)0);
        w.Write(Encoding.ASCII.GetBytes("fact"));
        w.Write(4);
        w.Write(samples);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(samples);
        for (int i = 0; i < samples; i++) w.Write(MuLaw(BitConverter.ToInt16(pcm, i * 2)));
        w.Flush();
        return ms.ToArray();
    }

    static byte MuLaw(short sample)
    {
        const int Bias = 0x84, Clip = 32635;
        int s = sample;
        int sign = 0;
        if (s < 0) { sign = 0x80; s = -s; }
        if (s > Clip) s = Clip;
        s += Bias;
        int exponent = 7;
        for (int mask = 0x4000; (s & mask) == 0 && exponent > 0; mask >>= 1) exponent--;
        int mantissa = (s >> (exponent + 3)) & 0x0F;
        return (byte)~(sign | (exponent << 4) | mantissa);
    }

    public static byte[] ToWav(byte[] pcm)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + pcm.Length);
        w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(16000);
        w.Write(32000);
        w.Write((short)2);
        w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(pcm.Length);
        w.Write(pcm);
        w.Flush();
        return ms.ToArray();
    }
}

// Small status bubble near the bottom of the screen. It never takes focus, so the text lands in the app you were using.
class Pill : Form
{
    public static readonly Color Red = Color.FromArgb(200, 40, 55);
    public static readonly Color Purple = Color.FromArgb(110, 60, 190);
    public static readonly Color Blue = Color.FromArgb(40, 90, 200);
    public static readonly Color Green = Color.FromArgb(0, 120, 80);
    public static readonly Color Gray = Color.FromArgb(70, 70, 70);

    readonly Label label;
    readonly System.Windows.Forms.Timer hideTimer;

    public Pill()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        label = new Label();
        label.Dock = DockStyle.Fill;
        label.ForeColor = Color.White;
        label.TextAlign = ContentAlignment.MiddleCenter;
        label.Font = new Font("Nirmala UI", 11f, FontStyle.Bold);
        Controls.Add(label);
        hideTimer = new System.Windows.Forms.Timer();
        hideTimer.Tick += delegate { hideTimer.Stop(); Hide(); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x80 | 0x8; // NOACTIVATE | TOOLWINDOW | TOPMOST
            return cp;
        }
    }

    public void ShowText(string text, Color color)
    {
        hideTimer.Stop();
        label.Text = text;
        BackColor = color;
        Size size = TextRenderer.MeasureText(text, label.Font);
        Width = Math.Max(150, size.Width + 40);
        Height = 40;
        using (var path = new GraphicsPath())
        {
            int r = Height;
            path.AddArc(0, 0, r, r, 90, 180);
            path.AddArc(Width - r, 0, r, r, 270, 180);
            path.CloseFigure();
            Region = new Region(path);
        }
        Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Bottom - Height - 30);
        if (!Visible) Show();
    }

    public void Flash(string text, Color color, int ms)
    {
        ShowText(text, color);
        hideTimer.Interval = ms;
        hideTimer.Start();
    }
}

static class Native
{
    public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct KBDLLHOOKSTRUCT
    {
        public uint vkCode, scanCode, flags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct WAVEFORMATEX
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags, dwLoops;
        public IntPtr lpNext, reserved;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandle(string name);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    public static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    [DllImport("winmm.dll")]
    public static extern int waveInOpen(out IntPtr device, int deviceId, ref WAVEFORMATEX format, IntPtr callback, IntPtr instance, int flags);

    [DllImport("winmm.dll")]
    public static extern int waveInPrepareHeader(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll")]
    public static extern int waveInUnprepareHeader(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll")]
    public static extern int waveInAddBuffer(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll")]
    public static extern int waveInStart(IntPtr device);

    [DllImport("winmm.dll")]
    public static extern int waveInReset(IntPtr device);

    [DllImport("winmm.dll")]
    public static extern int waveInClose(IntPtr device);
}
