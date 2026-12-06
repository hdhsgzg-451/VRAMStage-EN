# VRAMStage · VRAM Scheduler

> See what every GPU and every process is holding. Free it when you need the room, bring it back with one click.
> Windows 10/11, a single portable exe, no installer, no registry writes.

**中文版（Chinese version）: [VRAMStage](https://github.com/hdhsgzg-451/VRAMStage) — same exe, Chinese UI and Chinese manual.**

---

## What it is

A small tool for looking at and managing VRAM, written for the case where "local LLM / image generation / game" is always a few hundred MB short.

- **Whole-card VRAM**: total / used / free / utilization / temperature, refreshed once a second, with a switch for which card you watch.
- **Per-process VRAM**: read from the Windows performance counter `GPU Process Memory`, so graphics programs report real numbers without going through nvidia-smi.
- **Release VRAM**: one process or all at once. It calls the program's own unload endpoint first (e.g. llama.cpp `/models/unload`) and only ends the process when no such endpoint exists — and always asks once before doing that.
- **One-click restore**: every release writes a `.cmd` restore command (original command line and working directory included); "Restore last" runs it.
- **Sweep**: close browsers and chat apps before you start working; whitelist and critical system processes are left alone.
- **Custom lists**: group processes you care about ("AI tools", "Games") instead of scrolling the process table.
- **Auto-optimize / GPU assignment**: push light apps to the iGPU and keep the discrete card for models. It writes Windows' own per-app graphics preference, which survives a reboot.
- **Bilingual**: one exe, switch between Chinese and English in Settings; command-line output follows the same setting.

## What it does not do (said up front)

"Move the contents of VRAM to disk and move them back unchanged" **does not exist** on Windows: CUDA has no such interface, and NVIDIA does not hand ordinary processes a VRAM snapshot. So "staging" here means:

- **release** = let the program unload its models, or end the process;
- **restore** = load again (measured 5–15 s), not a bit-exact snapshot.

Any tool claiming bit-exact restore is either using a vendor-internal interface or selling you a story.

## Quick start

1. Download [release/VRAMStage.exe](release/VRAMStage.exe) and double-click it. Nothing to install.
2. Read "Free" at the top; sort the process table by VRAM to find the big consumers.
3. Select one → **Release selected** → confirm. Free VRAM goes up.
4. To bring it back → **Restore last**.

Full illustrated manual: [VRAMStage 使用教程-EN.pdf](VRAMStage%20使用教程-EN.pdf) (37 pages, 17 screenshots from a real machine).
Short text version: [QUICKSTART-EN.txt](QUICKSTART-EN.txt).

## Command line

```
VRAMStage.exe --list                list processes with their VRAM
VRAMStage.exe --plan                compute an optimization plan, change nothing
VRAMStage.exe --release <pid>       release one process
VRAMStage.exe --restore             restore the most recent release
VRAMStage.exe --sweep               close non-essential programs
```

16 switches in total; all documented in the manual, chapter 13.

## Build from source

No Visual Studio, no .NET SDK — only the C# compiler that ships with Windows (.NET Framework 4.x):

```bat
Build.cmd
```

which is:

```
csc.exe /target:winexe /platform:anycpu /optimize+ /win32icon:app.ico ^
  /out:VRAMStage.exe /r:System.dll /r:System.Core.dll ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll ^
  VRAMStage.cs Lang.cs LangTable.cs
```

The code is deliberately **C# 5** (no string interpolation, no `?.`) so the in-box compiler can build it.

| File | Role |
|---|---|
| `VRAMStage.cs` | all UI and logic (about 7,600 lines, one file) |
| `Lang.cs` | language runtime: `Lang.T("中文")` / `Lang.F("…{0}…", x)` |
| `LangTable.cs` | 663 generated Chinese→English entries (do not hand-edit) |
| `app.ico` | icon |

## Language

- Bottom right of **Settings** → **Language:**, or the **View → Language** menu.
- The app then asks once whether to restart; the choice is saved to `lang=` in `config.ini`, so a later start also picks it up.
- A missing translation falls back to the Chinese source string — never a blank label or a raw key.

## Files it creates at runtime

All next to the exe; deleting them is safe (they are regenerated):

```
config.ini      settings      groups.ini     custom lists
pins.ini        GPU pins      whitelist.ini  sweep whitelist
logs\           logs          staging\       restore commands (.cmd) and records
```

## Known limits

- Temperature and utilization are NVIDIA-only (via nvidia-smi); AMD and Intel go through DXGI and report VRAM only.
- MessageBox buttons ("OK"/"Cancel") follow the OS language; the app cannot change them.
- The first refresh is slow (2–5 s) because of this machine's performance counters; afterwards it is one second.
- Windows 10/11 64-bit only.

## License

MIT, see [LICENSE](LICENSE).
