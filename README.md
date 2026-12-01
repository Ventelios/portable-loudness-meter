# Portable Loudness Meter · 便携响度计

[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011-0078D4?logo=windows11&logoColor=white)](#)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](#)
[![License](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![Release](https://img.shields.io/github/v/release/Ventelios/portable-loudness-meter?color=4ADE80)](https://github.com/Ventelios/portable-loudness-meter/releases/latest)

实时测量**系统正在播放的声音**有多响。单文件便携 exe，双击即用——不需要安装、不需要虚拟声卡、不需要 .NET 运行时，也不会往系统里写驱动。

算法遵循 **ITU-R BS.1770-4 / EBU R128**，与 ffmpeg、Youlean 等专业工具读数一致。

![深色主题](docs/preview-dark.png)

---

## 下载

前往 [Releases](https://github.com/Ventelios/portable-loudness-meter/releases/latest) 下载 `LoudnessMeter.exe`（约 92 MB，单文件自包含）。

双击运行即可，无需安装。首次启动会解压运行时到临时目录，约 1–2 秒，之后是秒开。

> 只支持 64 位 Windows 10 1809+ / Windows 11。

## 功能

| | |
|---|---|
| **瞬时响度** | Momentary，400 ms 窗口，10 Hz 刷新 |
| **短期响度** | Short-term，3 秒滑动窗口 |
| **整体响度** | Integrated，带 −70 LUFS 绝对门限与 −10 LU 相对门限 |
| **真峰值** | True Peak，4 倍过采样重建样本间峰值（dBTP） |
| **响度区间** | 横向色带，标出 −23 广播 / −14 流媒体 / −9 偏响三条参考线 |
| **历史曲线** | 最近 90 秒的瞬时与短期响度走势 |
| **音量补偿** | 自动抵消系统音量，读数与你把音量调到几格无关（见下） |

界面相关：

- **WinUI 3 + Fluent**：真正的系统控件，配合 Windows 11 的 Mica 材质与圆角规范
- **主题**：浅色 / 深色 / 跟随系统，选择会被记住
- **收起模式**：只留四个数值，窗口缩到约 230 px 高，适合挂在一角边看边听
- **置顶**：可悬浮在其他窗口之上
- **记忆窗口**：尺寸与位置自动保存，下次启动回到原处；换了显示器或拔了外接屏也不会跑到屏幕外
- **响应式**：窗口可任意缩放，最小 660×480，窄宽度下标签与坐标轴自动降级而不是被裁切

---

## 音量补偿（这个项目最特别的地方）

WASAPI 环回抓取的是**送进扬声器的那一路信号**，也就是「音量之后」的数据。系统音量 20% 时，同一首歌抓回来会低十几 dB。所以直接测环回，读数会跟着你的音量滑块跑。

常见的补偿做法是「除以音量百分比」，但这在 Windows 上是**错的**。实测数据：

| 系统音量 | 端点实际衰减 | 线性模型预测 |
|---|---|---|
| 100% | 0.0 dB | 0.0 dB |
| 50% | −10.5 dB | −6.0 dB |
| 25% | −21.0 dB | −12.0 dB |

Windows 的音量标量到实际衰减是一条非线性曲线。正确做法是读端点的**分贝值**（`IAudioEndpointVolume::GetMasterVolumeLevel`），再按 `10^(−dB/20)` 反向增益。这样补偿是精确的：

| 系统音量 | 端点衰减 | 补偿前 | 补偿后 |
|---|---|---|---|
| 100% | 0.0 dB | −26.00 | −26.00 |
| 50% | −10.5 dB | −36.51 | −26.00 |
| 25% | −21.0 dB | −46.99 | −26.00 |
| 1% | −67.5 dB | −93.5 | −26.00 |

补偿后读数与音量完全无关，覆盖 6 个频点（63 Hz – 10 kHz）× 7 档音量，误差 **0.00 dB**。

页脚会实时显示当前补偿状态：`音量 10% · 已补偿 +20.0 dB`。静音或音量极低时会直接提示，而不是假装测到了。

---

## 准确性

不是「自己验自己」，有两路外部证据。

**一、EBU Tech 3341 标准测试信号**（`--selftest`）

| 用例 | 期望 | 实测 |
|---|---|---|
| 1 kHz 正弦 −23 dBFS | −23.0 LUFS | −23.04 |
| 1 kHz 正弦 −33 dBFS | −33.0 LUFS | −33.04 |
| 阶梯 −36 / −23 / −36 | −23.0 LUFS | −23.0 |
| 满幅 1 kHz | ≈ 0.0 LUFS | −0.04 |
| 门限行为（−30 段 + −10 段） | −13.0 LUFS | −13.0 |

偏差 ≤ **0.04 dB**，而 EBU 允许 ±0.1 LU。

**二、与独立实现交叉验证**

同一段 40 秒节目素材（含安静段、响段、4 秒静音、动态起伏），交给 Python 的 [`pyloudnorm`](https://github.com/csteinmetz1/pyloudnorm)（另一套 BS.1770-4 实现）和本程序各测一次：

| 测量方 | 整体响度 |
|---|---|
| pyloudnorm | **−15.68 LUFS** |
| Portable Loudness Meter | **−15.68 LUFS** |

真峰值用的是 4 倍过采样重建。在一个采样峰值只有 −9.03 dBFS 的信号上，它正确还原出 −5.90 dBTP——说明插值确实在抓样本之间的峰值，而不是直接读样本最大值。

---

## 命令行（诊断用，可选）

程序可以当普通 exe 双击运行，也支持几个无界面的诊断参数：

```bat
LoudnessMeter.exe --selftest                     :: EBU 3341 自检，结果写入 %TEMP%
LoudnessMeter.exe --measure "D:\music\test.wav"  :: 离线测量一个 WAV 文件
LoudnessMeter.exe --voltest                      :: 验证音量补偿（会短暂改变系统音量并恢复）
LoudnessMeter.exe --stability                    :: 播放中改音量，验证读数稳定性
LoudnessMeter.exe --where                        :: 输出窗口实际落点（排查位置记忆）
```

诊断结果统一写到 `%TEMP%\loudnessmeter-*.txt`。

---

## 从源码构建

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download)。WinUI 3 的构建会通过 NuGet 拉取 Windows App SDK。

```bat
git clone https://github.com/Ventelios/portable-loudness-meter.git
cd portable-loudness-meter

dotnet publish src/LoudnessMeter.App -c Release -r win-x64 -o dist
```

产物是 `dist/LoudnessMeter.exe`——一个文件，可以直接拷走。

生产发布版用的是同一套属性（`PublishSingleFile` + `WindowsAppSDKSelfContained` + 压缩），已经在 `.csproj` 里写好，所以上面的命令出来就是最终的便携形态。

构建后可以校验算法没有回归：

```bat
dist\LoudnessMeter.exe --selftest
type %TEMP%\loudnessmeter-selftest.txt
```

### 项目结构

```
src/LoudnessMeter.Core/     音频采集、BS.1770-4 算法、诊断工具（无 UI 依赖）
  Audio/                    WASAPI 环回抓取、测试音渲染
  Dsp/                      K 加权滤波、响度积分、真峰值
  Interop/                  WASAPI / COM 手写互操作
  Diagnostics/              自检、离线测量、音量探针
src/LoudnessMeter.App/      WinUI 3 前端（当前发布版）
  Controls/                 响度色带、历史曲线
  Themes/                   浅色 / 深色调色板
  Interop/                  窗口最小尺寸约束（WM_GETMINMAXINFO）
src/LoudnessMeter/          WPF 前端（早期版本，保留作回退，产物约 59 MB）
tools/                      图标生成、PE 资源校验、参考信号生成
```

音频链路不依赖 NAudio 或任何第三方 DLL，全部是手写的 COM 互操作，所以发布物里没有外部依赖。

---

## 已知限制

- **抓不到独占模式**。某些播放器或游戏用 WASAPI Exclusive / ASIO 直通声卡时，环回听到的是静音。普通共享模式的浏览器、音乐客户端、视频播放器都正常。
- **单个应用的音量补偿不了**。音量合成器里某个 App 的滑块、网页播放器自带的音量，发生在混音之前，端点音量看不出来——那时读数变化反映的是真实输出电平变化。
- **真峰值有 ±0.1–0.3 dB 误差**。4 倍过采样是近似重建，不是采样级精确。整体响度没有这个问题。
- **启动后 M 要 400 ms、S 要 3 秒才有读数**。这是 BS.1770 的窗口长度决定的，不是卡顿。
- **整体响度只代表你测过的那一段**。中途才点开始，统计的就不是整首。暂停不会污染它——低于 −70 LUFS 的静音块会被门限排除。
- 多声道按 5.1 规范处理（LFE 不计入、环绕声道 +1.5 dB 权重）。如果你的默认输出是 5.1 且系统开了「扬声器填充」，立体声内容被上混后读数会比纯立体声略高——这是标准本身的行为。

## 许可

[MIT](LICENSE)

---

<sub>Built with .NET 10 and WinUI 3 / Windows App SDK. Loudness algorithm per ITU-R BS.1770-4 and EBU R128.</sub>
