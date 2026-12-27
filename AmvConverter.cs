// AMV 转码器 — 老式 MP4 播放器专用 (C# 5 / .NET Framework 4.x WinForms)
// 编译: 用同目录 build.ps1；等价于
//   csc.exe /target:winexe /platform:anycpu /optimize+ /codepage:65001 /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /resource:<ffmpeg.exe路径>,ffmpeg.exe /out:AMVConverter.exe AmvConverter.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace AmvConverter
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--convert")
            {
                return RunCli(args);
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        private static string cachedFfmpeg;

        private static void ExtractTo(Stream s, string path)
        {
            if (s.CanSeek) s.Position = 0;
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write)) { s.CopyTo(fs); }
        }

        /// <summary>找到可用的 ffmpeg：环境变量 → exe 同目录 → 释放内嵌的 ffmpeg.exe。</summary>
        public static string EnsureFfmpeg()
        {
            if (cachedFfmpeg != null) return cachedFfmpeg;
            string env = Environment.GetEnvironmentVariable("AMV_CONVERTER_FFMPEG");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) { cachedFfmpeg = env; return env; }
            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string beside = Path.Combine(exeDir, "ffmpeg.exe");
            if (File.Exists(beside)) { cachedFfmpeg = beside; return beside; }

            string resName = null;
            Assembly asm = Assembly.GetExecutingAssembly();
            foreach (string n in asm.GetManifestResourceNames())
            {
                if (n.EndsWith("ffmpeg.exe", StringComparison.OrdinalIgnoreCase)) { resName = n; break; }
            }
            if (resName == null) throw new Exception("程序内没有内嵌 ffmpeg.exe。请使用完整版 exe，或把 ffmpeg.exe 放在本程序同目录。");

            string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AMVConverter");
            string path = Path.Combine(baseDir, "ffmpeg.exe");
            using (Stream s = asm.GetManifestResourceStream(resName))
            {
                bool ready = false;
                try
                {
                    Directory.CreateDirectory(baseDir);
                    if (File.Exists(path) && new FileInfo(path).Length == s.Length) ready = true;
                    else { if (File.Exists(path)) File.Delete(path); ExtractTo(s, path); ready = true; }
                }
                catch { ready = false; }
                if (!ready)
                {
                    // 目录不可写，或另一个实例正占用着 ffmpeg.exe → 释放到本进程专属的临时文件
                    path = Path.Combine(Path.GetTempPath(), "AMVConverter", "ffmpeg_" + Process.GetCurrentProcess().Id.ToString() + ".exe");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    ExtractTo(s, path);
                }
            }
            cachedFfmpeg = path;
            return path;
        }

        private static int RunCli(string[] args)
        {
            // --convert <input> <outdir> <split 0|1> <seconds> <presetIndex> [keep 0|1] [reportFile] [audio.m4a|audio.mp4|-]
            string report = (args.Length > 7) ? args[7] : null;
            try
            {
                if (args.Length < 6) throw new Exception("usage: --convert <input> <outdir> <split 0|1> <seconds> <presetIndex> [keep 0|1] [reportFile] [audio.m4a|audio.mp4|-]");
                ConvertJob job = new ConvertJob();
                job.InputPath = args[1];
                job.OutputDir = args[2];
                job.Split = args[3] == "1";
                job.SegmentSeconds = int.Parse(args[4], CultureInfo.InvariantCulture);
                job.Preset = Preset.All[int.Parse(args[5], CultureInfo.InvariantCulture)];
                job.KeepIntermediate = args.Length > 6 && args[6] == "1";
                if (args.Length > 8 && args[8] != "-" && args[8].Length > 0) job.AudioPath = args[8];
                StringBuilder sb = new StringBuilder();
                job.OnLog += delegate(string line) { lock (sb) { sb.AppendLine(line); } };
                try { job.Run(); }
                catch (Exception ex)
                {
                    lock (sb) { sb.AppendLine("ERROR: " + ex.Message); sb.AppendLine(ex.ToString()); }
                    if (report != null) File.WriteAllText(report, sb.ToString(), new UTF8Encoding(false));
                    return 1;
                }
                if (report != null) File.WriteAllText(report, sb.ToString(), new UTF8Encoding(false));
                return 0;
            }
            catch (Exception ex)
            {
                if (report != null) { try { File.WriteAllText(report, "ERROR: " + ex.ToString(), new UTF8Encoding(false)); } catch { } }
                return 1;
            }
        }
    }

    internal sealed class Preset
    {
        public string Name;
        public int Width;
        public int Height;
        public int Q;

        public static readonly Preset[] All = new Preset[]
        {
            new Preset { Name = "设备标准 · 320×240 · 15 fps（默认，已实测可播）", Width = 320, Height = 240, Q = 8 },
            new Preset { Name = "省空间 · 320×240 · 15 fps · 压缩更强（画质略低）", Width = 320, Height = 240, Q = 14 },
            new Preset { Name = "更清晰 · 320×240 · 15 fps · 文件更大", Width = 320, Height = 240, Q = 4 },
            new Preset { Name = "小尺寸 · 160×120 · 15 fps（未在本机实测）", Width = 160, Height = 120, Q = 8 }
        };
    }

    internal sealed class AppSettings
    {
        public string DefaultOutputDir = "";
        public bool Split = true;
        public int SegmentSeconds = 600;
        public int PresetIndex = 0;
        public bool KeepIntermediate = false;

        private static string FilePath
        {
            // 便携式设置：存在 exe 旁边（拷走文件夹即可带走设置）；目录不可写时退回 Roaming
            get
            {
                try
                {
                    string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
                    if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir)) return Path.Combine(exeDir, "settings.ini");
                }
                catch { }
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AMVConverter", "settings.ini");
            }
        }

        public static AppSettings Load()
        {
            AppSettings s = new AppSettings();
            try
            {
                if (File.Exists(FilePath))
                {
                    foreach (string line in File.ReadAllLines(FilePath, Encoding.UTF8))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i).Trim();
                        string v = line.Substring(i + 1).Trim();
                        if (k == "DefaultOutputDir") s.DefaultOutputDir = v;
                        else if (k == "Split") s.Split = v == "1";
                        else if (k == "SegmentSeconds") { int n; if (int.TryParse(v, out n) && n >= 10 && n <= 36000) s.SegmentSeconds = n; }
                        else if (k == "PresetIndex") { int n; if (int.TryParse(v, out n) && n >= 0 && n < Preset.All.Length) s.PresetIndex = n; }
                        else if (k == "KeepIntermediate") s.KeepIntermediate = v == "1";
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                List<string> lines = new List<string>();
                lines.Add("DefaultOutputDir=" + DefaultOutputDir);
                lines.Add("Split=" + (Split ? "1" : "0"));
                lines.Add("SegmentSeconds=" + SegmentSeconds.ToString(CultureInfo.InvariantCulture));
                lines.Add("PresetIndex=" + PresetIndex.ToString(CultureInfo.InvariantCulture));
                lines.Add("KeepIntermediate=" + (KeepIntermediate ? "1" : "0"));
                File.WriteAllLines(FilePath, lines.ToArray(), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    /// <summary>核心转换引擎：与手工验证成功的流程完全一致。</summary>
    internal sealed class ConvertJob
    {
        public string InputPath;
        public string OutputDir;
        public bool Split;
        public int SegmentSeconds;
        public Preset Preset;
        public bool KeepIntermediate;
        public string AudioPath;

        public event Action<string> OnLog;
        public event Action<int> OnProgress;

        private const int Fps = 15;
        private const int SampleRate = 22050;
        private const int BlockSize = 1470; // 22050 / 15

        private volatile bool cancelRequested;
        private Process current;
        private readonly object procLock = new object();
        private double totalSeconds;
        private double audioSeconds;

        public double TotalSeconds { get { return totalSeconds; } }

        public void Cancel()
        {
            cancelRequested = true;
            lock (procLock)
            {
                try { if (current != null && !current.HasExited) current.Kill(); } catch { }
            }
        }

        private void Log(string s) { Action<string> h = OnLog; if (h != null) h(s); }

        private void Report(double frac)
        {
            if (frac < 0) frac = 0; if (frac > 1) frac = 1;
            int p = (int)Math.Round(frac * 100);
            Action<int> h = OnProgress; if (h != null) h(p);
        }

        private static string Q(string s)
        {
            if (s == null) return "\"\"";
            if (s.Length > 0 && s.IndexOfAny(new char[] { ' ', '\t', '\n', '\v', '"' }) < 0) return s;
            StringBuilder sb = new StringBuilder();
            sb.Append('"');
            int bs = 0;
            foreach (char c in s)
            {
                if (c == '\\') bs++;
                else if (c == '"') { sb.Append('\\', bs * 2 + 1); sb.Append('"'); bs = 0; }
                else { if (bs > 0) { sb.Append('\\', bs); bs = 0; } sb.Append(c); }
            }
            if (bs > 0) sb.Append('\\', bs * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private static string FormatTime(double sec)
        {
            return TimeSpan.FromSeconds(sec).ToString(@"hh\:mm\:ss");
        }

        private static string FormatMB(string path)
        {
            try { return (new FileInfo(path).Length / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture); }
            catch { return "?"; }
        }

        /// <summary>只读地运行 ffmpeg -i，用来读取流信息（不完整解码，也不写任何文件）。</summary>
        private static string RunProbe(string ffmpeg, string path)
        {
            ProcessStartInfo psi = new ProcessStartInfo(ffmpeg, "-hide_banner -nostdin -i " + Q(path));
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardError = true;
            psi.RedirectStandardOutput = true;
            using (Process p = Process.Start(psi))
            {
                string err = p.StandardError.ReadToEnd();
                string so = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return err + "\n" + so;
            }
        }

        private static double ParseDuration(string all)
        {
            Match m = Regex.Match(all, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
            if (!m.Success) return -1;
            return int.Parse(m.Groups[1].Value) * 3600.0 + int.Parse(m.Groups[2].Value) * 60.0 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        }

        internal static bool IsSupportedAudioPath(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".m4a" || ext == ".mp4";
        }

        /// <summary>.avi / .mkv 只有在没有画面、只有音频轨时，才允许作为外部音频放进音频轨。</summary>
        internal static bool IsAudioOnlyContainerPath(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".avi" || ext == ".mkv";
        }

        /// <summary>判断文件里有没有画面流、有没有音频流（给界面提前提示用；真正的校验仍在 Probe 里）。</summary>
        internal static void GetStreamPresence(string ffmpeg, string path, out bool hasVideo, out bool hasAudio)
        {
            string all = RunProbe(ffmpeg, path);
            hasVideo = Regex.IsMatch(all, @"Stream #0:\d+[^\r\n]*Video:");
            hasAudio = Regex.IsMatch(all, @"Stream #0:\d+[^\r\n]*Audio:");
        }

        internal static bool HasAudioStream(string ffmpeg, string path)
        {
            bool hasVideo, hasAudio;
            GetStreamPresence(ffmpeg, path, out hasVideo, out hasAudio);
            return hasAudio;
        }

        private void Probe(string ffmpeg)
        {
            string all = RunProbe(ffmpeg, InputPath);
            double d = ParseDuration(all);
            if (d < 0) throw new Exception("无法读取视频信息：文件可能损坏，或不是有效的视频文件。");
            totalSeconds = d;
            if (totalSeconds <= 0) throw new Exception("无法获取有效时长。");
            bool hasVideoStream = Regex.IsMatch(all, @"Stream #0:\d+[^\r\n]*Video:");
            bool embedded = Regex.IsMatch(all, @"Stream #0:\d+[^\r\n]*Audio:");
            if (!hasVideoStream && embedded)
                throw new Exception("源文件只有音频轨、没有画面。请在界面中把它添加到「音频文件」栏，再选择一个带画面的源视频（命令行不能交互询问）。");
            if (!hasVideoStream) throw new Exception("输入文件中没有视频流。");
            Log("源文件：" + Path.GetFileName(InputPath));
            Log("时长：" + FormatTime(totalSeconds) + "（" + totalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " 秒）");

            if (!string.IsNullOrEmpty(AudioPath))
            {
                if (!File.Exists(AudioPath)) throw new Exception("找不到音频文件：" + AudioPath);
                if (!IsSupportedAudioPath(AudioPath) && !IsAudioOnlyContainerPath(AudioPath))
                    throw new Exception("外部音频只支持 .m4a / .mp4 文件，或没有画面只有音频轨的 .avi / .mkv 文件。当前文件：" + Path.GetFileName(AudioPath));
                string aall = RunProbe(ffmpeg, AudioPath);
                bool aHasAudio = Regex.IsMatch(aall, @"Stream #0:\d+[^\r\n]*Audio:");
                bool aHasVideo = Regex.IsMatch(aall, @"Stream #0:\d+[^\r\n]*Video:");
                if (!aHasAudio) throw new Exception("指定的音频文件里没有音频流：" + AudioPath);
                if (IsAudioOnlyContainerPath(AudioPath) && aHasVideo)
                    throw new Exception("外部音频 " + Path.GetFileName(AudioPath) + " 里带有画面，不能放进音频轨。只有没有画面、只有音频轨的 .avi / .mkv 才能作为外部音频使用。");
                double ad = ParseDuration(aall);
                audioSeconds = ad > 0 ? ad : 0;
                Log("音频来源：外部音频 " + Path.GetFileName(AudioPath) + (audioSeconds > 0 ? "（" + audioSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " 秒）" : ""));
                if (audioSeconds > 0 && audioSeconds < totalSeconds - 0.5)
                    Log(string.Format(CultureInfo.InvariantCulture, "提示：外部音频比视频短 {0:0.0} 秒，缺少的部分会用静音补齐。", totalSeconds - audioSeconds));
                else if (audioSeconds > totalSeconds + 0.5)
                    Log(string.Format(CultureInfo.InvariantCulture, "提示：外部音频比视频长 {0:0.0} 秒，超出视频时长的部分会被裁掉。", audioSeconds - totalSeconds));
                if (embedded) Log("（源视频自带的音轨将被外部音频替代。）");
            }
            else if (embedded)
            {
                Log("音频来源：源视频自带的音频轨。");
            }
            else
            {
                throw new Exception("源视频没有音频轨。请在「音频文件」处选择一个 .m4a / .mp4 音频文件（或纯音频 .mkv / .avi）后再开始转换。");
            }
        }

        private string VideoFilter()
        {
            return string.Format(CultureInfo.InvariantCulture,
                "fps={0},scale={1}:{2}:force_original_aspect_ratio=decrease:flags=lanczos,pad={1}:{2}:(ow-iw)/2:(oh-ih)/2:black,setsar=1",
                Fps, Preset.Width, Preset.Height);
        }

        /// <summary>运行一次 ffmpeg 并把 -progress 输出换算为整体进度。</summary>
        private void RunFfmpeg(string ffmpeg, string arguments, double totalForProgress, double baseFrac, double spanFrac)
        {
            if (cancelRequested) throw new OperationCanceledException();
            ProcessStartInfo psi = new ProcessStartInfo(ffmpeg, "-hide_banner -nostdin -v error -y -nostats -progress pipe:1 " + arguments);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            StringBuilder errBuf = new StringBuilder();
            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    string line = e.Data.Trim();
                    if (line.StartsWith("out_time_us=") || line.StartsWith("out_time_ms="))
                    {
                        long us;
                        if (long.TryParse(line.Substring(line.IndexOf('=') + 1), out us) && us > 0 && totalForProgress > 0)
                        {
                            double t = us / 1000000.0;
                            double f = t / totalForProgress; if (f > 1) f = 1;
                            Report(baseFrac + spanFrac * f);
                        }
                    }
                };
                p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null) { lock (errBuf) errBuf.AppendLine(e.Data); }
                };
                lock (procLock) { current = p; }
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                p.WaitForExit(); // 让异步输出读完
                lock (procLock) { current = null; }
                if (cancelRequested) throw new OperationCanceledException();
                if (p.ExitCode != 0)
                {
                    string msg;
                    lock (errBuf) msg = errBuf.ToString().Trim();
                    if (msg.Length > 1500) msg = msg.Substring(msg.Length - 1500);
                    throw new Exception("FFmpeg 返回错误码 " + p.ExitCode + "。\n" + msg);
                }
            }
        }

        public void Run()
        {
            cancelRequested = false;
            if (!File.Exists(InputPath)) throw new Exception("找不到输入文件：" + InputPath);
            string ffmpeg = Program.EnsureFfmpeg();
            Probe(ffmpeg);
            Directory.CreateDirectory(OutputDir);
            Log("FFmpeg：" + ffmpeg);
            if (Split) RunSplit(ffmpeg); else RunSingle(ffmpeg);
            Report(1.0);
        }

        private void RunSingle(string ffmpeg)
        {
            string baseName = Path.GetFileNameWithoutExtension(InputPath);
            string outPath = Path.Combine(OutputDir, baseName + ".amv");
            Log("──────── 输出设置 ────────");
            Log(string.Format("不分段 → 单个文件：{0}", Path.GetFileName(outPath)));
            Log(string.Format("视频：AMV 编码 · {0}×{1} · {2} fps · 画质 q={3}；音频：IMA ADPCM {4} Hz 单声道；容器 .amv", Preset.Width, Preset.Height, Fps, Preset.Q, SampleRate));
            string extraIn = "";
            string map = "-map 0:v:0 -map 0:a:0";
            string af = "";
            if (!string.IsNullOrEmpty(AudioPath))
            {
                extraIn = " -i " + Q(AudioPath);
                map = "-map 0:v:0 -map 1:a:0";
                // 以视频时长为准：音频短了用 apad 补足到视频时长，长了用 -t 截断（不用 -shortest，AMV 复用器下不可靠）
                af = string.Format(CultureInfo.InvariantCulture, " -af apad=whole_dur={0} -t {0}", totalSeconds.ToString("R", CultureInfo.InvariantCulture));
            }
            string args = string.Format(CultureInfo.InvariantCulture,
                "-i {0}{1} {2} -vf {3}{4} -c:v amv -q:v {5} -pix_fmt yuvj420p -c:a adpcm_ima_amv -block_size {6} -ar {7} -ac 1 -f amv {8}",
                Q(InputPath), extraIn, map, Q(VideoFilter()), af, Preset.Q, BlockSize, SampleRate, Q(outPath));
            try
            {
                RunFfmpeg(ffmpeg, args, totalSeconds, 0.0, 1.0);
            }
            catch
            {
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                throw;
            }
            Log(string.Format("  → {0}  （{1} MB）", Path.GetFileName(outPath), FormatMB(outPath)));
            Log("全部完成 ✔");
        }

        private void RunSplit(string ffmpeg)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string tmp = Path.Combine(OutputDir, "_avi_tmp_" + stamp);
            Directory.CreateDirectory(tmp);
            List<string> produced = new List<string>();
            string curOut = null;
            try
            {
                string extraIn = "";
                string map = "-map 0:v:0 -map 0:a:0";
                string af = "";
                if (!string.IsNullOrEmpty(AudioPath))
                {
                    extraIn = " -i " + Q(AudioPath);
                    map = "-map 0:v:0 -map 1:a:0";
                    af = string.Format(CultureInfo.InvariantCulture, " -af apad=whole_dur={0} -t {0}", totalSeconds.ToString("R", CultureInfo.InvariantCulture));
                }
                string args1 = string.Format(CultureInfo.InvariantCulture,
                    "-i {0}{1} {2} -vf {3}{4} -c:v mjpeg -q:v 3 -pix_fmt yuvj420p -c:a libmp3lame -b:a 32k -ar 22050 -ac 1 -f segment -segment_time {5} -reset_timestamps 1 -segment_format avi {6}",
                    Q(InputPath), extraIn, map, Q(VideoFilter()), af, SegmentSeconds, Q(Path.Combine(tmp, "part_%02d.avi")));
                Log("──────── 第 1 步 / 共 2 步 ────────");
                if (!string.IsNullOrEmpty(AudioPath)) Log("外部音频：" + Path.GetFileName(AudioPath) + "（短了补静音、长了按视频时长截断）");
                Log(string.Format("FFmpeg 一条 segment 命令同时完成「转 MJPEG + 切 {0} 秒一段」→ AVI 中间文件（part_%02d.avi）…", SegmentSeconds));
                Log("MJPEG 每帧都是 I 帧，切点精确到帧；音视频时长取较短者。");
                RunFfmpeg(ffmpeg, args1, totalSeconds, 0.0, 0.35);
                string[] parts = Directory.GetFiles(tmp, "part_*.avi");
                Array.Sort(parts, StringComparer.OrdinalIgnoreCase);
                if (parts.Length == 0) throw new Exception("第 1 步没有生成任何 AVI 片段。");
                Log(string.Format("第 1 步完成：共生成 {0} 个 AVI 片段（放于临时目录 {1}）。", parts.Length, tmp));

                Log("──────── 第 2 步 / 共 2 步 ────────");
                Log(string.Format("逐个走 AMV 专用编码：视频 amv，音频 adpcm_ima_amv {0} Hz 单声道，{1} fps，q={2}，block_size={3} …", SampleRate, Fps, Preset.Q, BlockSize));
                double share = 0.65 / parts.Length;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (cancelRequested) throw new OperationCanceledException();
                    string outPath = Path.Combine(OutputDir, Path.GetFileNameWithoutExtension(parts[i]) + ".amv");
                    string args2 = string.Format(CultureInfo.InvariantCulture,
                        "-i {0} -vf fps={1},setsar=1 -c:v amv -q:v {2} -pix_fmt yuvj420p -c:a adpcm_ima_amv -block_size {3} -ar {4} -ac 1 -f amv {5}",
                        Q(parts[i]), Fps, Preset.Q, BlockSize, SampleRate, Q(outPath));
                    curOut = outPath;
                    RunFfmpeg(ffmpeg, args2, totalSeconds, 0.35 + share * i, share);
                    produced.Add(outPath);
                    curOut = null;
                    Log(string.Format("  [{0}/{1}] {2}  →  {3}  （{4} MB）", (i + 1).ToString().PadLeft(2), parts.Length, Path.GetFileName(parts[i]), Path.GetFileName(outPath), FormatMB(outPath)));
                }
                Report(1.0);
                Log(string.Format("全部完成 ✔ 共 {0} 个 AMV：{1}", produced.Count, OutputDir));
                if (KeepIntermediate) Log("中间 AVI 已保留在：" + tmp);
            }
            catch (OperationCanceledException)
            {
                foreach (string f in produced) { try { File.Delete(f); } catch { } }
                if (curOut != null) { try { File.Delete(curOut); } catch { } }
                throw;
            }
            catch
            {
                if (curOut != null) { try { File.Delete(curOut); } catch { } }
                throw;
            }
            finally
            {
                if (!KeepIntermediate) { try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { } }
            }
        }
    }

    internal sealed class MainForm : Form
    {
        private TextBox txtInput, txtOutput, txtLog;
        private TextBox txtAudio;
        private ComboBox cboPreset;
        private CheckBox chkSplit, chkRemember, chkKeep;
        private NumericUpDown numSeg;
        private Button btnIn, btnOut, btnStart, btnCancel, btnOpenDir;
        private Button btnAudio;
        private ProgressBar prg;
        private Label lblDefault, lblStatus, lblSpec;
        private AppSettings settings;
        private ConvertJob job;
        private Thread worker;
        private volatile bool running;
        private string lastOutDir = "";
        private int probeSeq = 0;
        private bool probing = false;
        private bool probedHasAudio = true;
        private string probedPath = null;
        private bool audioAwaitsVideo = false;   // 刚把「只有音频轨的源文件」挪进音频栏，等用户选带画面的视频

        private static readonly Color Accent = Color.FromArgb(0, 102, 184);

        public MainForm()
        {
            settings = AppSettings.Load();
            Text = "AMV 转码器 — 老式 MP4 播放器专用";
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(780, 726);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AllowDrop = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Label title = new Label();
            title.Text = "AMV 转码器 · 老式 MP4 播放器专用";
            title.Font = new Font("Microsoft YaHei UI", 13.5F, FontStyle.Bold);
            title.AutoSize = true;
            title.Location = new Point(16, 12);
            Controls.Add(title);

            Label sub = new Label();
            sub.Text = "输出：AMV 视频编码 + IMA ADPCM 22050 Hz 单声道（与已验证可播的 part_XX.amv 同一套参数）";
            sub.ForeColor = Color.DimGray;
            sub.AutoSize = true;
            sub.Location = new Point(18, 44);
            Controls.Add(sub);

            // ---------- 1. 输入 ----------
            GroupBox g1 = new GroupBox();
            g1.Text = "1. 源视频（.mp4 / .avi / .mkv，可拖进窗口）｜没有音频轨时，在下方添加 .m4a / .mp4 音频文件，或纯音频 .mkv / .avi";
            g1.Location = new Point(16, 68);
            g1.Size = new Size(748, 108);
            Controls.Add(g1);
            txtInput = new TextBox();
            txtInput.Location = new Point(14, 30);
            txtInput.Size = new Size(618, 26);
            txtInput.AllowDrop = true;
            txtInput.DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            txtInput.DragDrop += delegate(object s, DragEventArgs e) { string[] fs = e.Data.GetData(DataFormats.FileDrop) as string[]; if (fs != null && fs.Length > 0) SetInput(fs[0]); };
            g1.Controls.Add(txtInput);
            btnIn = new Button();
            btnIn.Text = "浏览…";
            btnIn.Location = new Point(640, 28);
            btnIn.Size = new Size(92, 28);
            btnIn.Click += delegate { BrowseInput(); };
            g1.Controls.Add(btnIn);
            Label lAudio = new Label();
            lAudio.Text = "音频文件：";
            lAudio.AutoSize = true;
            lAudio.Location = new Point(14, 66);
            g1.Controls.Add(lAudio);
            txtAudio = new TextBox();
            txtAudio.Location = new Point(84, 61);
            txtAudio.Size = new Size(540, 26);
            txtAudio.AllowDrop = true;
            txtAudio.DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            txtAudio.DragDrop += delegate(object s, DragEventArgs e) { string[] fs = e.Data.GetData(DataFormats.FileDrop) as string[]; if (fs != null && fs.Length > 0) SetAudio(fs[0]); };
            g1.Controls.Add(txtAudio);
            btnAudio = new Button();
            btnAudio.Text = "选音频…";
            btnAudio.Location = new Point(640, 59);
            btnAudio.Size = new Size(92, 28);
            btnAudio.Click += delegate { BrowseAudio(); };
            g1.Controls.Add(btnAudio);

            // ---------- 2. 输出文件夹 ----------
            GroupBox g2 = new GroupBox();
            g2.Text = "2. 目标文件夹（留空 = 用默认文件夹；默认也没设就用源文件旁的「AMV输出」）";
            g2.Location = new Point(16, 182);
            g2.Size = new Size(748, 112);
            Controls.Add(g2);
            Label lOut = new Label();
            lOut.Text = "输出到：";
            lOut.AutoSize = true;
            lOut.Location = new Point(14, 31);
            g2.Controls.Add(lOut);
            txtOutput = new TextBox();
            txtOutput.Location = new Point(84, 27);
            txtOutput.Size = new Size(540, 26);
            g2.Controls.Add(txtOutput);
            btnOut = new Button();
            btnOut.Text = "浏览…";
            btnOut.Location = new Point(632, 25);
            btnOut.Size = new Size(100, 28);
            btnOut.Click += delegate { BrowseOutput(); };
            g2.Controls.Add(btnOut);
            chkRemember = new CheckBox();
            chkRemember.Text = "记住这个文件夹为默认输出文件夹（下次启动自动填入）";
            chkRemember.AutoSize = true;
            chkRemember.Location = new Point(84, 58);
            g2.Controls.Add(chkRemember);
            lblDefault = new Label();
            lblDefault.AutoSize = true;
            lblDefault.ForeColor = Color.DimGray;
            lblDefault.Location = new Point(84, 84);
            g2.Controls.Add(lblDefault);

            // ---------- 3. 清晰度 ----------
            GroupBox g3 = new GroupBox();
            g3.Text = "3. 清晰度 / 输出规格";
            g3.Location = new Point(16, 300);
            g3.Size = new Size(748, 112);
            Controls.Add(g3);
            Label lPre = new Label();
            lPre.Text = "清晰度：";
            lPre.AutoSize = true;
            lPre.Location = new Point(14, 30);
            g3.Controls.Add(lPre);
            cboPreset = new ComboBox();
            cboPreset.DropDownStyle = ComboBoxStyle.DropDownList;
            cboPreset.Location = new Point(84, 26);
            cboPreset.Size = new Size(470, 26);
            foreach (Preset p in Preset.All) cboPreset.Items.Add(p.Name);
            g3.Controls.Add(cboPreset);
            cboPreset.SelectedIndexChanged += delegate { UpdateSpecLabel(); };
            lblSpec = new Label();
            lblSpec.AutoSize = true;
            lblSpec.Location = new Point(14, 58);
            g3.Controls.Add(lblSpec);
            Label lNote = new Label();
            lNote.Text = "画面按原比例缩放并补黑边；音频为 AMV 标准 IMA ADPCM（不是 MP3）；输出扩展名 .amv。";
            lNote.AutoSize = true;
            lNote.ForeColor = Color.DimGray;
            lNote.Location = new Point(14, 84);
            g3.Controls.Add(lNote);

            // ---------- 4. 分段 ----------
            GroupBox g4 = new GroupBox();
            g4.Text = "4. 分段设置";
            g4.Location = new Point(16, 418);
            g4.Size = new Size(748, 116);
            Controls.Add(g4);
            chkSplit = new CheckBox();
            chkSplit.Text = "分段输出（切成多个 part_XX.amv）";
            chkSplit.AutoSize = true;
            chkSplit.Location = new Point(14, 24);
            g4.Controls.Add(chkSplit);
            chkSplit.CheckedChanged += delegate { ApplyEnabledState(); };
            Label lSeg = new Label();
            lSeg.Text = "每段时长：";
            lSeg.AutoSize = true;
            lSeg.Location = new Point(34, 56);
            g4.Controls.Add(lSeg);
            numSeg = new NumericUpDown();
            numSeg.Minimum = 10;
            numSeg.Maximum = 36000;
            numSeg.Increment = 10;
            numSeg.Location = new Point(104, 52);
            numSeg.Size = new Size(78, 26);
            numSeg.TextAlign = HorizontalAlignment.Right;
            g4.Controls.Add(numSeg);
            Label lSec = new Label();
            lSec.Text = "秒（600 秒 = 10 分钟；范围 10–36000）";
            lSec.AutoSize = true;
            lSec.Location = new Point(192, 56);
            g4.Controls.Add(lSec);
            chkKeep = new CheckBox();
            chkKeep.Text = "保留中间 AVI 文件（排查用）";
            chkKeep.AutoSize = true;
            chkKeep.Location = new Point(520, 26);
            g4.Controls.Add(chkKeep);
            Label lHint = new Label();
            lHint.Text = "不勾选「分段」→ 输出单个 <原文件名>.amv；勾选 → part_00.amv、part_01.amv …（最后一段是剩余时长）";
            lHint.AutoSize = true;
            lHint.ForeColor = Color.DimGray;
            lHint.Location = new Point(34, 86);
            g4.Controls.Add(lHint);

            // ---------- 进度与日志 ----------
            prg = new ProgressBar();
            prg.Location = new Point(16, 544);
            prg.Size = new Size(748, 20);
            prg.Minimum = 0;
            prg.Maximum = 100;
            Controls.Add(prg);
            lblStatus = new Label();
            lblStatus.Text = "就绪";
            lblStatus.AutoSize = true;
            lblStatus.Location = new Point(16, 570);
            Controls.Add(lblStatus);
            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.BackColor = Color.White;
            txtLog.Font = new Font("Consolas", 8.5F);
            txtLog.Location = new Point(16, 590);
            txtLog.Size = new Size(748, 84);
            Controls.Add(txtLog);

            btnOpenDir = new Button();
            btnOpenDir.Text = "打开输出文件夹";
            btnOpenDir.Location = new Point(16, 682);
            btnOpenDir.Size = new Size(130, 30);
            btnOpenDir.Click += delegate { OpenOutputDir(); };
            Controls.Add(btnOpenDir);
            btnStart = new Button();
            btnStart.Text = "开始转换";
            btnStart.Location = new Point(548, 682);
            btnStart.Size = new Size(116, 34);
            btnStart.BackColor = Accent;
            btnStart.ForeColor = Color.White;
            btnStart.FlatStyle = FlatStyle.Flat;
            btnStart.Click += delegate { StartConvert(); };
            Controls.Add(btnStart);
            btnCancel = new Button();
            btnCancel.Text = "取消";
            btnCancel.Location = new Point(672, 682);
            btnCancel.Size = new Size(92, 34);
            btnCancel.Enabled = false;
            btnCancel.Click += delegate { CancelConvert(); };
            Controls.Add(btnCancel);

            // ---------- 载入设置 ----------
            txtOutput.Text = settings.DefaultOutputDir;
            chkRemember.Checked = settings.DefaultOutputDir.Length > 0;
            cboPreset.SelectedIndex = settings.PresetIndex;
            chkSplit.Checked = settings.Split;
            numSeg.Value = settings.SegmentSeconds;
            chkKeep.Checked = settings.KeepIntermediate;
            UpdateDefaultLabel();
            UpdateSpecLabel();
            ApplyEnabledState();
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (running)
                {
                    e.Cancel = true;
                    MessageBox.Show(this, "正在转换中，请先点「取消」等待结束再关闭。", "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            };
        }

        private void SetInput(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            txtInput.Text = path;
            string p = path.Trim().Trim('"');
            string ext = Path.GetExtension(p).ToLowerInvariant();
            if (!File.Exists(p) || (ext != ".mp4" && ext != ".avi" && ext != ".mkv")) return;

            // 换了源视频：旧的外部音频一般不再沿用；但刚由「纯音频源」提示挪进音频栏的那一个，要留给接下来选的视频。
            bool keepExternalAudio = audioAwaitsVideo && txtAudio.Text.Trim().Trim('"').Length > 0;
            audioAwaitsVideo = false;
            if (!keepExternalAudio)
            {
                txtAudio.Text = "";
                txtAudio.BackColor = SystemColors.Window;
            }
            int seq = ++probeSeq;
            probing = true;
            probedPath = null;
            probedHasAudio = true;
            SetStatus("正在检测源视频是否有画面和音频轨…");
            Thread t = new Thread(delegate()
            {
                bool hasAudio = false;
                bool hasVideo = false;
                string err = null;
                try
                {
                    string ff = Program.EnsureFfmpeg();
                    ConvertJob.GetStreamPresence(ff, p, out hasVideo, out hasAudio);
                }
                catch (Exception ex) { err = ex.Message; }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (IsDisposed || seq != probeSeq) return;
                        probing = false;
                        probedPath = p;
                        if (err != null)
                        {
                            // 预检测失败就不预先拦截，交给真正开始转换时的 Probe 报具体错误
                            probedHasAudio = true;
                            SetStatus("就绪（未能预先检测画面/音频轨：" + err + "）");
                            return;
                        }
                        probedHasAudio = hasAudio;
                        if (!hasVideo && hasAudio)
                        {
                            // 只有音频轨、没有画面：问一下要不要把它挪到「音频文件」栏。
                            DialogResult route = MessageBox.Show(this,
                                "这个文件没有画面，只有音频轨。\r\n\r\n要把它当作音频文件放进「音频文件」栏吗？\r\n\r\n放进去之后，再选择一个带画面的源视频，就可以用它当声音轨了。",
                                "这个文件只有音频轨", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                            txtInput.Text = "";
                            probedPath = null;
                            probedHasAudio = true;
                            if (route == DialogResult.Yes)
                            {
                                txtAudio.Text = p;
                                txtAudio.BackColor = Color.FromArgb(226, 244, 226);
                                audioAwaitsVideo = true;
                                SetStatus("已把「" + Path.GetFileName(p) + "」放进音频文件栏；请再选择一个带画面的源视频（.mp4 / .avi / .mkv），选好后会继续用它当声音轨。");
                            }
                            else
                            {
                                SetStatus("这个文件只有音频轨、没有画面，不能作为源视频。请选择带画面的源视频。");
                            }
                            return;
                        }
                        if (!hasVideo)
                        {
                            // 既没有画面也没有音频轨（比如空容器）：两个位置都用不了。
                            MessageBox.Show(this,
                                "这个文件里没有画面，也没有可用的音频轨，不能作为源视频或音频文件使用。",
                                "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            txtInput.Text = "";
                            probedPath = null;
                            probedHasAudio = true;
                            SetStatus("这个文件既没有画面也没有音频轨。请选择有效的源视频。");
                            return;
                        }
                        if (hasAudio)
                        {
                            string extAudio = Path.GetFileName(txtAudio.Text.Trim().Trim('"'));
                            if (extAudio.Length > 0)
                                SetStatus("就绪（源视频自带音频轨；已添加外部音频 " + extAudio + "，转换时将替代源视频音轨）");
                            else
                                SetStatus("就绪（源视频自带音频轨；不需要另选音频文件）");
                        }
                        else
                        {
                            string extAudio = Path.GetFileName(txtAudio.Text.Trim().Trim('"'));
                            if (extAudio.Length > 0)
                            {
                                txtAudio.BackColor = Color.FromArgb(226, 244, 226);
                                SetStatus("就绪（源视频没有音频轨，将使用已添加的外部音频：" + extAudio + "）");
                            }
                            else
                            {
                                txtAudio.BackColor = Color.FromArgb(255, 244, 190);
                                SetStatus("⚠ 该视频没有音频轨，请点「选音频…」添加 .m4a / .mp4 音频文件（或纯音频 .mkv / .avi）");
                                DialogResult r = MessageBox.Show(this,
                                    "这个视频没有音频轨。\r\n\r\n请选择一个 .m4a / .mp4 音频文件（或纯音频 .mkv / .avi）作为它的声音轨。\r\n\r\n现在就去选择吗？",
                                    "源视频没有音频轨", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                                if (r == DialogResult.Yes) BrowseAudio();
                            }
                        }
                    });
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void BrowseAudio()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要添加的音频文件（.m4a / .mp4，或没有画面只有音频轨的 .mkv / .avi）";
                dlg.Filter = "音频文件 (*.m4a;*.mp4;*.mkv;*.avi)|*.m4a;*.mp4;*.mkv;*.avi|M4A 音频文件 (*.m4a)|*.m4a|MP4 文件 (*.mp4)|*.mp4|没有画面只有音频轨的容器 (*.mkv;*.avi)|*.mkv;*.avi|所有文件 (*.*)|*.*";
                try
                {
                    string cur = txtAudio.Text.Trim().Trim('"');
                    if (cur.Length == 0) cur = txtInput.Text.Trim().Trim('"');
                    string d = Path.GetDirectoryName(cur);
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) dlg.InitialDirectory = d;
                }
                catch { }
                if (dlg.ShowDialog(this) == DialogResult.OK) SetAudio(dlg.FileName);
            }
        }

        private void SetAudio(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            path = path.Trim().Trim('"');
            if (!File.Exists(path))
            {
                MessageBox.Show(this, "找不到音频文件：\r\n" + path, "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!ConvertJob.IsSupportedAudioPath(path) && !ConvertJob.IsAudioOnlyContainerPath(path))
            {
                MessageBox.Show(this, "外部音频只支持 .m4a / .mp4 文件，或没有画面只有音频轨的 .avi / .mkv 文件。\r\n当前文件扩展名：" + Path.GetExtension(path), "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                string ff = Program.EnsureFfmpeg();
                bool hasVideo, hasAudio;
                ConvertJob.GetStreamPresence(ff, path, out hasVideo, out hasAudio);
                if (!hasAudio)
                {
                    MessageBox.Show(this, "这个文件里没有可用的音频流：\r\n" + path, "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (!ConvertJob.IsSupportedAudioPath(path) && hasVideo)
                {
                    MessageBox.Show(this, "这个文件里有画面，不能放进音频轨。\r\n\r\n只有「没有画面、只有音频轨」的 .avi / .mkv 才能这样作为外部音频使用；带画面的请直接选作源视频，或改用 .m4a / .mp4 音频文件。", "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法检测音频文件：\r\n" + ex.Message, "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            txtAudio.Text = path;
            txtAudio.BackColor = Color.FromArgb(226, 244, 226);
            audioAwaitsVideo = false;
            if (txtInput.Text.Trim().Length == 0)
            {
                SetStatus("就绪（已添加音频文件：" + Path.GetFileName(path) + "；请选择带画面的源视频）");
                return;
            }
            string note = (probedPath == txtInput.Text.Trim().Trim('"') && !probedHasAudio)
                ? "已添加外部音频（源视频无音轨）："
                : "已指定外部音频（将替代源视频自带音轨）：";
            SetStatus("就绪（" + note + Path.GetFileName(path) + "）");
        }

        private void AppendLog(string line)
        {
            txtLog.AppendText(line + "\r\n");
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.ScrollToCaret();
        }

        private void UpdateDefaultLabel()
        {
            if (settings.DefaultOutputDir.Length > 0) lblDefault.Text = "当前默认输出文件夹：" + settings.DefaultOutputDir;
            else lblDefault.Text = "当前默认：未设置（留空时 = 源文件所在文件夹\\AMV输出）";
        }

        private void UpdateSpecLabel()
        {
            Preset p = Preset.All[Math.Max(0, cboPreset.SelectedIndex)];
            lblSpec.Text = string.Format("视频：AMV 编码 · {0}×{1} · {2} fps · q={3}　｜　音频：IMA ADPCM {4} Hz 单声道　｜　容器：.amv", p.Width, p.Height, 15, p.Q, 22050);
        }

        private void ApplyEnabledState()
        {
            bool en = !running;
            txtInput.Enabled = en;
            btnIn.Enabled = en;
            txtAudio.Enabled = en;
            btnAudio.Enabled = en;
            txtOutput.Enabled = en;
            btnOut.Enabled = en;
            chkRemember.Enabled = en;
            cboPreset.Enabled = en;
            chkSplit.Enabled = en;
            chkKeep.Enabled = en;
            numSeg.Enabled = en && chkSplit.Checked;
            btnStart.Enabled = en;
            btnCancel.Enabled = !en && running;
        }

        private void BrowseInput()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "选择源视频（MP4 / AVI / MKV）";
                dlg.Filter = "视频文件 (*.mp4;*.avi;*.mkv)|*.mp4;*.avi;*.mkv|MP4 文件 (*.mp4)|*.mp4|AVI 文件 (*.avi)|*.avi|MKV 文件 (*.mkv)|*.mkv|所有文件 (*.*)|*.*";
                if (txtInput.Text.Trim().Length > 0)
                {
                    try { string d = Path.GetDirectoryName(txtInput.Text.Trim().Trim('"')); if (Directory.Exists(d)) dlg.InitialDirectory = d; } catch { }
                }
                if (dlg.ShowDialog(this) == DialogResult.OK) SetInput(dlg.FileName);
            }
        }

        private void BrowseOutput()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择输出文件夹（存放 .amv 文件）";
                dlg.ShowNewFolderButton = true;
                string cur = txtOutput.Text.Trim().Trim('"');
                if (cur.Length > 0 && Directory.Exists(cur)) dlg.SelectedPath = cur;
                else if (settings.DefaultOutputDir.Length > 0 && Directory.Exists(settings.DefaultOutputDir)) dlg.SelectedPath = settings.DefaultOutputDir;
                if (dlg.ShowDialog(this) == DialogResult.OK) txtOutput.Text = dlg.SelectedPath;
            }
        }

        private void OpenOutputDir()
        {
            string dir = lastOutDir;
            if (dir.Length == 0) dir = txtOutput.Text.Trim().Trim('"');
            if (dir.Length == 0) dir = settings.DefaultOutputDir;
            if (dir.Length > 0 && Directory.Exists(dir)) Process.Start("explorer.exe", "\"" + dir + "\"");
            else MessageBox.Show(this, "还没有输出文件夹。先完成一次转换，或填写目标文件夹。", "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void StartConvert()
        {
            if (running) return;
            string input = txtInput.Text.Trim().Trim('"');
            if (input.Length == 0) { MessageBox.Show(this, "请先选择源视频。", "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (!File.Exists(input)) { MessageBox.Show(this, "找不到文件：\n" + input, "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            string ext = Path.GetExtension(input).ToLowerInvariant();
            if (ext != ".mp4" && ext != ".avi" && ext != ".mkv")
            {
                MessageBox.Show(this, "只支持 MP4 / AVI / MKV 源文件。\n当前文件扩展名：" + ext, "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (probing)
            {
                MessageBox.Show(this, "正在检测源视频是否有音频轨，请稍等一秒再点「开始转换」。", "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (probedPath != input)
            {
                // 手动输入/粘贴的路径不会触发 SetInput 的异步检测，这里同步补测一次有没有画面和音频轨。
                bool hv = true, ha = true;
                try
                {
                    ConvertJob.GetStreamPresence(Program.EnsureFfmpeg(), input, out hv, out ha);
                    probedPath = input;
                    probedHasAudio = ha;
                }
                catch { hv = true; ha = true; /* 读取失败就放行，让后台 Probe 报具体错误 */ }
                if (!hv && ha)
                {
                    DialogResult route = MessageBox.Show(this,
                        "这个文件没有画面，只有音频轨。\r\n\r\n要把它当作音频文件放进「音频文件」栏吗？\r\n\r\n放进去之后，再选择一个带画面的源视频，就可以用它当声音轨了。",
                        "这个文件只有音频轨", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (route == DialogResult.Yes)
                    {
                        txtAudio.Text = input;
                        txtAudio.BackColor = Color.FromArgb(226, 244, 226);
                        audioAwaitsVideo = true;
                        txtInput.Text = "";
                        probedPath = null;
                        probedHasAudio = true;
                        SetStatus("已把「" + Path.GetFileName(input) + "」放进音频文件栏；请再选择一个带画面的源视频（.mp4 / .avi / .mkv），选好后会继续用它当声音轨。");
                    }
                    else
                    {
                        txtInput.Text = "";
                        probedPath = null;
                        probedHasAudio = true;
                        SetStatus("这个文件只有音频轨、没有画面，不能作为源视频。请选择带画面的源视频。");
                    }
                    return;
                }
                if (!hv && !ha)
                {
                    MessageBox.Show(this, "这个文件里没有画面，也没有可用的音频轨，不能作为源视频或音频文件使用。", "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    txtInput.Text = "";
                    probedPath = null;
                    probedHasAudio = true;
                    SetStatus("这个文件既没有画面也没有音频轨。请选择有效的源视频。");
                    return;
                }
            }
            string audio = txtAudio.Text.Trim().Trim('"');
            if (audio.Length == 0 && probedPath == input && !probedHasAudio)
            {
                DialogResult ar = MessageBox.Show(this, "这个视频没有音频轨，需要先添加一个 .m4a / .mp4 音频文件（或纯音频 .mkv / .avi）才能转成 AMV。\r\n\r\n现在选择音频文件吗？", "缺少音频轨", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (ar == DialogResult.Yes) BrowseAudio();
                audio = txtAudio.Text.Trim().Trim('"');
                if (audio.Length == 0) return;
            }
            if (audio.Length > 0)
            {
                if (!File.Exists(audio)) { MessageBox.Show(this, "找不到音频文件：\r\n" + audio, "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                if (!ConvertJob.IsSupportedAudioPath(audio) && !ConvertJob.IsAudioOnlyContainerPath(audio)) { MessageBox.Show(this, "外部音频只支持 .m4a / .mp4 文件，或没有画面只有音频轨的 .avi / .mkv 文件。", "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            }
            string outDir = txtOutput.Text.Trim().Trim('"');
            if (outDir.Length == 0)
            {
                if (settings.DefaultOutputDir.Length > 0) outDir = settings.DefaultOutputDir;
                else outDir = Path.Combine(Path.GetDirectoryName(input), "AMV输出");
            }
            try { Directory.CreateDirectory(outDir); }
            catch (Exception ex) { MessageBox.Show(this, "无法创建输出文件夹：\n" + outDir + "\n" + ex.Message, "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }

            bool split = chkSplit.Checked;
            if (split)
            {
                string[] old = Directory.GetFiles(outDir, "part_*.amv");
                if (old.Length > 0)
                {
                    DialogResult r = MessageBox.Show(this, string.Format("目标文件夹里已经有 {0} 个 part_*.amv 文件（可能是上一次转换留下的）。\n继续转换会覆盖其中的同名文件；如果段数变少，多出的旧片段仍会保留。\n\n要改用别的文件夹，请点「否」然后把目标文件夹改成一个空文件夹或新文件夹。\n\n仍要继续吗？", old.Length), "目标文件夹已有旧片段", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                    if (r != DialogResult.Yes) return;
                }
            }
            else
            {
                string single = Path.Combine(outDir, Path.GetFileNameWithoutExtension(input) + ".amv");
                if (File.Exists(single))
                {
                    if (MessageBox.Show(this, "目标文件已存在：\n" + single + "\n\n要继续并覆盖它吗？", "文件已存在", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                }
            }

            Preset preset = Preset.All[Math.Max(0, cboPreset.SelectedIndex)];
            settings.Split = split;
            settings.SegmentSeconds = (int)numSeg.Value;
            settings.PresetIndex = cboPreset.SelectedIndex;
            settings.KeepIntermediate = chkKeep.Checked;
            settings.DefaultOutputDir = chkRemember.Checked ? outDir : "";
            settings.Save();
            UpdateDefaultLabel();

            job = new ConvertJob();
            job.InputPath = input;
            job.OutputDir = outDir;
            job.Split = split;
            job.SegmentSeconds = (int)numSeg.Value;
            job.Preset = preset;
            job.KeepIntermediate = chkKeep.Checked;
            job.AudioPath = audio.Length > 0 ? audio : null;
            job.OnLog += delegate(string line) { if (!IsDisposed) try { BeginInvoke((Action)delegate { AppendLog(line); }); } catch { } };
            job.OnProgress += delegate(int p) { if (!IsDisposed) try { BeginInvoke((Action)delegate { if (p >= 0 && p <= 100) prg.Value = p; SetStatus(string.Format("正在转换… {0}%", p)); }); } catch { } };

            running = true;
            lastOutDir = outDir;
            txtLog.Clear();
            prg.Value = 0;
            lblStatus.Text = "正在准备…";
            ApplyEnabledState();
            worker = new Thread(delegate() { WorkerRun(); });
            worker.IsBackground = true;
            worker.Start();
        }

        private void SetStatus(string s) { lblStatus.Text = s; }

        private void WorkerRun()
        {
            bool ok = false;
            string err = null;
            try { job.Run(); ok = true; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { err = ex.Message; }
            try { BeginInvoke((Action)delegate { OnWorkerDone(ok, err); }); } catch { }
        }

        private void OnWorkerDone(bool ok, string err)
        {
            running = false;
            ApplyEnabledState();
            if (ok)
            {
                prg.Value = 100;
                SetStatus("完成 ✔  输出文件夹：" + job.OutputDir);
                AppendLog("");
                AppendLog("✔ 转换完成。输出文件夹：" + job.OutputDir);
                MessageBox.Show(this, "转换完成！\n\n输出文件夹：\n" + job.OutputDir + "\n\n把里面的 .amv 文件拷进播放器存储卡即可（旧的同名 .amv 请先删掉）。", "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (err == null)
            {
                SetStatus("已取消（未完成的输出文件已清理）");
                AppendLog("✖ 已取消。");
            }
            else
            {
                SetStatus("失败 ✖");
                AppendLog("✖ 失败：" + err);
                if (err != null && err.IndexOf("源视频没有音频轨") >= 0)
                {
                    AppendLog("提示：请点「选音频…」添加音频文件后重新开始转换。");
                    DialogResult r = MessageBox.Show(this, "这个视频没有音频轨。\r\n\r\n要现在选择一个 .m4a / .mp4 音频文件（或纯音频 .mkv / .avi），然后重新开始转换吗？", "缺少音频轨", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (r == DialogResult.Yes)
                    {
                        BrowseAudio();
                        if (txtAudio.Text.Trim().Length > 0) StartConvert();
                        return;
                    }
                }
                else
                {
                    MessageBox.Show(this, "转换失败：\n\n" + err, "AMV 转码器", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void CancelConvert()
        {
            if (!running || job == null) return;
            SetStatus("正在取消…");
            btnCancel.Enabled = false;
            job.Cancel();
        }
    }
}
