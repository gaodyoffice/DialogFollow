// DialogFollow.cs —— 只做一件事：切回"打开/另存为"对话框时，把路径跳到你在资源管理器里最后待的文件夹
//
// 为什么不用 TheLastFolder：它走 IFileDialog 接口，只认 #32770；WPS 这类 Qt 自绘对话框没有该接口。
// 本工具走"UI Automation 找文件名输入框 → 点进去 → 粘贴路径 → 回车"，与对话框类型无关（Qt 也吃）。
//
// 依赖：.NET Framework 4.8（Windows 10 自带），编译产物是单个 exe，无第三方运行时。
// 用法：常驻运行即可（建议开机自启）。日志写到同目录 dialogfollow.log。

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

static class DialogFollow
{
    // ---------- Win32 ----------
    delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);

    const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    const uint MOUSEEVENTF_LEFTUP = 0x0004;

    // ---------- 状态 ----------
    static string lastFolder = null;
    static DateTime lastFolderAt = DateTime.MinValue;
    static string lastAppliedKey = null;
    static WinEventDelegate cb;   // 必须保引用，否则会被 GC
    static string logPath;
    static System.Windows.Forms.Timer ticker;
    static System.Threading.Mutex singleInstance;
    static DateTime suppressUntil = DateTime.MinValue;
    static string lastAppliedPath = null;
    static DateTime lastAppliedAt = DateTime.MinValue;
    static readonly System.Collections.Generic.HashSet<IntPtr> retriedOnce = new System.Collections.Generic.HashSet<IntPtr>();   // 自己动作引发的下一步事件要忽略   // 资源管理器在同一窗口内导航时没有前台事件，用轻量定时器补上

    [STAThread]
    static void Main(string[] args)
    {
        logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dialogfollow.log");

        // 单实例：两个实例会同时对同一个对话框动手，表现就是"连续跳转"
        bool createdNew;
        singleInstance = new System.Threading.Mutex(true, @"Global\DialogFollow_SingleInstance", out createdNew);
        if (!createdNew)
        {
            Log("另一个 DialogFollow 已在运行，本次退出（避免重复跳转）");
            return;
        }

        bool noAutostart = args != null && Array.Exists(args, a => string.Equals(a, "--no-autostart", StringComparison.OrdinalIgnoreCase));
        EnsureAutostart(noAutostart);
        Log("启动；等资源管理器与对话框事件。" + (noAutostart ? "（本次不碰开机自启）" : ""));
        cb = new WinEventDelegate(OnForeground);
        IntPtr hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, cb, 0, 0, WINEVENT_OUTOFCONTEXT);
        if (hook == IntPtr.Zero) { Log("SetWinEventHook 失败，退出"); return; }
        ticker = new System.Windows.Forms.Timer();
        ticker.Interval = 600;
        ticker.Tick += delegate { RefreshExplorerPath(); };
        ticker.Start();
        Application.Run();   // 只跑消息循环，没有窗口
        UnhookWinEvent(hook);
    }

    static void OnForeground(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return;
            string cls = ClassOf(hwnd);

            if (cls == "CabinetWClass" || cls == "ExploreWClass")
            {
                string p = ExplorerPath(hwnd);
                if (!string.IsNullOrEmpty(p))
                {
                    lastFolder = p;
                    lastFolderAt = DateTime.UtcNow;
                    Log("记住资源管理器目录: " + p);
                }
                return;
            }

            if (DateTime.UtcNow < suppressUntil) return;      // 刚自己动过手，忽略由它引发的窗口切换
            if (lastAppliedPath != null && lastAppliedPath == lastFolder &&
                (DateTime.UtcNow - lastAppliedAt).TotalSeconds < 5) return;   // 同一路径 5 秒内不重复写
            if (lastFolder == null) return;
            if ((DateTime.UtcNow - lastFolderAt).TotalMinutes > 30) return;   // 太久以前的不算

            TryJump(hwnd, cls);
        }
        catch (Exception e) { Log("前台事件异常: " + e.GetType().Name + " " + e.Message); }
    }

    // 首次运行即写入开机自启；--no-autostart 可跳过（已有条目不动，只更新路径）
    static void EnsureAutostart(bool disable)
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "DialogFollow";
        try
        {
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            string want = "\"" + exe + "\"";
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (key == null) { Log("自启：无法打开 HKCU Run 键"); return; }

                if (disable)
                {
                    if (key.GetValue(ValueName) != null)
                    {
                        key.DeleteValue(ValueName, false);
                        Log("自启：已按 --no-autostart 移除");
                    }
                    return;
                }

                string cur = key.GetValue(ValueName) as string;
                if (cur != want)
                {
                    key.SetValue(ValueName, want, Microsoft.Win32.RegistryValueKind.String);
                    Log("自启：已写入 HKCU Run → " + want);
                }
            }
        }
        catch (Exception e) { Log("自启：设置失败 " + e.Message); }
    }

    // 资源管理器在同一个窗口里换目录时不会触发前台事件，这里每 600ms 补一次
    static void RefreshExplorerPath()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return;
            string cls = ClassOf(fg);
            if (cls != "CabinetWClass" && cls != "ExploreWClass") return;
            string p = ExplorerPath(fg);
            if (string.IsNullOrEmpty(p)) return;
            if (p == lastFolder) return;
            lastFolder = p;
            lastFolderAt = DateTime.UtcNow;
            lastAppliedKey = null;          // 路径变了，允许对同一个对话框再跳一次
            Log("记住资源管理器目录(导航): " + p);
        }
        catch { }
    }

    // 首次拿不到控件多半是对话框还没画完：1.5 秒后补一次（每个 hwnd 只补一次）
    static void ScheduleRetry(IntPtr hwnd, string cls)
    {
        lock (retriedOnce) { if (!retriedOnce.Add(hwnd)) return; }
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                Thread.Sleep(1500);
                if (DateTime.UtcNow < suppressUntil) return;
                if (!IsWindow(hwnd) || !IsWindowVisible(hwnd)) return;
                if (GetForegroundWindow() != hwnd) return;
                if (lastAppliedPath != null && lastAppliedPath == lastFolder &&
                    (DateTime.UtcNow - lastAppliedAt).TotalSeconds < 5) return;
                Log("补跳重试: " + hwnd.ToString("X"));
                TryJump(hwnd, cls);
            }
            catch { }
        });
    }

    static string TitleOf(IntPtr h)
    {
        var sb = new StringBuilder(512);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    // 标题含"打开/保存/另存/插入/选择/浏览"这类词
    static bool TitleLooksLikeFileDialog(IntPtr hwnd)
    {
        string t = TitleOf(hwnd);
        if (string.IsNullOrEmpty(t)) return false;
        string[] kw = { "打开", "保存", "另存", "插入", "选择", "浏览", "Open", "Save", "Select", "Browse", "Insert" };
        foreach (string k in kw)
            if (t.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    // 同时存在"取消"与"保存/打开/选择"按钮
    static bool HasActionButton(AutomationElement root)
    {
        if (root == null) return false;
        try
        {
            bool hasCancel = false, hasOk = false;
            var buttons = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement b in buttons)
            {
                string n = b.Current.Name ?? "";
                if (n.Contains("取消") || n.IndexOf("Cancel", StringComparison.OrdinalIgnoreCase) >= 0) hasCancel = true;
                if (n.Contains("保存") || n.Contains("打开") || n.Contains("选择") || n.Contains("插入") ||
                    n.IndexOf("Save", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Open", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Select", StringComparison.OrdinalIgnoreCase) >= 0) hasOk = true;
            }
            return hasCancel && hasOk;
        }
        catch { return false; }
    }

    static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    // 用 Shell.Application 把 Explorer 窗口映射到真实路径
    static string ExplorerPath(IntPtr hwnd)
    {
        try
        {
            Type t = Type.GetTypeFromProgID("Shell.Application");
            if (t == null) return null;
            dynamic shell = Activator.CreateInstance(t);
            dynamic wins = shell.Windows();
            foreach (dynamic w in wins)
            {
                try
                {
                    if ((int)w.HWND != hwnd.ToInt32()) continue;
                    dynamic folder = w.Document.Folder;
                    string p = (string)folder.Self.Path;
                    return p;
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    static void TryJump(IntPtr hwnd, string cls)
    {
        Log("候选窗口 " + hwnd.ToString("X") + " class=" + (cls ?? "(null)") + " title=" + TitleOf(hwnd));

        // 快速排除：这些类从来不是文件对话框，别在它们身上白耗 20x200ms
        if (cls == "Notepad" || cls == "Notepad++" || cls == "CabinetWClass" || cls == "ExploreWClass" ||
            cls == "OpusApp" || cls == "ApplicationFrameWindow" || cls == "Chrome_WidgetWin_1" ||
            cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "TaskListThumbnailWnd")
        {
            Log("  → 快速跳过（不是对话框）");
            return;
        }

        AutomationElement root = null;
        AutomationElement edit = null;
        // 对话框刚出现时控件往往还没就绪，重试几次
        for (int attempt = 1; attempt <= 20; attempt++)
        {
            try { root = AutomationElement.FromHandle(hwnd); } catch { root = null; }
            if (root != null) edit = FindFileNameEdit(root);
            if (edit != null) break;
            Thread.Sleep(200);
        }

        bool isQt = cls != null && cls.StartsWith("Qt", StringComparison.OrdinalIgnoreCase);

        if (edit == null)
        {
            if (isQt)
            {
                string why2;
                if (LooksLikeQtFileDialog(root, hwnd, out why2)) { Log("窗口 " + hwnd.ToString("X") + " UIA 无控件（" + cls + "），盲写"); BlindPaste(hwnd); }
                else Log("窗口 " + hwnd.ToString("X") + " UIA 无控件且不像文件对话框（" + why2 + "），跳过");
                return;
            }
            if (cls == "#32770") { Log("窗口 " + hwnd.ToString("X") + " 标准对话框但无控件，改盲写"); BlindPaste(hwnd); return; }
            if (TitleLooksLikeFileDialog(hwnd) && HasActionButton(root))
            {
                Log("窗口 " + hwnd.ToString("X") + " 未知类但标题+按钮像文件对话框，改盲写");
                BlindPaste(hwnd);
                return;
            }
            Log("窗口 " + hwnd.ToString("X") + " 重试 20 次仍无可用控件，跳过");
            ScheduleRetry(hwnd, cls);
            return;
        }

        // Qt：必须先确认它像"文件对话框"，否则一律不动（曾经把路径粘进普通输入框）
        if (isQt)
        {
            string why;
            if (!LooksLikeQtFileDialog(root, hwnd, out why))
            {
                Log("Qt 窗口 " + hwnd.ToString("X") + " 不像文件对话框（" + why + "），跳过");
                return;
            }
            AutomationElement target = FindBottomEdit(root) ?? edit;
            Log("Qt 文件对话框 " + hwnd.ToString("X") + " 目标框 id=" + (target.Current.AutomationId ?? "") +
                " name=" + (target.Current.Name ?? ""));
            ApplyToEdit(target, hwnd);
            return;
        }

        if (!LooksLikeFileDialog(root)) { Log("窗口 " + hwnd.ToString("X") + " 不像文件对话框，跳过"); return; }
        ApplyToEdit(edit, hwnd);
    }

    // 挑最靠下、可用的输入框（Qt 文件对话框的文件名框在底部）
    static AutomationElement FindBottomEdit(AutomationElement root)
    {
        try
        {
            var edits = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            AutomationElement best = null;
            double bestY = double.MinValue;
            foreach (AutomationElement e in edits)
            {
                try
                {
                    if (!e.Current.IsEnabled) continue;
                    System.Windows.Rect r = (System.Windows.Rect)e.GetCurrentPropertyValue(
                        AutomationElement.BoundingRectangleProperty);
                    if (r.IsEmpty || r.Width < 20) continue;
                    if (r.Y > bestY) { bestY = r.Y; best = e; }
                }
                catch { }
            }
            return best;
        }
        catch { return null; }
    }

    // 点进输入框 → 全选 → 粘贴路径 → 回车
    static void ApplyToEdit(AutomationElement edit, IntPtr hwnd)
    {
        if (DateTime.UtcNow < suppressUntil) return;   // 冷却期内不重复动作
        string key = hwnd.ToString() + "|" + lastFolder;
        if (key == lastAppliedKey) return;
        try
        {
            SetForegroundWindow(hwnd);
            Thread.Sleep(80);

            System.Windows.Rect r = (System.Windows.Rect)edit.GetCurrentPropertyValue(
                AutomationElement.BoundingRectangleProperty);
            if (r.IsEmpty || r.Width < 4) { Log("输入框无有效坐标，跳过"); return; }

            int x = (int)(r.X + r.Width / 2);
            int y = (int)(r.Y + r.Height / 2);
            SetCursorPos(x, y);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            Thread.Sleep(80);

            Clipboard.SetText(lastFolder);
            Thread.Sleep(30);
            SendKeys.SendWait("^a");
            SendKeys.SendWait("^v");
            Thread.Sleep(120);
            SendKeys.SendWait("{ENTER}");

            lastAppliedKey = key;
            lastAppliedPath = lastFolder;
            lastAppliedAt = DateTime.UtcNow;
            suppressUntil = DateTime.UtcNow.AddMilliseconds(2500);
            Log("已写入路径: " + lastFolder + "  → 窗口 " + hwnd.ToString("X"));
        }
        catch (Exception e) { Log("写入失败: " + e.Message); }
    }

    // Qt 专用判定：标题含"打开/保存/插入/选择"这类词，或同时有"取消 + 打开/保存"按钮
    static bool LooksLikeQtFileDialog(AutomationElement root, IntPtr hwnd, out string why)
    {
        why = "";
        try
        {
            var sb = new StringBuilder(512);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString() ?? "";
            string[] kw = { "打开", "保存", "另存", "插入", "选择", "浏览", "Open", "Save", "Select", "Browse", "Insert" };
            foreach (string k in kw)
                if (title.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) { why = "title=" + title; return true; }

            if (root == null) { why = "无 UIA 根"; return false; }

            bool hasCancel = false, hasOk = false;
            var buttons = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement b in buttons)
            {
                string n = b.Current.Name ?? "";
                if (n.IndexOf("取消", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Cancel", StringComparison.OrdinalIgnoreCase) >= 0) hasCancel = true;
                if (n.IndexOf("打开", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("保存", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("插入", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("选择", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Open", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Save", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Select", StringComparison.OrdinalIgnoreCase) >= 0) hasOk = true;
            }
            var edits = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            why = "title=" + title + " buttons(cancel=" + hasCancel + ",ok=" + hasOk + ") edits=" + edits.Count;
            return hasCancel && hasOk && edits.Count >= 1;
        }
        catch (Exception e) { why = "判定异常: " + e.Message; return false; }
    }

    // 安全闸：必须像"文件对话框"才动手，避免把路径粘进别人的文本框
    static bool LooksLikeFileDialog(AutomationElement root)
    {
        try
        {
            string cls = ClassOf(new IntPtr(root.Current.NativeWindowHandle));
            if (cls == "#32770") return true;                              // 标准对话框
            if (cls == "CabinetWClass" || cls == "OpusApp") return false;   // 资源管理器 / WPS 主窗口

            // 自绘对话框：要求同时存在"文件名字段"和"保存/打开类按钮"
            bool hasNameField = false, hasActionButton = false;
            var edits = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            foreach (AutomationElement e in edits)
            {
                string n = e.Current.Name ?? "";
                if (n.IndexOf("文件名", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("File name", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("名称", StringComparison.OrdinalIgnoreCase) >= 0) { hasNameField = true; break; }
            }
            if (!hasNameField) return false;

            var buttons = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement b in buttons)
            {
                string n = b.Current.Name ?? "";
                if (n.IndexOf("保存", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("打开", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("插入", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("选择", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Save", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Open", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Select", StringComparison.OrdinalIgnoreCase) >= 0) { hasActionButton = true; break; }
            }
            return hasActionButton;
        }
        catch { return false; }
    }

    // 在对话框里找"文件名"输入框：标准对话框 AutomationId 常见 1001/1148；Qt 靠 Name 命中
    static AutomationElement FindFileNameEdit(AutomationElement root)
    {
        try
        {
            var edits = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            AutomationElement fallback = null;
            foreach (AutomationElement e in edits)
            {
                string id = e.Current.AutomationId ?? "";
                string name = e.Current.Name ?? "";
                if (id == "1001" || id == "1148") return e;
                if (name.IndexOf("文件名", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("File name", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("名称", StringComparison.OrdinalIgnoreCase) >= 0)
                    return e;
                if (id == "FileNameControlHost") return e;
                if (fallback == null && e.Current.IsEnabled && e.Current.IsKeyboardFocusable) fallback = e;
            }
            return fallback;
        }
        catch { return null; }
    }

    // 自绘对话框诊断：把 UIA 看到的前 30 个元素写进日志，供后续放宽匹配用
    static void DumpTree(AutomationElement root, IntPtr hwnd)
    {
        try
        {
            var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            Log("UIA 树（窗口 " + hwnd.ToString("X") + "，共 " + all.Count + " 个元素，列前 30）：");
            int n = 0;
            foreach (AutomationElement e in all)
            {
                if (n++ >= 30) break;
                string ct = "?", nm = "", id = "";
                try { ct = e.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""); } catch { }
                try { nm = e.Current.Name ?? ""; } catch { }
                try { id = e.Current.AutomationId ?? ""; } catch { }
                Log("    " + ct + " | name=" + nm + " | id=" + id);
            }
        }
        catch (Exception ex) { Log("DumpTree 失败: " + ex.Message); }
    }

    // 盲写：不依赖 UIA，直接把路径粘进"当前焦点控件"再回车（Qt 文件对话框的文件名框通常默认聚焦）
    static void BlindPaste(IntPtr hwnd)
    {
        if (DateTime.UtcNow < suppressUntil) return;   // 冷却期内不重复动作
        string key = hwnd.ToString() + "|blind|" + lastFolder;
        if (key == lastAppliedKey) return;
        try
        {
            SetForegroundWindow(hwnd);
            Thread.Sleep(150);
            Clipboard.SetText(lastFolder);
            Thread.Sleep(50);
            SendKeys.SendWait("^a");
            SendKeys.SendWait("^v");
            Thread.Sleep(120);
            SendKeys.SendWait("{ENTER}");
            lastAppliedKey = key;
            lastAppliedPath = lastFolder;
            lastAppliedAt = DateTime.UtcNow;
            suppressUntil = DateTime.UtcNow.AddMilliseconds(2500);
            Log("盲写路径: " + lastFolder + "  → 窗口 " + hwnd.ToString("X"));
        }
        catch (Exception e) { Log("盲写失败: " + e.Message); }
    }

    static readonly object logLock = new object();
    static void Log(string msg)
    {
        try
        {
            lock (logLock)
            {
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine;
                File.AppendAllText(logPath, line, Encoding.UTF8);
                var fi = new FileInfo(logPath);
                if (fi.Length > 512 * 1024)
                {
                    var tail = File.ReadAllLines(logPath);
                    int keep = Math.Max(0, tail.Length - 300);
                    var keepLines = new string[tail.Length - keep];
                    Array.Copy(tail, keep, keepLines, 0, keepLines.Length);
                    File.WriteAllLines(logPath, keepLines, Encoding.UTF8);
                }
            }
        }
        catch { }
    }
}
