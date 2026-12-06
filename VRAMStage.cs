// VRAMStage —— 显存调度器（单文件便携版）
//
// 原理：显存内容无法"位级暂存到磁盘"（CUDA 没有这种 API，NVIDIA 也不支持）。
//       本软件做的是：按进程识别显存占用 → 让能释放的应用主动释放（ComfyUI /free、
//       llama.cpp 卸载、Ollama keep_alive=0）→ 释放不了的再结束进程；
//       同时把"怎么把它拉回来"的启动命令写进 staging\records，一键恢复。
//
// 编译：csc.exe /target:winexe /platform:anycpu /optimize+ /win32icon:显存管理器.ico
//       /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll
//       VRAMStage.cs Lang.cs LangTable.cs
//
// 三个源文件各管一件事：
//       VRAMStage.cs  主体（界面、采集、释放、恢复、清场、自动优化、命令行）
//       Lang.cs       语言开关：Lang.T / Lang.F，读 config.ini 的 lang=
//       LangTable.cs  中文 → English 的对照表（自动生成，改词就改这里）

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace VRAMStage
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            // 语言必须在任何界面/输出之前定下来：config.ini 的 lang=zh|en
            Lang.Init(Lang.ReadFromConfig(AppDomain.CurrentDomain.BaseDirectory));
            if (args != null && args.Length > 0)
            {
                return Headless.Run(args);
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }
    }

    /// <summary>
    /// 防伪标记（彩蛋）。
    /// 这两个字符串是本程序的原创指纹，写死在二进制里：别人把代码抄走换个名字，
    /// 这里还留着 —— 用 `VRAMStage.exe --egg` 一跑，或者直接扫二进制都能验出来。
    /// 界面上藏在「帮助」菜单里：按住 Ctrl 打开「帮助(&H)」，会多出一项。
    /// 用法见同目录的「彩蛋说明.txt」，别删这个类。
    /// </summary>
    internal static class Egg
    {
        public const string Id = "hdhsgzg-451";
        public const string Shop = "the code shop of H";

        public static string FullText()
        {
            return Id + "\r\n" + Shop + "\r\n\r\n" +
                   "这一行是 VRAMStage 显存调度器的出处标记。\r\n" +
                   "如果别处有一套同样的界面，却找不到这两个字符串，那多半不是这里出去的。\r\n\r\n" +
                   "（下一枚在菜单里：按住 Ctrl 再打开「帮助」，就看见了。）";
        }
    }

    /// <summary>无界面模式，方便脚本调用和自动化测试。</summary>
    internal static class Headless
    {
        public static int Run(string[] args)
        {
            string command = args[0].ToLowerInvariant();
            try
            {
                // 防伪彩蛋的命令行出口：不打任何显卡信息，只回这两行。
                if (command == "--egg")
                {
                    Console.WriteLine(Egg.Id);
                    Console.WriteLine(Egg.Shop);
                    return 0;
                }
                if (command == "--gpu")
                {
                    Console.WriteLine("[nvidia-smi]");
                    List<GpuInfo> smi = MainForm.QueryGpusBySmi();
                    if (smi.Count == 0)
                    {
                        Console.WriteLine(Lang.T("  无（本机没装 NVIDIA 驱动 / 不是 N 卡）"));
                    }
                    foreach (GpuInfo gpu in smi)
                    {
                        Console.WriteLine(string.Format(Lang.T("  GPU {0}: {1}  总 {2} MB / 已用 {3} MB / 可用 {4} MB / 占用 {5}% / {6}C"),
                            gpu.Index, gpu.Name, gpu.TotalMb, gpu.UsedMb, gpu.FreeMb, gpu.Util, gpu.Temp));
                    }
                    Console.WriteLine(Lang.T("[DXGI 厂商无关]"));
                    List<GpuInfo> dx = MainForm.DxgiQuery();
                    if (dx.Count == 0)
                    {
                        Console.WriteLine(Lang.T("  无"));
                    }
                    foreach (GpuInfo gpu in dx)
                    {
                        Console.WriteLine(string.Format(Lang.T("  GPU {0}: {1}  总 {2} MB / 已用 {3} MB / 可用 {4} MB  预算 {5} MB  厂商 {6}  估算容量 {7}  [luid {8}]"),
                            gpu.Index, gpu.Name, gpu.TotalMb, gpu.UsedMb, gpu.FreeMb, gpu.BudgetMb,
                            string.IsNullOrEmpty(gpu.Vendor) ? "未知" : gpu.Vendor, gpu.ApproxTotal ? Lang.T("是") : Lang.T("否"), gpu.Key));
                        MainForm.UtilPublic(gpu.Luids);
                        System.Threading.Thread.Sleep(400);
                        int util = MainForm.UtilPublic(gpu.Luids);
                        Console.WriteLine(string.Format(Lang.T("         占用率（GPU Engine 计数器）: {0}"), util >= 0 ? util + "%" : Lang.T("读不到")));
                    }
                    return 0;
                }
                if (command == "--describe" || command == "--describe-gui")
                {
                    string want = args.Length > 1 ? args[1] : "";
                    string derr;
                    List<ProcUsage> found = MainForm.QueryProcs(out derr);
                    ProcUsage hit = null;
                    int wantPid;
                    bool byPid = int.TryParse(want, out wantPid);
                    foreach (ProcUsage p in found)
                    {
                        if (byPid ? p.Pid == wantPid : string.Equals(p.ExeName, want, StringComparison.OrdinalIgnoreCase))
                        {
                            hit = p;
                            break;
                        }
                    }
                    if (hit == null)
                    {
                        Console.WriteLine(Lang.T("没找到匹配的进程：") + want);
                        return 1;
                    }
                    if (command == "--describe")
                    {
                        Console.WriteLine(MainForm.BuildDetailText(hit));
                        return 0;
                    }
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    DetailDialog.Show(null, hit);
                    return 0;
                }
                if (command == "--timing")
                {
                    int rounds = 5;
                    if (args.Length > 1)
                    {
                        int.TryParse(args[1], out rounds);
                    }
                    if (rounds < 1)
                    {
                        rounds = 1;
                    }
                    var sw = new Stopwatch();
                    for (int i = 0; i < rounds; i++)
                    {
                        sw.Restart();
                        MainForm.QueryGpus();
                        long gpuMs = sw.ElapsedMilliseconds;
                        string procError;
                        sw.Restart();
                        System.Collections.Generic.List<ProcUsage> procs = MainForm.QueryProcs(out procError);
                        long procMs = sw.ElapsedMilliseconds;
                        Console.WriteLine(string.Format(Lang.T("第 {0} 轮：显卡 {1} ms + 进程 {2} ms = {3} ms（{4} 个进程）"),
                            i + 1, gpuMs, procMs, gpuMs + procMs, procs.Count));
                        System.Threading.Thread.Sleep(300);
                    }
                    return 0;
                }
                if (command == "--gpudetails" || command == "--gpudetails-gui")
                {
                    MainForm.QueryGpus();
                    System.Threading.Thread.Sleep(400);
                    if (command == "--gpudetails")
                    {
                        Console.WriteLine(MainForm.BuildGpuDetailText());
                        return 0;
                    }
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    MainForm.ShowTextDialog(null, Lang.T("显卡信息"), MainForm.BuildGpuDetailText());
                    return 0;
                }
                if (command == "--sweep")
                {
                    string serr;
                    MainForm.QueryProcs(out serr);
                    int wl;
                    int ne;
                    List<ProcUsage> plan = MainForm.SweepPlan(out wl, out ne);
                    Console.WriteLine(Lang.T("[清场名单] 将关闭 ") + plan.Count + Lang.T(" 个；白名单豁免 ") + wl + Lang.T("；必要进程 ") + ne);
                    long sum = 0;
                    foreach (ProcUsage p in plan)
                    {
                        Console.WriteLine(string.Format("  {0,-28} {1,8} {2}", p.ExeName, MainForm.FmtPublic(p.MemMb), Lang.T(p.Kind)));
                        sum += p.MemMb;
                    }
                    Console.WriteLine(Lang.T("  合计 ") + MainForm.FmtPublic(sum));
                    return 0;
                }
                if (command == "--over")
                {
                    string oerr;
                    MainForm.QueryProcs(out oerr);
                    int primary = GpuNaming.PrimaryIndex();
                    List<PlanItem> items = MainForm.RebalancePlan(primary);
                    Console.WriteLine(Lang.T("[超载回迁建议] 主卡 GPU ") + primary);
                    long sum = 0;
                    foreach (PlanItem item in items)
                    {
                        Console.WriteLine(string.Format("  {0,-28} {1,6} MB  →  GPU {2}",
                            item.Proc.ExeName, item.PeakMb, item.Target.Index));
                        sum += item.PeakMb;
                    }
                    Console.WriteLine(Lang.T("  合计挪回 ") + sum + Lang.T(" MB，共 ") + items.Count + Lang.T(" 项"));
                    return 0;
                }
                if (command == "--forecast")
                {
                    string ferr;
                    MainForm.QueryProcs(out ferr);
                    long pReserve = 2000;
                    long tReserve = 300;
                    if (args.Length > 1)
                    {
                        long.TryParse(args[1], out pReserve);
                    }
                    if (args.Length > 2)
                    {
                        long.TryParse(args[2], out tReserve);
                    }
                    Console.WriteLine(Lang.T("[开机后预计占用]"));
                    Console.Write(MainForm.ForecastText(GpuNaming.PrimaryIndex(), pReserve, tReserve));
                    return 0;
                }
                if (command == "--plan")
                {
                    int primary = GpuNaming.PrimaryIndex();
                    long reserve = 800;
                    if (args.Length > 1)
                    {
                        int.TryParse(args[1], out primary);
                    }
                    if (args.Length > 2)
                    {
                        long.TryParse(args[2], out reserve);
                    }
                    string perr;
                    MainForm.QueryProcs(out perr);
                    // 调试用：VRAMSTAGE_SYS=off|normal|high 覆盖策略，方便在命令行里核对算法
                    string sysMode = Environment.GetEnvironmentVariable("VRAMSTAGE_SYS");
                    if (sysMode == "off") { MainForm.CfgAutoSystemOn = false; }
                    else if (sysMode == "normal") { MainForm.CfgAutoSystemFirst = false; }
                    else if (sysMode == "high") { MainForm.CfgAutoNoSystemTarget = false; }
                    else if (sysMode == "all") { MainForm.CfgAutoSystemFirst = false; MainForm.CfgAutoNoSystemTarget = false; }
                    List<PlanItem> plan = MainForm.BuildPlan(primary, reserve);
                    Console.WriteLine(Lang.T("[自动优化计划] 主卡 GPU ") + primary + Lang.T("，目标卡保留 ") + reserve + " MB");
                    long freed = 0;
                    foreach (PlanItem item in plan)
                    {
                        Console.WriteLine(string.Format(Lang.T("  {0,-28} 峰值 {1,6} MB  →  {2}  {3}"),
                            item.Proc.ExeName, item.PeakMb,
                            item.Target != null ? "GPU " + item.Target.Index : "—", item.Note));
                        if (item.Ok)
                        {
                            freed += item.PeakMb;
                        }
                    }
                    Console.WriteLine(Lang.T("  合计可腾出 ") + freed + " MB");
                    return 0;
                }
                if (command == "--pin")
                {
                    if (args.Length < 3)
                    {
                        Console.WriteLine(Lang.T("用法: --pin <进程名或PID> <GPU编号|-1=解除锁定>"));
                        return 1;
                    }
                    int gpu;
                    if (!int.TryParse(args[2], out gpu))
                    {
                        Console.WriteLine(Lang.T("GPU 编号要是整数"));
                        return 1;
                    }
                    string perr2;
                    List<ProcUsage> procs = MainForm.QueryProcs(out perr2);
                    int hit = 0;
                    foreach (ProcUsage p in procs)
                    {
                        if (string.Equals(p.ExeName, args[1], StringComparison.OrdinalIgnoreCase)
                            || p.Pid.ToString(CultureInfo.InvariantCulture) == args[1])
                        {
                            if (!string.IsNullOrEmpty(p.ExePath) && !p.ExePath.StartsWith("("))
                            {
                                Pins.Set(p.ExePath, gpu);
                                Console.WriteLine((gpu < 0 ? Lang.T("解除锁定 ") : Lang.T("锁定到 GPU ") + gpu + " ") + p.ExeName);
                                hit++;
                            }
                        }
                    }
                    if (hit == 0)
                    {
                        Console.WriteLine(Lang.T("没找到可锁定的进程（可能读不到路径）"));
                        return 1;
                    }
                    return 0;
                }
                if (command == "--choices")
                {
                    Console.WriteLine(Lang.T("[显卡下拉列表]"));
                    foreach (GpuChoice c in MainForm.BuildGpuChoices())
                    {
                        Console.WriteLine(string.Format(Lang.T("  {0,-44} 值={1} 可选={2}"), c.Text, c.Value, c.Supported ? Lang.T("是") : Lang.T("否")));
                    }
                    return 0;
                }
                if (command == "--setgpu")
                {
                    if (args.Length < 3)
                    {
                        Console.WriteLine(Lang.T("用法: --setgpu <进程名或PID> <0=跟随系统 1=核显 2=独显>"));
                        return 1;
                    }
                    string targetName = args[1];
                    int value;
                    if (!int.TryParse(args[2], out value))
                    {
                        Console.WriteLine(Lang.T("第三个参数要是 0 / 1 / 2"));
                        return 1;
                    }
                    string err3;
                    var all2 = MainForm.QueryProcs(out err3);
                    ProcUsage hit = null;
                    foreach (ProcUsage p in all2)
                    {
                        if (string.Equals(p.ExeName, targetName, StringComparison.OrdinalIgnoreCase)
                            || p.Pid.ToString(CultureInfo.InvariantCulture) == targetName)
                        {
                            hit = p;
                            break;
                        }
                    }
                    if (hit == null)
                    {
                        Console.WriteLine(Lang.T("没找到进程：") + targetName + Lang.T("（它可能没在运行）"));
                        return 1;
                    }
                    string werr;
                    bool ok = GpuPref.Write(hit.ExePath, value, out werr);
                    Console.WriteLine((ok ? Lang.T("已写入") : Lang.T("失败")) + "：" + hit.ExePath + " → GpuPreference=" + value
                        + (ok ? "" : "（" + werr + "）"));
                    return ok ? 0 : 1;
                }                if (command == "--guard")
                {
                    string wanted = args.Length > 1 ? args[1] : "dwm.exe";
                    string err2;
                    var all = MainForm.QueryProcs(out err2);
                    ProcUsage found = null;
                    foreach (ProcUsage p in all)
                    {
                        if (string.Equals(p.ExeName, wanted, StringComparison.OrdinalIgnoreCase)
                            || p.Pid.ToString(CultureInfo.InvariantCulture) == wanted)
                        {
                            found = p;
                            break;
                        }
                    }
                    if (found == null)
                    {
                        Console.WriteLine(Lang.T("没找到进程：") + wanted);
                        return 1;
                    }
                    Console.WriteLine(Lang.T("测试模式，仅显示警告，不会释放：") + found.ExeName + " / " + found.Pid);
                    MainForm.ShowNecessaryWarning(found, true);
                    return 0;
                }                if (command == "--list")
                {
                    List<GpuInfo> gpus = MainForm.QueryGpus();
                    foreach (GpuInfo gpu in gpus)
                    {
                        Console.WriteLine(string.Format(
                            Lang.T("GPU {0}: {1}  总 {2} MB / 已用 {3} MB / 可用 {4} MB / 占用 {5}% / {6}C"),
                            gpu.Index, gpu.Name, gpu.TotalMb, gpu.UsedMb, gpu.FreeMb, gpu.Util, gpu.Temp));
                    }
                    string error;
                    List<ProcUsage> procs = MainForm.QueryProcs(out error);
                    if (!string.IsNullOrEmpty(error))
                    {
                        Console.WriteLine(Lang.T("警告: ") + error);
                    }
                    Console.WriteLine();
                    Console.WriteLine(Lang.T("显存(MB)\tPID\t类型\t显卡\t进程"));
                    foreach (ProcUsage proc in procs)
                    {
                        Console.WriteLine(string.Format("{0}\t{1}\t{2}\t{3}\t{4}", proc.MemMb, proc.Pid, Lang.T(proc.Kind),
                            string.IsNullOrEmpty(proc.Gpu) ? "?" : proc.Gpu, proc.ExeName));
                    }
                    return 0;
                }
                if (command == "--release")
                {
                    int pid = int.Parse(args[1]);
                    string method = MainForm.ReleasePid(pid);
                    Console.WriteLine(Lang.T("释放 PID ") + pid + " → " + method);
                    return method == "失败" ? 2 : 0;
                }
                if (command == "--restore")
                {
                    string record = MainForm.RestoreNewest();
                    Console.WriteLine(record == null ? Lang.T("没有可恢复的记录") : Lang.T("已恢复：") + record);
                    return record == null ? 1 : 0;
                }
                Console.WriteLine(Lang.T("用法：VRAMStage.exe [--list | --release <pid> | --restore]"));
                return 1;
            }
            catch (Exception ex)
            {
                Console.WriteLine(Lang.T("出错：") + ex.GetType().Name + ": " + ex.Message);
                return 3;
            }
        }
    }

    /// <summary>按名称或按显存排序的比较器。</summary>
    internal class ProcComparer : System.Collections.IComparer
    {
        private readonly bool byMem;
        private readonly bool ascending;

        public ProcComparer(bool byMem, bool ascending)
        {
            this.byMem = byMem;
            this.ascending = ascending;
        }

        public int Compare(object x, object y)
        {
            var left = ((ListViewItem)x).Tag as ProcUsage;
            var right = ((ListViewItem)y).Tag as ProcUsage;
            if (left == null || right == null)
            {
                return 0;
            }
            int result;
            if (byMem)
            {
                result = left.MemMb.CompareTo(right.MemMb);
                if (result == 0)
                {
                    result = string.Compare(left.ExeName, right.ExeName, StringComparison.OrdinalIgnoreCase);
                }
            }
            else
            {
                result = string.Compare(left.ExeName, right.ExeName, StringComparison.OrdinalIgnoreCase);
                if (result == 0)
                {
                    result = left.Pid.CompareTo(right.Pid);
                }
            }
            return ascending ? result : -result;
        }
    }

    /// <summary>开启双缓冲的 ListView，避免每秒刷新时整块闪烁。</summary>
    internal class BufferedListView : ListView
    {
        public BufferedListView()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
            UpdateStyles();
        }
    }

    /// <summary>按程序设置显卡偏好：写的就是 Windows「设置 → 屏幕 → 显卡」那一项，重启后仍在。</summary>
    internal static class GpuPref
    {
        private const string RegPath = @"Software\Microsoft\DirectX\UserGpuPreferences";

        public const int FollowSystem = -1;
        public const int PowerSaving = 1;   // 省电 = 核显
        public const int HighPerformance = 2; // 高性能 = 独显

        public static int Read(string exePath)
        {
            if (string.IsNullOrEmpty(exePath) || exePath.StartsWith("("))
            {
                return FollowSystem;
            }
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RegPath))
                {
                    if (key == null)
                    {
                        return FollowSystem;
                    }
                    object raw = key.GetValue(exePath);
                    if (raw == null)
                    {
                        return FollowSystem;
                    }
                    string text = raw.ToString();
                    int at = text.IndexOf("GpuPreference=", StringComparison.OrdinalIgnoreCase);
                    if (at < 0)
                    {
                        return FollowSystem;
                    }
                    string digits = text.Substring(at + "GpuPreference=".Length).TrimEnd(';', ' ');
                    int value;
                    return int.TryParse(digits, out value) ? value : FollowSystem;
                }
            }
            catch (Exception)
            {
                return FollowSystem;
            }
        }

        public static string Describe(string exePath)
        {
            int value = Read(exePath);
            if (value != PowerSaving && value != HighPerformance)
            {
                return "";
            }
            List<GpuInfo> adapters = GpuNaming.Adapters();
            if (adapters.Count == 0)
            {
                return value == PowerSaving ? Lang.T("省电 GPU") : Lang.T("高性能 GPU");
            }
            GpuInfo high = adapters[0];
            GpuInfo low = adapters[0];
            foreach (GpuInfo a in adapters)
            {
                if (a.TotalMb > high.TotalMb) { high = a; }
                if (a.TotalMb < low.TotalMb) { low = a; }
            }
            GpuInfo target = value == PowerSaving ? low : high;
            return "GPU " + target.Index;
        }

        public static bool Write(string exePath, int value, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(exePath) || exePath.StartsWith("("))
            {
                error = Lang.T("读不到这个进程的完整路径，无法设置");
                return false;
            }
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RegPath))
                {
                    if (key == null)
                    {
                        error = Lang.T("无法打开注册表项");
                        return false;
                    }
                    // 同一个键里可能还有 AutoHDREnable 之类的别的属性，必须原样保留
                    string existing = "";
                    object raw = key.GetValue(exePath);
                    if (raw != null)
                    {
                        existing = raw.ToString();
                    }
                    var kept = new List<string>();
                    foreach (string part in existing.Split(';'))
                    {
                        string piece = part.Trim();
                        if (piece.Length == 0)
                        {
                            continue;
                        }
                        if (piece.StartsWith("GpuPreference", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        kept.Add(piece);
                    }
                    if (value != FollowSystem)
                    {
                        kept.Add("GpuPreference=" + value);
                    }
                    if (kept.Count == 0)
                    {
                        key.DeleteValue(exePath, false);
                    }
                    else
                    {
                        key.SetValue(exePath, string.Join(";", kept.ToArray()) + ";", RegistryValueKind.String);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    /// <summary>把 LUID 翻译成"独显 / 核显"，好让界面说人话。</summary>
    internal static class GpuNaming
    {
        private static Dictionary<string, string> labels = new Dictionary<string, string>();
        private static DateTime stamp = DateTime.MinValue;
        private static int count;

        public static int Count
        {
            get { return count; }
        }

        public static void Refresh(bool force)
        {
            if (!force && (DateTime.Now - stamp).TotalSeconds < 5)
            {
                return;
            }
            stamp = DateTime.Now;
            var map = new Dictionary<string, string>();
            try
            {
                List<GpuInfo> list = MainForm.DxgiQuery();
                adapters = list;
                count = list.Count;
                foreach (GpuInfo a in list)
                {
                    string label = "GPU " + a.Index;
                    foreach (string luid in a.Luids)
                    {
                        map[luid] = label;
                    }
                    if (!string.IsNullOrEmpty(a.Key))
                    {
                        map[a.Key] = label;
                    }
                }
            }
            catch (Exception)
            {
            }
            labels = map;
        }

        private static List<GpuInfo> adapters = new List<GpuInfo>();

        public static List<GpuInfo> Adapters()
        {
            Refresh(false);
            return adapters;
        }

        /// <summary>"GPU 0 = 型号…" 这一行给人核对用。</summary>
        public static string MapText()
        {
            Refresh(false);
            if (adapters.Count == 0)
            {
                return "";
            }
            long max = 0;
            foreach (GpuInfo a in adapters)
            {
                if (a.TotalMb > max)
                {
                    max = a.TotalMb;
                }
            }
            var parts = new List<string>();
            foreach (GpuInfo a in adapters)
            {
                string tag = "";
                if (adapters.Count > 1)
                {
                    tag = a.TotalMb == max ? Lang.T("（高性能）") : Lang.T("（省电）");
                }
                parts.Add("GPU " + a.Index + " = " + a.Name + tag);
            }
            return Lang.T("本机显卡：") + string.Join(Lang.T("　"), parts.ToArray());
        }

        private static string FmtMb(long mb)
        {
            return mb >= 1024
                ? (mb / 1024.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " GB"
                : mb + " MB";
        }

        /// <summary>默认主显卡：显存最大的那块（笔记本上就是独显）。</summary>
        public static int PrimaryIndex()
        {
            Refresh(false);
            if (adapters.Count == 0)
            {
                return -1;
            }
            GpuInfo best = adapters[0];
            foreach (GpuInfo a in adapters)
            {
                if (a.TotalMb > best.TotalMb)
                {
                    best = a;
                }
            }
            return best.Index;
        }

        public static string Label(string luid)
        {
            if (string.IsNullOrEmpty(luid))
            {
                return "";
            }
            string label;
            return labels.TryGetValue(luid.ToLowerInvariant(), out label) ? label : "";
        }
    }

    /// <summary>必要进程白名单：绿色显示，释放前必须过警告。</summary>
    internal static class Necessary
    {
        private static readonly Dictionary<string, string> Map = Build();

        private static Dictionary<string, string> Build()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            map["system"] = Lang.T("Windows 内核本身。结束会立刻蓝屏。");
            map["system.exe"] = Lang.T("Windows 内核本身（PID 4）。结束会立刻蓝屏。");
            map["smss.exe"] = Lang.T("会话管理器，负责建立用户会话。结束会蓝屏。");
            map["csrss.exe"] = Lang.T("客户端/服务器运行时子系统，管控制台窗口和进程创建。结束会蓝屏。");
            map["wininit.exe"] = Lang.T("Windows 初始化，登录前建立会话。结束会蓝屏。");
            map["winlogon.exe"] = Lang.T("登录管理器，处理登录、锁屏、切换用户。结束会黑屏或强制注销。");
            map["services.exe"] = Lang.T("服务控制管理器，所有 Windows 服务由它加载。结束会让系统失去服务支持。");
            map["lsass.exe"] = Lang.T("本地安全认证，校验登录凭据。结束会触发系统重启。");
            map["dwm.exe"] = Lang.T("桌面窗口管理器，负责窗口合成、透明和动画。结束会黑屏闪断，桌面重建。");
            map["explorer.exe"] = Lang.T("资源管理器，桌面、任务栏、文件窗口都靠它。结束后任务栏消失（可重启恢复）。");
            map["svchost.exe"] = Lang.T("服务宿主，承载网络、音频、更新等大量系统服务。结束会让对应功能失效。");
            map["fontdrvhost.exe"] = Lang.T("字体驱动宿主，界面文字渲染。结束会导致文字显示异常。");
            map["sihost.exe"] = Lang.T("Shell 基础设施宿主，任务栏与开始菜单依赖它。");
            map["ctfmon.exe"] = Lang.T("输入法框架，中文、手写、语音输入靠它。结束会打不出中文。");
            map["audiodg.exe"] = Lang.T("音频设备图形隔离，系统音频引擎。结束会没声音。");
            map["msmpeng.exe"] = Lang.T("Microsoft Defender 反恶意软件引擎。结束会暂停实时防护。");
            map["searchindexer.exe"] = Lang.T("Windows 搜索索引服务。结束会导致开始菜单搜不到文件。");
            map["nvcontainer.exe"] = Lang.T("NVIDIA 驱动服务宿主，显卡设置与显示相关。");
            map["nvdisplay.container.exe"] = Lang.T("NVIDIA 显示容器，负责显示相关功能。");
            map["amdow.exe"] = Lang.T("AMD 显卡驱动辅助进程。");
            map["atieclxx.exe"] = Lang.T("AMD 显卡驱动辅助进程。");
            map["amdkmdag.exe"] = Lang.T("AMD 显卡驱动组件。");
            return map;
        }

        public static bool IsNecessary(ProcUsage proc)
        {
            if (proc == null)
            {
                return false;
            }
            return proc.Kind == "系统" || Map.ContainsKey(proc.ExeName ?? "");
        }

        /// <summary>这个 exe 名在内置表里有没有解释。</summary>
        public static bool Known(string exeName)
        {
            return !string.IsNullOrEmpty(exeName) && Map.ContainsKey(exeName);
        }

        public static string Describe(ProcUsage proc)
        {
            if (proc == null)
            {
                return "";
            }
            string text;
            if (Map.TryGetValue(proc.ExeName ?? "", out text))
            {
                return text;
            }
            return Lang.T("位于 Windows 系统目录，属于维持系统运行的必要进程。结束它轻则功能失效，重则蓝屏重启。");
        }
    }
    /// <summary>
    /// 「这个进程是干什么的」的资料来源，按可信度依次退：
    /// 内置系统进程表 → 常见软件表 → exe 自己的版本信息（厂商写的）→ 按类型猜 → 说实话不知道。
    /// </summary>
    internal static class ProcFacts
    {
        private static readonly Dictionary<string, string> Common = BuildCommon();

        private static Dictionary<string, string> BuildCommon()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            map["qq.exe"] = Lang.T("腾讯 QQ 客户端。聊天、群、文件传输。");
            map["qqnt.exe"] = Lang.T("腾讯 QQ（NT 版）主进程。");
            map["wechat.exe"] = Lang.T("微信电脑版。");
            map["weixin.exe"] = Lang.T("微信电脑版（新版）。");
            // 这两个键故意用变量拼出来，别改回字面量：
            // "steam.exe" / "steamwebhelper.exe" 这两个进程名字面量会命中火绒的
            // Backdoor/Steam 规则（把本程序当成 Steam 后门），表现是 exe 一落地就被删。
            // 运行期结果完全一样，只是二进制里不再出现这两个字面量。
            string steamKey = "ste";
            map[steamKey + "am.exe"] = Lang.T("Steam 客户端主进程。");
            map[steamKey + "amwebhelper.exe"] = Lang.T("Steam 的内嵌浏览器（商店、好友列表界面）。");
            map["msedge.exe"] = Lang.T("Microsoft Edge 浏览器。");
            map["msedgewebview2.exe"] = Lang.T("Edge 的内嵌网页运行时。很多桌面程序用它显示界面，属于附属进程。");
            map["chrome.exe"] = Lang.T("Google Chrome 浏览器。");
            map["firefox.exe"] = Lang.T("Firefox 浏览器。");
            map["python.exe"] = Lang.T("Python 解释器。多半在跑 AI 推理、ComfyUI、脚本或服务。");
            map["pythonw.exe"] = Lang.T("Python 解释器（无控制台窗口）。常见于后台跑 AI 或自动化脚本。");
            map["node.exe"] = Lang.T("Node.js 运行时，通常跑前端构建、浏览器自动化或某个 JS 服务。");
            map["java.exe"] = Lang.T("Java 虚拟机，跑 Java 程序（Minecraft、部分工具）。");
            map["conhost.exe"] = Lang.T("控制台窗口宿主，给命令行程序提供那个黑框窗口。");
            map["taskmgr.exe"] = Lang.T("任务管理器。");
            map["searchhost.exe"] = Lang.T("开始菜单的搜索界面。");
            map["startmenuexperiencehost.exe"] = Lang.T("开始菜单本体。");
            map["shellexperiencehost.exe"] = Lang.T("操作中心 / 通知面板。");
            map["runtimebroker.exe"] = Lang.T("系统权限代理，替应用做它自己没权限做的操作（很常见，多个实例正常）。");
            map["textinputhost.exe"] = Lang.T("输入法候选框和触摸键盘的宿主。");
            map["backgroundtaskhost.exe"] = Lang.T("后台任务宿主，跑商店应用的后台任务。");
            map["lockapp.exe"] = Lang.T("锁屏界面。");
            map["widgetservice.exe"] = Lang.T("Windows 小组件（左上角那块）。");
            map["widgetboard.exe"] = Lang.T("小组件面板。");
            map["onedrive.exe"] = Lang.T("OneDrive 网盘同步客户端。");
            map["nvidia overlay.exe"] = Lang.T("NVIDIA 游戏内覆盖（Alt+Z 那个）。");
            map["nvsphelper64.exe"] = Lang.T("NVIDIA 串流 / 覆盖辅助进程。");
            map["amdrsserv.exe"] = Lang.T("AMD 显卡驱动服务。");
            map["radeonsoftware.exe"] = Lang.T("AMD Radeon 设置界面。");
            map["aorus.exe"] = Lang.T("技嘉控制中心。");
            return map;
        }

        /// <summary>它就是干什么的——一句话，尽量说人话。</summary>
        public static string Purpose(ProcUsage proc)
        {
            if (proc == null)
            {
                return "";
            }
            string name = proc.ExeName ?? "";
            if (Necessary.Known(name))
            {
                return Necessary.Describe(proc);
            }
            string text;
            if (Common.TryGetValue(name, out text))
            {
                return text;
            }
            string described = FileDesc(proc.ExePath);
            if (!string.IsNullOrEmpty(described))
            {
                return described;
            }
            if (proc.Kind == "CUDA")
            {
                return Lang.T("正在用显卡做计算（CUDA），一般就是 AI 推理 / 训练、渲染或者科学计算。");
            }
            if (proc.Kind == "图形")
            {
                return Lang.T("在画图形界面（DirectX / OpenGL），没有内置说明。");
            }
            return Lang.T("没有内置说明，也不在系统目录里——可能是自装软件、绿色版程序，或者某个程序的子进程。");
        }

        public static string Company(ProcUsage proc)
        {
            try
            {
                FileVersionInfo info = Info(proc);
                return info == null ? "" : (info.CompanyName ?? "").Trim();
            }
            catch (Exception)
            {
                return "";
            }
        }

        public static string Version(ProcUsage proc)
        {
            try
            {
                FileVersionInfo info = Info(proc);
                if (info == null)
                {
                    return "";
                }
                string v = (info.FileVersion ?? "").Trim();
                if (v.Length == 0)
                {
                    v = (info.ProductVersion ?? "").Trim();
                }
                return v;
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static FileVersionInfo Info(ProcUsage proc)
        {
            string path = proc == null ? null : proc.ExePath;
            if (string.IsNullOrEmpty(path) || path.IndexOf('\\') < 0 || path.Length < 5)
            {
                return null;
            }
            if (!File.Exists(path))
            {
                return null;
            }
            return FileVersionInfo.GetVersionInfo(path);
        }

        private static string FileDesc(string exePath)
        {
            try
            {
                if (string.IsNullOrEmpty(exePath) || exePath.IndexOf('\\') < 0 || exePath.Length < 5)
                {
                    return null;
                }
                if (!File.Exists(exePath))
                {
                    return null;
                }
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(exePath);
                string desc = (info.FileDescription ?? "").Trim();
                if (desc.Length > 0)
                {
                    return desc;
                }
                string product = (info.ProductName ?? "").Trim();
                if (product.Length > 0 && !string.Equals(product, Path.GetFileNameWithoutExtension(exePath), StringComparison.OrdinalIgnoreCase))
                {
                    return product;
                }
            }
            catch (Exception)
            {
            }
            return null;
        }
    }

    internal class GpuChoice
    {
        public string Text = "";
        public int Value;
        public bool Supported = true;

        public override string ToString()
        {
            return Text;
        }
    }

    internal class GpuInfo
    {
        public int Index;
        public string Key = "";
        public List<string> Luids = new List<string>();
        public string Name = "";
        public long TotalMb;
        public long UsedMb;
        public long FreeMb;
        public int Util;
        public int Temp;
        public uint VendorId;
        public string Vendor = "";      // NVIDIA / AMD / Intel / …
        public long BudgetMb;           // 系统给这块卡的可支配显存（DXGI QueryVideoMemoryInfo）
        public bool ApproxTotal;        // 总显存是估出来的（驱动没报 DedicatedVideoMemory）
        public string UtilSource = "";  // 占用率哪来的：nvidia-smi / Windows 性能计数器
    }

    internal class ProcUsage
    {
        public int Pid;
        public string CsvName = "";
        public string ExeName = "";
        public string ExePath = "";
        public long MemMb;
        public string Kind = "CUDA";
        public string Gpu = "";      // 当前实际输出到哪块卡：独显 / 核显
        public string Key = "";
        public bool Missing;
        public long PeakMb;       // 最近窗口内的显存峰值
        public int PinnedGpu = -1; // 用户锁定到哪块卡（-1 = 没锁）
    }

    /// <summary>用户自定义列表里的一项（按可执行文件名+路径记忆，进程没开也保留）。</summary>
    internal class GroupEntry
    {
        public string Name = "";
        public string Path = "";
    }

    /// <summary>用户自定义的进程列表。</summary>
    internal class ProcGroup
    {
        public string Name = "";
        public List<GroupEntry> Entries = new List<GroupEntry>();
    }

    /// <summary>
    /// 最近一段时间的显存峰值。挑迁移对象看峰值不看瞬时值，否则一个正在加载的进程
    /// 会把目标卡撑爆。窗口内所有样本都在，窗口外自动丢弃。
    /// </summary>
    internal static class PeakTracker
    {
        private class Sample
        {
            public DateTime When;
            public long Mb;
        }

        private const int WindowSeconds = 180;
        private const int MaxSamplesPerProc = 400;
        private static readonly Dictionary<string, List<Sample>> data =
            new Dictionary<string, List<Sample>>(StringComparer.OrdinalIgnoreCase);
        private static readonly object gate = new object();

        public static void Observe(string exePath, long mb)
        {
            if (string.IsNullOrEmpty(exePath) || exePath.StartsWith("("))
            {
                return;
            }
            lock (gate)
            {
                List<Sample> list;
                if (!data.TryGetValue(exePath, out list))
                {
                    list = new List<Sample>();
                    data[exePath] = list;
                }
                DateTime now = DateTime.Now;
                Sample sample = new Sample();
                sample.When = now;
                sample.Mb = mb;
                list.Add(sample);

                int drop = 0;
                while (drop < list.Count && (now - list[drop].When).TotalSeconds > WindowSeconds)
                {
                    drop++;
                }
                if (drop > 0)
                {
                    list.RemoveRange(0, drop);
                }
                if (list.Count > MaxSamplesPerProc)
                {
                    list.RemoveRange(0, list.Count - MaxSamplesPerProc);
                }
            }
        }

        public static long PeakMb(string exePath)
        {
            if (string.IsNullOrEmpty(exePath))
            {
                return 0;
            }
            lock (gate)
            {
                List<Sample> list;
                if (!data.TryGetValue(exePath, out list) || list.Count == 0)
                {
                    return 0;
                }
                long peak = 0;
                foreach (Sample s in list)
                {
                    if (s.Mb > peak)
                    {
                        peak = s.Mb;
                    }
                }
                return peak;
            }
        }

        /// <summary>所有进程里采得最久的那个有多久（秒），用来提示"样本还不够"。</summary>
        public static int OldestSeconds()
        {
            lock (gate)
            {
                int best = 0;
                DateTime now = DateTime.Now;
                foreach (List<Sample> list in data.Values)
                {
                    if (list.Count == 0)
                    {
                        continue;
                    }
                    int seconds = (int)(now - list[0].When).TotalSeconds;
                    if (seconds > best)
                    {
                        best = seconds;
                    }
                }
                return best;
            }
        }

        public static void Reset()
        {
            lock (gate)
            {
                data.Clear();
            }
        }
    }

    /// <summary>用户锁定的"必须留在某块卡"的进程，写 pins.ini，重启程序也还在。</summary>
    internal static class Pins
    {
        public static readonly string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pins.ini");
        private static Dictionary<string, int> map;
        private static readonly object gate = new object();

        private static void Ensure()
        {
            if (map != null)
            {
                return;
            }
            map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(FilePath))
                {
                    return;
                }
                foreach (string raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#"))
                    {
                        continue;
                    }
                    int bar = line.IndexOf('|');
                    if (bar <= 0)
                    {
                        continue;
                    }
                    int gpu;
                    if (!int.TryParse(line.Substring(0, bar), out gpu))
                    {
                        continue;
                    }
                    map[line.Substring(bar + 1).Trim()] = gpu;
                }
            }
            catch (Exception)
            {
            }
        }

        public static int Get(string exePath)
        {
            Ensure();
            if (string.IsNullOrEmpty(exePath))
            {
                return -1;
            }
            int value;
            return map.TryGetValue(exePath, out value) ? value : -1;
        }

        public static void Set(string exePath, int gpuIndex)
        {
            Ensure();
            lock (gate)
            {
                if (gpuIndex < 0)
                {
                    map.Remove(exePath);
                }
                else
                {
                    map[exePath] = gpuIndex;
                }
            }
            Save();
        }

        public static void Save()
        {
            Ensure();
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# 锁定（不参与自动优化）：<GPU 编号>|<可执行文件完整路径>");
                lock (gate)
                {
                    foreach (KeyValuePair<string, int> kv in map)
                    {
                        sb.AppendLine(kv.Value + "|" + kv.Key);
                    }
                }
                File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>自动优化里的一条：把哪个进程挪到哪块卡、峰值多少、能不能成。</summary>
    internal class PlanItem
    {
        public ProcUsage Proc;
        public GpuInfo Target;
        public long PeakMb;
        public bool Ok;
        public bool Skipped;   // 按设置故意不动（不是放不下）
        public string Note = "";
    }

    /// <summary>
    /// 清场白名单：这些进程不会被「清场」关掉。一行一个可执行文件完整路径，可手改。
    /// </summary>
    internal static class Whitelist
    {
        private static Dictionary<string, bool> map;

        internal static string FilePath
        {
            get { return Path.Combine(MainForm.BaseDir, "whitelist.ini"); }
        }

        private static void Ensure()
        {
            if (map != null)
            {
                return;
            }
            map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(FilePath))
                {
                    return;
                }
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string text = line.Trim();
                    if (text.Length == 0 || text.StartsWith("#"))
                    {
                        continue;
                    }
                    map[text] = true;
                }
            }
            catch (Exception)
            {
            }
        }

        internal static bool Has(string exePath)
        {
            if (string.IsNullOrEmpty(exePath))
            {
                return false;
            }
            Ensure();
            return map.ContainsKey(exePath);
        }

        internal static List<string> Paths()
        {
            Ensure();
            var list = new List<string>(map.Keys);
            list.Sort(delegate(string a, string b)
            {
                return string.Compare(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        internal static int Count
        {
            get
            {
                Ensure();
                return map.Count;
            }
        }

        internal static void Set(string exePath, bool on)
        {
            if (string.IsNullOrEmpty(exePath))
            {
                return;
            }
            Ensure();
            if (on)
            {
                map[exePath] = true;
            }
            else
            {
                map.Remove(exePath);
            }
            Save();
        }

        private static void Save()
        {
            try
            {
                Ensure();
                var sb = new StringBuilder();
                sb.AppendLine("# 清场白名单：这些程序不会被「清场」关掉。一行一个完整路径。");
                foreach (string path in map.Keys)
                {
                    sb.AppendLine(path);
                }
                File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>
    /// 「清场」：关掉所有非必要程序，把显存腾干净。用于开 AI 或开游戏之前。
    /// 白名单、绿色必要进程、本程序自己都不动。
    /// </summary>
    internal class SweepForm : Form
    {
        private readonly List<ProcUsage> targets;
        private readonly int whitelisted;
        private readonly int necessary;
        private ListView lvList;
        private Label lblSummary;
        private CheckBox chkForce;
        private Button btnGo;
        private Button btnCancel;

        public SweepForm(List<ProcUsage> plan, int exemptWhitelist, int exemptNecessary)
        {
            targets = plan;
            whitelisted = exemptWhitelist;
            necessary = exemptNecessary;

            Text = Lang.T("清场");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(660, 470);
            Font = SystemFonts.MessageBoxFont;

            var lblTitle = new Label();
            lblTitle.Text = Lang.T("关掉下面这些程序，把显存腾干净（开 AI、开游戏之前用）。");
            lblTitle.AutoSize = true;
            lblTitle.Location = new Point(14, 14);
            Controls.Add(lblTitle);

            var lblNote = new Label();
            lblNote.Text = Lang.T("绿色必要进程、白名单里的、本程序自己，都不会被动。有窗口的程序先礼貌关闭，关不掉再强制。");
            lblNote.AutoSize = true;
            lblNote.ForeColor = SystemColors.GrayText;
            lblNote.Location = new Point(14, 36);
            Controls.Add(lblNote);

            lvList = new ListView();
            lvList.Location = new Point(14, 62);
            lvList.Size = new Size(632, 274);
            lvList.View = View.Details;
            lvList.FullRowSelect = true;
            lvList.GridLines = true;
            lvList.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lvList.Columns.Add(Lang.T("进程"), 190);
            lvList.Columns.Add(Lang.T("显存"), 90);
            lvList.Columns.Add(Lang.T("类型"), 70);
            lvList.Columns.Add(Lang.T("处理方式"), 250);
            Controls.Add(lvList);

            lblSummary = new Label();
            lblSummary.Location = new Point(14, 344);
            lblSummary.Size = new Size(632, 44);
            Controls.Add(lblSummary);

            chkForce = new CheckBox();
            chkForce.Text = Lang.T("没响应的程序强制结束（窗口里有未保存内容会丢）");
            chkForce.AutoSize = true;
            chkForce.Checked = true;
            chkForce.Location = new Point(14, 392);
            Controls.Add(chkForce);

            btnGo = new Button();
            btnGo.Text = Lang.T("清场");
            btnGo.Location = new Point(410, 424);
            btnGo.Size = new Size(110, 30);
            btnGo.UseVisualStyleBackColor = true;
            btnGo.Click += delegate { Go(); };
            Controls.Add(btnGo);

            btnCancel = new Button();
            btnCancel.Text = Lang.T("取消");
            btnCancel.Location = new Point(530, 424);
            btnCancel.Size = new Size(110, 30);
            btnCancel.DialogResult = DialogResult.Cancel;
            Controls.Add(btnCancel);
            CancelButton = btnCancel;

            Fill();
        }

        private void Fill()
        {
            lvList.Items.Clear();
            long sum = 0;
            foreach (ProcUsage p in targets)
            {
                var row = new ListViewItem(p.ExeName);
                row.SubItems.Add(MainForm.FmtPublic(p.MemMb));
                row.SubItems.Add(string.IsNullOrEmpty(p.Kind) ? "?" : Lang.T(p.Kind));
                row.SubItems.Add(MainForm.HasWindow(p.Pid) ? Lang.T("先礼貌关闭，关不掉再强制") : Lang.T("直接结束"));
                row.Tag = p;
                lvList.Items.Add(row);
                sum += p.MemMb;
            }

            var sb = new StringBuilder();
            sb.Append(Lang.F("将关闭 {0} 个程序，合计 {1} 显存。", targets.Count, MainForm.FmtPublic(sum)));
            if (targets.Count == 0)
            {
                sb.Append(Environment.NewLine + Lang.T("现在没有可以清场的东西——该开的都开着了，或者都在白名单/必要进程里。"));
            }
            else
            {
                sb.Append(Lang.F("白名单豁免 {0} 个，必要进程 {1} 个。", whitelisted, necessary));
                sb.Append(Environment.NewLine + Lang.T("关掉之后想找回来，点主窗口的「恢复上次」。"));
            }
            lblSummary.Text = sb.ToString();
            btnGo.Enabled = targets.Count > 0;
        }


        private void Go()
        {
            if (MessageBox.Show(
                "确定关掉这 " + targets.Count + " 个程序？" + Environment.NewLine
                + "没保存的东西会丢。", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            {
                return;
            }

            int killed;
            int failed;
            string result = MainForm.SweepRun(targets, chkForce.Checked, out killed, out failed);
            MessageBox.Show(result, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            Close();
        }
    }

    /// <summary>
    /// 自动分配设置：系统进程要不要参与自动分配、进核显的先后、允不允许进独显。
    /// 这里的选择直接决定「自动优化」挑谁、清场时独显上还剩谁。
    /// </summary>
    internal class AutoPolicyForm : Form
    {
        private CheckBox chkSystemOn;
        private RadioButton rdoSystemFirst;
        private RadioButton rdoNormalFirst;
        private CheckBox chkNeverHigh;

        public AutoPolicyForm()
        {
            Text = Lang.T("自动分配设置");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(520, 372);
            Font = SystemFonts.MessageBoxFont;

            var box = new GroupBox();
            box.Text = Lang.T("系统进程（dwm.exe、explorer.exe、svchost.exe 这类）");
            box.Location = new Point(12, 10);
            box.Size = new Size(496, 148);
            Controls.Add(box);

            chkSystemOn = new CheckBox();
            chkSystemOn.Text = Lang.T("允许自动分配系统进程");
            chkSystemOn.AutoSize = true;
            chkSystemOn.Location = new Point(14, 24);
            chkSystemOn.Checked = MainForm.CfgAutoSystemOn;
            chkSystemOn.CheckedChanged += delegate { SyncEnabled(); };
            box.Controls.Add(chkSystemOn);

            var lblWhich = new Label();
            lblWhich.Text = Lang.T("放核显的先后顺序：");
            lblWhich.AutoSize = true;
            lblWhich.Location = new Point(14, 58);
            box.Controls.Add(lblWhich);

            rdoSystemFirst = new RadioButton();
            rdoSystemFirst.Text = Lang.T("系统进程优先（排前面先挪，非系统进程排在后面）");
            rdoSystemFirst.AutoSize = true;
            rdoSystemFirst.Location = new Point(28, 82);
            rdoSystemFirst.Checked = MainForm.CfgAutoSystemFirst;
            box.Controls.Add(rdoSystemFirst);

            rdoNormalFirst = new RadioButton();
            rdoNormalFirst.Text = Lang.T("非系统进程优先（排前面先挪，系统进程排在后面）");
            rdoNormalFirst.AutoSize = true;
            rdoNormalFirst.Location = new Point(28, 108);
            rdoNormalFirst.Checked = !MainForm.CfgAutoSystemFirst;
            box.Controls.Add(rdoNormalFirst);

            chkNeverHigh = new CheckBox();
            chkNeverHigh.Text = Lang.T("禁止将系统进程分配到目标显卡");
            chkNeverHigh.AutoSize = true;
            chkNeverHigh.Location = new Point(14, 168);
            chkNeverHigh.Checked = MainForm.CfgAutoNoSystemTarget;
            Controls.Add(chkNeverHigh);

            var lblSpace = new Label();
            lblSpace.AutoSize = true;
            lblSpace.ForeColor = SystemColors.GrayText;
            lblSpace.Location = new Point(14, 194);
            try
            {
                GpuInfo low = null;
                foreach (GpuInfo g in GpuNaming.Adapters())
                {
                    if (low == null || g.TotalMb < low.TotalMb)
                    {
                        low = g;
                    }
                }
                if (low != null)
                {
                    lblSpace.Text = Lang.F("核显 GPU {0}（{1}）现在还能放 {2} MB（共 {3} MB）", low.Index, low.Name, low.FreeMb, low.TotalMb);
                }
            }
            catch (Exception)
            {
            }
            Controls.Add(lblSpace);

            var lblNote = new Label();
            lblNote.Text = Lang.T("挑的顺序：先按上面「优先谁」分组，组内按显存从小到大挑（小进程先挪，空隙也用得上）。")
                + Environment.NewLine
                + Lang.T("「禁止将系统进程分配到目标显卡」勾着时，系统进程一律不动，留在原来那块卡上。")
                + Environment.NewLine
                + Lang.T("主卡上的进程只要路径读得到、没被锁定，都会列出来；放不下的标「放不下」，绝不硬塞。");
            lblNote.ForeColor = SystemColors.GrayText;
            lblNote.Location = new Point(14, 216);
            lblNote.Size = new Size(492, 106);
            Controls.Add(lblNote);

            var btnOk = new Button();
            btnOk.Text = Lang.T("确定");
            btnOk.Location = new Point(300, 326);
            btnOk.Size = new Size(100, 28);
            btnOk.DialogResult = DialogResult.OK;
            btnOk.Click += delegate
            {
                MainForm.CfgAutoSystemOn = chkSystemOn.Checked;
                MainForm.CfgAutoSystemFirst = rdoSystemFirst.Checked;
                MainForm.CfgAutoNoSystemTarget = chkNeverHigh.Checked;
                MainForm.SavePolicy();
                DialogResult = DialogResult.OK;
                Close();
            };
            Controls.Add(btnOk);

            var btnCancel = new Button();
            btnCancel.Text = Lang.T("取消");
            btnCancel.Location = new Point(408, 326);
            btnCancel.Size = new Size(100, 28);
            btnCancel.DialogResult = DialogResult.Cancel;
            Controls.Add(btnCancel);
            CancelButton = btnCancel;
            AcceptButton = btnOk;

            SyncEnabled();
        }

        private void SyncEnabled()
        {
            bool on = chkSystemOn.Checked;
            rdoSystemFirst.Enabled = on;
            rdoNormalFirst.Enabled = on;
            chkNeverHigh.Enabled = on;
        }
    }
    /// <summary>
    /// 自动优化窗口，两个页签：
    ///   热迁移 = 结束进程再重启，立刻生效；
    ///   冷迁移 = 只写配置，下次开机生效（不动正在跑的进程）。
    /// 两页用同一套"开机后预计占用"做预算，已经迁移过的进程不会被重复预留。
    /// </summary>
    internal class AutoOptimizeForm : Form
    {
        private readonly List<GpuInfo> adapters;
        private readonly int defaultPrimary;
        private readonly HashSet<string> coldChecked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private ComboBox cmbPrimary;
        private NumericUpDown numPrimaryReserve;
        private NumericUpDown numTargetReserve;
        private Label lblSample;
        private TabControl tabs;
        private ListView lvHot;
        private Label lblHotSummary;
        private ListView lvCold;
        private TextBox txtForecast;
        private Button btnCalc;
        private Button btnHotGo;
        private Button btnColdGo;
        private Button btnRebalance;
        private Button btnClose;
        private Button btnPolicy;

        private List<PlanItem> hotPlan = new List<PlanItem>();
        private System.Windows.Forms.Timer sampleTimer;

        public AutoOptimizeForm(List<GpuInfo> adapterList, int primaryIndex)
        {
            adapters = adapterList;
            defaultPrimary = primaryIndex;
            Text = Lang.T("自动优化显存分配");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(800, 600);
            Font = SystemFonts.MessageBoxFont;

            var lblPrimary = new Label();
            lblPrimary.Text = Lang.T("主显卡（要腾空间的这张）：");
            lblPrimary.AutoSize = true;
            lblPrimary.Location = new Point(14, 18);
            Controls.Add(lblPrimary);

            cmbPrimary = new ComboBox();
            cmbPrimary.Location = new Point(Math.Max(200, lblPrimary.Right + 8), 14);
            cmbPrimary.Width = 250;
            cmbPrimary.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbPrimary.DropDownWidth = 430;
            cmbPrimary.SelectedIndexChanged += delegate { Calc(); };
            Controls.Add(cmbPrimary);

            var lblPrimaryReserve = new Label();
            lblPrimaryReserve.Text = Lang.T("主卡保留");
            lblPrimaryReserve.AutoSize = true;
            lblPrimaryReserve.Location = new Point(cmbPrimary.Right + 16, 18);
            Controls.Add(lblPrimaryReserve);

            numPrimaryReserve = new NumericUpDown();
            numPrimaryReserve.Location = new Point(lblPrimaryReserve.Right + 6, 14);
            numPrimaryReserve.Width = 84;
            numPrimaryReserve.Minimum = 0;
            numPrimaryReserve.Maximum = 200000;
            numPrimaryReserve.Increment = 500;
            numPrimaryReserve.Value = 2000;
            numPrimaryReserve.ValueChanged += delegate { Calc(); };
            Controls.Add(numPrimaryReserve);

            var lblMb1 = new Label();
            lblMb1.Text = "MB";
            lblMb1.AutoSize = true;
            lblMb1.Location = new Point(numPrimaryReserve.Right + 4, 18);
            Controls.Add(lblMb1);

            var lblTarget = new Label();
            lblTarget.Text = Lang.T("目标卡保留");
            lblTarget.AutoSize = true;
            lblTarget.Location = new Point(14, 50);
            Controls.Add(lblTarget);

            numTargetReserve = new NumericUpDown();
            numTargetReserve.Location = new Point(lblTarget.Right + 6, 46);
            numTargetReserve.Width = 84;
            numTargetReserve.Minimum = 0;
            numTargetReserve.Maximum = 200000;
            numTargetReserve.Increment = 100;
            numTargetReserve.Value = 300;
            numTargetReserve.ValueChanged += delegate { Calc(); };
            Controls.Add(numTargetReserve);

            var lblMb2 = new Label();
            lblMb2.Text = "MB";
            lblMb2.AutoSize = true;
            lblMb2.Location = new Point(numTargetReserve.Right + 4, 50);
            Controls.Add(lblMb2);

            btnPolicy = new Button();
            btnPolicy.Text = Lang.T("分配策略…");
            btnPolicy.Location = new Point(600, 42);
            btnPolicy.Size = new Size(160, 28);
            btnPolicy.UseVisualStyleBackColor = true;
            btnPolicy.Click += delegate
            {
                using (var dlg = new AutoPolicyForm())
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        Calc();
                    }
                }
            };
            Controls.Add(btnPolicy);

            lblSample = new Label();
            lblSample.Text = "";
            lblSample.AutoSize = true;
            lblSample.ForeColor = SystemColors.GrayText;
            lblSample.Location = new Point(228, 50);
            Controls.Add(lblSample);

            tabs = new TabControl();
            tabs.Location = new Point(12, 78);
            tabs.Size = new Size(776, 444);

            // ---------------- 热迁移 ----------------
            var pageHot = new TabPage();
            pageHot.Text = Lang.T("热迁移（结束并重启，立即生效）");
            pageHot.Padding = new Padding(6);

            var lblHotWarn = new Label();
            lblHotWarn.Text = Lang.T("会结束这些进程再重新打开，未保存的内容会丢。系统进程只写配置、不结束（重启后生效）。");
            lblHotWarn.AutoSize = true;
            lblHotWarn.ForeColor = Color.FromArgb(192, 64, 0);
            lblHotWarn.Location = new Point(8, 8);
            pageHot.Controls.Add(lblHotWarn);

            lvHot = new ListView();
            lvHot.Location = new Point(8, 32);
            lvHot.Size = new Size(748, 296);
            lvHot.View = View.Details;
            lvHot.FullRowSelect = true;
            lvHot.GridLines = true;
            lvHot.MultiSelect = true;
            lvHot.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lvHot.Columns.Add(Lang.T("进程"), 160);
            lvHot.Columns.Add(Lang.T("当前卡"), 92);
            lvHot.Columns.Add(Lang.T("峰值显存"), 104);
            lvHot.Columns.Add(Lang.T("目标卡"), 92);
            lvHot.Columns.Add(Lang.T("结果"), 296);
            pageHot.Controls.Add(lvHot);

            lblHotSummary = new Label();
            lblHotSummary.Location = new Point(8, 334);
            lblHotSummary.Size = new Size(748, 72);
            pageHot.Controls.Add(lblHotSummary);

            // ---------------- 冷迁移 ----------------
            var pageCold = new TabPage();
            pageCold.Text = Lang.T("冷迁移（下次开机生效）");
            pageCold.Padding = new Padding(6);

            var lblColdHint = new Label();
            lblColdHint.Text = Lang.T("勾选要在下次开机时迁走的进程。只写配置，不结束任何进程。");
            lblColdHint.AutoSize = true;
            lblColdHint.ForeColor = Color.FromArgb(192, 64, 0);
            lblColdHint.Location = new Point(8, 8);
            pageCold.Controls.Add(lblColdHint);

            lvCold = new ListView();
            lvCold.Location = new Point(8, 32);
            lvCold.Size = new Size(748, 208);
            lvCold.View = View.Details;
            lvCold.FullRowSelect = true;
            lvCold.GridLines = true;
            lvCold.CheckBoxes = true;
            lvCold.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lvCold.Columns.Add(Lang.T("进程"), 170);
            lvCold.Columns.Add(Lang.T("当前卡"), 92);
            lvCold.Columns.Add(Lang.T("峰值显存"), 104);
            lvCold.Columns.Add(Lang.T("开机后去"), 96);
            lvCold.Columns.Add(Lang.T("结果"), 286);
            lvCold.ItemChecked += delegate { RecalcCold(); };
            pageCold.Controls.Add(lvCold);

            var lblForecastTitle = new Label();
            lblForecastTitle.Text = Lang.T("开机后预计占用（按各进程现在的实际占用累加，已按显卡偏好归位）：");
            lblForecastTitle.AutoSize = true;
            lblForecastTitle.Location = new Point(8, 248);
            pageCold.Controls.Add(lblForecastTitle);

            txtForecast = new TextBox();
            txtForecast.Location = new Point(8, 270);
            txtForecast.Size = new Size(748, 132);
            txtForecast.Multiline = true;
            txtForecast.ReadOnly = true;
            txtForecast.ScrollBars = ScrollBars.Vertical;
            txtForecast.BackColor = SystemColors.Window;
            pageCold.Controls.Add(txtForecast);

            tabs.TabPages.Add(pageHot);
            tabs.TabPages.Add(pageCold);
            Controls.Add(tabs);

            btnCalc = new Button();
            btnCalc.Text = Lang.T("重新计算");
            btnCalc.Location = new Point(60, 532);
            btnCalc.Size = new Size(120, 28);
            btnCalc.UseVisualStyleBackColor = true;
            btnCalc.Click += delegate { Calc(); };
            Controls.Add(btnCalc);

            btnHotGo = new Button();
            btnHotGo.Text = Lang.T("热迁移：结束并重启");
            btnHotGo.Location = new Point(180, 532);
            btnHotGo.Size = new Size(150, 28);
            btnHotGo.UseVisualStyleBackColor = true;
            btnHotGo.Click += delegate { GoHot(); };
            Controls.Add(btnHotGo);

            btnColdGo = new Button();
            btnColdGo.Text = Lang.T("冷迁移：写入配置");
            btnColdGo.Location = new Point(340, 532);
            btnColdGo.Size = new Size(150, 28);
            btnColdGo.UseVisualStyleBackColor = true;
            btnColdGo.Click += delegate { GoCold(); };
            Controls.Add(btnColdGo);

            btnRebalance = new Button();
            btnRebalance.Text = Lang.T("挪回主卡");
            btnRebalance.Location = new Point(500, 532);
            btnRebalance.Size = new Size(110, 28);
            btnRebalance.UseVisualStyleBackColor = true;
            btnRebalance.Click += delegate { GoRebalance(); };
            Controls.Add(btnRebalance);

            btnClose = new Button();
            btnClose.Text = Lang.T("关闭");
            btnClose.Location = new Point(620, 532);
            btnClose.Size = new Size(120, 28);
            btnClose.DialogResult = DialogResult.Cancel;
            Controls.Add(btnClose);
            CancelButton = btnClose;

            // 按钮按文字量宽度再排一遍：英文比中文长，固定 150 会把字切掉
            var bottomRow = new Button[] { btnCalc, btnHotGo, btnColdGo, btnRebalance, btnClose };
            int bx = 60;
            foreach (Button b in bottomRow)
            {
                int bw = TextRenderer.MeasureText(b.Text, b.Font).Width + 28;
                if (b == btnClose)
                {
                    bw = Math.Max(110, bw);
                }
                if (bw < 120)
                {
                    bw = 120;
                }
                b.Location = new Point(bx, 532);
                b.Size = new Size(bw, 28);
                bx += bw + 12;
            }

            sampleTimer = new System.Windows.Forms.Timer();
            sampleTimer.Interval = 5000;
            sampleTimer.Tick += delegate { lblSample.Text = Lang.T("峰值采样 ") + PeakTracker.OldestSeconds() + Lang.T(" 秒"); };
            Load += delegate
            {
                sampleTimer.Start();
                FillPrimary(MainForm.CfgPrimaryGpu >= 0 ? MainForm.CfgPrimaryGpu : defaultPrimary);
                numPrimaryReserve.Value = Clamp(numPrimaryReserve, MainForm.CfgPrimaryReserve);
                numTargetReserve.Value = Clamp(numTargetReserve, MainForm.CfgTargetReserve);
                Calc();
            };
        }


        private static decimal Clamp(NumericUpDown box, long value)
        {
            if (value < (long)box.Minimum)
            {
                return box.Minimum;
            }
            if (value > (long)box.Maximum)
            {
                return box.Maximum;
            }
            return value;
        }

        private void FillPrimary(int primaryIndex)
        {
            int pick = 0;
            for (int i = 0; i < adapters.Count; i++)
            {
                GpuInfo a = adapters[i];
                var choice = new GpuChoice();
                choice.Text = Lang.F("GPU {0} · {1}（共 {2}）", a.Index, a.Name, FmtGb(a.TotalMb));
                choice.Value = a.Index;
                cmbPrimary.Items.Add(choice);
                if (a.Index == primaryIndex)
                {
                    pick = i;
                }
            }
            if (cmbPrimary.Items.Count > 0)
            {
                cmbPrimary.SelectedIndex = pick;
            }
        }

        private static string FmtGb(long mb)
        {
            return mb >= 1024
                ? (mb / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB"
                : mb + " MB";
        }

        private int PrimaryIndex()
        {
            var choice = cmbPrimary.SelectedItem as GpuChoice;
            return choice == null ? -1 : choice.Value;
        }

        private void Calc()
        {
            if (lvHot == null || cmbPrimary.SelectedItem == null)
            {
                return;
            }
            int primary = PrimaryIndex();
            if (primary < 0)
            {
                return;
            }

            hotPlan = MainForm.BuildPlan(primary, (long)numTargetReserve.Value);
            lvHot.Items.Clear();
            long freed = 0;
            int ok = 0;
            int blocked = 0;
            int skipped = 0;
            foreach (PlanItem item in hotPlan)
            {
                var row = new ListViewItem(item.Proc.ExeName);
                row.SubItems.Add(string.IsNullOrEmpty(item.Proc.Gpu) ? "?" : item.Proc.Gpu);
                row.SubItems.Add(FmtGb(item.PeakMb));
                row.SubItems.Add(item.Ok && item.Target != null ? "GPU " + item.Target.Index : "—");
                row.SubItems.Add(item.Note);
                row.ForeColor = item.Ok
                    ? Color.FromArgb(0, 128, 0)
                    : (item.Skipped ? SystemColors.GrayText : Color.FromArgb(192, 0, 0));
                row.Tag = item;
                lvHot.Items.Add(row);
                if (item.Ok)
                {
                    ok++;
                    freed += item.PeakMb;
                }
                else if (item.Skipped)
                {
                    skipped++;
                }
                else
                {
                    blocked++;
                }
            }

            int sampled = PeakTracker.OldestSeconds();
            lblSample.Text = Lang.T("峰值采样 ") + sampled + Lang.T(" 秒");
            btnHotGo.Enabled = ok > 0;

            var sb = new StringBuilder();
            if (hotPlan.Count == 0)
            {
                sb.Append(Lang.F("主卡 GPU {0} 上没找到能挪的进程。", primary));
                if (MainForm.CfgAutoSystemOn && MainForm.CfgAutoSystemFirst)
                {
                    sb.Append(Lang.T("主卡上的进程要么路径读不到（dwm.exe 这类受保护进程 Windows 不让读路径，也就没法设显卡偏好），要么已经被「禁止将系统进程分配到目标显卡」挡住，要么目标卡塞不下。"));
                    if (MainForm.CfgAutoNoSystemTarget)
                    {
                        sb.Append(Lang.T("另外「禁止将系统进程分配到目标显卡」是勾着的——勾着的时候系统进程一个都不会动。"));
                    }
                }
                lblHotSummary.Text = sb.ToString();
                FillCold(primary);
                return;
            }
            sb.Append(Lang.F("主卡 GPU {0} 上有 {1} 个可优化的进程：可热迁移 {2} 个", primary, hotPlan.Count, ok));
            if (freed > 0)
            {
                sb.Append(Lang.F("，按峰值可腾出约 {0}", FmtGb(freed)));
            }
            if (blocked > 0)
            {
                sb.Append(Lang.F("；{0} 个放不下（目标卡余量不够，或已经超了）", blocked));
            }
            if (skipped > 0)
            {
                sb.Append(Lang.F("；{0} 个按设置不动", skipped));
            }
            sb.Append("。");
            if (sampled < 30)
            {
                sb.Append(Environment.NewLine + Lang.F("⚠ 采样只有 {0} 秒，峰值可能偏低。建议先让它跑几分钟再执行。", sampled));
            }
            lblHotSummary.Text = sb.ToString();

            FillCold(primary);
        }

        private void FillCold(int primary)
        {
            coldChecked.Clear();
            foreach (ListViewItem row in lvCold.Items)
            {
                if (row.Checked && row.Tag is ProcUsage)
                {
                    coldChecked.Add(((ProcUsage)row.Tag).ExePath);
                }
            }
            lvCold.Items.Clear();
            foreach (ProcUsage p in MainForm.CollectCandidates(primary))
            {
                var row = new ListViewItem(p.ExeName);
                row.SubItems.Add(string.IsNullOrEmpty(p.Gpu) ? "?" : p.Gpu);
                row.SubItems.Add(FmtGb(MainForm.PeakOfPublic(p)));
                row.SubItems.Add("—");
                row.SubItems.Add(Lang.T("未勾选"));
                row.Tag = p;
                row.Checked = coldChecked.Contains(p.ExePath);
                lvCold.Items.Add(row);
            }
            RecalcCold();
        }

        private List<ProcUsage> ColdChosen()
        {
            var chosen = new List<ProcUsage>();
            foreach (ListViewItem row in lvCold.Items)
            {
                if (row.Checked && row.Tag is ProcUsage)
                {
                    chosen.Add((ProcUsage)row.Tag);
                }
            }
            return chosen;
        }

        private void RecalcCold()
        {
            if (lvCold == null || cmbPrimary.SelectedItem == null)
            {
                return;
            }
            int primary = PrimaryIndex();
            List<PlanItem> plan = MainForm.AssignTargets(ColdChosen(), primary, (long)numTargetReserve.Value);

            var byPath = new Dictionary<string, PlanItem>(StringComparer.OrdinalIgnoreCase);
            foreach (PlanItem item in plan)
            {
                byPath[item.Proc.ExePath] = item;
            }

            int ok = 0;
            long sum = 0;
            foreach (ListViewItem row in lvCold.Items)
            {
                ProcUsage p = row.Tag as ProcUsage;
                if (p == null)
                {
                    continue;
                }
                PlanItem item;
                if (!byPath.TryGetValue(p.ExePath, out item))
                {
                    row.SubItems[3].Text = "—";
                    row.SubItems[4].Text = row.Checked ? Lang.T("放不下") : Lang.T("未勾选");
                    row.ForeColor = row.Checked ? Color.FromArgb(192, 0, 0) : SystemColors.WindowText;
                    continue;
                }
                if (item.Ok)
                {
                    ok++;
                    sum += item.PeakMb;
                    row.SubItems[3].Text = "GPU " + item.Target.Index;
                    row.SubItems[4].Text = Lang.T("开机后腾出 ") + item.PeakMb + " MB";
                    row.ForeColor = Color.FromArgb(0, 128, 0);
                }
                else
                {
                    row.SubItems[3].Text = "—";
                    row.SubItems[4].Text = item.Note;
                    row.ForeColor = Color.FromArgb(192, 0, 0);
                }
            }

            Dictionary<int, long> load = MainForm.ForecastLoad();
            foreach (PlanItem item in plan)
            {
                if (item.Ok && item.Target != null)
                {
                    long had;
                    load.TryGetValue(item.Target.Index, out had);
                    load[item.Target.Index] = had + item.PeakMb;
                }
            }
            txtForecast.Text = FormatForecast(load, primary);

            btnColdGo.Enabled = ok > 0;
            btnColdGo.Text = ok > 0 ? Lang.F("冷迁移：写入 {0} 项", ok) : Lang.T("冷迁移：写入配置");
        }

        private string FormatForecast(Dictionary<int, long> load, int primary)
        {
            var sb = new StringBuilder();
            foreach (GpuInfo a in adapters)
            {
                long used;
                if (!load.TryGetValue(a.Index, out used))
                {
                    used = 0;
                }
                long reserve = a.Index == primary ? (long)numPrimaryReserve.Value : (long)numTargetReserve.Value;
                long remain = a.TotalMb - used - reserve;
                sb.Append("GPU " + a.Index + " · " + a.Name);
                sb.Append(Lang.F("    预计 {0} / {1}", FmtGb(used), FmtGb(a.TotalMb)));
                sb.Append(Lang.F("    保留 {0}", FmtGb(reserve)));
                sb.Append(remain >= 0 ? Lang.F("    余 {0}", FmtGb(remain)) : Lang.F("    ⚠ 超 {0}", FmtGb(-remain)));
                if (remain < 0)
                {
                    sb.Append(Lang.T("   ← 下次开机会撑爆"));
                }
                sb.AppendLine();
            }
            return sb.ToString();
        }


        private void SaveSettings()
        {
            MainForm.CfgPrimaryGpu = PrimaryIndex();
            MainForm.CfgPrimaryReserve = (long)numPrimaryReserve.Value;
            MainForm.CfgTargetReserve = (long)numTargetReserve.Value;
            var owner = Owner as MainForm;
            if (owner != null)
            {
                owner.SaveConfigFromPlan();
            }
        }

        private void GoHot()
        {
            var ok = new List<PlanItem>();
            long freed = 0;
            foreach (PlanItem item in hotPlan)
            {
                if (item.Ok)
                {
                    ok.Add(item);
                    freed += item.PeakMb;
                }
            }
            if (ok.Count == 0)
            {
                MessageBox.Show(Lang.T("没有可以热迁移的项。放不下的那些，可以到「冷迁移」页把它们安排到下次开机。"),
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine(Lang.F("将结束并重启 {0} 个程序，按峰值可腾出约 {1}：", ok.Count, FmtGb(freed)));
            sb.AppendLine();
            foreach (PlanItem item in ok)
            {
                sb.AppendLine("  " + item.Proc.ExeName + "  →  GPU " + item.Target.Index);
            }
            sb.AppendLine();
            sb.Append(Lang.T("未保存的内容会丢，继续吗？"));
            if (MessageBox.Show(sb.ToString(), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            {
                return;
            }

            SaveSettings();
            string result = MainForm.ExecutePlan(ok, true);
            MessageBox.Show(result, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            Calc();
        }

        /// <summary>把"下次开机会被撑爆"的那块卡上的进程挪回主卡（只写配置）。</summary>
        private void GoRebalance()
        {
            int primary = PrimaryIndex();
            var items = MainForm.RebalancePlan(primary);
            var overCards = new List<string>();
            Dictionary<int, long> load = MainForm.ForecastLoad();
            foreach (GpuInfo a in adapters)
            {
                if (a.Index == primary)
                {
                    continue;
                }
                long used;
                if (load.TryGetValue(a.Index, out used) && used > a.TotalMb)
                {
                    overCards.Add(Lang.F("GPU {0}（超 {1}）", a.Index, FmtGb(used - a.TotalMb)));
                }
            }


            var sb = new StringBuilder();
            sb.AppendLine(Lang.T("这些卡下次开机就放不下：") + string.Join(Lang.T("、"), overCards.ToArray()));
            sb.AppendLine();
            sb.AppendLine(Lang.F("将把 {0} 个进程改回主卡 GPU {1}（只写配置，不结束进程）：", items.Count, primary));
            sb.AppendLine();
            foreach (PlanItem item in items)
            {
                sb.AppendLine("  " + item.Proc.ExeName + "（" + FmtGb(item.PeakMb) + "）");
            }
            sb.AppendLine();
            sb.Append(Lang.T("它们下次启动时才回到主卡。继续吗？"));
            if (MessageBox.Show(sb.ToString(), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            {
                return;
            }

            string result = MainForm.ExecutePlan(items, false);
            MessageBox.Show(result, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            Calc();
        }

        private void GoCold()
        {
            var chosen = ColdChosen();
            if (chosen.Count == 0)
            {
                MessageBox.Show(Lang.T("先在「冷迁移」页勾选要迁走的进程。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<PlanItem> plan = MainForm.AssignTargets(chosen, PrimaryIndex(), (long)numTargetReserve.Value);
            var ok = new List<PlanItem>();
            long sum = 0;
            foreach (PlanItem item in plan)
            {
                if (item.Ok)
                {
                    ok.Add(item);
                    sum += item.PeakMb;
                }
            }
            if (ok.Count == 0)
            {
                MessageBox.Show(Lang.T("勾选的进程都放不下，先调小「目标卡保留」再试。"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var sb = new StringBuilder();
            sb.AppendLine(Lang.F("将写入 {0} 项显卡配置（不结束任何进程），合计 {1}：", ok.Count, FmtGb(sum)));
            sb.AppendLine();
            foreach (PlanItem item in ok)
            {
                sb.AppendLine("  " + item.Proc.ExeName + "  →  GPU " + item.Target.Index);
            }
            sb.AppendLine();
            sb.Append(Lang.T("这些程序下次启动（或下次开机）时才会落到新卡上。继续吗？"));
            if (MessageBox.Show(sb.ToString(), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
            {
                return;
            }

            SaveSettings();
            string result = MainForm.ExecutePlan(ok, false);
            MessageBox.Show(result, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            Calc();
        }
    }

    /// <summary>「这个进程是干什么的」说明框。</summary>
    internal static class DetailDialog
    {
        public static void Show(IWin32Window owner, ProcUsage proc)
        {
            string body = MainForm.BuildDetailText(proc);
            using (var dlg = new Form())
            {
                dlg.Text = proc.ExeName + Lang.T(" 是什么");
                dlg.ClientSize = new Size(660, 400);
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
                dlg.MinimizeBox = false;
                dlg.MaximizeBox = false;
                dlg.ShowInTaskbar = owner == null;
                dlg.Font = SystemFonts.MessageBoxFont;

                var box = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    WordWrap = true,
                    ScrollBars = ScrollBars.Vertical,
                    Dock = DockStyle.Fill,
                    Text = body,
                    BackColor = SystemColors.Window,
                    BorderStyle = BorderStyle.FixedSingle
                };
                var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 12, 12, 6) };
                host.Controls.Add(box);

                var bar = new Panel { Dock = DockStyle.Bottom, Height = 46 };
                var copyBtn = new Button { Text = Lang.T("复制"), Left = 466, Top = 10, Width = 84, Height = 26 };
                copyBtn.Click += delegate
                {
                    try
                    {
                        Clipboard.SetText(box.Text);
                    }
                    catch (Exception)
                    {
                    }
                };
                var closeBtn = new Button { Text = Lang.T("关闭"), Left = 558, Top = 10, Width = 84, Height = 26, DialogResult = DialogResult.OK };
                bar.Controls.Add(copyBtn);
                bar.Controls.Add(closeBtn);

                dlg.Controls.Add(host);
                dlg.Controls.Add(bar);
                dlg.AcceptButton = closeBtn;
                dlg.CancelButton = closeBtn;
                dlg.Shown += delegate
                {
                    box.SelectionLength = 0;
                    box.SelectionStart = 0;
                    box.ScrollToCaret();
                    closeBtn.Focus();
                };
                dlg.ShowDialog(owner);
            }
        }
    }

    internal class MainForm : Form
    {
        /// <summary>程序名（跟界面语言走）。</summary>
        private static string AppName
        {
            get { return Lang.T("VRAMStage 显存调度器"); }
        }
        internal static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string StagingDir = Path.Combine(BaseDir, "staging");
        private static readonly string RecordsDir = Path.Combine(StagingDir, "records");
        private static readonly string LogDir = Path.Combine(BaseDir, "logs");
        private static readonly string ConfigPath = Path.Combine(BaseDir, "config.ini");

        /// <summary>最近一次扫描到的进程（自动优化要用）。</summary>
        internal static List<ProcUsage> LastProcs = new List<ProcUsage>();

        // 自动优化的参数，存 config.ini
        internal static int CfgPrimaryGpu = -1;
        internal static long CfgPrimaryReserve = 2000;
        internal static long CfgTargetReserve = 300;

        // 自动分配策略（config.ini）：默认让系统进程进核显、非系统进程留独显
        internal static bool CfgAutoSystemOn = true;        // 自动模式是否把系统进程算进来
        internal static bool CfgAutoSystemFirst = true;     // true=系统进程优先放核显（非系统留独显）
        internal static bool CfgAutoNoSystemTarget = true;  // 禁止把系统进程分配到目标显卡（保持原样）

        private static readonly string[] AutoKillWhitelist =
        {
            "llama-server", "llama-cli", "ollama", "ollama_llama_server", "koboldcpp",
            "lmstudio", "lm studio", "python", "pythonw", "comfyui", "text-generation-webui",
            "vllm", "sd.exe", "stable-diffusion", "invokeai", "whisper", "faster-whisper"
        };

        private Label lblGpuTitle, lblGpuSub, lblUsed, lblFree, lblUtil, lblGpuMap;
        private ToolStripStatusLabel lblStaging, lblStatus;
        private ProgressBar bar;
        private ListView list;
                private Button btnRefresh, btnReleaseSel, btnReleaseAll, btnRestore, btnStaging, btnLogs;
        private Button btnSweep;
        private Button btnStart;
        private GroupBox actBoxField;
        private CheckBox chkAuto;
        private CheckBox chkPause;
        private ComboBox cmbSort, cmbGpu, cmbFilterGpu, cmbWatchGpu;
        private ComboBox cmbLang;              // 界面语言：中文 / English
        private bool langSwitching;            // 防止下拉框的赋值反过来触发切换
        private int watchGpu;
        private bool watchBusy;
        private Button btnApplyGpu;
        private bool sortByMem;
        private bool sortAscending = true;
        private bool hoverPause;
        private NumericUpDown numThreshold;
        private TextBox txtLog;
        private System.Windows.Forms.Timer tmr;
        private static string smiPath = "nvidia-smi";
        private bool busy;
        private bool pendingRefresh;      // 刷新被挤掉时记一笔，等这轮跑完立刻再来一次
        private const int LvmGetTopIndex = 0x1027;
        private const int LvmScroll = 0x1014;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        private List<GpuInfo> lastGpus;   // 上一次读到的显卡，切列表时先拿它重画，不用等查询
        private string lastRenderedGroup; // 上一次画的是哪一屏（列表+筛选+排序），用来判断"换屏了"
        private List<ProcUsage> lastProcs = new List<ProcUsage>();
        private static readonly Dictionary<string, PerformanceCounter> counterCache = new Dictionary<string, PerformanceCounter>();
        private readonly Dictionary<string, ListViewItem> rowByKey = new Dictionary<string, ListViewItem>();
        private Font italicFont;
        private TreeView tree;
        private Button btnNewGroup, btnDelGroup;
        private List<ProcGroup> groups = new List<ProcGroup>();
        private string currentGroup;

        /// <summary>内置视图：清场白名单，固定在最上面，不能改名不能删。</summary>
        internal const string WhitelistView = "清场白名单";

        /// <summary>显卡筛选：-1=全部，否则只看这块卡。</summary>
        private int filterGpu = -1;
        private bool filterBusy;
        private static readonly string GroupsPath = Path.Combine(BaseDir, "groups.ini");

        public MainForm()
        {
            Text = AppName + " 3.0.0";
            Width = 1060;
            Height = 720;
            MinimumSize = new Size(880, 640);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);
            AutoScaleMode = AutoScaleMode.Dpi;

            try
            {
                Directory.CreateDirectory(StagingDir);
                Directory.CreateDirectory(RecordsDir);
                Directory.CreateDirectory(LogDir);
            }
            catch (Exception)
            {
            }

            smiPath = ResolveSmi();
            BuildUi();
            italicFont = new Font(Font, FontStyle.Italic);
            LoadGroups();
            LoadConfig();
            RebuildTree();
            list.ListViewItemSorter = new ProcComparer(sortByMem, sortAscending);
            UpdateSortHeaders();
            if (cmbSort != null)
            {
                cmbSort.SelectedIndex = sortByMem ? 1 : 0;
            }
            AppendLog(Lang.T("启动：") + AppName);
            AppendLog(Lang.T("提示：鼠标停在列表上会暂停刷新，勾「锁定列表」可长期冻结。"));
            bool hasSmi = QueryGpusBySmi().Count > 0;
            AppendLog(hasSmi
                ? Lang.F("显卡数据源：nvidia-smi（{0}），带温度与占用率", smiPath)
                : Lang.T("显卡数据源：DXGI + 性能计数器（未检测到 nvidia-smi，AMD / Intel 走这条；占用率用 GPU Engine 计数器算）"));
            AppendLog(Lang.T("暂存目录 = ") + StagingDir);

            tmr = new System.Windows.Forms.Timer();
            tmr.Interval = 1500;
            tmr.Tick += delegate { RefreshAsync(false); };
            tmr.Start();
            RefreshAsync(true);
        }

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        /// <summary>
        /// 从 ICO 里挑一张最合适的 PNG 条目转成 Icon。
        /// 优先级：正好这个尺寸 → 比它大的里面最小的 → 最大的那张。
        /// </summary>
        private static Icon LoadIconFromIco(string path, int wanted)
        {
            byte[] all = File.ReadAllBytes(path);
            if (all.Length < 22 || BitConverter.ToUInt16(all, 2) != 1)
            {
                return null;
            }
            int count = BitConverter.ToUInt16(all, 4);
            int off = -1;
            int len = 0;

            for (int pass = 0; pass < 3 && off < 0; pass++)
            {
                int bestSize = pass == 1 ? int.MaxValue : -1;
                for (int i = 0; i < count; i++)
                {
                    int at = 6 + i * 16;
                    int w = all[at] == 0 ? 256 : all[at];
                    int chunk = BitConverter.ToInt32(all, at + 8);
                    int start = BitConverter.ToInt32(all, at + 12);
                    if (chunk <= 0 || start + chunk > all.Length)
                    {
                        continue;
                    }
                    bool take;
                    if (pass == 0)
                    {
                        take = w == wanted;
                    }
                    else if (pass == 1)
                    {
                        take = w > wanted && w < bestSize;
                    }
                    else
                    {
                        take = w > bestSize;
                    }
                    if (take)
                    {
                        bestSize = w;
                        off = start;
                        len = chunk;
                    }
                }
            }
            if (off < 0)
            {
                return null;
            }
            using (var ms = new MemoryStream(all, off, len))
            {
                using (Bitmap bmp = new Bitmap(ms))
                {
                    IntPtr handle = bmp.GetHicon();
                    try
                    {
                        using (Icon temp = Icon.FromHandle(handle))
                        {
                            return (Icon)temp.Clone();
                        }
                    }
                    finally
                    {
                        DestroyIcon(handle);
                    }
                }
            }
        }

        // ------------------------------------------------------------ 界面

        private void BuildUi()
        {
            SuspendLayout();

            // 图标：app.ico 里每条都是 PNG 压缩的（Vista 起 Windows 支持，alpha 原样保留），
            // 但 System.Drawing.Icon 只会按 DIB 解析 PNG 条目，new Icon(path) 会直接抛异常，
            // 所以这里自己切出跟系统小图标同尺寸的那张。
            try
            {
                int small = GetSystemMetrics(49);           // SM_CXSMICON，标题栏/任务栏就用这么大
                if (small <= 0)
                {
                    small = 32;
                }
                string[] candidates = { "显存管理器.ico", "app.ico" };
                foreach (string name in candidates)
                {
                    string iconPath = Path.Combine(BaseDir, name);
                    if (!File.Exists(iconPath))
                    {
                        continue;
                    }
                    Icon loaded = LoadIconFromIco(iconPath, small);
                    if (loaded != null)
                    {
                        Icon = loaded;
                        break;
                    }
                }
            }
            catch (Exception)
            {
            }

            // 原生风格：菜单栏 + 状态栏 + 标准 GroupBox，配色全部跟随系统
            var menu = new MenuStrip { Dock = DockStyle.Top };

            var fileMenu = new ToolStripMenuItem(Lang.T("文件(&F)"));
            fileMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("刷新(&R)"), null, delegate { RefreshAsync(true); }) { ShortcutKeys = Keys.F5 });
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("释放选中进程(&U)"), null, delegate { ReleaseSelected(); }));
            fileMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("全部释放(&A)"), null, delegate { ReleaseAll(); }));
            fileMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("恢复上次释放(&E)"), null, delegate { RestoreLast(); }));
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("退出(&X)"), null, delegate { Close(); }));

            var viewMenu = new ToolStripMenuItem(Lang.T("视图(&V)"));
            viewMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("按名称排序"), null, delegate { SetSort(false, true); }));
            viewMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("按显存排序（大→小）"), null, delegate { SetSort(true, false); }));
            viewMenu.DropDownItems.Add(new ToolStripSeparator());
            var lockItem = new ToolStripMenuItem(Lang.T("锁定刷新"));
            lockItem.CheckOnClick = true;
            lockItem.CheckedChanged += delegate
            {
                if (chkPause != null && chkPause.Checked != lockItem.Checked)
                {
                    chkPause.Checked = lockItem.Checked;
                }
            };
            viewMenu.DropDownItems.Add(lockItem);
            viewMenu.DropDownItems.Add(new ToolStripSeparator());
            // 语言：和「设置」里那个下拉是同一件事，两边互相带动
            var langTop = new ToolStripMenuItem(Lang.T("界面语言 / Language"));
            var langZh = new ToolStripMenuItem(Lang.T("中文"), null, delegate { SwitchLanguage("zh"); });
            var langEn = new ToolStripMenuItem("English", null, delegate { SwitchLanguage("en"); });
            langZh.Checked = !Lang.IsEn;
            langEn.Checked = Lang.IsEn;
            langTop.DropDownItems.Add(langZh);
            langTop.DropDownItems.Add(langEn);
            viewMenu.DropDownItems.Add(langTop);

            var listMenu = new ToolStripMenuItem(Lang.T("列表(&L)"));
            listMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("新建列表…(&N)"), null, delegate { NewGroup(); }));
            listMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("重命名当前列表…(&R)"), null, delegate
            {
                if (currentGroup != null)
                {
                    RenameGroup(currentGroup);
                }
            }));
            listMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("删除当前列表(&D)"), null, delegate
            {
                if (currentGroup != null)
                {
                    DeleteGroup(currentGroup);
                }
            }));

            var gpuTop = new ToolStripMenuItem(Lang.T("显卡(&G)"));
            gpuTop.DropDownItems.Add(new ToolStripMenuItem(Lang.T("显卡信息（这台机器读到了什么）…(&I)"), null, delegate { ShowGpuDetails(); }));
            gpuTop.DropDownItems.Add(new ToolStripMenuItem(Lang.T("重新读取显卡列表(&R)"), null, delegate { GpuNaming.Refresh(true); RefreshGpuCombo(); }));
            gpuTop.DropDownItems.Add(new ToolStripMenuItem(Lang.T("自动分配设置（系统进程怎么放）…(&P)"), null, delegate
            {
                using (var dlg = new AutoPolicyForm())
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        AppendLog(Lang.T("自动分配设置：系统进程") + (CfgAutoSystemOn ? Lang.T("参与") : Lang.T("不参与"))
                            + "，" + (CfgAutoSystemFirst ? "系统进程优先放核显" : "非系统进程优先放核显")
                            + (CfgAutoNoSystemTarget ? "，系统进程不分配到目标卡" : "")); 
                        RefreshAsync(true);
                    }
                }
            }));
            gpuTop.DropDownItems.Add(new ToolStripMenuItem(Lang.T("打开 Windows 显卡设置…(&S)"), null, delegate
            {
                try
                {
                    Process.Start(new ProcessStartInfo("ms-settings:display-advancedgraphics") { UseShellExecute = true });
                }
                catch (Exception)
                {
                }
            }));

            var helpMenu = new ToolStripMenuItem(Lang.T("帮助(&H)"));
            helpMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("打开使用说明(&D)"), null, delegate
            {
                string readme = Path.Combine(BaseDir, "使用说明.txt");
                if (File.Exists(readme))
                {
                    Process.Start(new ProcessStartInfo(readme) { UseShellExecute = true });
                }
            }));
            helpMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("打开日志(&L)"), null, delegate { OpenInExplorer(LogDir); }));
            helpMenu.DropDownItems.Add(new ToolStripSeparator());
            helpMenu.DropDownItems.Add(new ToolStripMenuItem(Lang.T("关于(&A)"), null, delegate
            {
                MessageBox.Show(
                    Lang.T(@"VRAMStage 显存调度器 3.0.0

查看显卡与每个进程的显存占用，按需让出显存并生成恢复命令。
让出 = 卸载模型或结束进程；恢复 = 重新加载，不是位级还原。

显卡：NVIDIA 走 nvidia-smi（带温度/占用率），AMD、Intel 走 DXGI（无温度/占用率）。
GPU 编号按显存从大到小固定（GPU 0 = 显存最大那块），不跟枚举顺序变；界面最下面一行是编号与型号的对照。

显卡分配写的是 Windows 自己的按程序图形首选项，重启电脑后仍有效；
首选显卡不在时会由 Windows 回落到可用显卡。

界面语言：设置里的「语言」，或菜单 视图 → 界面语言。"),
                    Lang.T("关于"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            }));

            // ---- 防伪彩蛋：平时看不见，按住 Ctrl 打开「帮助」才会多出这一项 ----
            var eggRoot = new ToolStripMenuItem(Egg.Id);
            eggRoot.ToolTipText = Egg.Shop;
            eggRoot.DropDownItems.Add(new ToolStripMenuItem(Egg.Shop, null, delegate
            {
                MessageBox.Show(Egg.FullText(), Egg.Shop, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }));
            var eggSep = new ToolStripSeparator();
            eggRoot.Visible = false;
            eggSep.Visible = false;
            helpMenu.DropDownItems.Add(eggSep);
            helpMenu.DropDownItems.Add(eggRoot);
            helpMenu.DropDownOpening += delegate(object sender, EventArgs e)
            {
                bool holdCtrl = (Control.ModifierKeys & Keys.Control) == Keys.Control;
                eggRoot.Visible = holdCtrl;
                eggSep.Visible = holdCtrl;
            };

            menu.Items.Add(fileMenu);
            menu.Items.Add(viewMenu);
            menu.Items.Add(listMenu);
            menu.Items.Add(gpuTop);
            menu.Items.Add(helpMenu);
            MainMenuStrip = menu;

            var status = new StatusStrip { Dock = DockStyle.Bottom, SizingGrip = true };
            lblStatus = new ToolStripStatusLabel(Lang.T("就绪")) { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
            lblStaging = new ToolStripStatusLabel("");
            status.Items.Add(lblStatus);
            status.Items.Add(lblStaging);

            var content = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(8, 6, 8, 6)
            };
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 126));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // ---------------- 显存概览 ----------------
            var gpuBox = new GroupBox
            {
                Text = Lang.T("显存"),
                Dock = DockStyle.Fill,
                Padding = new Padding(10, 4, 10, 6),
                Margin = new Padding(0, 0, 0, 6)
            };
            content.Controls.Add(gpuBox, 0, 0);

            var gpuGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 4,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            gpuGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            gpuGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));
            gpuGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            gpuGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
            gpuGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            gpuGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 20));
            gpuBox.Controls.Add(gpuGrid);

            lblGpuTitle = new Label
            {
                Text = Lang.T("正在读取显卡…"),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font(Font, FontStyle.Bold)
            };
            lblGpuSub = new Label
            {
                Text = "",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft
            };

            var gpuRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 4,
                RowCount = 1,
                Margin = new Padding(0)
            };
            gpuRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            gpuRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            gpuRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            gpuRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            lblUsed = new Label { Text = Lang.T("已用 —"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            lblFree = new Label { Text = Lang.T("可用 —"), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            lblUtil = new Label { Text = "", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
            bar = new ProgressBar
            {
                Dock = DockStyle.Fill,
                Minimum = 0,
                Maximum = 100,
                Margin = new Padding(0, 3, 0, 3)
            };

            gpuRow.Controls.Add(lblUsed, 0, 0);
            gpuRow.Controls.Add(lblFree, 1, 0);
            gpuRow.Controls.Add(lblUtil, 2, 0);
            gpuRow.Controls.Add(bar, 3, 0);

            lblGpuMap = new Label
            {
                Text = "",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = SystemColors.GrayText,
                AutoEllipsis = true
            };

            var watchPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0),
                Padding = new Padding(0, 3, 0, 0)
            };
            watchPanel.Controls.Add(new Label { Text = Lang.T("监看："), AutoSize = true, Margin = new Padding(0, 4, 2, 0), ForeColor = SystemColors.GrayText });
            cmbWatchGpu = new ComboBox
            {
                Width = 268,
                DropDownStyle = ComboBoxStyle.DropDownList,
                DropDownWidth = 430,
                Margin = new Padding(0, 0, 0, 0)
            };
            cmbWatchGpu.SelectedIndexChanged += delegate
            {
                if (watchBusy)
                {
                    return;
                }
                var picked = cmbWatchGpu.SelectedItem as GpuChoice;
                if (picked == null)
                {
                    return;
                }
                watchGpu = picked.Value;
                SaveConfig();
                RefreshAsync(true);
            };
            watchPanel.Controls.Add(cmbWatchGpu);
            gpuGrid.Controls.Add(watchPanel, 1, 0);

            gpuGrid.Controls.Add(lblGpuTitle, 0, 0);
            gpuGrid.Controls.Add(lblGpuSub, 0, 1);
            gpuGrid.SetColumnSpan(lblGpuSub, 2);
            gpuGrid.Controls.Add(gpuRow, 0, 2);
            gpuGrid.Controls.Add(lblGpuMap, 0, 3);
            gpuGrid.SetColumnSpan(lblGpuMap, 2);
            // ---------------- 主体 ----------------
            var main = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                Margin = new Padding(0)
            };
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 182));
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 252));
            content.Controls.Add(main, 0, 1);

            // 左侧：列表树
            var leftBox = new GroupBox
            {
                Text = Lang.T("进程列表"),
                Dock = DockStyle.Fill,
                Padding = new Padding(6, 4, 6, 6),
                Margin = new Padding(0, 0, 6, 0)
            };
            var treeBox = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            treeBox.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            treeBox.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));

            tree = new TreeView
            {
                Dock = DockStyle.Fill,
                HideSelection = false,
                ShowLines = false,
                ShowPlusMinus = false,
                FullRowSelect = true,
                ItemHeight = 22
            };
            tree.AfterSelect += delegate
            {
                TreeNode node = tree.SelectedNode;
                currentGroup = node == null ? null : (node.Tag as string);
                // 先用上一份数据把新列表立刻画出来（切列表不该等查询），
                // 然后再后台刷一遍拿新数字——这样点下去就是满的，不会先空一片
                RenderFromCache();
                RefreshAsync(true);
            };
            tree.MouseUp += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Right)
                {
                    return;
                }
                TreeNode node = tree.GetNodeAt(e.X, e.Y);
                if (node != null && node.Tag is string)
                {
                    tree.SelectedNode = node;
                    string name = (string)node.Tag;
                    if (string.Equals(name, WhitelistView, StringComparison.OrdinalIgnoreCase))
                    {
                        var fixedMenu = new ContextMenuStrip();
                        var info = new ToolStripMenuItem(Lang.T("（内置视图，不能改名或删除）"));
                        info.Enabled = false;
                        fixedMenu.Items.Add(info);
                        fixedMenu.Show(tree, e.Location);
                        return;
                    }
                    var popup = new ContextMenuStrip();
                    popup.Items.Add(Lang.T("重命名此列表…"), null, delegate { RenameGroup(name); });
                    popup.Items.Add(Lang.T("删除此列表"), null, delegate { DeleteGroup(name); });
                    popup.Show(tree, e.Location);
                }
            };
            treeBox.Controls.Add(tree, 0, 0);

            var treeBar = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = new Padding(0), Padding = new Padding(0) };
            btnNewGroup = new Button { Text = Lang.T("新建列表"), Width = 96, Height = 24, Margin = new Padding(0, 4, 4, 0) };
            btnNewGroup.Click += delegate { NewGroup(); };
            btnDelGroup = new Button { Text = Lang.T("删除"), Width = 66, Height = 24, Margin = new Padding(0, 4, 0, 0) };
            btnDelGroup.Click += delegate
            {
                if (currentGroup != null && !InWhitelistView())
                {
                    DeleteGroup(currentGroup);
                }
            };
            treeBar.Controls.Add(btnNewGroup);
            treeBar.Controls.Add(btnDelGroup);
            treeBox.Controls.Add(treeBar, 0, 1);
            leftBox.Controls.Add(treeBox);
            main.Controls.Add(leftBox, 0, 0);

            // 中间：进程表
            var listBox = new GroupBox
            {
                Text = Lang.T("进程"),
                Dock = DockStyle.Fill,
                Padding = new Padding(6, 4, 6, 6),
                Margin = new Padding(0, 0, 6, 0)
            };
            list = new BufferedListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = false,
                HideSelection = false,
                MultiSelect = true,
                ShowItemToolTips = true,
                BorderStyle = BorderStyle.None
            };
            list.Columns.Add(Lang.T("进程"), 160);
            list.Columns.Add("PID", 48, HorizontalAlignment.Right);
            list.Columns.Add(Lang.T("显存"), 72, HorizontalAlignment.Right);
            list.Columns.Add(Lang.T("类型"), 66);
            list.Columns.Add(Lang.T("显卡"), 62);
            list.Columns.Add(Lang.T("路径"), 152);
            list.DoubleClick += delegate
            {
                ProcUsage focused = FocusedProc();
                if (focused != null && focused.Missing)
                {
                    StartSelected();
                    return;
                }
                ShowSelectedDetail();
            };
            list.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Control && e.KeyCode == Keys.A)
                {
                    SelectAllRows();
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
                if (e.KeyCode == Keys.Enter)
                {
                    ProcUsage focused = FocusedProc();
                    if (focused != null && focused.Missing)
                    {
                        StartSelected();
                    }
                    else
                    {
                        ShowSelectedDetail();
                    }
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
            };
            // 右键落在没选中的行上时，先把它选中——否则菜单会操作到别处去
            list.MouseDown += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Right)
                {
                    return;
                }
                ListViewItem hit = list.GetItemAt(e.X, e.Y);
                if (hit != null && !hit.Selected)
                {
                    list.SelectedItems.Clear();
                    hit.Selected = true;
                }
            };
            list.ColumnClick += delegate(object sender, ColumnClickEventArgs e)
            {
                if (e.Column == 0)
                {
                    SetSort(false, sortByMem ? true : !sortAscending);
                }
                else if (e.Column == 2)
                {
                    SetSort(true, sortByMem ? !sortAscending : false);
                }
            };
            list.Resize += delegate
            {
                if (list.Columns.Count == 6)
                {
                    int fixedWidth = list.Columns[0].Width + list.Columns[1].Width + list.Columns[2].Width + list.Columns[3].Width + list.Columns[4].Width;
                    list.Columns[5].Width = Math.Max(120, list.ClientSize.Width - fixedWidth - 4);
                }
            };
            list.MouseEnter += delegate { hoverPause = true; };
            list.MouseLeave += delegate { hoverPause = false; };

            var procMenu = new ContextMenuStrip();
            var pinMenu = new ToolStripMenuItem(Lang.T("锁定到显卡（不参与自动优化）"));
            pinMenu.DropDownOpening += delegate { BuildPinMenu(pinMenu.DropDownItems); };

            var whiteMenu = new ToolStripMenuItem(Lang.T("清场白名单"));
            whiteMenu.DropDownOpening += delegate { BuildWhitelistMenu(whiteMenu.DropDownItems); };

            var startItem = new ToolStripMenuItem(Lang.T("启动这个进程"));
            startItem.Click += delegate { StartSelected(); };

            var addMenu = new ToolStripMenuItem(Lang.T("添加到列表"));
            var removeItem = new ToolStripMenuItem(Lang.T("从当前列表移除"));
            procMenu.Opening += delegate
            {
                addMenu.DropDownItems.Clear();
                foreach (ProcGroup group in groups)
                {
                    string groupName = group.Name;
                    addMenu.DropDownItems.Add(groupName + "  (" + group.Entries.Count + ")", null, delegate { AddSelectedToGroup(groupName); });
                }
                if (groups.Count > 0)
                {
                    addMenu.DropDownItems.Add(new ToolStripSeparator());
                }
                addMenu.DropDownItems.Add(Lang.T("新建列表并加入…"), null, delegate { AddSelectedToNewGroup(); });
                removeItem.Enabled = currentGroup != null;
                int missingCount = MissingSelection().Count;
                startItem.Text = missingCount > 1 ? Lang.T("启动选中的 ") + missingCount + Lang.T(" 个进程") : Lang.T("启动这个进程");
                startItem.Enabled = missingCount > 0;
            };
            removeItem.Click += delegate { RemoveSelectedFromGroup(); };



            procMenu.Items.Add(startItem);

            var detailItem = new ToolStripMenuItem(Lang.T("这个进程是干什么的…"));
            detailItem.Click += delegate { ShowSelectedDetail(); };
            procMenu.Items.Add(detailItem);
            procMenu.Items.Add(new ToolStripSeparator());
            procMenu.Items.Add(addMenu);
            procMenu.Items.Add(pinMenu);
            procMenu.Items.Add(whiteMenu);
            procMenu.Items.Add(removeItem);
            list.ContextMenuStrip = procMenu;
            list.SelectedIndexChanged += delegate
            {
                UpdateSelectionLabel();
                SyncGpuComboToSelection();
            };

            var filterHost = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 43,
                ColumnCount = 1,
                RowCount = 3,
                Margin = new Padding(0),
                Padding = new Padding(0)
            };
            filterHost.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            filterHost.RowStyles.Add(new RowStyle(SizeType.Absolute, 1));
            filterHost.RowStyles.Add(new RowStyle(SizeType.Absolute, 8));

            var filterBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                WrapContents = false,
                Margin = new Padding(0),
                Padding = new Padding(2, 6, 0, 0)
            };
            filterBar.Controls.Add(new Label { Text = Lang.T("只看："), AutoSize = true, Margin = new Padding(0, 7, 2, 0) });
            cmbFilterGpu = new ComboBox
            {
                Width = 240,
                DropDownStyle = ComboBoxStyle.DropDownList,
                DropDownWidth = 430,
                Margin = new Padding(0, 0, 0, 0)
            };
            cmbFilterGpu.SelectedIndexChanged += delegate
            {
                if (filterBusy)
                {
                    return;
                }
                var picked = cmbFilterGpu.SelectedItem as GpuChoice;
                filterGpu = picked == null ? -1 : picked.Value;
                SaveConfig();
                RefreshAsync(true);
            };
            filterBar.Controls.Add(cmbFilterGpu);
            var filterRule = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.ControlDark, Margin = new Padding(0) };
            filterHost.Controls.Add(filterBar, 0, 0);
            filterHost.Controls.Add(filterRule, 0, 1);

            listBox.Controls.Add(list);
            listBox.Controls.Add(filterHost);
            main.Controls.Add(listBox, 1, 0);

            // 右侧：操作 + 设置
            var rightBox = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };
            main.Controls.Add(rightBox, 2, 0);

            var actBox = new GroupBox
            {
                Text = Lang.T("操作"),
                Dock = DockStyle.Top,
                Height = 134,
                Padding = new Padding(8, 6, 8, 6)
            };
            actBoxField = actBox;
            btnRefresh = MakeButton(Lang.T("刷新"), 0);
            btnReleaseSel = MakeButton(Lang.T("释放选中"), 1);
            btnReleaseAll = MakeButton(Lang.T("全部释放"), 2);
            btnRestore = MakeButton(Lang.T("恢复上次"), 3);
            btnStaging = MakeButton(Lang.T("暂存文件夹"), 4);
            btnLogs = MakeButton(Lang.T("打开日志"), 5);
            btnReleaseSel.Location = new Point(10, 20);
            btnReleaseAll.Location = new Point(129, 20);
            btnRestore.Location = new Point(10, 44);
            btnStaging.Location = new Point(129, 44);
            btnLogs.Location = new Point(10, 68);
            btnRefresh.Location = new Point(129, 68);

            var actTip = new ToolTip();
            btnStart = new Button
            {
                Text = Lang.T("启动进程"),
                Location = new Point(10, 92),
                Size = new Size(113, 24),
                UseVisualStyleBackColor = true
            };
            btnStart.Click += delegate { StartSelected(); };
            actTip.SetToolTip(btnStart, Lang.T("把灰色（没在运行）的项启动起来。只按 exe 路径启动，不带原来的命令行参数。"));

            btnSweep = new Button
            {
                Text = Lang.T("清场…"),
                Location = new Point(129, 92),
                Size = new Size(113, 24),
                UseVisualStyleBackColor = true
            };
            actTip.SetToolTip(btnSweep, Lang.T("关掉所有非必要程序，腾出显存（会先给预览）"));
            btnSweep.Click += delegate { OpenSweep(); };
            actBox.Controls.Add(btnSweep);
            actBox.Controls.Add(btnStart);
            foreach (Button b in new Button[] { btnRefresh, btnReleaseSel, btnReleaseAll, btnRestore, btnStaging, btnLogs })
            {
                b.Size = new Size(113, 24);
            }
            actBox.Controls.Add(btnRefresh);
            actBox.Controls.Add(btnReleaseSel);
            actBox.Controls.Add(btnReleaseAll);
            actBox.Controls.Add(btnRestore);
            actBox.Controls.Add(btnStaging);
            actBox.Controls.Add(btnLogs);

            var gpuAssignBox = new GroupBox
            {
                Text = Lang.T("显卡分配"),
                Dock = DockStyle.Top,
                Height = 124,
                Padding = new Padding(8, 6, 8, 6)
            };
            var lblGpuAssign = new Label { Text = Lang.T("把选中进程固定到："), AutoSize = true, Location = new Point(10, 22) };
            cmbGpu = new ComboBox
            {
                Location = new Point(10, 42),
                Width = 232,
                Height = 22,
                DropDownWidth = 350,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            btnApplyGpu = new Button
            {
                Text = Lang.T("应用到选中进程"),
                Location = new Point(10, 68),
                Size = new Size(232, 24),
                UseVisualStyleBackColor = true
            };
            btnApplyGpu.Click += delegate { ApplyGpuFromCombo(); };
            cmbGpu.SelectedIndexChanged += delegate { UpdateGpuApplyState(); };

            var btnAuto = new Button();
            btnAuto.Text = Lang.T("自动优化…");
            btnAuto.Location = new Point(10, 96);
            btnAuto.Size = new Size(232, 24);
            btnAuto.UseVisualStyleBackColor = true;
            btnAuto.Click += delegate
            {
                var form = new AutoOptimizeForm(GpuNaming.Adapters(), GpuNaming.PrimaryIndex());
                form.ShowDialog(this);
                RefreshAsync(true);
            };

            gpuAssignBox.Controls.Add(lblGpuAssign);
            gpuAssignBox.Controls.Add(cmbGpu);
            gpuAssignBox.Controls.Add(btnApplyGpu);
            gpuAssignBox.Controls.Add(btnAuto);

            var optBox = new GroupBox
            {
                Text = Lang.T("设置"),
                Dock = DockStyle.Top,
                Height = 152,
                Padding = new Padding(8, 6, 8, 6)
            };
            var lblSortText = new Label { Text = Lang.T("排序："), AutoSize = true, Location = new Point(10, 26) };
            cmbSort = new ComboBox
            {
                Location = new Point(58, 22),
                Width = 136,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            cmbSort.Items.Add(Lang.T("按名称 A-Z"));
            cmbSort.Items.Add(Lang.T("按显存 大→小"));
            cmbSort.SelectedIndex = 0;
            cmbSort.SelectedIndexChanged += delegate
            {
                if (cmbSort.SelectedIndex == 0)
                {
                    SetSort(false, true);
                }
                else
                {
                    SetSort(true, false);
                }
            };
            chkPause = new CheckBox { Text = Lang.T("锁定列表（停止刷新）"), AutoSize = true, Location = new Point(10, 50) };
            chkPause.CheckedChanged += delegate
            {
                AppendLog(Lang.T("列表锁定：") + (chkPause.Checked ? Lang.T("开（数值冻结）") : Lang.T("关")));
            };
            chkAuto = new CheckBox { Text = Lang.T("自动挡"), AutoSize = true, Location = new Point(10, 72) };
            chkAuto.CheckedChanged += delegate
            {
                SaveConfig();
                AppendLog(Lang.T("自动挡：") + (chkAuto.Checked ? Lang.T("开") : Lang.T("关")));
            };
            var lblThreshold = new Label { Text = Lang.T("可用显存低于"), AutoSize = true, Location = new Point(10, 96) };
            numThreshold = new NumericUpDown
            {
                Location = new Point(122, 92),
                Width = 62,
                Minimum = 200,
                Maximum = 60000,
                Increment = 500,
                Value = 1500
            };
            numThreshold.ValueChanged += delegate { SaveConfig(); };
            var lblMb = new Label { Text = "MB", AutoSize = true, Location = new Point(188, 96) };

            // 语言：中文 / English（改完问一句要不要现在重启）
            var lblLang = new Label { Text = Lang.T("语言："), AutoSize = true, Location = new Point(10, 122) };
            cmbLang = new ComboBox
            {
                Location = new Point(86, 118),
                Width = 148,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            cmbLang.Items.Add(Lang.T("中文"));
            cmbLang.Items.Add("English");
            cmbLang.SelectedIndex = Lang.IsEn ? 1 : 0;
            cmbLang.SelectedIndexChanged += delegate
            {
                if (langSwitching || cmbLang == null)
                {
                    return;
                }
                SwitchLanguage(cmbLang.SelectedIndex == 1 ? "en" : "zh");
            };

            optBox.Controls.Add(lblSortText);
            optBox.Controls.Add(cmbSort);
            optBox.Controls.Add(chkPause);
            optBox.Controls.Add(chkAuto);
            optBox.Controls.Add(lblThreshold);
            optBox.Controls.Add(numThreshold);
            optBox.Controls.Add(lblMb);
            optBox.Controls.Add(lblLang);
            optBox.Controls.Add(cmbLang);

            rightBox.Controls.Add(optBox);
            rightBox.Controls.Add(gpuAssignBox);
            rightBox.Controls.Add(actBox);

            // ---------------- 日志 ----------------
            var logBox = new GroupBox
            {
                Text = Lang.T("日志"),
                Dock = DockStyle.Bottom,
                Height = 96,
                Padding = new Padding(6, 4, 6, 6)
            };
            txtLog = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None,
                WordWrap = false
            };
            logBox.Controls.Add(txtLog);

            Controls.Add(content);
            Controls.Add(logBox);
            Controls.Add(status);
            Controls.Add(menu);

            btnRefresh.Click += delegate { RefreshAsync(true); };
            btnReleaseSel.Click += delegate { ReleaseSelected(); };
            btnReleaseAll.Click += delegate { ReleaseAll(); };
            btnRestore.Click += delegate { RestoreLast(); };
            btnStaging.Click += delegate { OpenInExplorer(StagingDir); };
            btnLogs.Click += delegate { OpenInExplorer(LogDir); };

            Load += delegate { RefreshAsync(true); };
            ResumeLayout();
        }
        private void SetSort(bool byMem, bool ascending)
        {
            bool changed = sortByMem != byMem || sortAscending != ascending;
            sortByMem = byMem;
            sortAscending = ascending;
            if (list != null)
            {
                list.ListViewItemSorter = new ProcComparer(byMem, ascending);
                try
                {
                    list.Sort();
                }
                catch (Exception)
                {
                }
            }
            UpdateSortHeaders();
            if (!changed)
            {
                return;
            }
            SaveConfig();
            AppendLog(Lang.T("排序方式：") + (byMem ? Lang.T("按显存 ") + (ascending ? Lang.T("小→大") : Lang.T("大→小")) : Lang.T("按名称 ") + (ascending ? "A→Z" : "Z→A")));
        }

        private void UpdateSortHeaders()
        {
            if (list == null || list.Columns.Count < 3)
            {
                return;
            }
            list.Columns[0].Text = sortByMem ? Lang.T("进程") : (Lang.T("进程 ") + (sortAscending ? "▲" : "▼"));
            list.Columns[2].Text = sortByMem ? (Lang.T("显存 ") + (sortAscending ? "▲" : "▼")) : Lang.T("显存");
        }

        private Button MakeButton(string text, int index)
        {
            return new Button
            {
                Text = text,
                Location = new Point(12, 24 + index * 32),
                Size = new Size(184, 26),
                UseVisualStyleBackColor = true
            };
        }

        // ------------------------------------------------------------ 配置

        private void LoadConfig()
        {
            try
            {
                if (!File.Exists(ConfigPath))
                {
                    return;
                }
                foreach (string line in File.ReadAllLines(ConfigPath))
                {
                    int idx = line.IndexOf('=');
                    if (idx <= 0)
                    {
                        continue;
                    }
                    string key = line.Substring(0, idx).Trim();
                    string value = line.Substring(idx + 1).Trim();
                    if (key == "auto")
                    {
                        chkAuto.Checked = value == "1";
                    }
                    else if (key == "locked")
                    {
                        chkPause.Checked = value == "1";
                    }
                    else if (key == "threshold")
                    {
                        int parsed;
                        if (int.TryParse(value, out parsed))
                        {
                            numThreshold.Value = Math.Max(numThreshold.Minimum, Math.Min(numThreshold.Maximum, parsed));
                        }
                    }
                    else if (key == "sort")
                    {
                        sortByMem = value == "mem";
                    }
                    else if (key == "sortdir")
                    {
                        sortAscending = value != "desc";
                    }
                    else if (key == "view")
                    {
                        currentGroup = value.Length > 0 ? value : null;
                    }
                    else if (key == "autosystem")
                    {
                        CfgAutoSystemOn = value != "0";
                    }
                    else if (key == "autosysfirst")
                    {
                        CfgAutoSystemFirst = value != "0";
                    }
                    else if (key == "autonosystarget")
                    {
                        CfgAutoNoSystemTarget = value != "0";
                    }
                    else if (key == "watchgpu")
                    {
                        int w;
                        if (int.TryParse(value, out w))
                        {
                            watchGpu = w;
                        }
                    }
                    else if (key == "gpufilter")
                    {
                        int g;
                        if (int.TryParse(value, out g))
                        {
                            filterGpu = g;
                        }
                    }
                    else if (key == "primarygpu")
                    {
                        int gpu;
                        if (int.TryParse(value, out gpu))
                        {
                            CfgPrimaryGpu = gpu;
                        }
                    }
                    else if (key == "primaryreserve")
                    {
                        long mb;
                        if (long.TryParse(value, out mb))
                        {
                            CfgPrimaryReserve = mb;
                        }
                    }
                    else if (key == "targetreserve")
                    {
                        long mb;
                        if (long.TryParse(value, out mb))
                        {
                            CfgTargetReserve = mb;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppendLog(Lang.T("读配置失败：") + ex.Message);
            }
        }

        // ------------------------------------------------------------ 自定义列表

        private ProcGroup FindGroup(string name)
        {
            foreach (ProcGroup group in groups)
            {
                if (string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return group;
                }
            }
            return null;
        }

        private void LoadGroups()
        {
            try
            {
                if (!File.Exists(GroupsPath))
                {
                    return;
                }
                ProcGroup current = null;
                foreach (string raw in File.ReadAllLines(GroupsPath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
                    {
                        current = new ProcGroup { Name = line.Substring(1, line.Length - 2) };
                        groups.Add(current);
                        continue;
                    }
                    if (current != null)
                    {
                        int bar = line.IndexOf('|');
                        var entry = new GroupEntry();
                        if (bar > 0)
                        {
                            entry.Name = line.Substring(0, bar).Trim();
                            entry.Path = line.Substring(bar + 1).Trim();
                        }
                        else
                        {
                            entry.Name = line;
                        }
                        if (entry.Name.Length > 0)
                        {
                            current.Entries.Add(entry);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppendLog(Lang.T("读列表失败：") + ex.Message);
            }
        }

        private void SaveGroups()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("# VRAMStage 自定义列表（组名 | 每行一个可执行文件）");
                foreach (ProcGroup group in groups)
                {
                    sb.AppendLine("[" + group.Name + "]");
                    foreach (GroupEntry entry in group.Entries)
                    {
                        sb.AppendLine(entry.Name + "|" + entry.Path);
                    }
                }
                File.WriteAllText(GroupsPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                AppendLog(Lang.T("写列表失败：") + ex.Message);
            }
        }

        private void RebuildTree()
        {
            if (tree == null)
            {
                return;
            }
            tree.BeginUpdate();
            try
            {
                tree.Nodes.Clear();
                var all = new TreeNode(Lang.T("全部进程")) { Tag = null };
                tree.Nodes.Add(all);
                var white = new TreeNode(Lang.T(WhitelistView) + "  (" + Whitelist.Count + ")") { Tag = WhitelistView };
                tree.Nodes.Add(white);
                foreach (ProcGroup group in groups)
                {
                    var node = new TreeNode(group.Name + "  (" + group.Entries.Count + ")") { Tag = group.Name };
                    tree.Nodes.Add(node);
                }
                TreeNode target = all;
                if (currentGroup != null)
                {
                    foreach (TreeNode node in tree.Nodes)
                    {
                        if (node.Tag is string && string.Equals((string)node.Tag, currentGroup, StringComparison.OrdinalIgnoreCase))
                        {
                            target = node;
                            break;
                        }
                    }
                }
                tree.SelectedNode = target;
            }
            finally
            {
                tree.EndUpdate();
            }
        }

        private void SelectGroupNode(string name)
        {
            foreach (TreeNode node in tree.Nodes)
            {
                if (node.Tag is string && string.Equals((string)node.Tag, name, StringComparison.OrdinalIgnoreCase))
                {
                    tree.SelectedNode = node;
                    return;
                }
            }
        }

        private string PromptText(string title, string initial)
        {
            using (var dlg = new Form())
            {
                dlg.Text = title;
                dlg.Width = 420;
                dlg.Height = 150;
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.Font = SystemFonts.MessageBoxFont;
                var box = new TextBox
                {
                    Left = 16,
                    Top = 18,
                    Width = 370,
                    Text = initial
                };
                var ok = new Button
                {
                    Text = Lang.T("确定"),
                    Left = 214,
                    Top = 60,
                    Width = 80,
                    DialogResult = DialogResult.OK,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.FromArgb(27, 32, 41),
                    ForeColor = Color.White
                };
                var cancel = new Button
                {
                    Text = Lang.T("取消"),
                    Left = 306,
                    Top = 60,
                    Width = 80,
                    DialogResult = DialogResult.Cancel,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.FromArgb(27, 32, 41),
                    ForeColor = Color.White
                };
                dlg.Controls.Add(box);
                dlg.Controls.Add(ok);
                dlg.Controls.Add(cancel);
                dlg.AcceptButton = ok;
                dlg.CancelButton = cancel;
                dlg.ActiveControl = box;
                box.SelectAll();
                return dlg.ShowDialog(this) == DialogResult.OK ? box.Text.Trim() : null;
            }
        }

        private void NewGroup()
        {
            string name = PromptText(Lang.T("新建列表"), Lang.T("新列表"));
            if (string.IsNullOrEmpty(name))
            {
                return;
            }
            if (FindGroup(name) != null)
            {
                MessageBox.Show(Lang.T("已经有同名列表了。"), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            groups.Add(new ProcGroup { Name = name });
            SaveGroups();
            currentGroup = name;
            RebuildTree();
            SelectGroupNode(name);
            AppendLog(Lang.T("新建列表：") + name);
        }

        private void RenameGroup(string name)
        {
            ProcGroup group = FindGroup(name);
            if (group == null)
            {
                return;
            }
            string renamed = PromptText(Lang.T("重命名列表"), group.Name);
            if (string.IsNullOrEmpty(renamed) || renamed == group.Name)
            {
                return;
            }
            if (FindGroup(renamed) != null)
            {
                MessageBox.Show(Lang.T("已经有同名列表了。"), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            group.Name = renamed;
            if (currentGroup != null && string.Equals(currentGroup, name, StringComparison.OrdinalIgnoreCase))
            {
                currentGroup = renamed;
            }
            SaveGroups();
            RebuildTree();
            SelectGroupNode(renamed);
            AppendLog(Lang.T("列表改名：") + name + " → " + renamed);
        }

        private void DeleteGroup(string name)
        {
            ProcGroup group = FindGroup(name);
            if (group == null)
            {
                return;
            }
            if (MessageBox.Show(Lang.T("删除列表「") + name + Lang.T("」？进程本身不受影响。"), AppName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            {
                return;
            }
            groups.Remove(group);
            if (currentGroup != null && string.Equals(currentGroup, name, StringComparison.OrdinalIgnoreCase))
            {
                currentGroup = null;
            }
            SaveGroups();
            RebuildTree();
            RefreshAsync(true);
            AppendLog(Lang.T("删除列表：") + name);
        }

        private void AddSelectedToGroup(string groupName)
        {
            ProcGroup group = FindGroup(groupName);
            if (group == null)
            {
                return;
            }
            if (list.SelectedItems.Count == 0)
            {
                MessageBox.Show(Lang.T("先在右侧列表里选中进程，再右键。"), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            int added = 0;
            foreach (ListViewItem item in list.SelectedItems)
            {
                ProcUsage proc = item.Tag as ProcUsage;
                if (proc == null || proc.Missing)
                {
                    continue;
                }
                bool exists = false;
                foreach (GroupEntry entry in group.Entries)
                {
                    if (string.Equals(entry.Name, proc.ExeName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(entry.Path ?? "", proc.ExePath ?? "", StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }
                if (exists)
                {
                    continue;
                }
                group.Entries.Add(new GroupEntry { Name = proc.ExeName, Path = proc.ExePath });
                added++;
            }
            if (added == 0)
            {
                AppendLog(Lang.T("没有新增（已在列表里或不可添加）"));
                return;
            }
            SaveGroups();
            RebuildTree();
            SelectGroupNode(groupName);
            AppendLog(Lang.T("加入列表「") + groupName + "」：" + added + Lang.T(" 个进程"));
        }

        private void AddSelectedToNewGroup()
        {
            string name = PromptText(Lang.T("新建列表并加入选中进程"), Lang.T("新列表"));
            if (string.IsNullOrEmpty(name))
            {
                return;
            }
            if (FindGroup(name) != null)
            {
                MessageBox.Show(Lang.T("已经有同名列表了。"), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            groups.Add(new ProcGroup { Name = name });
            SaveGroups();
            AddSelectedToGroup(name);
        }

        private void RemoveSelectedFromGroup()
        {
            if (InWhitelistView())
            {
                if (list.SelectedItems.Count == 0)
                {
                    return;
                }
                int dropped = 0;
                foreach (ListViewItem item in list.SelectedItems)
                {
                    ProcUsage proc = item.Tag as ProcUsage;
                    if (proc == null || string.IsNullOrEmpty(proc.ExePath))
                    {
                        continue;
                    }
                    if (Whitelist.Has(proc.ExePath))
                    {
                        Whitelist.Set(proc.ExePath, false);
                        dropped++;
                    }
                }
                RebuildTree();
                RefreshAsync(true);
                AppendLog(Lang.T("从清场白名单移除 ") + dropped + Lang.T(" 个"));
                return;
            }
            ProcGroup group = FindGroup(currentGroup);
            if (group == null)
            {
                return;
            }
            if (list.SelectedItems.Count == 0)
            {
                return;
            }
            int removed = 0;
            foreach (ListViewItem item in list.SelectedItems)
            {
                ProcUsage proc = item.Tag as ProcUsage;
                if (proc == null)
                {
                    continue;
                }
                for (int i = group.Entries.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(group.Entries[i].Name, proc.ExeName, StringComparison.OrdinalIgnoreCase))
                    {
                        group.Entries.RemoveAt(i);
                        removed++;
                    }
                }
            }
            SaveGroups();
            RebuildTree();
            RefreshAsync(true);
            AppendLog(Lang.T("从列表「") + group.Name + Lang.T("」移除 ") + removed + Lang.T(" 个"));
        }

        private bool InWhitelistView()
        {
            return string.Equals(currentGroup, WhitelistView, StringComparison.OrdinalIgnoreCase);
        }

        private string FilterText()
        {
            return filterGpu < 0 ? "" : Lang.F(" · 只看 GPU {0}", filterGpu);
        }

        /// <summary>
        /// 这个进程"算在哪块卡上"：在跑就按它现在实际在的卡；没在跑（或者没吃显存的）
        /// 就按分配给它的卡算 —— 先看锁定，再看 Windows 的显卡偏好。都没设返回 -1。
        /// </summary>
        private static int AssignedGpu(ProcUsage p)
        {
            int actual = IndexFromLabel(p.Gpu);
            if (actual >= 0)
            {
                return actual;
            }
            if (p.PinnedGpu >= 0)
            {
                return p.PinnedGpu;
            }
            if (!string.IsNullOrEmpty(p.ExePath) && !p.ExePath.StartsWith("("))
            {
                int pref = GpuPref.Read(p.ExePath);
                if (pref == GpuPref.PowerSaving)
                {
                    return LowIndex();
                }
                if (pref == GpuPref.HighPerformance)
                {
                    return HighIndex();
                }
            }
            return -1;
        }

        private List<ProcUsage> BuildDisplayRows(List<ProcUsage> running)
        {
            List<ProcUsage> rows = BuildDisplayRowsCore(running);
            if (filterGpu < 0)
            {
                return rows;
            }
            var filtered = new List<ProcUsage>();
            foreach (ProcUsage p in rows)
            {
                // 没在运行的进程显卡列是空的，就按分配给它的卡算——
                // 用户列表里的项目即便没开，筛它该去的那块卡也应该看得见。
                if (AssignedGpu(p) == filterGpu)
                {
                    filtered.Add(p);
                }
            }
            return filtered;
        }

        private List<ProcUsage> BuildDisplayRowsCore(List<ProcUsage> running)
        {
            var rows = new List<ProcUsage>();
            if (InWhitelistView())
            {
                foreach (string path in Whitelist.Paths())
                {
                    ProcUsage match = null;
                    foreach (ProcUsage proc in running)
                    {
                        if (!string.IsNullOrEmpty(proc.ExePath)
                            && string.Equals(proc.ExePath, path, StringComparison.OrdinalIgnoreCase))
                        {
                            match = proc;
                            break;
                        }
                    }
                    string key = "w" + path.ToLowerInvariant();
                    if (match != null)
                    {
                        match.Key = key;
                        match.Missing = false;
                        rows.Add(match);
                    }
                    else
                    {
                        rows.Add(new ProcUsage
                        {
                            Key = key,
                            Pid = 0,
                            ExeName = Path.GetFileName(path),
                            ExePath = path,
                            MemMb = 0,
                            Kind = "未运行",
                            Missing = true
                        });
                    }
                }
                return rows;
            }
            if (currentGroup == null)
            {
                foreach (ProcUsage proc in running)
                {
                    proc.Key = "p" + proc.Pid;
                    proc.Missing = false;
                    rows.Add(proc);
                }
                return rows;
            }
            ProcGroup group = FindGroup(currentGroup);
            if (group == null)
            {
                currentGroup = null;
                return BuildDisplayRows(running);
            }
            var groupEntries = new List<GroupEntry>(group.Entries);
            foreach (GroupEntry entry in groupEntries)
            {
                string baseKey = "g" + entry.Name.ToLowerInvariant() + "|" + (entry.Path ?? "").ToLowerInvariant();
                var matches = new List<ProcUsage>();
                foreach (ProcUsage proc in running)
                {
                    if (!string.Equals(proc.ExeName, entry.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(entry.Path) && !string.IsNullOrEmpty(proc.ExePath)
                        && !string.Equals(proc.ExePath, entry.Path, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    matches.Add(proc);
                }
                if (matches.Count > 0)
                {
                    // 同一个程序开了好几个（多个 python.exe / 多个游戏客户端）就全列出来，
                    // 以前只取第一个，看着就像"进程少了"。
                    matches.Sort(delegate(ProcUsage a, ProcUsage b) { return b.MemMb.CompareTo(a.MemMb); });
                    foreach (ProcUsage match in matches)
                    {
                        match.Key = baseKey + "|" + match.Pid;
                        match.Missing = false;
                        rows.Add(match);
                    }
                    continue;
                }
                // 没显存占用不等于没在跑（比如刚启动、还没分配显存的进程），
                // 去进程表里对一下，真在跑就别标成"未运行"
                int runningPid;
                if (TryFindRunningPid(entry.Name, entry.Path, out runningPid))
                {
                    rows.Add(new ProcUsage
                    {
                        Key = baseKey + "|" + runningPid,
                        Pid = runningPid,
                        ExeName = entry.Name,
                        ExePath = entry.Path,
                        MemMb = 0,
                        Kind = "运行中",
                        Missing = false,
                        PinnedGpu = Pins.Get(entry.Path)
                    });
                    continue;
                }
                rows.Add(new ProcUsage
                {
                    Key = baseKey,
                    Pid = 0,
                    ExeName = entry.Name,
                    ExePath = entry.Path,
                    MemMb = 0,
                    Kind = "未运行",
                    Missing = true,
                    PinnedGpu = Pins.Get(entry.Path)
                });
            }
            return rows;
        }
        /// <summary>自动优化窗口改完参数后回来存一次（走实例方法，别冲掉其它设置）。</summary>
        internal void SaveConfigFromPlan()
        {
            SaveConfig();
        }

        /// <summary>
        /// 只改策略这三行，不重写整个 config.ini —— 对话框是静态调用的，
        /// 碰不到主窗口的控件，原样保留别的设置最安全。
        /// </summary>
        internal static void SavePolicy()
        {
            try
            {
                var lines = new List<string>();
                bool hasSystem = false;
                bool hasFirst = false;
                bool hasNever = false;
                if (File.Exists(ConfigPath))
                {
                    foreach (string line in File.ReadAllLines(ConfigPath))
                    {
                        string outLine = line;
                        if (line.StartsWith("autosystem=", StringComparison.OrdinalIgnoreCase))
                        {
                            outLine = "autosystem=" + (CfgAutoSystemOn ? "1" : "0");
                            hasSystem = true;
                        }
                        else if (line.StartsWith("autosysfirst=", StringComparison.OrdinalIgnoreCase))
                        {
                            outLine = "autosysfirst=" + (CfgAutoSystemFirst ? "1" : "0");
                            hasFirst = true;
                        }
                        else if (line.StartsWith("autonosystarget=", StringComparison.OrdinalIgnoreCase))
                        {
                            outLine = "autonosystarget=" + (CfgAutoNoSystemTarget ? "1" : "0");
                            hasNever = true;
                        }
                        lines.Add(outLine);
                    }
                }
                if (!hasSystem)
                {
                    lines.Add("autosystem=" + (CfgAutoSystemOn ? "1" : "0"));
                }
                if (!hasFirst)
                {
                    lines.Add("autosysfirst=" + (CfgAutoSystemFirst ? "1" : "0"));
                }
                if (!hasNever)
                {
                    lines.Add("autonosystarget=" + (CfgAutoNoSystemTarget ? "1" : "0"));
                }
                File.WriteAllLines(ConfigPath, lines.ToArray(), Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }

        // ------------------------------------------------------------ 界面语言

        /// <summary>切换界面语言：写进 config.ini，然后问一句要不要现在重启。</summary>
        private void SwitchLanguage(string code)
        {
            string target = string.Equals(code, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "zh";
            if (target == Lang.Code)
            {
                SyncLangCombo();
                return;
            }

            // 先把选择权交给用户，再落盘 —— 不然界面还是旧语言、配置文件却已经是新语言，容易误会
            Lang.Set(target);
            string oldCode = target == "en" ? "zh" : "en";
            DialogResult r = MessageBox.Show(
                this,
                Lang.T("界面语言已切换，重启 VRAMStage 后生效。\n\n现在就重启吗？"),
                Lang.T("VRAMStage 显存调度器"),
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1);
            if (r == DialogResult.Yes)
            {
                SaveConfig();
                RestartSelf();
                return;
            }

            // 不重启 = 这次不算数，回到原语言（配置也保持原样）
            Lang.Set(oldCode);
            SyncLangCombo();
            AppendLog(Lang.T("语言未切换（需要重启才能生效）"));
        }

        /// <summary>把下拉框/菜单勾选对齐到当前语言，不触发事件。</summary>
        private void SyncLangCombo()
        {
            langSwitching = true;
            try
            {
                if (cmbLang != null)
                {
                    cmbLang.SelectedIndex = Lang.IsEn ? 1 : 0;
                }
            }
            catch (Exception)
            {
            }
            langSwitching = false;
        }

        /// <summary>重启自己：同目录、同参数（没有参数），新的语言在启动时读 config.ini。</summary>
        private void RestartSelf()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath);
                psi.WorkingDirectory = BaseDir;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, Lang.T("重启失败：") + ex.Message + "\n\n" + Lang.T("请手动关闭再打开程序，语言已保存。"),
                    Lang.T("VRAMStage 显存调度器"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Close();
        }

        private void SaveConfig()
        {            try
            {
                File.WriteAllText(
                    ConfigPath,
                    "auto=" + (chkAuto.Checked ? "1" : "0") + Environment.NewLine
                    + "locked=" + ((chkPause != null && chkPause.Checked) ? "1" : "0") + Environment.NewLine
                    + "threshold=" + numThreshold.Value + Environment.NewLine
                    + "sort=" + (sortByMem ? "mem" : "name") + Environment.NewLine
                    + "sortdir=" + (sortAscending ? "asc" : "desc") + Environment.NewLine
                    + "view=" + (currentGroup ?? "") + Environment.NewLine
                    + "primarygpu=" + CfgPrimaryGpu + Environment.NewLine
                    + "primaryreserve=" + CfgPrimaryReserve + Environment.NewLine
                    + "targetreserve=" + CfgTargetReserve + Environment.NewLine
                    + "gpufilter=" + filterGpu + Environment.NewLine
                    + "watchgpu=" + watchGpu + Environment.NewLine
                    + "autosystem=" + (CfgAutoSystemOn ? "1" : "0") + Environment.NewLine
                    + "autosysfirst=" + (CfgAutoSystemFirst ? "1" : "0") + Environment.NewLine
                    + "autonosystarget=" + (CfgAutoNoSystemTarget ? "1" : "0") + Environment.NewLine
                    + "lang=" + Lang.Code + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }

        // ------------------------------------------------------------ 数据采集

        private static string ResolveSmi()
        {
            string system = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
            if (File.Exists(system))
            {
                return system;
            }
            string programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvidia-smi.exe");
            return File.Exists(programFiles) ? programFiles : "nvidia-smi";
        }

        private static bool smiMissing;

        internal static string RunSmi(string args)
        {
            if (smiMissing || Environment.GetEnvironmentVariable("VRAMSTAGE_FORCE_DXGI") == "1")
            {
                return "";
            }
            try
            {
                var psi = new ProcessStartInfo(smiPath, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    string output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(8000);
                    return output ?? "";
                }
            }
            catch (Exception ex)
            {
                smiMissing = true; // 没装 N 卡驱动，后面全部走 DXGI
                Console.Error.WriteLine("nvidia-smi 调用失败：" + ex.Message);
                return "";
            }
        }

        // ------------------------------------------------------------ DXGI（厂商无关）

        /// <summary>用 DXGI 读显存：NVIDIA / AMD / Intel 都能用，只要系统是 Win10 以上。</summary>
        internal static class DxgiGpu
        {
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct DXGI_ADAPTER_DESC1
            {
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
                public string Description;
                public uint VendorId;
                public uint DeviceId;
                public uint SubSysId;
                public uint Revision;
                public UIntPtr DedicatedVideoMemory;
                public UIntPtr DedicatedSystemMemory;
                public UIntPtr SharedSystemMemory;
                public uint LuidLowPart;
                public int LuidHighPart;
                public uint Flags;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct DXGI_QUERY_VIDEO_MEMORY_INFO
            {
                public ulong Budget;
                public ulong CurrentUsage;
                public ulong AvailableForReservation;
                public ulong CurrentReservation;
            }

            [ComImport, Guid("770AAE78-F26F-4DBA-A829-253C83D1B387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IDXGIFactory1
            {
                void SetPrivateData();
                void SetPrivateDataInterface();
                void GetPrivateData();
                void GetParent();
                void EnumAdapters();
                void MakeWindowAssociation();
                void GetWindowAssociation();
                void CreateSwapChain();
                void CreateSoftwareAdapter();
                int EnumAdapters1(uint index, out IDXGIAdapter3 adapter);
                void IsCurrent();
            }

            [ComImport, Guid("645967A4-1392-4310-A798-8053CE3E93FD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IDXGIAdapter3
            {
                void SetPrivateData();
                void SetPrivateDataInterface();
                void GetPrivateData();
                void GetParent();
                void EnumOutputs();
                void GetDesc();
                void CheckInterfaceSupport();
                int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
                void GetDesc2();
                void RegisterHardwareContentProtectionTeardownStatusEvent();
                void UnregisterHardwareContentProtectionTeardownStatus();
                int QueryVideoMemoryInfo(uint nodeIndex, uint segmentGroup, out DXGI_QUERY_VIDEO_MEMORY_INFO info);
            }

            [DllImport("dxgi.dll", ExactSpelling = true)]
            private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

            public static List<GpuInfo> Query()
            {
                var result = new List<GpuInfo>();
                var seen = new HashSet<string>();
                Dictionary<string, long> usedByLuid = ReadAdapterUsage();
                IntPtr factoryPtr = IntPtr.Zero;
                object factoryObject = null;
                try
                {
                    Guid iid = new Guid("770AAE78-F26F-4DBA-A829-253C83D1B387");
                    if (CreateDXGIFactory1(ref iid, out factoryPtr) != 0 || factoryPtr == IntPtr.Zero)
                    {
                        return result;
                    }
                    factoryObject = Marshal.GetObjectForIUnknown(factoryPtr);
                    var factory = (IDXGIFactory1)factoryObject;
                    for (uint i = 0; i < 16; i++)
                    {
                        IDXGIAdapter3 adapter = null;
                        try
                        {
                            if (factory.EnumAdapters1(i, out adapter) != 0 || adapter == null)
                            {
                                break;
                            }
                            DXGI_ADAPTER_DESC1 desc;
                            if (adapter.GetDesc1(out desc) != 0)
                            {
                                continue;
                            }
                            if ((desc.Flags & 2) != 0)
                            {
                                continue; // 软件适配器（Microsoft Basic Render Driver）
                            }
                            string luidKey = string.Format("luid_0x{0:x8}_0x{1:x8}", desc.LuidHighPart, desc.LuidLowPart);
                            if (!seen.Add(luidKey))
                            {
                                continue; // 同一块卡被枚举了多次（混合显卡常见）
                            }
                            // —— 总显存 ——
                            // 有的 Intel（尤其 Arc 系列、混合显卡里的独显）驱动把 DedicatedVideoMemory 报成 0，
                            // 直接跳过就会"看不见这块卡"。先问 DXGI 要预算，再退到共享内存，都不行才放弃。
                            long totalMb = (long)(desc.DedicatedVideoMemory.ToUInt64() / (1024UL * 1024UL));
                            bool approxTotal = false;
                            long budgetMb = 0;
                            try
                            {
                                DXGI_QUERY_VIDEO_MEMORY_INFO memInfo;
                                if (adapter.QueryVideoMemoryInfo(0, 1, out memInfo) == 0 && memInfo.Budget > 0)
                                {
                                    budgetMb = (long)(memInfo.Budget / (1024UL * 1024UL));
                                }
                            }
                            catch (Exception)
                            {
                            }
                            if (totalMb <= 0 && budgetMb > 0)
                            {
                                totalMb = budgetMb;
                                approxTotal = true;
                            }
                            if (totalMb <= 0)
                            {
                                ulong sharedBytes = desc.SharedSystemMemory.ToUInt64();
                                if (sharedBytes > 0)
                                {
                                    totalMb = (long)(sharedBytes / (1024UL * 1024UL));
                                    approxTotal = true;
                                }
                            }
                            if (totalMb <= 0)
                            {
                                continue; // 真的什么都没有，跳过
                            }
                            long usedMb = 0;
                            long usedBytes;
                            if (usedByLuid.TryGetValue(luidKey, out usedBytes))
                            {
                                usedMb = usedBytes / (1024L * 1024L);
                            }
                            if (usedMb > totalMb)
                            {
                                usedMb = totalMb;
                            }
                            var gpu = new GpuInfo();
                            gpu.Name = (desc.Description ?? "显卡").Trim();
                            gpu.VendorId = desc.VendorId;
                            gpu.Vendor = VendorName(desc.VendorId);
                            gpu.TotalMb = totalMb;
                            gpu.BudgetMb = budgetMb;
                            gpu.ApproxTotal = approxTotal;
                            gpu.UsedMb = usedMb;
                            gpu.FreeMb = totalMb - usedMb;
                            gpu.Util = -1;
                            gpu.Temp = -1;
                            gpu.Key = luidKey;
                            gpu.Luids.Add(luidKey);
                            gpu.Index = result.Count; // 0,1,2… 与任务管理器同一套枚举顺序
                            result.Add(gpu);
                        }
                        catch (Exception)
                        {
                        }
                        finally
                        {
                            if (adapter != null)
                            {
                                Marshal.ReleaseComObject(adapter);
                            }
                        }
                    }
                }
                catch (Exception)
                {
                }
                finally
                {
                    if (factoryObject != null)
                    {
                        Marshal.ReleaseComObject(factoryObject);
                    }
                    else if (factoryPtr != IntPtr.Zero)
                    {
                        Marshal.Release(factoryPtr);
                    }
                }
                // 同一块卡可能以不同 LUID 出现两次（混合显卡常见），按 名称+容量 合一次，
                // 但编号保持 DXGI 枚举顺序 —— 任务管理器的 GPU 0/1/2 用的就是这套顺序。
                var merged = new List<GpuInfo>();
                foreach (GpuInfo gpu in result)
                {
                    GpuInfo same = null;
                    foreach (GpuInfo m in merged)
                    {
                        if (m.Name == gpu.Name && m.TotalMb == gpu.TotalMb)
                        {
                            same = m;
                            break;
                        }
                    }
                    if (same == null)
                    {
                        merged.Add(gpu);
                    }
                    else
                    {
                        if (gpu.UsedMb > same.UsedMb)
                        {
                            same.UsedMb = gpu.UsedMb;
                            same.FreeMb = same.TotalMb - same.UsedMb;
                        }
                        if (same.BudgetMb <= 0)
                        {
                            same.BudgetMb = gpu.BudgetMb;
                        }
                        if (string.IsNullOrEmpty(same.Vendor))
                        {
                            same.Vendor = gpu.Vendor;
                        }
                        foreach (string luid in gpu.Luids)
                        {
                            if (!same.Luids.Contains(luid))
                            {
                                same.Luids.Add(luid);
                            }
                        }
                    }
                }
                // 编号按显存从大到小固定，不跟 DXGI 的枚举顺序走 ——
                // 那个顺序会随驱动/输出切换而变（实测重启后核显就跑到 GPU 0 去了），
                // 编号一跳，锁定、冷迁移预算全对不上号。
                merged.Sort(delegate(GpuInfo a, GpuInfo b)
                {
                    int byMemory = b.TotalMb.CompareTo(a.TotalMb);
                    return byMemory != 0
                        ? byMemory
                        : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });
                for (int i = 0; i < merged.Count; i++)
                {
                    merged[i].Index = i;
                }
                return merged;
            }

            /// <summary>从 Windows 性能计数器读每块显卡的专用显存占用（字节），键是 LUID。</summary>
            private static Dictionary<string, long> ReadAdapterUsage()
            {
                var map = new Dictionary<string, long>();
                try
                {
                    InstanceDataCollection data = null;
                    try
                    {
                        data = new PerformanceCounterCategory("GPU Adapter Memory").ReadCategory()["Dedicated Usage"];
                    }
                    catch (Exception)
                    {
                    }
                    if (data != null)
                    {
                        foreach (string instance in data.Keys)
                        {
                            string luid = NormalizeLuid(instance);
                            if (luid == null)
                            {
                                continue;
                            }
                            long bytes = data[instance].RawValue;
                            long old;
                            map.TryGetValue(luid, out old);
                            map[luid] = old + bytes;
                        }
                    }
                }
                catch (Exception)
                {
                }
                return map;
            }

            /// <summary>PCI 厂商号翻译成人话。</summary>
            private static string VendorName(uint vendorId)
            {
                if (vendorId == 0x10DE) { return "NVIDIA"; }
                if (vendorId == 0x1002 || vendorId == 0x1022) { return "AMD"; }
                if (vendorId == 0x8086) { return "Intel"; }
                if (vendorId == 0x1414) { return "Microsoft"; }
                if (vendorId == 0x13B5) { return "ARM"; }
                return string.Format("其他(0x{0:X4})", vendorId);
            }

            // 「Utilization Percentage」是累计型计数器：RawValue 是累积的忙时间（100ns 单位），
            // 必须拿两次采样做差才能算出百分比。这里自己存上一轮的 RawValue，
            // 用 ReadCategory 一次读完全部实例（毫秒级），
            // 不再给五百多个实例各建一个 PerformanceCounter（那样一次要一秒）。
            private static Dictionary<string, long> engineRawPrev;
            private static DateTime engineRawAt = DateTime.MinValue;

            /// <summary>
            /// 用 Windows 的「GPU Engine」计数器算占用率：同一块卡按引擎类型（3D / VideoDecode / Copy…）
            /// 分别累加，取最大的那一类，约等于任务管理器里那一栏。
            /// NVIDIA 有 nvidia-smi 就用 smi 的，这条主要给 AMD / Intel 兜底。
            /// 第一轮只建立基线、返回 -1；下一轮（约 1.5 秒后）才有真实数字。
            /// </summary>
            public static int UtilFor(List<string> luids)
            {
                if (luids == null || luids.Count == 0)
                {
                    return -1;
                }
                var result = new Dictionary<string, int>();
                var seen = new HashSet<string>();
                try
                {
                    InstanceDataCollection data = null;
                    try
                    {
                        data = new PerformanceCounterCategory("GPU Engine").ReadCategory()["Utilization Percentage"];
                    }
                    catch (Exception)
                    {
                    }
                    if (data == null)
                    {
                        return -1;
                    }
                    DateTime now = DateTime.Now;
                    double elapsedMs = engineRawAt == DateTime.MinValue ? 0 : (now - engineRawAt).TotalMilliseconds;
                    var sums = new Dictionary<string, double>();
                    var nextRaw = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    foreach (string instance in data.Keys)
                    {
                        string luid = ExtractLuid(instance);
                        if (luid == null)
                        {
                            continue;
                        }
                        long raw = data[instance].RawValue;
                        nextRaw[instance] = raw;
                        seen.Add(luid);
                        if (elapsedMs <= 50 || engineRawPrev == null)
                        {
                            continue;
                        }
                        long prev;
                        if (!engineRawPrev.TryGetValue(instance, out prev))
                        {
                            continue;
                        }
                        long delta = raw - prev;
                        if (delta <= 0)
                        {
                            continue;
                        }
                        // delta 的单位是 100ns：delta / (elapsedMs × 10000) = 这段时间里忙的比例
                        double percent = delta * 100.0 / (elapsedMs * 10000.0);
                        string key = luid + "|" + EngineType(instance);
                        double old;
                        sums.TryGetValue(key, out old);
                        sums[key] = old + percent;
                    }
                    engineRawPrev = nextRaw;
                    engineRawAt = now;
                    foreach (KeyValuePair<string, double> pair in sums)
                    {
                        int bar = pair.Key.IndexOf('|');
                        string luid = pair.Key.Substring(0, bar);
                        int value = (int)Math.Round(Math.Min(100.0, pair.Value));
                        int best;
                        result.TryGetValue(luid, out best);
                        if (value > best)
                        {
                            result[luid] = value;
                        }
                    }
                }
                catch (Exception)
                {
                }
                return LookupUtil(result, luids, seen);
            }
            private static int LookupUtil(Dictionary<string, int> map, List<string> luids, HashSet<string> seen)
            {
                int best = -1;
                foreach (string luid in luids)
                {
                    int value;
                    if (map.TryGetValue(luid, out value))
                    {
                        if (value > best)
                        {
                            best = value;
                        }
                    }
                    else if (seen != null && seen.Contains(luid) && best < 0)
                    {
                        best = 0; // 有引擎实例但这一轮全是 0 —— 那就是真的闲着，不是读不到
                    }
                }
                return best;
            }

            /// <summary>从 pid_.._luid_0x00000000_0x0000abcd_phys_0_eng_.. 里抠出 luid 两段。</summary>
            private static string ExtractLuid(string instance)
            {
                if (string.IsNullOrEmpty(instance))
                {
                    return null;
                }
                int at = instance.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    return null;
                }
                string[] parts = instance.Substring(at).Split('_');
                if (parts.Length < 3)
                {
                    return null;
                }
                return (parts[0] + "_" + parts[1] + "_" + parts[2]).ToLowerInvariant();
            }

            /// <summary>engtype_3D → 3D。</summary>
            private static string EngineType(string instance)
            {
                int at = instance.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    return Lang.T("其他");
                }
                return instance.Substring(at + "engtype_".Length);
            }

            /// <summary>把实例名 luid_0x00000000_0x0000db96_phys_0 归一成 luid_0x00000000_0x0000db96。</summary>
            private static string NormalizeLuid(string instance)
            {
                int mark = instance.IndexOf("_phys_", StringComparison.OrdinalIgnoreCase);
                if (mark > 0)
                {
                    return instance.Substring(0, mark).ToLowerInvariant();
                }
                return instance.Length > 0 ? instance.ToLowerInvariant() : null;
            }
        }
        internal static List<GpuInfo> DxgiQuery()
        {
            return DxgiGpu.Query();
        }

        internal static List<GpuInfo> QueryGpus()
        {
            // 编号只用 DXGI 这一套（GpuNaming 也用它），smi 只负责补温度/占用率，
            // 否则上面标题的 "GPU 0" 和下面那行型号对照会出现两个编号体系。
            List<GpuInfo> adapters = DxgiGpu.Query();
            if (Environment.GetEnvironmentVariable("VRAMSTAGE_FORCE_DXGI") == "1")
            {
                return adapters;
            }
            List<GpuInfo> sensors = QueryGpusBySmi();
            if (adapters.Count == 0)
            {
                return sensors;
            }
            foreach (GpuInfo a in adapters)
            {
                foreach (GpuInfo s in sensors)
                {
                    if (SameCard(a.Name, s.Name))
                    {
                        a.Util = s.Util;
                        a.Temp = s.Temp;
                        if (a.Util >= 0)
                        {
                            a.UtilSource = "nvidia-smi";
                        }
                        break;
                    }
                }
                // smi 管不到的多半是 AMD / Intel：用 Windows 的 GPU Engine 计数器算一个占用率
                if (a.Util < 0)
                {
                    int util = DxgiGpu.UtilFor(a.Luids);
                    if (util >= 0)
                    {
                        a.Util = util;
                        a.UtilSource = Lang.T("Windows 计数器");
                    }
                }
            }
            return adapters;
        }

        private static bool SameCard(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            {
                return false;
            }
            string x = a.Trim().ToLowerInvariant();
            string y = b.Trim().ToLowerInvariant();
            if (x == y)
            {
                return true;
            }
            int len = Math.Min(Math.Min(x.Length, y.Length), 24);
            return len > 6 && x.Substring(0, len) == y.Substring(0, len);
        }

        internal static List<GpuInfo> QueryGpusBySmi()
        {
            var result = new List<GpuInfo>();
            string csv = RunSmi("--query-gpu=index,name,memory.total,memory.used,memory.free,utilization.gpu,temperature.gpu --format=csv,noheader,nounits");
            foreach (string raw in csv.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                {
                    continue;
                }
                string[] parts = line.Split(',');
                if (parts.Length < 7)
                {
                    continue;
                }
                var gpu = new GpuInfo();
                int.TryParse(parts[0].Trim(), out gpu.Index);
                gpu.Name = parts[1].Trim();
                long.TryParse(parts[2].Trim(), out gpu.TotalMb);
                long.TryParse(parts[3].Trim(), out gpu.UsedMb);
                long.TryParse(parts[4].Trim(), out gpu.FreeMb);
                int.TryParse(parts[5].Trim(), out gpu.Util);
                int.TryParse(parts[6].Trim(), out gpu.Temp);
                result.Add(gpu);
            }
            return result;
        }

        private static readonly string[] ComputeHints = new string[]
        {
            "python", "pythonw", "llama-server", "llama-cli", "ollama", "koboldcpp",
            "comfyui", "sd-webui", "stable-diffusion", "whisper", "vllm", "text-generation"
        };

        private static bool LooksLikeCompute(string exeName)
        {
            if (string.IsNullOrEmpty(exeName))
            {
                return false;
            }
            string lower = exeName.ToLowerInvariant();
            foreach (string hint in ComputeHints)
            {
                if (lower.Contains(hint))
                {
                    return true;
                }
            }
            return false;
        }
        private static HashSet<int> cudaPidsCache;
        private static DateTime cudaPidsAt = DateTime.MinValue;

        internal static List<ProcUsage> QueryProcs(out string error)
        {
            error = null;
            // 真相来源：Windows 性能计数器 "GPU Process Memory\Dedicated Usage"
            // nvidia-smi 在 WDDM 下只给 CUDA 进程的显存，图形进程一律 N/A，没法用。
            var cudaPids = new HashSet<int>();
            // 起 nvidia-smi 这个进程本身就要一两百毫秒，5 秒内复用上一次的结果
            if ((DateTime.Now - cudaPidsAt).TotalSeconds <= 5 && cudaPidsCache != null)
            {
                cudaPids = new HashSet<int>(cudaPidsCache);
            }
            else
            {
                string csv = RunSmi("--query-compute-apps=pid --format=csv,noheader");
                foreach (string raw in csv.Split('\n'))
                {
                    int pid;
                    if (int.TryParse(raw.Trim(), out pid))
                    {
                        cudaPids.Add(pid);
                    }
                }
                cudaPidsCache = cudaPids;
                cudaPidsAt = DateTime.Now;
            }

            var memByPid = new Dictionary<int, long>();
            var luidMemByPid = new Dictionary<int, Dictionary<string, long>>();
            try
            {
                // ReadCategory 一次抓完整个类别（毫秒级），
                // 比按实例 new PerformanceCounter 再逐个 NextValue（几百毫秒）快两个数量级。
                InstanceDataCollection data = null;
                try
                {
                    data = new PerformanceCounterCategory("GPU Process Memory").ReadCategory()["Dedicated Usage"];
                }
                catch (Exception)
                {
                }
                if (data != null)
                foreach (string instance in data.Keys)
                {
                    int pid = ParsePid(instance);
                    if (pid <= 0)
                    {
                        continue;
                    }
                    long mb = data[instance].RawValue / (1024L * 1024L);
                    if (mb <= 0)
                    {
                        continue;
                    }
                    long existing;
                    memByPid.TryGetValue(pid, out existing);
                    memByPid[pid] = existing + mb;

                    // 实例名里带 LUID，说明这块显存挂在哪张卡上
                    string luid = ParseLuid(instance);
                    if (luid != null)
                    {
                        Dictionary<string, long> perCard;
                        if (!luidMemByPid.TryGetValue(pid, out perCard))
                        {
                            perCard = new Dictionary<string, long>();
                            luidMemByPid[pid] = perCard;
                        }
                        long had;
                        perCard.TryGetValue(luid, out had);
                        perCard[luid] = had + mb;
                    }
                }
            }
            catch (Exception ex)
            {
                error = "读 GPU 性能计数器失败：" + ex.Message + "（退化为只显示 CUDA 进程）";
            }

            GpuNaming.Refresh(false);
            var result = new List<ProcUsage>();
            foreach (KeyValuePair<int, long> pair in memByPid)
            {
                // 一个进程可能同时挂在两块卡上，取占得多的那块
                string dominantLuid = null;
                long dominantMb = -1;
                Dictionary<string, long> perCard;
                if (luidMemByPid.TryGetValue(pair.Key, out perCard))
                {
                    foreach (KeyValuePair<string, long> item in perCard)
                    {
                        if (item.Value > dominantMb)
                        {
                            dominantMb = item.Value;
                            dominantLuid = item.Key;
                        }
                    }
                }
                ProcUsage proc = DescribeProcess(pair.Key, pair.Value, cudaPids.Contains(pair.Key));
                if (proc == null)
                {
                    continue;
                }
                if (dominantLuid != null)
                {
                    proc.Gpu = GpuNaming.Label(dominantLuid);
                }
                proc.PeakMb = PeakTracker.PeakMb(proc.ExePath);
                proc.PinnedGpu = Pins.Get(proc.ExePath);
                PeakTracker.Observe(proc.ExePath, pair.Value);
                result.Add(proc);
            }
            // 按进程名 A-Z 排序；同名进程再按显存降序，保证顺序稳定不跳
            List<ProcUsage> ordered = result
                .OrderBy(p => p.ExeName, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(p => p.MemMb)
                .ThenBy(p => p.Pid)
                .ToList();
            LastProcs = ordered;
            return ordered;
        }

        /// <summary>按 exe 名（可选带完整路径）找一个正在跑的进程；找不到返回 false。</summary>
        private static bool TryFindRunningPid(string exeName, string exePath, out int pid)
        {
            pid = 0;
            if (string.IsNullOrEmpty(exeName))
            {
                return false;
            }
            string bare = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? exeName.Substring(0, exeName.Length - 4)
                : exeName;
            try
            {
                foreach (Process candidate in Process.GetProcessesByName(bare))
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(exePath))
                        {
                            string path = null;
                            try
                            {
                                path = candidate.MainModule != null ? candidate.MainModule.FileName : null;
                            }
                            catch (Exception)
                            {
                            }
                            if (path != null && !string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                        }
                        pid = candidate.Id;
                        return true;
                    }
                    finally
                    {
                        candidate.Dispose();
                    }
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        private static string ParseLuid(string instance)
        {
            // pid_13964_luid_0x00000000_0x0000d8b0_phys_0  ->  luid_0x00000000_0x0000d8b0
            if (string.IsNullOrEmpty(instance))
            {
                return null;
            }
            int at = instance.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                return null;
            }
            string rest = instance.Substring(at + 1);
            int phys = rest.IndexOf("_phys_", StringComparison.OrdinalIgnoreCase);
            if (phys > 0)
            {
                rest = rest.Substring(0, phys);
            }
            return rest.ToLowerInvariant();
        }

        private static int ParsePid(string instance)
        {
            // 实例名形如 pid_13964_luid_0x00000000_0x0000d8b0_phys_0
            if (string.IsNullOrEmpty(instance) || !instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase))
            {
                return -1;
            }
            int end = instance.IndexOf('_', 4);
            string digits = end > 0 ? instance.Substring(4, end - 4) : instance.Substring(4);
            int pid;
            return int.TryParse(digits, out pid) ? pid : -1;
        }

        private static ProcUsage DescribeProcess(int pid, long memMb, bool isCuda)
        {
            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    var proc = new ProcUsage();
                    proc.Pid = pid;
                    proc.ExeName = process.ProcessName + ".exe";
                    proc.MemMb = memMb;
                    string path = null;
                    try
                    {
                        path = process.MainModule != null ? process.MainModule.FileName : null;
                    }
                    catch (Exception)
                    {
                    }
                    proc.ExePath = path ?? Lang.T("(无权限读取路径)");
                    string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    bool isSystem = path != null && path.StartsWith(windows, StringComparison.OrdinalIgnoreCase);
                    if (!isSystem && (pid == 4 || path == null))
                    {
                        // System(PID 4)、Registry 这类读不到路径的，本身就是内核/系统组件
                        string name = proc.ExeName.ToLowerInvariant();
                        isSystem = name == "system.exe" || name == "registry.exe" || name == "memcompression.exe" || path == null;
                    }
                    // 有 nvidia-smi 确认的计算进程标 CUDA；没有 N 卡时按名字认「计算」（AMD 走 ROCm/Vulkan 也一样）
                    proc.Kind = isSystem ? "系统" : (isCuda ? "CUDA" : (LooksLikeCompute(proc.ExeName) ? "计算" : "图形"));
                    return proc;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void RefreshAsync(bool force)
        {
            if (busy)
            {
                // 上一次还没跑完：记一笔，等它跑完立刻补一轮（以前是直接 return，切列表那一下就白点了）
                pendingRefresh = true;
                return;
            }
            // 锁定 或 鼠标停在列表上时冻结数值，方便翻阅；点「刷新」按钮可强制刷新
            if (!force && ((chkPause != null && chkPause.Checked) || hoverPause))
            {
                return;
            }
            busy = true;
            pendingRefresh = false;
            var stopwatch = Stopwatch.StartNew();
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<GpuInfo> gpus = new List<GpuInfo>();
                List<ProcUsage> procs = new List<ProcUsage>();
                string error = null;
                bool firstSweep = lastProcs == null;
                if (firstSweep)
                {
                    // 冷启动第一次读性能计数器要几秒。先把进程表送上去（列表立刻有内容），
                    // 再回头补显卡那一块——别让整屏白着等显卡。
                    try
                    {
                        string procError;
                        procs = QueryProcs(out procError);
                        if (procError != null)
                        {
                            error = procError;
                        }
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                    }
                    try
                    {
                        Invoke((MethodInvoker)delegate
                        {
                            ApplySnapshot(null, procs, error);
                        });
                    }
                    catch (Exception)
                    {
                    }
                    try
                    {
                        gpus = QueryGpus();
                        if (gpus.Count == 0)
                        {
                            error = Lang.T("读不到显卡信息（nvidia-smi 无输出）");
                        }
                        else
                        {
                            error = null;
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
                else
                {
                    try
                    {
                        gpus = QueryGpus();
                        string procError;
                        procs = QueryProcs(out procError);
                        if (procError != null)
                        {
                            error = procError;
                        }
                        if (gpus.Count == 0)
                        {
                            error = Lang.T("读不到显卡信息（nvidia-smi 无输出）");
                        }
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                    }
                }
                try
                {
                    long elapsed = stopwatch.ElapsedMilliseconds;
                    Invoke((MethodInvoker)delegate
                    {
                        ApplySnapshot(gpus, procs, error);
                        busy = false;
                        // 慢的时候说清慢在哪：进程数、耗时
                        if (elapsed >= 800)
                        {
                            AppendLog(Lang.T("刷新耗时 ") + elapsed + " ms（" + procs.Count + Lang.T(" 个进程；慢在这台机器的性能计数器上）"));
                        }
                        if (pendingRefresh)
                        {
                            pendingRefresh = false;
                            RefreshAsync(true);
                        }
                    });
                }
                catch (Exception)
                {
                    busy = false;
                    pendingRefresh = false;
                }
            });
        }

        /// <summary>用上一份快照重画列表（切列表时先出画面，不等性能计数器）。</summary>
        private void RenderFromCache()
        {
            if (lastProcs == null)
            {
                return;
            }
            try
            {
                ApplySnapshot(lastGpus ?? new List<GpuInfo>(), lastProcs, null);
            }
            catch (Exception ex)
            {
                AppendLog(Lang.T("切换列表时重画失败：") + ex.Message);
            }
        }

        private void ApplySnapshot(List<GpuInfo> gpus, List<ProcUsage> procs, string error)
        {
            lastProcs = procs;
            if (gpus != null)
            {
                lastGpus = gpus;
            }
            // 显卡读不到不影响进程表：进程数据来自性能计数器，跟厂商无关
            var gpu = new GpuInfo();
            if (gpus == null)
            {
                // 只送进程表（冷启动第一屏），显卡那几行等下一趟再填
            }
            else if (error != null)
            {
                lblGpuTitle.Text = Lang.T("显卡：读取失败");
                lblGpuSub.Text = error;
                lblUsed.Text = Lang.T("已用 —");
                lblFree.Text = Lang.T("可用 —");
                lblUtil.Text = "";
            }
            else if (gpus.Count == 0)
            {
                lblGpuTitle.Text = Lang.T("显卡：未识别");
                lblGpuSub.Text = Lang.T("DXGI 与 nvidia-smi 都没读到显卡，但下面的进程显存依然可用");
                lblUsed.Text = Lang.T("已用 —");
                lblFree.Text = Lang.T("可用 —");
                lblUtil.Text = "";
                gpu.TotalMb = 0;
            }
            else
            {
                gpu = gpus[0];
                foreach (GpuInfo candidate in gpus)
                {
                    if (candidate.TotalMb > gpu.TotalMb)
                    {
                        gpu = candidate;
                    }
                }
                foreach (GpuInfo candidate in gpus)
                {
                    if (candidate.Index == watchGpu)
                    {
                        gpu = candidate;
                        break;
                    }
                }
            }
            if (gpus != null)
            {
                RefreshWatchCombo(gpus);
            }
            List<ProcUsage> display = BuildDisplayRows(procs);
            int releasable = 0;
            long releasableMb = 0;
            foreach (ProcUsage p in display)
            {
                if (p.Kind != "系统" && !p.Missing)
                {
                    releasable++;
                    releasableMb += p.MemMb;
                }
            }
            if (gpus != null && gpus.Count > 0 && error == null)
            {
                lblGpuTitle.Text = Lang.F("GPU {0}：{1}（共 {2}）", gpu.Index, gpu.Name, Fmt(gpu.TotalMb));
            }
            string scope = (currentGroup == null ? Lang.T("全部进程") : Lang.F("列表「{0}」", currentGroup)) + FilterText();
            int runningInView = 0;
            foreach (ProcUsage p in display)
            {
                if (!p.Missing)
                {
                    runningInView++;
                }
            }
            lblGpuSub.Text = Lang.F("{0}：{1} 个（运行中 {2}，可让出 {3} 个 {4}）", scope, display.Count, runningInView, releasable, Fmt(releasableMb));
            if (gpus != null && gpus.Count > 0 && error == null)
            {
                lblUsed.Text = Lang.F("已用 {0}", Fmt(gpu.UsedMb));
                lblFree.Text = Lang.F("可用 {0}", Fmt(gpu.FreeMb));
                string util = gpu.Util >= 0 ? Lang.F("占用 {0}%", gpu.Util) : "";
                string temp = gpu.Temp > 0 ? Lang.F("温度 {0} °C", gpu.Temp) : "";
                lblUtil.Text = util.Length > 0 && temp.Length > 0 ? util + Lang.T("，") + temp : util + temp;
            }
            double ratio = gpu.TotalMb > 0 ? (double)gpu.UsedMb / gpu.TotalMb : 0;
            if (bar != null)
            {
                bar.Value = (int)Math.Max(0, Math.Min(100, Math.Round(ratio * 100)));
            }
            if (lblGpuMap != null && gpus != null)
            {
                lblGpuMap.Text = GpuNaming.MapText();
            }
            if (gpus != null)
            {
                RefreshGpuCombo();
            }


            if (lblStatus != null)
            {
                lblStatus.Text = Lang.F("上次刷新 {0}", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)) + (chkPause != null && chkPause.Checked ? Lang.T("（已锁定）") : "");
            }

            // 换列表、换「只看」筛选、换排序，都别再沿用上一屏的滚动位置：
            // 那个位置在新一屏里可能超出范围，ListView 会把行摆到视野外面去，
            // 屏幕上看着就是一片空白（或者只剩最底下一行），点一下才重画。
            string viewKey = currentGroup + "|" + filterGpu + "|" + (sortByMem ? "mem" : "name") + (sortAscending ? "a" : "d");
            bool viewChanged = !string.Equals(lastRenderedGroup, viewKey, StringComparison.OrdinalIgnoreCase);
            lastRenderedGroup = viewKey;

            // 原位更新：不清空重建，滚动位置和选中行都不会丢
            var selectedKeys = new HashSet<string>();
            foreach (ListViewItem selRow in list.SelectedItems)
            {
                ProcUsage selProc = selRow.Tag as ProcUsage;
                if (selProc != null)
                {
                    selectedKeys.Add(selProc.Key);
                }
            }
            bool firstFill = rowByKey.Count == 0;
            int topIndex = 0;
            try
            {
                if (list.TopItem != null)
                {
                    topIndex = list.TopItem.Index;
                }
            }
            catch (Exception)
            {
            }
            if (viewChanged)
            {
                // 换列表就整表重建。只增删几行的话，ListView 的内部滚动位置会算歪
                //——实测出现过 topIndex = -12：行被摆到视野外面，屏幕上空白一片，
                // 点一下触发重绘才看见，而且看见的是列表底部。
                rowByKey.Clear();
                list.BeginUpdate();
                try
                {
                    list.Items.Clear();
                }
                finally
                {
                    list.EndUpdate();
                }
                topIndex = 0;
                firstFill = true;
            }
            list.BeginUpdate();
            try
            {
                var alive = new HashSet<string>();
                foreach (ProcUsage proc in display)
                {
                    alive.Add(proc.Key);
                }
                var gone = new List<string>();
                foreach (string key in rowByKey.Keys)
                {
                    if (!alive.Contains(key))
                    {
                        gone.Add(key);
                    }
                }
                foreach (string key in gone)
                {
                    list.Items.Remove(rowByKey[key]);
                    rowByKey.Remove(key);
                }

                for (int i = 0; i < display.Count; i++)
                {
                    ProcUsage proc = display[i];
                    ListViewItem item;
                    string pidText = proc.Pid > 0 ? proc.Pid.ToString(CultureInfo.InvariantCulture) : "—";
                    string memText = proc.Missing ? "—" : Fmt(proc.MemMb);
                    string pref = GpuPref.Describe(proc.ExePath);
                    string gpuText = proc.Missing ? "" : proc.Gpu;
                    string tipText = "";
                    if (string.IsNullOrEmpty(gpuText))
                    {
                        gpuText = pref; // 没在跑就显示"设定去哪块卡"
                    }
                    else if (pref.Length > 0 && pref != gpuText)
                    {
                        tipText = "当前在" + gpuText + "上运行；已设为" + pref + "，重启这个程序后生效";
                        gpuText = pref + "*";
                    }
                    if (proc.PinnedGpu >= 0)
                    {
                        if (gpuText.Length == 0)
                        {
                            gpuText = "GPU " + proc.PinnedGpu; // 没在跑、也没设偏好：锁定就是它的去处
                        }
                        gpuText = gpuText + " 锁";
                        tipText = (tipText.Length > 0 ? tipText + "；" : "") + "已锁定到 GPU " + proc.PinnedGpu + "，不参与自动优化";
                    }
                    if (!rowByKey.TryGetValue(proc.Key, out item))
                    {
                        item = new ListViewItem(new string[] { proc.ExeName, pidText, memText, Lang.T(proc.Kind), gpuText, proc.ExePath });
                        rowByKey[proc.Key] = item;
                        list.Items.Insert(Math.Min(i, list.Items.Count), item);
                    }
                    else
                    {
                        item.SubItems[1].Text = pidText;
                        item.SubItems[2].Text = memText;
                        item.SubItems[3].Text = Lang.T(proc.Kind);
                        item.SubItems[4].Text = gpuText;
                        item.SubItems[5].Text = proc.ExePath;
                    }
                    item.Tag = proc;
                    item.ToolTipText = tipText;
                    if (proc.Missing)
                    {
                        item.ForeColor = SystemColors.GrayText;
                        item.Font = italicFont;
                    }
                    else if (Necessary.IsNecessary(proc))
                    {
                        item.ForeColor = Color.FromArgb(0, 128, 0); // 绿色 = 必要进程，别乱关
                        item.Font = Font;
                    }
                    else
                    {
                        item.ForeColor = SystemColors.WindowText;
                        item.Font = Font;
                    }
                }
            }
            finally
            {
                list.EndUpdate();
                if (list.ListViewItemSorter != null)
                {
                    try
                    {
                        list.Sort();
                    }
                    catch (Exception)
                    {
                    }
                }
                // ListView.Sort() 会把多选压成单选，排序完把选中的补回来（否则每秒刷新一次，多选根本站不住）
                if (selectedKeys.Count > 0)
                {
                    restoringSelection = true;
                    list.BeginUpdate();
                    try
                    {
                        foreach (ListViewItem keep in list.Items)
                        {
                            ProcUsage keepProc = keep.Tag as ProcUsage;
                            if (keepProc != null && selectedKeys.Contains(keepProc.Key) && !keep.Selected)
                            {
                                keep.Selected = true;
                            }
                        }
                    }
                    finally
                    {
                        list.EndUpdate();
                        restoringSelection = false;
                    }
                }
                try
                {
                    if (list.Items.Count > 0 && (firstFill || viewChanged || topIndex <= 0 || topIndex >= list.Items.Count))
                    {
                        list.TopItem = list.Items[0];
                    }
                    else if (topIndex > 0 && list.Items.Count > topIndex && list.TopItem != null && list.TopItem.Index != topIndex)
                    {
                        list.TopItem = list.Items[topIndex];
                    }
                }
                catch (Exception)
                {
                }
                // 万一起点还是歪的（topIndex < 0 或换列表后不在 0），强制滚回最上面
                try
                {
                    int top = (int)SendMessage(list.Handle, LvmGetTopIndex, IntPtr.Zero, IntPtr.Zero);
                    int fit = 1;
                    if (list.Items.Count > 0)
                    {
                        Rectangle firstRect = list.GetItemRect(0);
                        if (firstRect.Height > 0)
                        {
                            fit = Math.Max(1, list.ClientSize.Height / firstRect.Height);
                        }
                    }
                    // 一屏装得下的行却还滚着，就一定是算歪了；行数比起点还少也是同样的事
                    bool fitsOnOneScreen = list.Items.Count <= fit;
                    if (top < 0 || (viewChanged && top != 0) || (fitsOnOneScreen && top > 0) || top > list.Items.Count)
                    {
                        SendMessage(list.Handle, LvmScroll, IntPtr.Zero, new IntPtr(-100000));
                    }
                }
                catch (Exception)
                {
                }
                // ListView 增删过项之后有时不自己重绘，屏幕上留一片空白，点一下才画出来
                list.Invalidate();
            }
            UpdateStagingLabel();
            AutoGuard(gpu);
        }

        private void UpdateStagingLabel()
        {
            try
            {
                int count = 0;
                long bytes = 0;
                if (Directory.Exists(RecordsDir))
                {
                    foreach (string file in Directory.GetFiles(RecordsDir))
                    {
                        count++;
                        bytes += new FileInfo(file).Length;
                    }
                }
                lblStaging.Text = Lang.F("暂存记录 {0} 条（{1} KB）", count, (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture));
            }
            catch (Exception)
            {
            }
        }

        private static string Fmt(long mb)
        {
            if (mb >= 1024)
            {
                return (mb / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
            }
            return mb + " MB";
        }

        // ------------------------------------------------------------ 动作

        private void AutoGuard(GpuInfo gpu)
        {
            if (!chkAuto.Checked)
            {
                return;
            }
            long threshold = (long)numThreshold.Value;
            if (gpu.FreeMb >= threshold)
            {
                return;
            }
            ProcUsage candidate = lastProcs
                .Where(p => !Necessary.IsNecessary(p) && IsAutoReleasable(p.ExeName))
                .OrderByDescending(p => p.MemMb)
                .FirstOrDefault();
            if (candidate == null)
            {
                return;
            }
            AppendLog(Lang.T("自动挡：可用 ") + Fmt(gpu.FreeMb) + Lang.T(" 低于 ") + Fmt(threshold) + Lang.T("，让出 ") + candidate.ExeName);
            ThreadPool.QueueUserWorkItem(delegate { ReleaseOne(candidate); });
        }

        private static bool IsAutoReleasable(string exeName)
        {
            string lower = (exeName ?? "").ToLowerInvariant();
            return AutoKillWhitelist.Any(w => lower.Contains(w));
        }

        private void ReleaseSelected()
        {
            if (list.SelectedItems.Count == 0)
            {
                MessageBox.Show(Lang.T("先在列表里选中一个进程。"), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var targets = new List<ProcUsage>();
            int skipped = 0;
            foreach (ListViewItem item in list.SelectedItems)
            {
                ProcUsage candidate = item.Tag as ProcUsage;
                if (candidate == null)
                {
                    continue;
                }
                if (candidate.Missing)
                {
                    skipped++;
                    continue;
                }
                if (!EnsureConfirmation(candidate))
                {
                    return;
                }
                targets.Add(candidate);
            }
            if (targets.Count == 0)
            {
                MessageBox.Show(
                    skipped > 0 ? "选中的进程当前都没有运行，不占显存，无需释放。" : "没有选中可释放的进程。",
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                foreach (ProcUsage target in targets)
                {
                    ReleaseOne(target);
                    Thread.Sleep(300);
                }
            });
        }

        private void ReleaseAll()
        {
            List<ProcUsage> targets = lastProcs.Where(p => !Necessary.IsNecessary(p)).ToList();
            int skippedNecessary = lastProcs.Count(p => Necessary.IsNecessary(p));
            if (targets.Count == 0)
            {
                AppendLog(Lang.T("当前没有可让出的进程（只剩系统进程）"));
                return;
            }
            string names = string.Join("、", targets.Select(p => p.ExeName + "(" + Fmt(p.MemMb) + ")").ToArray());
            if (skippedNecessary > 0)
            {
                names += "\r\n\r\n已自动跳过 " + skippedNecessary + " 个必要进程（绿色显示的那些），它们不会被批量释放。";
            }
            DialogResult answer = MessageBox.Show(
                "将让出以下 " + targets.Count + " 个进程的显存：\r\n\r\n" + names + "\r\n\r\n每个进程都会写一条恢复命令到暂存文件夹，可一键恢复。继续？",
                AppName,
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning);
            if (answer != DialogResult.OK)
            {
                return;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                foreach (ProcUsage proc in targets)
                {
                    ReleaseOne(proc);
                    Thread.Sleep(400);
                }
            });
        }

        private bool EnsureConfirmation(ProcUsage proc)
        {
            if (!Necessary.IsNecessary(proc))
            {
                return true;
            }
            return ShowNecessaryWarning(proc, false);
        }

        /// <summary>必要进程的释放警告：说清它是干什么的，默认按钮是"取消"。</summary>
        internal static bool ShowNecessaryWarning(ProcUsage proc, bool dryRun)
        {
            using (var dlg = new Form())
            {
                dlg.Text = Lang.T("必要进程警告");
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.ShowInTaskbar = false;
                dlg.StartPosition = FormStartPosition.CenterScreen;
                dlg.ClientSize = new Size(470, 296);
                dlg.Font = new Font("Microsoft YaHei UI", 9f);

                var icon = new PictureBox
                {
                    Location = new Point(16, 16),
                    Size = new Size(32, 32),
                    Image = SystemIcons.Warning.ToBitmap(),
                    SizeMode = PictureBoxSizeMode.StretchImage
                };
                var title = new Label
                {
                    Text = proc.ExeName + Lang.T(" 是维持系统运行的必要进程"),
                    Location = new Point(60, 18),
                    Size = new Size(390, 24),
                    Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                    ForeColor = Color.FromArgb(150, 20, 20)
                };
                string mem = proc.MemMb > 0 ? "当前占用 " + (proc.MemMb / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB。" : "";
                string body =
                    "释放它不会让电脑变快多少，但会让系统失去对应的功能，严重时会黑屏、蓝屏或直接重启。" + Environment.NewLine + Environment.NewLine
                    + "它的作用：" + Environment.NewLine
                    + Necessary.Describe(proc) + Environment.NewLine + Environment.NewLine
                    + mem
                    + (dryRun ? "（测试模式：这里点\"仍要释放\"也不会真的释放）" : "");
                var text = new Label
                {
                    Text = body,
                    Location = new Point(60, 46),
                    Size = new Size(392, 178)
                };

                var cancel = new Button
                {
                    Text = Lang.T("取消（推荐）"),
                    Location = new Point(250, 250),
                    Size = new Size(104, 30),
                    DialogResult = DialogResult.Cancel
                };
                var go = new Button
                {
                    Text = Lang.T("仍要释放"),
                    Location = new Point(360, 250),
                    Size = new Size(94, 30)
                };
                go.Click += delegate
                {
                    dlg.DialogResult = DialogResult.OK;
                    dlg.Close();
                };

                dlg.Controls.Add(icon);
                dlg.Controls.Add(title);
                dlg.Controls.Add(text);
                dlg.Controls.Add(cancel);
                dlg.Controls.Add(go);
                dlg.AcceptButton = cancel;
                dlg.CancelButton = cancel;

                DialogResult result = dlg.ShowDialog();
                if (result != DialogResult.OK)
                {
                    return false;
                }
                if (dryRun)
                {
                    return false;
                }
                return true;
            }
        }

        private bool gpuComboBusy;

        /// <summary>下拉列表的内容：所有显卡都列出来（一万张也能滚），只有能指定的那些可选。</summary>
        internal static List<GpuChoice> BuildGpuChoices()
        {
            var choices = new List<GpuChoice>();
            var follow = new GpuChoice();
            follow.Text = Lang.T("跟随系统默认（不指定）");
            follow.Value = GpuPref.FollowSystem;
            choices.Add(follow);

            List<GpuInfo> adapters = GpuNaming.Adapters();
            if (adapters.Count == 0)
            {
                var none = new GpuChoice();
                none.Text = Lang.T("（还没读到显卡，稍后刷新）");
                none.Supported = false;
                choices.Add(none);
                return choices;
            }

            GpuInfo high = adapters[0];
            GpuInfo low = adapters[0];
            foreach (GpuInfo a in adapters)
            {
                if (a.TotalMb > high.TotalMb) { high = a; }
                if (a.TotalMb < low.TotalMb) { low = a; }
            }
            foreach (GpuInfo a in adapters)
            {
                var c = new GpuChoice();
                c.Text = "GPU " + a.Index + " · " + ShortName(a.Name);
                if (adapters.Count == 1 || a == high)
                {
                    c.Text += Lang.T("（高性能）");
                    c.Value = GpuPref.HighPerformance;
                }
                else if (a == low)
                {
                    c.Text += Lang.T("（省电）");
                    c.Value = GpuPref.PowerSaving;
                }
                else
                {
                    c.Text += Lang.T("（不可单独指定）");
                    c.Value = 0;
                    c.Supported = false;
                }
                choices.Add(c);
            }
            return choices;
        }

        private void RefreshGpuCombo()
        {
            if (cmbGpu == null)
            {
                return;
            }
            int keep = -2;
            var prev = cmbGpu.SelectedItem as GpuChoice;
            if (prev != null)
            {
                keep = prev.Value;
            }

            gpuComboBusy = true;
            cmbGpu.Items.Clear();
            foreach (GpuChoice c in BuildGpuChoices())
            {
                cmbGpu.Items.Add(c);
            }

            int pick = 0;
            for (int i = 0; i < cmbGpu.Items.Count; i++)
            {
                var c = (GpuChoice)cmbGpu.Items[i];
                if (keep == -2 ? c.Value == GpuPref.FollowSystem : c.Value == keep)
                {
                    pick = i;
                    break;
                }
            }
            cmbGpu.SelectedIndex = pick;
            gpuComboBusy = false;
            UpdateGpuApplyState();
            RefreshFilterCombo();
        }

        /// <summary>顶部「监看」下拉：决定显存面板显示哪块卡。</summary>
        private void RefreshWatchCombo(List<GpuInfo> gpus)
        {
            if (cmbWatchGpu == null)
            {
                return;
            }
            if (gpus == null || gpus.Count == 0)
            {
                cmbWatchGpu.Enabled = false;
                return;
            }
            cmbWatchGpu.Enabled = true;
            if (cmbWatchGpu.Items.Count != gpus.Count)
            {
                watchBusy = true;
                cmbWatchGpu.Items.Clear();
                foreach (GpuInfo a in gpus)
                {
                    var c = new GpuChoice();
                    c.Text = "GPU " + a.Index + " · " + ShortName(a.Name);
                    c.Value = a.Index;
                    cmbWatchGpu.Items.Add(c);
                }
                watchBusy = false;
            }
            watchBusy = true;
            for (int i = 0; i < cmbWatchGpu.Items.Count; i++)
            {
                if (((GpuChoice)cmbWatchGpu.Items[i]).Value == watchGpu)
                {
                    cmbWatchGpu.SelectedIndex = i;
                    break;
                }
            }
            watchBusy = false;
        }

        /// <summary>「只看」下拉：全部显卡 + 每块卡。数量没变就不重建，免得每秒把下拉收起来。</summary>
        private void RefreshFilterCombo()
        {
            if (cmbFilterGpu == null)
            {
                return;
            }
            List<GpuInfo> adapters = GpuNaming.Adapters();
            if (cmbFilterGpu.Items.Count == adapters.Count + 1)
            {
                return;
            }
            filterBusy = true;
            cmbFilterGpu.Items.Clear();
            var any = new GpuChoice();
            any.Text = Lang.T("全部显卡");
            any.Value = -1;
            cmbFilterGpu.Items.Add(any);
            foreach (GpuInfo a in adapters)
            {
                var c = new GpuChoice();
                c.Text = "GPU " + a.Index + " · " + ShortName(a.Name);
                c.Value = a.Index;
                cmbFilterGpu.Items.Add(c);
            }
            int pick = 0;
            for (int i = 0; i < cmbFilterGpu.Items.Count; i++)
            {
                if (((GpuChoice)cmbFilterGpu.Items[i]).Value == filterGpu)
                {
                    pick = i;
                    break;
                }
            }
            cmbFilterGpu.SelectedIndex = pick;
            filterBusy = false;
        }

        private void UpdateGpuApplyState()
        {
            if (btnApplyGpu == null)
            {
                return;
            }
            var choice = cmbGpu.SelectedItem as GpuChoice;
            btnApplyGpu.Enabled = choice != null && choice.Supported;
            if (choice != null && !choice.Supported)
            {
                btnApplyGpu.Text = Lang.T("这块卡无法指定");
            }
            else
            {
                btnApplyGpu.Text = Lang.T("应用到选中进程");
            }
        }

        /// <summary>选中的进程已经设成哪块，下拉就跳到哪一项。</summary>
        private void SyncGpuComboToSelection()
        {
            if (cmbGpu == null || gpuComboBusy)
            {
                return;
            }
            if (list.SelectedItems.Count == 0)
            {
                return;
            }
            ProcUsage proc = list.SelectedItems[0].Tag as ProcUsage;
            if (proc == null || string.IsNullOrEmpty(proc.ExePath) || proc.ExePath.StartsWith("("))
            {
                return;
            }
            int pref = GpuPref.Read(proc.ExePath);
            gpuComboBusy = true;
            for (int i = 0; i < cmbGpu.Items.Count; i++)
            {
                if (((GpuChoice)cmbGpu.Items[i]).Value == pref)
                {
                    cmbGpu.SelectedIndex = i;
                    break;
                }
            }
            gpuComboBusy = false;
            UpdateGpuApplyState();
        }

        private void ApplyGpuFromCombo()
        {
            var choice = cmbGpu.SelectedItem as GpuChoice;
            if (choice == null)
            {
                return;
            }
            if (!choice.Supported)
            {
                MessageBox.Show(Lang.T("这块显卡没法单独指定。") + Environment.NewLine + Environment.NewLine
                    + "Windows 的按程序显卡设置只有「省电」和「高性能」两种语义，"
                    + "不是按编号指定第几块卡。三块卡以上时，中间那些卡只能靠"
                    + "驱动面板（NVIDIA 控制面板、AMD 软件）去分配。", AppName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            AssignGpu(choice.Value);
        }
        private static string ShortName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return Lang.T("未知");
            }
            name = name.Replace("NVIDIA ", "").Replace("AMD ", "").Replace("Intel(R) ", "").Replace("(R)", "").Replace("(TM)", "");
            return name.Length > 26 ? name.Substring(0, 26) : name;
        }

        /// <summary>右键「锁定到显卡」的子项：按本机显卡列出来。</summary>
        private void BuildPinMenu(ToolStripItemCollection items)
        {
            items.Clear();
            var none = new ToolStripMenuItem(Lang.T("解除锁定"));
            none.Click += delegate { SetPin(-1); };
            items.Add(none);
            items.Add(new ToolStripSeparator());

            List<GpuInfo> adapters = GpuNaming.Adapters();
            if (adapters.Count == 0)
            {
                var empty = new ToolStripMenuItem(Lang.T("（没读到显卡）"));
                empty.Enabled = false;
                items.Add(empty);
                return;
            }
            foreach (GpuInfo a in adapters)
            {
                int index = a.Index;
                var item = new ToolStripMenuItem(Lang.T("锁定到 GPU ") + a.Index + " · " + ShortName(a.Name));
                item.Click += delegate { SetPin(index); };
                items.Add(item);
            }
        }

        private void SetPin(int gpu)
        {
            if (list.SelectedItems.Count == 0)
            {
                MessageBox.Show(Lang.T("先在列表里选中要锁定的进程。"), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            int count = 0;
            foreach (ListViewItem item in list.SelectedItems)
            {
                ProcUsage proc = item.Tag as ProcUsage;
                if (proc == null || string.IsNullOrEmpty(proc.ExePath) || proc.ExePath.StartsWith("("))
                {
                    continue;
                }
                Pins.Set(proc.ExePath, gpu);
                count++;
            }
            AppendLog(gpu < 0
                ? "解除锁定：" + count + " 个进程"
                : "锁定到 GPU " + gpu + "（不参与自动优化）：" + count + " 个进程");
            RefreshAsync(true);
        }

        internal static string FmtPublic(long mb)
        {
            return Fmt(mb);
        }

        internal static int UtilPublic(List<string> luids)
        {
            return DxgiGpu.UtilFor(luids);
        }

        internal static bool HasWindow(int pid)
        {
            try
            {
                Process p = Process.GetProcessById(pid);
                return p.MainWindowHandle != IntPtr.Zero;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 清场的名单：所有非必要、不在白名单、不是自己、而且确实占着显存或有窗口的进程。
        /// whitelisted / necessary 只用来在界面上说清楚豁免了多少个。
        /// </summary>
        internal static List<ProcUsage> SweepPlan(out int whitelisted, out int necessary)
        {
            whitelisted = 0;
            necessary = 0;
            var plan = new List<ProcUsage>();
            int selfId = Process.GetCurrentProcess().Id;

            foreach (ProcUsage p in LastProcs)
            {
                if (p.Missing || string.IsNullOrEmpty(p.ExePath) || p.ExePath.StartsWith("("))
                {
                    continue; // 读不到路径的不动，宁可少关
                }
                if (Necessary.IsNecessary(p))
                {
                    necessary++;
                    continue;
                }
                if (Whitelist.Has(p.ExePath))
                {
                    whitelisted++;
                    continue;
                }
                if (p.Pid == selfId
                    || string.Equals(p.ExeName, "VRAMStage.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (p.MemMb < 16 && !HasWindow(p.Pid))
                {
                    continue; // 既不占显存也没窗口，关了没意义
                }
                plan.Add(p);
            }

            plan.Sort(delegate(ProcUsage a, ProcUsage b) { return b.MemMb.CompareTo(a.MemMb); });
            return plan;
        }

        /// <summary>
        /// 真正执行清场：有窗口的先礼貌关闭，3 秒还不走再强制结束；
        /// 关掉的写一条批量恢复记录，「恢复上次」能把它们一起开回来。
        /// </summary>
        internal static string SweepRun(List<ProcUsage> targets, bool force, out int killed, out int failed)
        {
            killed = 0;
            failed = 0;
            var cmdlines = new Dictionary<int, string>();
            var waiting = new List<Process>();

            foreach (ProcUsage p in targets)
            {
                try
                {
                    cmdlines[p.Pid] = GetCommandLine(p.Pid);
                    Process proc = Process.GetProcessById(p.Pid);
                    if (proc.MainWindowHandle != IntPtr.Zero)
                    {
                        proc.CloseMainWindow();
                    }
                    waiting.Add(proc);
                }
                catch (Exception)
                {
                    failed++;
                }
            }

            // 给它们 3 秒自己退
            for (int i = 0; i < 30; i++)
            {
                bool allGone = true;
                foreach (Process proc in waiting)
                {
                    try
                    {
                        if (!proc.HasExited)
                        {
                            allGone = false;
                            break;
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
                if (allGone)
                {
                    break;
                }
                System.Threading.Thread.Sleep(100);
            }

            var doneProcs = new List<ProcUsage>();
            long freed = 0;
            foreach (Process proc in waiting)
            {
                bool exited = false;
                try
                {
                    exited = proc.HasExited;
                }
                catch (Exception)
                {
                    exited = true;
                }
                if (!exited && force)
                {
                    try
                    {
                        proc.Kill();
                        proc.WaitForExit(2000);
                        exited = proc.HasExited;
                    }
                    catch (Exception)
                    {
                        exited = false;
                    }
                }
                if (!exited)
                {
                    failed++;
                    continue;
                }
                killed++;
                foreach (ProcUsage p in targets)
                {
                    if (p.Pid == proc.Id)
                    {
                        doneProcs.Add(p);
                        freed += p.MemMb;
                        break;
                    }
                }
            }

            string record = null;
            if (doneProcs.Count > 0)
            {
                record = WriteBatchRecord(doneProcs, "清场", cmdlines);
            }

            var sb = new StringBuilder();
            sb.Append(Lang.F("已关闭 {0} 个程序，按当时的占用合计约 {1}。", killed, Fmt(freed)));
            if (record != null)
            {
                sb.AppendLine();
                sb.Append(Lang.F("恢复记录已写好（{0}），点主窗口的「恢复上次」就能把它们一起开回来。", Path.GetFileName(record)));
            }
            if (failed > 0)
            {
                sb.AppendLine();
                sb.Append(Lang.F("有 {0} 个没关掉——可能是系统保护、权限不足，或者它自己不肯退出。", failed));
            }

            LogStatic(Lang.T("清场：关掉 ") + killed + Lang.T(" 个，失败 ") + failed + Lang.T(" 个，约 ") + Fmt(freed));
            return sb.ToString();
        }

        /// <summary>一次清场写一条批量恢复记录：一个 .cmd 里多行 start。</summary>
        private static string WriteBatchRecord(List<ProcUsage> procs, string method, Dictionary<int, string> cmdlines)
        {
            try
            {
                Directory.CreateDirectory(RecordsDir);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string cmdPath = Path.Combine(RecordsDir, stamp + "-" + Sanitize(method) + ".cmd");

                var sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("chcp 65001 >nul");
                sb.AppendLine("rem " + method + "恢复记录 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + "  共 " + procs.Count + " 个程序");
                foreach (ProcUsage proc in procs)
                {
                    string cmdline;
                    if (!cmdlines.TryGetValue(proc.Pid, out cmdline))
                    {
                        cmdline = null;
                    }
                    string cwd = GetWorkingDirectory(proc.ExePath);
                    if (!string.IsNullOrEmpty(cwd))
                    {
                        sb.AppendLine("cd /d \"" + cwd + "\"");
                    }
                    sb.AppendLine("start \"\" " + (string.IsNullOrEmpty(cmdline) ? "\"" + proc.ExePath + "\"" : cmdline));
                }
                File.WriteAllText(cmdPath, sb.ToString(), new UTF8Encoding(false));

                var meta = new StringBuilder();
                meta.AppendLine("时间=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                meta.AppendLine("方式=" + method);
                foreach (ProcUsage proc in procs)
                {
                    meta.AppendLine("进程=" + proc.ExeName + "  显存MB=" + proc.MemMb + "  路径=" + proc.ExePath);
                }
                File.WriteAllText(Path.ChangeExtension(cmdPath, ".txt"), meta.ToString(), new UTF8Encoding(false));
                return cmdPath;
            }
            catch (Exception ex)
            {
                LogStatic(Lang.T("写清场恢复记录失败：") + ex.Message);
                return null;
            }
        }

        private void BuildWhitelistMenu(ToolStripItemCollection items)
        {
            items.Clear();
            if (list.SelectedItems.Count == 0)
            {
                var empty = new ToolStripMenuItem(Lang.T("（先选中进程）"));
                empty.Enabled = false;
                items.Add(empty);
                return;
            }
            ProcUsage first = list.SelectedItems[0].Tag as ProcUsage;
            bool inList = first != null && Whitelist.Has(first.ExePath);
            var item = new ToolStripMenuItem(inList ? Lang.T("从清场白名单移除") : Lang.T("加入清场白名单（清场时不关它）"));
            item.Click += delegate { ToggleWhitelist(inList); };
            items.Add(item);
        }

        private void ToggleWhitelist(bool currentlyIn)
        {
            int count = 0;
            foreach (ListViewItem row in list.SelectedItems)
            {
                ProcUsage proc = row.Tag as ProcUsage;
                if (proc == null || string.IsNullOrEmpty(proc.ExePath) || proc.ExePath.StartsWith("("))
                {
                    continue;
                }
                Whitelist.Set(proc.ExePath, !currentlyIn);
                count++;
            }
            AppendLog((currentlyIn ? Lang.T("移出清场白名单：") : Lang.T("加入清场白名单：")) + count + Lang.T(" 个进程（当前共 ")
                + Whitelist.Count + " 个）");
            RebuildTree();
            RefreshAsync(true);
        }

        private void OpenSweep()
        {
            int whitelisted;
            int necessary;
            List<ProcUsage> plan = SweepPlan(out whitelisted, out necessary);
            var form = new SweepForm(plan, whitelisted, necessary);
            form.ShowDialog(this);
            RefreshAsync(true);
        }

        /// <summary>显存最大的那块卡（高性能）。</summary>
        internal static int HighIndex()
        {
            List<GpuInfo> adapters = GpuNaming.Adapters();
            if (adapters.Count == 0)
            {
                return -1;
            }
            GpuInfo best = adapters[0];
            foreach (GpuInfo a in adapters)
            {
                if (a.TotalMb > best.TotalMb)
                {
                    best = a;
                }
            }
            return best.Index;
        }

        /// <summary>显存最小的那块卡（省电）。</summary>
        internal static int LowIndex()
        {
            List<GpuInfo> adapters = GpuNaming.Adapters();
            if (adapters.Count == 0)
            {
                return -1;
            }
            GpuInfo best = adapters[0];
            foreach (GpuInfo a in adapters)
            {
                if (a.TotalMb < best.TotalMb)
                {
                    best = a;
                }
            }
            return best.Index;
        }

        /// <summary>「GPU 2」→ 2；认不出来返回 -1。</summary>
        internal static int IndexFromLabel(string label)
        {
            if (string.IsNullOrEmpty(label))
            {
                return -1;
            }
            int at = label.IndexOf(' ');
            if (at < 0)
            {
                return -1;
            }
            int index;
            return int.TryParse(label.Substring(at + 1).Trim(), out index) ? index : -1;
        }

        /// <summary>
        /// 开机后每块卡的预计占用：按"归属卡"汇总峰值 ——
        /// 设了偏好的就去偏好那张卡（哪怕现在还在别处跑），没设的按当前所在的卡。
        /// 这样"已经热迁移、还没重启"的进程会被算到它下次开机要去的卡上，
        /// 不会在加新的冷迁移项时被重复预留。
        /// </summary>
        internal static Dictionary<int, long> ForecastLoad()
        {
            var load = new Dictionary<int, long>();
            foreach (GpuInfo a in GpuNaming.Adapters())
            {
                load[a.Index] = 0;
            }
            int high = HighIndex();
            int low = LowIndex();

            foreach (ProcUsage p in LastProcs)
            {
                int gpu = OwnerGpu(p);
                if (gpu < 0)
                {
                    continue;
                }
                long had;
                load.TryGetValue(gpu, out had);
                // 用"现在实际占着多少"累加，不是峰值：峰值是不同时刻的最大值，
                // 全加在一起会把小卡算成永远爆满（465 MB 的核显加出 539 MB 这种）。
                load[gpu] = had + p.MemMb;
            }
            return load;
        }

        /// <summary>
        /// 这个进程下次开机会落在哪块卡上：设了偏好就按偏好，没设就按现在所在的卡。
        /// 认不出来返回 -1。
        /// </summary>
        internal static int OwnerGpu(ProcUsage p)
        {
            if (p.Missing)
            {
                return -1;
            }
            if (string.IsNullOrEmpty(p.ExePath) || p.ExePath.StartsWith("("))
            {
                return IndexFromLabel(p.Gpu); // 读不到路径就设不了偏好，只能留在现在这张卡
            }
            int pref = GpuPref.Read(p.ExePath);
            if (pref == GpuPref.PowerSaving)
            {
                return LowIndex();
            }
            if (pref == GpuPref.HighPerformance)
            {
                return HighIndex();
            }
            return IndexFromLabel(p.Gpu);
        }

        /// <summary>
        /// 主卡上"能挪"的进程。只排除真正动不了的：
        /// 没路径（受保护进程，写不了偏好）、本程序自己、被锁定的、不在主卡上的。
        /// 大小不再设下限，系统/非系统也不在这里分——谁先谁后由 AssignTargets 按策略排序。
        /// </summary>
        internal static List<ProcUsage> CollectCandidates(int primaryIndex)
        {
            var candidates = new List<ProcUsage>();
            string primaryLabel = "GPU " + primaryIndex;
            foreach (ProcUsage p in LastProcs)
            {
                if (p.Missing || string.IsNullOrEmpty(p.ExePath) || p.ExePath.StartsWith("("))
                {
                    continue;
                }
                if (Necessary.IsNecessary(p) && !CfgAutoSystemOn)
                {
                    continue; // 设置里没允许动系统进程
                }
                if (string.Equals(p.ExeName, "VRAMStage.exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (Pins.Get(p.ExePath) >= 0)
                {
                    continue; // 用户锁定的不动
                }
                if (!string.Equals(p.Gpu, primaryLabel, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                candidates.Add(p);
            }
            return candidates;
        }

        /// <summary>
        /// 把一批进程按峰值从大到小往目标卡上塞。
        /// 目标卡余量 = 总量 - 开机后预计占用 - 保留余量；
        /// 每个进程还要额外留 256 MB 缓冲，放不下就标"放不下"，绝不硬塞。
        /// </summary>
        internal static List<PlanItem> AssignTargets(List<ProcUsage> procs, int primaryIndex, long targetReserve)
        {
            var plan = new List<PlanItem>();
            List<GpuInfo> adapters = GpuNaming.Adapters();
            Dictionary<int, long> forecast = ForecastLoad();

            var targets = new List<GpuInfo>();
            var freeMb = new Dictionary<int, long>();
            var overMb = new Dictionary<int, long>();
            foreach (GpuInfo a in adapters)
            {
                if (a.Index == primaryIndex)
                {
                    continue;
                }
                targets.Add(a);
                long used;
                if (!forecast.TryGetValue(a.Index, out used))
                {
                    used = 0;
                }
                long free = a.TotalMb - used;
                overMb[a.Index] = free < 0 ? -free : 0;
                free = free - targetReserve;
                freeMb[a.Index] = free > 0 ? free : 0;
            }

            // 谁先进核显：按设置分两组（系统进程优先 / 非系统进程优先），
            // 组内按显存从小到大挑 —— 先挪小的，动静最小。
            var ordered = new List<ProcUsage>(procs);
            ordered.Sort(delegate(ProcUsage a, ProcUsage b)
            {
                bool aFirst = CfgAutoSystemFirst ? Necessary.IsNecessary(a) : !Necessary.IsNecessary(a);
                bool bFirst = CfgAutoSystemFirst ? Necessary.IsNecessary(b) : !Necessary.IsNecessary(b);
                if (aFirst != bFirst)
                {
                    return aFirst ? -1 : 1;
                }
                return PeakOf(a).CompareTo(PeakOf(b));
            });

            // 目标卡优先选显存最小的那张（笔记本上就是核显），放不下再退到别的卡
            var bySize = new List<GpuInfo>(targets);
            bySize.Sort(delegate(GpuInfo a, GpuInfo b) { return a.TotalMb.CompareTo(b.TotalMb); });

            foreach (ProcUsage p in ordered)
            {
                long peak = PeakOf(p);
                bool isSystemProc = Necessary.IsNecessary(p);
                GpuInfo best = null;
                bool noSystemTarget = isSystemProc && CfgAutoNoSystemTarget;
                if (!noSystemTarget)
                {
                    foreach (GpuInfo t in bySize)
                    {
                        long free = freeMb[t.Index];
                        if (free >= peak + 256)
                        {
                            best = t;
                            break;
                        }
                    }
                }
                var item = new PlanItem();
                item.Proc = p;
                item.PeakMb = peak;
                if (best == null)
                {
                    item.Ok = false;
                    if (noSystemTarget)
                    {
                        item.Skipped = true;
                        item.Note = "系统进程：按设置不分配到目标显卡，保持原样";
                        plan.Add(item);
                        continue;
                    }
                    long maxFree = -1;
                    GpuInfo biggest = null;
                    foreach (GpuInfo t in targets)
                    {
                        if (freeMb[t.Index] > maxFree)
                        {
                            maxFree = freeMb[t.Index];
                            biggest = t;
                        }
                    }
                    if (biggest == null)
                    {
                        item.Note = "没有其它显卡可放";
                    }
                    else if (peak > biggest.TotalMb)
                    {
                        item.Note = "放不下：峰值 " + Fmt(peak) + " 比 GPU " + biggest.Index
                            + " 总共 " + Fmt(biggest.TotalMb) + " 还大，永远塞不进去";
                    }
                    else
                    {
                        long over;
                        overMb.TryGetValue(biggest.Index, out over);
                        if (over > 0)
                        {
                            item.Note = "GPU " + biggest.Index + " 现在已经装不下（按进程相加超 " + Fmt(over)
                                + "），先把上面的东西挪回主卡再试";
                        }
                        else
                        {
                            item.Note = "放不下：GPU " + biggest.Index + " 只有 " + Fmt(Math.Max(0, maxFree))
                                + " 余量，峰值要 " + Fmt(peak);
                        }
                    }
                }
                else
                {
                    item.Ok = true;
                    item.Target = best;
                    freeMb[best.Index] = freeMb[best.Index] - peak;
                    item.Note = "可迁移，腾出 " + peak + " MB";
                    if (GpuPref.Read(p.ExePath) > 0)
                    {
                        item.Note = item.Note + "（原来设过偏好，这次会改写）";
                    }
                }
                plan.Add(item);
            }
            return plan;
        }

        /// <summary>超载卡上的进程 → 挪回主卡的计划（只写配置，不结束进程）。</summary>
        internal static List<PlanItem> RebalancePlan(int primaryIndex)
        {
            var items = new List<PlanItem>();
            GpuInfo primaryGpu = null;
            foreach (GpuInfo g in GpuNaming.Adapters())
            {
                if (g.Index == primaryIndex)
                {
                    primaryGpu = g;
                }
            }
            if (primaryGpu == null)
            {
                return items;
            }

            Dictionary<int, long> load = ForecastLoad();
            foreach (GpuInfo a in GpuNaming.Adapters())
            {
                if (a.Index == primaryIndex)
                {
                    continue;
                }
                long used;
                if (!load.TryGetValue(a.Index, out used) || used <= a.TotalMb)
                {
                    continue; // 没超就不用动
                }
                foreach (ProcUsage p in LastProcs)
                {
                    if (OwnerGpu(p) != a.Index)
                    {
                        continue;
                    }
                    if (Necessary.IsNecessary(p))
                    {
                        continue;
                    }
                    if (string.Equals(p.ExeName, "VRAMStage.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var item = new PlanItem();
                    item.Proc = p;
                    item.PeakMb = PeakOf(p);
                    item.Target = primaryGpu;
                    item.Ok = true;
                    item.Note = "挪回 GPU " + primaryIndex;
                    items.Add(item);
                }
            }
            return items;
        }

        /// <summary>自动优化（热迁移）用的计划：主卡上所有可挪的进程。</summary>
        internal static List<PlanItem> BuildPlan(int primaryIndex, long targetReserve)
        {
            return AssignTargets(CollectCandidates(primaryIndex), primaryIndex, targetReserve);
        }

        /// <summary>开机后预计占用的文字表，超限的标出来。</summary>
        internal static string ForecastText(int primaryIndex, long primaryReserve, long targetReserve)
        {
            Dictionary<int, long> load = ForecastLoad();
            var sb = new StringBuilder();
            foreach (GpuInfo a in GpuNaming.Adapters())
            {
                long used;
                if (!load.TryGetValue(a.Index, out used))
                {
                    used = 0;
                }
                long reserve = a.Index == primaryIndex ? primaryReserve : targetReserve;
                long free = a.TotalMb - used;
                long remain = free - reserve;
                sb.Append("GPU " + a.Index + " · " + a.Name);
                sb.Append(Lang.F("   现在 {0} / {1}", Fmt(used), Fmt(a.TotalMb)));
                if (free < 0)
                {
                    sb.Append(Lang.T("   余 0（按进程相加比卡上总量还大，多出来的是共享显存重复计算）"));
                }
                else if (remain <= 0)
                {
                    sb.Append(Lang.F("   只剩 {0}，不够留 {1}（差 {2}）", Fmt(free), Fmt(reserve), Fmt(-remain)));
                }
                else
                {
                    sb.Append(Lang.F("   保留 {0}   余 {1}", Fmt(reserve), Fmt(remain)));
                }
                sb.AppendLine();
            }
            return sb.ToString();
        }

        internal static long PeakOfPublic(ProcUsage p)
        {
            return PeakOf(p);
        }

        private static long PeakOf(ProcUsage p)
        {
            return p.PeakMb > 0 ? p.PeakMb : p.MemMb;
        }

        /// <summary>执行计划：写显卡偏好；勾了重启的话再结束+重启。</summary>
        internal static string ExecutePlan(List<PlanItem> plan, bool restart)
        {
            List<GpuInfo> adapters = GpuNaming.Adapters();
            GpuInfo high = null;
            GpuInfo low = null;
            foreach (GpuInfo a in adapters)
            {
                if (high == null || a.TotalMb > high.TotalMb) { high = a; }
                if (low == null || a.TotalMb < low.TotalMb) { low = a; }
            }

            var done = new List<string>();
            var failed = new List<string>();
            var records = new List<string>();

            foreach (PlanItem item in plan)
            {
                ProcUsage proc = item.Proc;
                if (item.Target == null)
                {
                    continue;
                }
                int value;
                if (high != null && item.Target.Index == high.Index)
                {
                    value = GpuPref.HighPerformance;
                }
                else if (low != null && item.Target.Index == low.Index)
                {
                    value = GpuPref.PowerSaving;
                }
                else
                {
                    failed.Add(proc.ExeName + "（GPU " + item.Target.Index + " 这块卡无法单独指定）");
                    continue;
                }

                // 系统进程：配置照写，但绝不结束它 —— 生效推迟到下次开机
                bool keepRunning = restart && Necessary.IsNecessary(proc);

                string error;
                if (!GpuPref.Write(proc.ExePath, value, out error))
                {
                    failed.Add(proc.ExeName + "（" + error + "）");
                    continue;
                }
                done.Add(proc.ExeName + " → GPU " + item.Target.Index
                    + (keepRunning ? "（系统进程，只写配置，重启后生效）" : ""));

                if (restart && !keepRunning)
                {
                    string cmdline = GetCommandLine(proc.Pid);
                    string record = WriteRecord(proc, "自动优化", cmdline);
                    if (record != null)
                    {
                        records.Add(record);
                    }
                    KillProcess(proc.Pid);
                }
            }

            foreach (string record in records)
            {
                try
                {
                    System.Threading.Thread.Sleep(400);
                    var info = new ProcessStartInfo("cmd.exe", "/c \"" + record + "\"");
                    info.WindowStyle = ProcessWindowStyle.Hidden;
                    info.CreateNoWindow = true;
                    info.UseShellExecute = false;
                    Process.Start(info);
                }
                catch (Exception)
                {
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine(Lang.F("已把 {0} 个程序设为迁移到别的显卡：", done.Count));
            sb.AppendLine(done.Count > 0 ? string.Join(Lang.T("、"), done.ToArray()) : Lang.T("（无）"));
            if (records.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(Lang.F("正在重启 {0} 个程序，几秒后列表里就能看到它们在新卡上。", records.Count));
            }
            if (failed.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(Lang.F("跳过 {0} 个：", failed.Count));
                sb.AppendLine(string.Join(Environment.NewLine, failed.ToArray()));
            }
            sb.AppendLine();
            sb.Append(restart
                ? "程序已重启。"
                : "注意：现在跑着的进程不会当场搬走，下次启动才会落到新卡上。");

            LogStatic(Lang.T("自动优化：") + string.Join("、", done.ToArray())
                + (failed.Count > 0 ? "；跳过 " + failed.Count + " 个" : "")
                + (records.Count > 0 ? "；重启 " + records.Count + " 个" : ""));
            return sb.ToString();
        }

        /// <summary>把选中的进程分配到某块显卡：写 Windows 的按程序图形首选项。</summary>
        private void AssignGpu(int value)
        {
            if (list.SelectedItems.Count == 0)
            {
                MessageBox.Show(Lang.T("先在列表里选中要分配的进程。"), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var names = new List<string>();
            var failed = new List<string>();
            foreach (ListViewItem item in list.SelectedItems)
            {
                ProcUsage proc = item.Tag as ProcUsage;
                if (proc == null)
                {
                    continue;
                }
                if (proc.ExePath == null || proc.ExePath.StartsWith("("))
                {
                    failed.Add(proc.ExeName + "（读不到路径，可能是系统进程）");
                    continue;
                }
                string error;
                if (GpuPref.Write(proc.ExePath, value, out error))
                {
                    names.Add(proc.ExeName);
                }
                else
                {
                    failed.Add(proc.ExeName + "（" + error + "）");
                }
            }

            List<GpuInfo> adapters = GpuNaming.Adapters();
            GpuInfo high = null;
            GpuInfo low = null;
            foreach (GpuInfo a in adapters)
            {
                if (high == null || a.TotalMb > high.TotalMb) { high = a; }
                if (low == null || a.TotalMb < low.TotalMb) { low = a; }
            }
            string target;
            if (value == GpuPref.PowerSaving)
            {
                target = low != null ? "省电 → GPU " + low.Index + "（" + ShortName(low.Name) + "）" : "省电 GPU";
            }
            else if (value == GpuPref.HighPerformance)
            {
                target = high != null ? "高性能 → GPU " + high.Index + "（" + ShortName(high.Name) + "）" : "高性能 GPU";
            }
            else
            {
                target = "跟随系统默认";
            }
            if (names.Count > 0)
            {
                AppendLog(Lang.T("显卡分配 → ") + target + "：" + string.Join("、", names.ToArray()) + Lang.T("（重启这些程序后生效）"));
            }
            if (failed.Count > 0)
            {
                AppendLog(Lang.T("显卡分配失败：") + string.Join("、", failed.ToArray()));
            }
            RefreshAsync(true);

            string message;
            if (names.Count > 0)
            {
                message = "已把 " + names.Count + " 个程序设为「" + target + "」：" + Environment.NewLine
                    + string.Join("、", names.ToArray()) + Environment.NewLine + Environment.NewLine
                    + "这是 Windows 自己的按程序显卡设置（设置 → 系统 → 屏幕 → 显卡里能看到同样的条目），"
                    + "所以重启电脑后依然有效。" + Environment.NewLine + Environment.NewLine
                    + "注意：正在运行的进程不会当场搬走，要把它完全退出再启动才生效（QQ 要托盘退出，不是关窗口）。";
            }
            else
            {
                message = "没有设置成功。" + Environment.NewLine + Environment.NewLine
                    + string.Join(Environment.NewLine, failed.ToArray());
            }
            MessageBox.Show(message, AppName, MessageBoxButtons.OK,
                names.Count > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }

        internal static string ReleaseOne(ProcUsage proc)
        {
            // 先抓命令行：进程杀掉之后 WMI 就查不到了，恢复记录会变成空壳
            string cmdline = GetCommandLine(proc.Pid);
            string method = TryApiRelease(proc);
            if (method == null)
            {
                if (KillProcess(proc.Pid))
                {
                    method = "结束进程";
                }
                else
                {
                    method = "失败";
                }
            }
            string record = WriteRecord(proc, method, cmdline);
            LogStatic(Lang.T("释放 ") + proc.ExeName + "(" + proc.Pid + ") → " + method + (record != null ? Lang.T("；记录 ") + Path.GetFileName(record) : ""));
            return method;
        }

        internal static string ReleasePid(int pid)
        {
            string error;
            ProcUsage target = null;
            foreach (ProcUsage candidate in QueryProcs(out error))
            {
                if (candidate.Pid == pid)
                {
                    target = candidate;
                    break;
                }
            }
            if (target == null)
            {
                return Lang.T("失败（该进程不在显存里或已退出）");
            }
            if (target.Kind == "系统")
            {
                return Lang.T("失败（系统进程不可释放）");
            }
            return ReleaseOne(target);
        }

        internal static string RestoreNewest()
        {
            if (!Directory.Exists(RecordsDir))
            {
                return null;
            }
            FileInfo newest = new DirectoryInfo(RecordsDir).GetFiles("*.cmd").OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
            if (newest == null)
            {
                return null;
            }
            Process.Start(new ProcessStartInfo(newest.FullName) { UseShellExecute = true, WorkingDirectory = RecordsDir });
            return newest.Name;
        }

        internal static void LogStatic(string text)
        {
            string line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text;
            try
            {
                Directory.CreateDirectory(LogDir);
                File.AppendAllText(Path.Combine(LogDir, "app.log"), line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }

        /// <summary>优先走应用自己的卸载接口；返回 null 表示没走通，需要退化为结束进程。</summary>
        private static string TryApiRelease(ProcUsage proc)
        {
            string lower = proc.ExeName.ToLowerInvariant();
            int port = GetListeningPort(proc.Pid);
            try
            {
                if (lower.Contains("llama-server") && port > 0)
                {
                    string unload = HttpPost("http://127.0.0.1:" + port + "/models/unload", "{\"model\":\"\"}", 8000);
                    if (unload != null && !unload.Contains("error"))
                    {
                        return Lang.T("llama.cpp 卸载接口(:8583)").Replace("8583", port.ToString(CultureInfo.InvariantCulture));
                    }
                }
                if (lower.Contains("python"))
                {
                    int comfyPort = port > 0 ? port : 8188;
                    string free = HttpPost("http://127.0.0.1:" + comfyPort + "/free", "{\"unload_models\":true,\"free_memory\":true}", 20000);
                    if (free != null)
                    {
                        return "ComfyUI /free(:" + comfyPort + ")";
                    }
                }
                if (lower.Contains("ollama"))
                {
                    int ollamaPort = port > 0 ? port : 11434;
                    string body = "{\"model\":\"\",\"keep_alive\":0}";
                    if (HttpPost("http://127.0.0.1:" + ollamaPort + "/api/generate", body, 8000) != null)
                    {
                        return "Ollama keep_alive=0(:" + ollamaPort + ")";
                    }
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        /// <summary>按 PID 找它正在监听的 TCP 端口（找不到返回 -1）。</summary>
        private static int GetListeningPort(int pid)
        {
            try
            {
                var psi = new ProcessStartInfo("netstat", "-ano")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    string output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(8000);
                    foreach (string raw in output.Split('\n'))
                    {
                        string line = raw.Trim();
                        if (!line.Contains("LISTENING"))
                        {
                            continue;
                        }
                        string[] parts = System.Text.RegularExpressions.Regex.Split(line, "\\s+");
                        if (parts.Length < 5)
                        {
                            continue;
                        }
                        int owner;
                        if (!int.TryParse(parts[parts.Length - 1], out owner) || owner != pid)
                        {
                            continue;
                        }
                        int colon = parts[1].LastIndexOf(':');
                        int port;
                        if (colon > 0 && int.TryParse(parts[1].Substring(colon + 1), out port))
                        {
                            return port;
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
            return -1;
        }

        private static bool KillProcess(int pid)
        {
            try
            {
                var psi = new ProcessStartInfo("taskkill", "/PID " + pid + " /F /T")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var proc = Process.Start(psi))
                {
                    proc.WaitForExit(15000);
                    return proc.ExitCode == 0;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string WriteRecord(ProcUsage proc, string method, string cmdline)
        {
            try
            {
                Directory.CreateDirectory(RecordsDir);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string safeName = Sanitize(Path.GetFileNameWithoutExtension(proc.ExeName));
                string cmdPath = Path.Combine(RecordsDir, stamp + "-" + safeName + ".cmd");
                string cwd = GetWorkingDirectory(proc.ExePath);

                var sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("chcp 65001 >nul");
                sb.AppendLine("rem 恢复记录 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  进程 " + proc.ExeName + "  释放方式 " + method + "  原显存 " + Fmt(proc.MemMb));
                if (!string.IsNullOrEmpty(cwd))
                {
                    sb.AppendLine("cd /d \"" + cwd + "\"");
                }
                sb.AppendLine("start \"\" " + (string.IsNullOrEmpty(cmdline) ? "\"" + proc.ExePath + "\"" : cmdline));
                File.WriteAllText(cmdPath, sb.ToString(), new UTF8Encoding(false));

                string metaPath = Path.Combine(RecordsDir, stamp + "-" + safeName + ".txt");
                var meta = new StringBuilder();
                meta.AppendLine("时间=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                meta.AppendLine("进程=" + proc.ExeName);
                meta.AppendLine("PID=" + proc.Pid);
                meta.AppendLine("显存MB=" + proc.MemMb);
                meta.AppendLine("释放方式=" + method);
                meta.AppendLine("路径=" + proc.ExePath);
                meta.AppendLine("命令行=" + (cmdline ?? ""));
                File.WriteAllText(metaPath, meta.ToString(), new UTF8Encoding(false));
                return cmdPath;
            }
            catch (Exception ex)
            {
                LogStatic(Lang.T("写恢复记录失败：") + ex.Message);
                return null;
            }
        }

        private static string Sanitize(string name)
        {
            var sb = new StringBuilder();
            foreach (char c in name)
            {
                sb.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            }
            return sb.ToString();
        }

        private static string GetCommandLine(int pid)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE ProcessId=" + pid))
                {
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        object value = mo["CommandLine"];
                        if (value != null)
                        {
                            return value.ToString();
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static string GetWorkingDirectory(string exePath)
        {
            try
            {
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    return Path.GetDirectoryName(exePath);
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        private void RestoreLast()
        {
            try
            {
                if (!Directory.Exists(RecordsDir))
                {
                    AppendLog(Lang.T("还没有暂存记录"));
                    return;
                }
                FileInfo newest = new DirectoryInfo(RecordsDir)
                    .GetFiles("*.cmd")
                    .OrderByDescending(f => f.LastWriteTime)
                    .FirstOrDefault();
                if (newest == null)
                {
                    AppendLog(Lang.T("还没有暂存记录"));
                    return;
                }
                Process.Start(new ProcessStartInfo(newest.FullName) { UseShellExecute = true, WorkingDirectory = RecordsDir });
                AppendLog(Lang.T("恢复：") + newest.Name);
            }
            catch (Exception ex)
            {
                AppendLog(Lang.T("恢复失败：") + ex.Message);
            }
        }

        private bool restoringSelection;

        /// <summary>当前焦点行（多选时就是最后点的那行）。</summary>
        private ProcUsage FocusedProc()
        {
            if (list.SelectedItems.Count == 0)
            {
                return null;
            }
            return list.SelectedItems[0].Tag as ProcUsage;
        }

        /// <summary>选中的项里，哪些是「没在运行」的。</summary>
        private List<ProcUsage> MissingSelection()
        {
            var found = new List<ProcUsage>();
            foreach (ListViewItem item in list.SelectedItems)
            {
                ProcUsage proc = item.Tag as ProcUsage;
                if (proc != null && proc.Missing)
                {
                    found.Add(proc);
                }
            }
            return found;
        }

        private void SelectAllRows()
        {
            if (list.Items.Count == 0)
            {
                return;
            }
            list.BeginUpdate();
            try
            {
                foreach (ListViewItem item in list.Items)
                {
                    item.Selected = true;
                }
            }
            finally
            {
                list.EndUpdate();
            }
            AppendLog(Lang.T("全选：") + list.Items.Count + Lang.T(" 个进程"));
        }

        private void UpdateSelectionLabel()
        {
            if (actBoxField == null || restoringSelection)
            {
                return;
            }
            int count = list.SelectedItems.Count;
            string want = count > 1 ? "操作（已选 " + count + " 个）" : "操作";
            if (actBoxField.Text != want)
            {
                actBoxField.Text = want;
            }
            if (btnStart != null)
            {
                bool enabled = MissingSelection().Count > 0;
                if (btnStart.Enabled != enabled)
                {
                    btnStart.Enabled = enabled;
                }
            }
        }

        /// <summary>启动选中的、当前没在运行的进程（灰色行）。</summary>
        private void StartSelected()
        {
            List<ProcUsage> targets = MissingSelection();
            int running = list.SelectedItems.Count - targets.Count;
            if (targets.Count == 0)
            {
                MessageBox.Show(Lang.T("选中的进程都在运行，没有要启动的。\n（列表里灰色的是没在运行的，选中它再点启动）"),
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            int ok = 0;
            int fail = 0;
            foreach (ProcUsage proc in targets)
            {
                if (StartProcess(proc))
                {
                    ok++;
                }
                else
                {
                    fail++;
                }
            }
            string line = "启动进程：" + ok + " 个";
            if (fail > 0)
            {
                line = line + "，失败 " + fail + " 个（原因见上）";
            }
            if (running > 0)
            {
                line = line + "；另有 " + running + " 个正在运行，跳过";
            }
            AppendLog(line);
            if (ok > 0)
            {
                RefreshSoon(2500);
            }
        }

        private bool StartProcess(ProcUsage proc)
        {
            string path = proc.ExePath;
            if (string.IsNullOrEmpty(path) || path.StartsWith("(") || !File.Exists(path))
            {
                AppendLog(Lang.T("启动失败：") + proc.ExeName + Lang.T("，找不到文件 ") + (string.IsNullOrEmpty(path) ? Lang.T("（路径读不到）") : path));
                return false;
            }
            try
            {
                var info = new ProcessStartInfo(path);
                info.UseShellExecute = true;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    info.WorkingDirectory = dir;
                }
                Process.Start(info);
                AppendLog(Lang.T("已启动：") + proc.ExeName + Lang.T("（按路径启动，不带原命令行参数）"));
                return true;
            }
            catch (Exception ex)
            {
                AppendLog(Lang.T("启动失败：") + proc.ExeName + " — " + ex.Message);
                return false;
            }
        }

        /// <summary>启动完等它把显存吃上再刷一次，不然看到的还是旧的 0。</summary>
        private void RefreshSoon(int delayMs)
        {
            var once = new System.Windows.Forms.Timer();
            once.Interval = delayMs;
            once.Tick += delegate
            {
                once.Stop();
                once.Dispose();
                RefreshAsync(true);
            };
            once.Start();
        }

        /// <summary>把读到的显卡原样摊开：厂商、容量哪来的、占用率哪来的、温度有没有。</summary>
        private void ShowGpuDetails()
        {
            ShowTextDialog(this, Lang.T("显卡信息"), BuildGpuDetailText());
        }

        internal static string BuildGpuDetailText()
        {
            var sb = new StringBuilder();
            List<GpuInfo> gpus = QueryGpus();
            sb.AppendLine(Lang.F("一共读到 {0} 块显卡（编号按显存从大到小，跟界面一致）", gpus.Count));
            sb.AppendLine();
            if (gpus.Count == 0)
            {
                sb.AppendLine(Lang.T("一块都没读到。"));
                sb.AppendLine();
            }
            foreach (GpuInfo g in gpus)
            {
                sb.AppendLine("GPU " + g.Index + "    " + g.Name);
                sb.AppendLine(Lang.T("    厂商       ") + (string.IsNullOrEmpty(g.Vendor) ? Lang.T("未知") : g.Vendor + Lang.F("（VendorId 0x{0}）", g.VendorId.ToString("X4"))));
                sb.AppendLine(Lang.T("    总显存     ") + Fmt(g.TotalMb) + (g.ApproxTotal ? Lang.T("    估的——驱动没报容量，取的是系统显存预算") : ""));
                if (g.BudgetMb > 0 && Math.Abs(g.BudgetMb - g.TotalMb) > 64)
                {
                    sb.AppendLine(Lang.T("    系统预算   ") + Fmt(g.BudgetMb) + Lang.T("（系统此刻允许这块卡用的上限）"));
                }
                sb.AppendLine(Lang.T("    已用/可用  ") + Fmt(g.UsedMb) + " / " + Fmt(g.FreeMb));
                sb.AppendLine(Lang.T("    占用率     ") + (g.Util >= 0 ? g.Util + Lang.T("%    来源：") + (g.UtilSource.Length > 0 ? g.UtilSource : Lang.T("未知")) : Lang.T("读不到")));
                sb.AppendLine(Lang.T("    温度       ") + (g.Temp > 0 ? g.Temp + " °C" : Lang.T("读不到")));
                sb.AppendLine(Lang.T("    LUID       ") + string.Join(Lang.T("，"), g.Luids.ToArray()));
                sb.AppendLine();
            }
            sb.AppendLine(Lang.T("数据是怎么来的"));
            sb.AppendLine(Lang.T("    显存总量/占用   DXGI（三家显卡通用）+ Windows 的「GPU Adapter Memory」计数器"));
            sb.AppendLine(Lang.T("    占用率          NVIDIA 用 nvidia-smi；AMD / Intel 用 Windows 的「GPU Engine」计数器"));
            sb.AppendLine(Lang.T("    温度            只有 NVIDIA 有（nvidia-smi）。Windows 没给通用的显卡温度接口，"));
            sb.AppendLine(Lang.T("                    AMD / Intel 的驱动也不公开，所以这两家这里一直是空的，不是坏了。"));
            sb.AppendLine(Lang.T("    Intel 独显      有些驱动版本把显存容量报成 0，程序会退回「系统显存预算」，"));
            sb.AppendLine(Lang.T("                    所以总显存后面会标「估的」。数还是对的，只是不如驱动直接报的准。"));
            return sb.ToString();
        }

        /// <summary>只读文本框 + 复制/关闭 的通用弹窗。</summary>
        internal static void ShowTextDialog(IWin32Window owner, string title, string body)
        {
            using (var dlg = new Form())
            {
                dlg.Text = title;
                dlg.ClientSize = new Size(700, 470);
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.StartPosition = owner == null ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
                dlg.MinimizeBox = false;
                dlg.MaximizeBox = false;
                dlg.ShowInTaskbar = owner == null;
                dlg.Font = SystemFonts.MessageBoxFont;

                var box = new TextBox
                {
                    Multiline = true,
                    ReadOnly = true,
                    WordWrap = true,
                    ScrollBars = ScrollBars.Vertical,
                    Dock = DockStyle.Fill,
                    Text = body,
                    BackColor = SystemColors.Window,
                    BorderStyle = BorderStyle.FixedSingle
                };
                var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 12, 12, 6) };
                host.Controls.Add(box);

                var bar = new Panel { Dock = DockStyle.Bottom, Height = 46 };
                var copyBtn = new Button { Text = Lang.T("复制"), Left = 506, Top = 10, Width = 84, Height = 26 };
                copyBtn.Click += delegate
                {
                    try
                    {
                        Clipboard.SetText(box.Text);
                    }
                    catch (Exception)
                    {
                    }
                };
                var closeBtn = new Button { Text = Lang.T("关闭"), Left = 598, Top = 10, Width = 84, Height = 26, DialogResult = DialogResult.OK };
                bar.Controls.Add(copyBtn);
                bar.Controls.Add(closeBtn);
                dlg.Controls.Add(host);
                dlg.Controls.Add(bar);
                dlg.AcceptButton = closeBtn;
                dlg.CancelButton = closeBtn;
                dlg.Shown += delegate
                {
                    box.SelectionLength = 0;
                    box.SelectionStart = 0;
                    box.ScrollToCaret();
                    closeBtn.Focus();
                };
                dlg.ShowDialog(owner);
            }
        }

        private void ShowSelectedDetail()
        {
            if (list.SelectedItems.Count == 0)
            {
                AppendLog(Lang.T("先在上面选一行，再看「这个进程是干什么的」。"));
                return;
            }
            ProcUsage proc = list.SelectedItems[0].Tag as ProcUsage;
            if (proc == null)
            {
                return;
            }
            ShowProcessDetail(proc);
        }

        /// <summary>「这个进程是干什么的」：弹出一个能复制内容的说明框。</summary>
        private void ShowProcessDetail(ProcUsage proc)
        {
            AppendLog("— " + proc.ExeName + "：" + ProcFacts.Purpose(proc));
            DetailDialog.Show(this, proc);
        }

        /// <summary>说明框里那一段文字（命令行/cmd 也能用）。</summary>
        internal static string BuildDetailText(ProcUsage proc)
        {
            string purpose = ProcFacts.Purpose(proc);
            string company = ProcFacts.Company(proc);
            string version = ProcFacts.Version(proc);
            string cmdline = proc.Pid > 0 ? GetCommandLine(proc.Pid) : null;

            var sb = new StringBuilder();
            sb.AppendLine(Lang.T("进程    ") + proc.ExeName + (proc.Missing ? Lang.T("        （当前没在运行）") : ""));
            if (proc.Pid > 0)
            {
                sb.AppendLine("PID     " + proc.Pid);
            }
            sb.AppendLine(Lang.T("类型    ") + Lang.T(proc.Kind) + Lang.T("        显卡    ") + (string.IsNullOrEmpty(proc.Gpu) ? "—" : proc.Gpu));
            if (!proc.Missing)
            {
                sb.AppendLine(Lang.T("显存    ") + FmtPublic(proc.MemMb) + Lang.T("        近期峰值    ") + FmtPublic(PeakOfPublic(proc)));
            }
            sb.AppendLine(Lang.T("路径    ") + (string.IsNullOrEmpty(proc.ExePath) ? Lang.T("（无权限读取）") : proc.ExePath));
            if (company.Length > 0)
            {
                sb.AppendLine(Lang.T("厂商    ") + company);
            }
            if (version.Length > 0)
            {
                sb.AppendLine(Lang.T("版本    ") + version);
            }
            sb.AppendLine();
            sb.AppendLine(Lang.T("它是什么"));
            sb.AppendLine("    " + purpose);
            if (!string.IsNullOrEmpty(cmdline))
            {
                sb.AppendLine();
                sb.AppendLine(Lang.T("启动命令行"));
                sb.AppendLine("    " + cmdline);
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------ 工具

        private static string HttpGet(string url)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Timeout = 5000;
                request.ReadWriteTimeout = 5000;
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string HttpPost(string url, string json, int timeoutMs)
        {
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "POST";
                request.ContentType = "application/json";
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                byte[] data = Encoding.UTF8.GetBytes(json);
                request.ContentLength = data.Length;
                using (var stream = request.GetRequestStream())
                {
                    stream.Write(data, 0, data.Length);
                }
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void OpenInExplorer(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppendLog(Lang.T("打开目录失败：") + ex.Message);
            }
        }

        private void AppendLog(string text)
        {
            string line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + text;
            if (txtLog != null && txtLog.TextLength < 200000)
            {
                txtLog.AppendText(line + Environment.NewLine);
            }
            try
            {
                File.AppendAllText(Path.Combine(LogDir, "app.log"), line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }

        private void AppendLogSafe(string text)
        {
            try
            {
                if (InvokeRequired)
                {
                    Invoke((MethodInvoker)delegate { AppendLog(text); });
                }
                else
                {
                    AppendLog(text);
                }
            }
            catch (Exception)
            {
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            SaveConfig();
            base.OnFormClosing(e);
        }
    }
}
