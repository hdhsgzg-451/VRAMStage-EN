// Lang.cs —— 界面语言（中文 / English）
//
// 设计要点：
//   1. 代码里所有用户可见的字符串仍然用中文原文写在原处，外面套一层 Lang.T("…")。
//      这样源码读起来还是中文，翻译只发生在 Lang.Table.cs 那张表里。
//   2. Lang.T 查不到就原样返回中文 —— 漏翻不会崩，也不会出现空字符串。
//   3. 动态拼接的句子用 Lang.F("模板 {0}", 值) ；模板同样查表。
//   4. 语言存在 config.ini 的 lang=zh|en，启动时 Program.Main 先读它，
//      所以命令行模式（--list 等）也跟界面同一个语言。
//   5. 切换语言要重启程序（WinForms 里原地重建整个界面风险大于收益），
//      切换处会问一句"现在重启吗"。
//
// 注意：程序内部当"身份标识"用的中文字符串（进程类型 "系统"/"图形"、
// 内置视图名 "清场白名单"、ReleasePid 的返回 "失败…" 等）不能套 Lang.T，
// 它们要参与比较。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace VRAMStage
{
    internal static class Lang
    {
        internal const string ConfigKey = "lang";

        private static bool isEn;
        private static Dictionary<string, string> table;

        /// <summary>true = 英文界面。</summary>
        internal static bool IsEn
        {
            get { return isEn; }
        }

        /// <summary>写进 config.ini 的值："zh" / "en"。</summary>
        internal static string Code
        {
            get { return isEn ? "en" : "zh"; }
        }

        /// <summary>界面语言的名字（永远用该语言自己的写法，方便在英文界面里切回中文）。</summary>
        internal static string DisplayName
        {
            get { return isEn ? "English" : "中文"; }
        }

        /// <summary>建词典 + 按语言码切换。Program.Main 一开始就调用。</summary>
        internal static void Init(string code)
        {
            if (table == null)
            {
                Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.Ordinal);
                try
                {
                    LangTable.Fill(d);
                }
                catch (Exception)
                {
                }
                table = d;
            }
            Set(code);
        }

        internal static void Set(string code)
        {
            isEn = string.Equals(code, "en", StringComparison.OrdinalIgnoreCase)
                || string.Equals(code, "english", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>翻译一个中文原文。英文模式下查表，查不到返回原文。</summary>
        internal static string T(string zh)
        {
            if (zh == null)
            {
                return "";
            }
            if (!isEn || table == null || table.Count == 0)
            {
                return zh;
            }
            string v;
            if (table.TryGetValue(zh, out v) && !string.IsNullOrEmpty(v))
            {
                return v;
            }
            return zh;
        }

        /// <summary>模板 + 参数：Lang.F("共 {0} 个", n)。模板本身也是查表翻译的。</summary>
        internal static string F(string zh, params object[] args)
        {
            string t = T(zh);
            if (args == null || args.Length == 0)
            {
                return t;
            }
            try
            {
                return string.Format(CultureInfo.InvariantCulture, t, args);
            }
            catch (FormatException)
            {
                return t;
            }
        }

        /// <summary>从程序目录的 config.ini 里读 lang= 那一行（读不到就按中文）。</summary>
        internal static string ReadFromConfig(string baseDir)
        {
            try
            {
                string path = Path.Combine(baseDir, "config.ini");
                if (!File.Exists(path))
                {
                    return "zh";
                }
                string[] lines = File.ReadAllLines(path);
                foreach (string raw in lines)
                {
                    string line = raw == null ? "" : raw.Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                    {
                        continue;
                    }
                    if (string.Equals(line.Substring(0, eq).Trim(), ConfigKey, StringComparison.OrdinalIgnoreCase))
                    {
                        return line.Substring(eq + 1).Trim();
                    }
                }
            }
            catch (Exception)
            {
            }
            return "zh";
        }
    }
}
