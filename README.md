# AMV 转码器 · 老式 MP4 播放器专用（图形界面 exe）

一个单文件 Windows 小程序：把 MP4 / AVI / MKV 电影转成老式 MP4 播放器能播的 **AMV** 文件
（AMV 视频编码 + IMA ADPCM 22050 Hz 单声道）。ffmpeg 已内嵌在 exe 里，**不需要另外安装任何东西**。

> 它产出的就是之前在 `D:\vedio\amv_native\` 里已经验证可播的那套格式（`part_XX.amv`），
> 只是把命令行步骤包成了带界面的 exe。我没有条件把它拷进真的播放器里实测。

## 文件

| 文件 | 作用 |
|---|---|
| `AMVConverter.exe` | 主程序（约 84 MB，内嵌 ffmpeg 7.1；双击即可运行） |
| `AmvConverter.cs` | 完整的 C# 源码（想改界面/参数可以改它） |
| `build.ps1` | 一键重新编译脚本（需要系统自带的 .NET Framework 4.x 的 csc.exe） |

系统要求：Windows 7 及以上（自带 .NET Framework 4.x 的 Win10/Win11 直接可用）。

## 快速上手

1. 双击 `AMVConverter.exe`。**第一次启动会等几秒**（在后台把内嵌的 ffmpeg 解到本地目录），之后秒开。
2. 点「浏览…」选源视频（也可以把文件直接拖进窗口）。支持 `.mp4`、`.avi`、`.mkv`。
3. 「输入到 / 输出到」填目标文件夹；不填就按下面的默认规则走。
4. 需要就改「清晰度」和「分段设置」。
5. 点「开始转换」，等进度条到 100%，弹出「转换完成！」后去输出文件夹拿 `.amv` 文件。

## 每个选项的含义

| 控件 | 说明 |
|---|---|
| 源视频 | `.mp4` / `.avi` / `.mkv`。只按扩展名判断，不检查内部编码。分辨率/比例随意，程序会按原比例缩放并补黑边。 |
| 目标文件夹 | 输出目录。留空时：先用「默认输出文件夹」（如果设过），否则用「源文件所在文件夹\AMV输出」。目录不存在会自动创建。 |
| 记住这个文件夹为默认输出文件夹 | 勾选并开始转换后，把本次输出目录写进 exe 旁边的 `settings.ini`，下次启动自动填入输出框。取消勾选后再转换，会清除默认文件夹。 |
| 清晰度 | 4 档都是 AMV 视频编码 + 15 fps：<br>① 设备标准 320×240 q=8（默认，与已验证可播的成品同参数）<br>② 省空间 320×240 q=14（画质略低、文件更小）<br>③ 更清晰 320×240 q=4（文件更大）<br>④ 小尺寸 160×120 q=8（未在本机实测） |
| 分段输出 | 勾选（默认）：切成 `part_00.amv`、`part_01.amv`…；不勾选：输出单个 `<原文件名>.amv`。 |
| 每段时长 | 单位秒，范围 10–36000，默认 600（10 分钟）。最后一段是剩余时长。例如 2 小时 1 分 → 自动得到 13 段，最后一段只有 1 分钟。 |
| 保留中间 AVI 文件 | 仅排查用。勾选后分段用的中间文件（`_avi_tmp_时间戳\part_XX.avi`）不会删除。 |
| 开始转换 / 取消 | 转换在后台进行，期间可以点「取消」；未完成的输出会被清理。转换中不能关闭窗口。 |
| 打开输出文件夹 | 打开最近一次（或当前填写的）输出目录。 |

## 两种模式各自做了什么

**不分段**（一条命令直出）：
`-vf "fps=15,scale=W:H:force_original_aspect_ratio=decrease:flags=lanczos,pad=W:H:(ow-iw)/2:(oh-ih)/2:black,setsar=1" -c:v amv -q:v Q -pix_fmt yuvj420p -c:a adpcm_ima_amv -block_size 1470 -ar 22050 -ac 1 -f amv 输出.amv`

**分段**（两步，与之前的手工流程一致）：
1. FFmpeg **一条 segment 命令**同时完成「转 MJPEG + 切成 N 秒一段」→ 临时目录里的 `part_%02d.avi`（MJPEG 每帧都是 I 帧，所以切点精确到帧；音频 22050 Hz 单声道 32 kbps MP3 中间件）。
2. 逐个用 FFmpeg 的 AMV 专用编码器把中间 AVI 转成 `part_XX.amv`（视频 AMV、音频 IMA ADPCM 22050 Hz 单声道、15 fps），完成后删除中间 AVI。

## 注意事项 / 已知限制

- 输出是真正的 AMV 容器（RIFF/AMV）：视频流 `amv`，音频流 `adpcm_ima_amv`。**不是**把后缀改掉，也不是 MJPEG+MP3。
- 请先用短片或第一段在播放器上确认能播，再拷整部电影；播放器上旧的同名 `.amv` 先删掉。
- 分段模式下，如果目标文件夹已有上一次留下的 `part_*.amv`，程序会弹窗确认覆盖；段数变少时多出来的旧片段**不会**被自动删除，请自己清理。
- 设置文件 `settings.ini` 就放在 exe 旁边（便携式）；移动 exe 时想保留设置就连它一起拷。删除它即恢复默认。
- 内嵌的 ffmpeg 为第三方 GPL 构建（gyan.dev essentials 7.1），仅作调用，未修改。
- 可用 `AMV_CONVERTER_FFMPEG` 环境变量指定外部 ffmpeg；或把 `ffmpeg.exe` 放在 exe 同目录，都会优先于内嵌版，方便升级。
- 命令行自测入口（一般用户不用）：
  `AMVConverter.exe --convert <输入> <输出目录> <是否分段 0|1> <每段秒数> <预设 0-3> [保留中间 0|1] [日志文件]`
  例：`AMVConverter.exe --convert "D:\电影\a.mkv" "D:\输出" 1 600 0 0 "D:\log.txt"`

## 重新编译（可选）

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
# 或自己指定 ffmpeg 路径：
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Ffmpeg "D:\某个\ffmpeg.exe"
```

源码是 C# 5 语法、只依赖 .NET Framework 自带的 System.Windows.Forms / System.Drawing，没有第三方包。
