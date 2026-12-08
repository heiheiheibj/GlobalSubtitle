
## User Requirements

## Product Overview
新建一个独立 Windows x64 桌面工具，用于捕获当前电脑正在播放的系统声音，并把音频内容实时转成简体中文文字。无论声音来自本地视频播放器、桌面应用，还是浏览器中的网页版 YouTube，只要声音从系统音频输出设备播放，工具都应能捕获并生成字幕。

字幕显示在单独的无边框悬浮字幕条中，窗口始终位于最前面，可覆盖在播放器、浏览器和桌面之上。现有 IPTV 项目保持稳定，本次不改造播放器，只把其中已验证的识别和翻译能力迁移到新工具中。

## Core Features
- 捕获 Windows 默认播放设备的系统混音，包括本地视频和浏览器音频。
- 将识别出的英文、日文、韩文等外语内容翻译为简体中文；中文内容直接显示。识别语言由用户手动指定（强制），不做自动检测；粤语需显式选择对应语言项，不承诺自动纠正。
- 使用独立字幕条实时显示字幕，支持置顶、半透明、拖动、隐藏和点击穿透。
- 提供轻量托盘入口，支持开始、停止、语言选择、音频设备选择、模型与翻译服务配置。
- 复用当前 IPTV 项目已有的 Whisper 识别、Ollama HTTP 翻译、音频缓冲与字幕显示经验。
- v1 不做按进程单独抓音，默认捕获整个系统的混音；翻译只做本地 Ollama，云端 OpenAI-compatible 地址与 API Key 延后到 v2。
- 延迟优先：允许同一句话被多次识别并覆盖更新，接受文字增长、重复与轻微跳动，换取字幕更早出现。



## Tech Stack Selection
- 操作系统：Windows 10 2004 及以上、Windows 11，x64。
- 目标框架：`net8.0-windows`（实施第 2 阶段搭建解决方案时与 IPTV 现行 TFM 对齐确认，以能复用 Whisper.net 1.9.1 为准）。
- 应用形态：独立 WinForms 桌面程序，托盘常驻，无主播放窗口。
- 音频采集：NAudio WASAPI Endpoint Loopback，捕获默认播放设备混音。
- 音频处理：PCM 格式统一、16 kHz 单声道重采样、VAD/静音切分、分段缓冲。
- 语音识别：复用当前 IPTV 项目中的 Whisper.net 1.9.1 方案（`IptvDesktop.csproj:32-34`），`UseGpu=true` + Vulkan 优先、失败重建 CPU processor（`WhisperService.cs:134-167,411-447`）。现行源码无 `WhisperWorker.exe`/命名管道/`ggml_backend_load_all_from_path`，不得按已归档的旧子进程方案实施。依赖：`Whisper.net.Runtime`、`Whisper.net.Runtime.Vulkan`、`runtimes/vulkan/win-x64` 原生 DLL、目标机 `vulkan-1.dll`。
- 模型选型：使用多语言模型，默认 `small`（8 GB 显存下延迟与准确率的平衡点）；随项目复制 **base / small 两个多语言模型**（合计约 600 MB），设置中可切换，切换时重新加载并递增 GenerationId。`tiny` 不随包（准确率过低）；`medium`（约 1.5 GB）需要时由用户自行下载放到 Models 目录。必须是多语言权重，禁止 `.en` 英语专用模型。**所有运行依赖（NuGet 包还原产物、runtimes 原生 DLL、上述两个 ggml 模型文件）全部复制到本项目目录，独立部署，不依赖 `d:/iptv` 任何文件。**
- 模型来源：`d:/iptv/Models` 实测仅有 `ggml-small.bin`（多语言，直接复制）、`ggml-base.en.bin`（英语专用，**禁用**）、`ggml-small-cantonese.bin`（粤语专用，作为粤语场景可选模型一并复制）。多语言 `base` 无现成文件，由 `scripts/fetch-models.ps1` 从 HuggingFace 下载（本机走代理 127.0.0.1:7890，设 `HTTP_PROXY/HTTPS_PROXY` 环境变量）。
- Ollama 自动拉起：复制 IPTV 的 `OllamaLauncher` 思路随项目部署，启动时检测本地 11434 端口；未运行则自动拉起 Ollama 并确保所选翻译模型可用（缺失时给出明确安装提示），避免翻译链路静默失效。
- 性能边界：CPU 模式实测约 9 倍慢（11 秒音频约需 100 秒推理，见 `docs/LiveCaption/archive/P2-Whisper识别报告.md:26-34`）；CPU 仅保证功能可用，不保证实时性，v1 推荐 Vulkan GPU 环境。
- 翻译：复用当前项目的 OpenAI-compatible HTTP Chat Completions 翻译契约（`HttpTranslator.cs:185-197`）；v1 只连接本地 Ollama（默认 11434），云端地址延后到 v2。
- 配置：JSON 配置，保存在 `%LOCALAPPDATA%\\GlobalSubtitle\\v1\\settings.json`。
- 日志：轻量本地日志，默认只记录错误、状态、性能摘要，不记录完整音频文本。
- 测试：独立测试项目，优先覆盖音频管线、分段、翻译队列、配置读写和状态重置。

## Implementation Approach
采用“独立新建、复制适配、绝不改 IPTV”的策略。

当前 IPTV 的字幕链路已经稳定，但 `VlcAudioOutput` 与 LibVLC 强耦合，不能直接用于全局系统音频。因此新项目不修改 `d:/iptv`，而是从当前项目中复制可移植模块到新解决方案，在命名空间、接口和入口层做适配。

核心链路：

1. WASAPI Loopback 采集系统混音。
2. 音频管线把不同采样率、声道格式统一为 16 kHz 单声道 float PCM。
3. 使用静音检测和最大长度切分形成 utterance。
4. Whisper 按用户强制指定的语言识别原文（滚动窗口产生 Partial，切分完成产生 Final）。
5. 强制语言为中文时直接显示、不翻译；选外语时 Partial 与 Final 都提交 HTTP 翻译：Partial 用极简 prompt 快速翻译并最新覆盖，Final 用完整 prompt 翻译并入 FIFO 保序。
6. 字幕窗口通过线程安全方式刷新文本，同句新结果直接覆盖旧文本；Final 到达即作废该 utterance 所有在途 Partial 译文。

关键决策：
- 不抽取共享类库作为 v1 方案。虽然共享库更 DRY，但会改动当前 IPTV 工程，风险高；复制适配可以保护已稳定播放器。
- v1 使用系统默认设备混音，简单可靠，能覆盖本地播放器和 YouTube 浏览器场景；按进程抓音复杂度高且 Windows 10 兼容性差，列为后续阶段。
- **v1 启用滚动窗口 Partial，延迟优先**：IPTV 的 `StreamingPreview` 默认 false（`SubtitleOptions.cs:58`），打开后每 1 秒对整句缓冲重跑一次 `ProcessAsync`（`SpeechChunker.cs:198-208`），非增量解码。v1 主动开启并调小滚动间隔以尽早出字；同一 utterance 的新 Partial 直接覆盖旧文本，允许文字增长、重复与轻微跳动。**不把重复文本过滤当作正确性要求**（IPTV 的 `SpeechRecognitionWorker.cs:260-271` 同 Seq 同文本跳过、`WhisperService.cs:230-232` 与 `_lastAcceptedText` 相同丢弃的过滤需慎用，不得吞掉合法的更新）。Final 段落稳定后固定。Whisper 推理期间采集线程必须继续运行，不得互相阻塞。
- **翻译队列：Partial 极简 prompt 最新覆盖 + Final 完整 prompt 有界 FIFO 保序**：IPTV 的 capacity-1 单槽会无条件覆盖槽内旧 Final（`TranslationWorker.cs:74-88`），且 Final 提交无 seq 校验（`:185-187`）；v1 分两条路径（用户确认方案 C）：
  - **Partial 路径**：用极简 system prompt（只翻当前短句、不带上下文、限制输出长度）追求快速返回；同一 utterance 的新 Partial 译文覆盖旧译文，旧译文全部丢弃以追上语音。
  - **Final 路径**：用完整 prompt（带上下文与术语约定）翻译，入有界 FIFO 按 Sequence 保序；不同 utterance 的 Final 不得互相覆盖。队列满时明确上报过载并记录丢弃数，不得静默丢 Final。
  - **并行消费**：两条路径由两个独立的 Translation Worker 并行消费——Partial Worker 只处理极简 prompt 快速请求，Final Worker 只处理完整 prompt 慢请求；Final 的 4.5 秒级翻译不得阻塞 Partial 的快速翻译（否则字幕延迟整体飙升）。
  - **取消语义**：客户端取消 HTTP 请求不会让 Ollama 服务端停止推理，堆积废弃请求反而更慢。因此 Partial 主要靠极简 prompt 压低单次耗时，不依赖取消；确需取消时按"到达序号"过滤迟到的旧译文，避免覆盖新译文。
  - **Final 作废在途 Partial**：Final 一旦到达，立即作废该 utterance 所有在途 Partial 翻译请求与结果（按 Sequence 标记），防止迟到的 Partial 译文回退已固定的 Final 字幕。
  - Ollama 单句完整翻译实测约 4.5 秒（`hy-mt3`），极简 prompt 的 Partial 路径需实测压到远低于此值；若仍追不上语音，优先缩短 prompt/输出长度，不回头改队列语义。
- **GenerationId（会话生命周期）与 Sequence（会话内段序号）分离并贯穿全链路**：AudioBlock → Utterance → RecognitionResult → TranslationRequest → TranslationResult → Subtitle。启动/停止/设备/语言/模型变化递增 GenerationId；每个异步结果提交前校验 GenerationId，停止时取消在途任务并清空旧队列，不能只靠 UI 忽略。

性能与复杂度：
- 音频采集和重采样是线性处理，复杂度 O(n)，每帧只做一次转换和拷贝。
- 主要瓶颈是 Whisper 推理和翻译请求。
- 缓解策略（以下为测试起点，非最终值，需用固定音频实测标定）：静音结束阈值 500 ms、最短语音段 500 ms、最大语音段 8 s、前后重叠 200–300 ms（需做重叠去重）、音频缓冲按时间有界；WASAPI `DataAvailable` 回调只做 PCM 复制入自有缓冲，不做 Whisper 推理、HTTP 翻译、重采样或 UI 更新；Whisper GPU 优先且 CPU 不保证实时；翻译有界 FIFO；UI 只做轻量 BeginInvoke 更新。

## Implementation Notes
**文件复用分级**（只读复制，不修改 `d:/iptv` 任何原文件；实施时必须按此分级，禁止整文件照搬）：

| 级别 | 文件 | 依据与处理方式 |
| --- | --- | --- |
| 原样复制 | `Audio/AudioBuffer.cs` | 纯 C# 线程安全有界环形缓冲，`Write(ReadOnlySpan<float>)`/`Read`，带 `DroppedSamples` 计数，无第三方依赖（`AudioBuffer.cs:7,16-21,41-104`）；WASAPI 回调拿到的 float PCM 可直接写入。 |
| 适配 | `Audio/AudioResampler.cs` | 依赖 NAudio `WdlResamplingSampleProvider`，且硬编码 48 kHz/2ch→16 kHz/1ch（`AudioResampler.cs:1-2,13-16,30-34`）；须按设备实际 `WaveFormat` 参数化，设备切换后重建重采样器。 |
| 适配 | `Speech/WhisperService.cs`、`Speech/SpeechRecognitionWorker.cs`、`Audio/SpeechChunker.cs` | 可整体搬迁，但耦合 `SubtitleOptions`/`AppLog`/`CacheStore`，需拆依赖；**开启** `StreamingPreview` 并调小滚动间隔，Final + Partial 都要输出。注意须一并带上 3 个 NuGet 引用、`runtimes/{win-x64,vulkan/win-x64}` 原生 DLL 与 ggml 模型文件。 |
| 适配 | `Translation/ITranslator.cs`、`Translation/HttpTranslator.cs`、`Translation/TranslationWorker.cs` | 纯 HTTP/调度逻辑无 IPTV 概念，但须把单槽覆盖改为有界 FIFO + Sequence；`HttpTranslator` Endpoint/Model 默认为空（`SubtitleOptions.cs:191-203`），需给新项目的默认值。 |
| 必须重写 | `Subtitle/SubtitleCoordinator.cs`、`Subtitle/SubtitleForm.cs` | 绑死 `VlcAudioOutput.IsAttached/RecognitionBuffer`、`OnChannelSwitching`、`UpdateVideoBounds(Rectangle)` 画面锚定与 WinForms 句柄（`SubtitleCoordinator.cs:16,31,56-57,61-71,146-166,176-196,235-263`；`SubtitleForm.cs:11,20-35,170,246-269,338-346`）。仅 `NextGeneration()` 的 `Interlocked.Increment` + `Func<long>` 注入模式可抽离复用。 |

- 新项目必须移除 IPTV 专属概念：频道、播放列表、VLC 播放器、LibVLC 回调、视频解码设置。
- **WASAPI 采集回调必须与识别/翻译彻底隔离**：`DataAvailable` 内只复制有效 PCM 到自有缓冲并入有界队列，禁止在其中做 Whisper 推理、HTTP 请求、长时间重采样或 UI 更新；NAudio 提供的缓冲区引用不得长期保存。共享模式输出不一定是 IEEE float：若为 16-bit/24-bit PCM，须在采集回调内按 `WaveFormat` 先转成 float 交错再写入 `AudioBuffer`；`AudioDataEventArgs` 始终携带原始格式，重采样器按实际格式参数化。采集阶段尽量不丢音频；识别阶段过载可丢弃未处理旧段，但必须记录丢弃数量。
- **音频设备变化分三态处理**：①默认播放设备被拔掉→停止采集、报告状态、等待设备变化；②Windows 默认设备切换→重新绑定新默认设备；③用户手动指定的设备被拔掉→报告设备不可用、等待恢复。使用 Windows 音频设备通知而非单纯轮询；采样率/声道/位深变化时重建重采样器，不能沿用旧格式。提供「跟随默认设备」与「固定指定设备」两种模式。
- **WASAPI 静默失效检测**：设备切换后，已在播放的音频流可能继续写入旧设备，导致新采集设备无任何数据且不报错。必须用「连续 N 秒（建议 5 秒）无有效音频样本 + 设备枚举发生变化」的联合条件判定静默失效，触发重新枚举并重建采集；仅监听设备变化事件不足以发现此类情况。状态栏/托盘需明确区分「无音频输入」与「正常静音」，避免用户误以为程序卡死。
- **VAD 分段需独立封装并重新标定**（`AudioBuffer` 不做静音判断）：IPTV 默认静音 380 ms、最大 6 s、Overlap 300 ms（`SubtitleOptions.cs:51-56`）是针对英文调优的初始值；新场景需实测调整，相邻段重叠部分必须有去重机制，避免重复识别同一句话。
- **模型与依赖独立部署**：所有运行依赖（NuGet 还原产物、`runtimes/{win-x64,vulkan/win-x64}` 原生 DLL、ggml 模型文件）全部复制到本项目目录，构建脚本 `build-publish.ps1` 负责打包，运行时不读取 `d:/iptv` 任何文件。随包模型为 base / small（多语言）+ 可选 small-cantonese；模型默认 `small`，设置中可切换 base/small/medium（medium 需用户自行下载）；切换时重新加载并递增 GenerationId。`scripts/fetch-models.ps1` 负责补齐需下载的模型（多语言 base，走代理 127.0.0.1:7890）。
- **多语言识别策略（强制语言）**：用户必须在设置/托盘中手动指定识别语言（中文/英语/日语/韩语/粤语等），Whisper 推理固定传入该语言，**不做自动语言检测**——避免短 Partial 段语言抖动导致字幕在"直接显示"与"送翻译"之间反复横跳。语义简化为：**选中文 → 识别结果直接显示、不进翻译链路；选外语 → 全部进翻译链路翻成中文**。粤语需显式选择对应语言项，不承诺自动纠正；句内混合语言不保证完美处理。
- **翻译配置统一（v1 仅本地 Ollama）**：Endpoint/Model/Timeout 沿用 IPTV 配置语义，默认指向本地 Ollama 11434 并走 warmup；云端地址、API Key 与 DPAPI 保护延后到 v2。Endpoint 修改后提供连接测试；请求需有连接/读取超时；服务不可用时按间隔重试，模型不存在时给出明确错误。**本地 Ollama 未运行时由内置 `OllamaLauncher` 自动拉起**（复制 IPTV 思路），并检测所选翻译模型是否就绪，缺失则托盘明确提示安装命令。Partial 与 Final 使用两套不同的 prompt 模板（极简 / 完整），均在配置中可调。
- **字幕显示时序（延迟优先）**：Partial 一有结果就立即显示；同一 utterance 的新 Partial 覆盖旧文本，允许重复/更新/轻微跳动，不做"相同文本即丢弃"的过滤。选外语时 Partial 与 Final 都送翻译：Partial 极简译文最新覆盖，Final 完整译文按 Sequence 保序替换；**Final 到达即按 Sequence 作废该 utterance 的所有在途 Partial 译文，迟到的 Partial 结果一律丢弃，不得回退已固定的字幕**。选中文时不送翻译，直接显示。字幕显示时长、连续字幕清除时间与新字幕替换策略独立配置，不绑定识别分段长度。翻译失败时默认显示识别原文并在托盘提示错误，避免字幕完全空白。
- **字幕绘制抗闪烁**：`Label.Text` 逐次赋值会导致 Partial 高频覆盖时明显闪烁。`SubtitleOverlayForm` 采用双缓冲自绘（`SetStyle(ControlStyles.OptimizedDoubleBuffer | AllPaintingInWmPaint | UserPaint, true)`，重写 `OnPaint` 用 `TextRenderer.DrawText`/`Graphics.DrawString` 绘制），或直接绘制到位图再贴图；只更新变化的文本区域，避免整窗重绘。
- **字幕窗口置顶**：沿用 `WS_EX_TOOLWINDOW`、`WS_EX_NOACTIVATE`、`TopMost`、`ShowInTaskbar=false` 机制避免抢焦点。仅靠 `TopMost` 会被后来置顶的播放器/浏览器盖住，因此增加「强制置顶」开关（托盘菜单 + 设置项）：开启后由一个 2 秒 Timer 调用 `SetWindowPos(handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE)` 周期性重新置顶；关闭时只靠基础层省资源。每次字幕刷新时顺带调用一次 `SetWindowPos`，成本极低。独占全屏（DirectX 硬件翻转）绕过桌面合成器，任何窗口 API 都无法覆盖，明确不保证。
- 点击穿透与拖动冲突通过「默认穿透 + 托盘切换到编辑模式允许拖动 + 拖动结束恢复穿透」解决。
- 日志不得记录完整识别原文或敏感内容，默认只记录长度和耗时；调试开关打开时才允许详细文本。

## Architecture Design

```mermaid
flowchart LR
    A[本地播放器或浏览器 YouTube] --> B[Windows 默认播放设备]
    B --> C[WASAPI Loopback Capture]
    C --> CQ[Bounded RawAudio Channel]
    CQ --> D[AudioPipeline 16k Mono PCM + VAD 分段]
    D --> UQ[Bounded Utterance Queue 有界背压]
    UQ --> E[Whisper Worker 滚动窗口识别 Partial + Final]
    E --> F{强制语言为中文?}
    F -- 是 --> S[SubtitleCoordinator 按 Sequence 排序提交]
    F -- 否 --> PQ[Partial 极简译文 覆盖槽]
    F -- 否 --> TQ[Translation FIFO Queue 完整译文 保留 Final]
    PQ --> G1[Partial Translation Worker 极简 prompt]
    TQ --> G2[Final Translation Worker 完整 prompt]
    G1 --> S
    G2 --> S
    S --> I[GlobalSubtitleOverlay 置顶字幕条]
    J[Tray Settings 配置] --> C
    J --> D
    J --> E
    J --> G
    K[AppCoordinator GenerationId 会话作废] --> C
    K --> UQ
    K --> S
```

组件边界：
- `SystemAudioCapture`：只负责抓系统音频和设备状态，不认识 Whisper；回调只做 PCM 复制与入队。
- `AudioPipeline`：只负责 PCM 标准化和 utterance 分段（VAD 独立封装，重叠去重），不认识翻译。
- `SpeechEngine`：只负责音频到原文，输出带 GenerationId + Sequence 的 Partial/Final，不关心字幕窗口；v1 启用滚动窗口 Partial 降低延迟。
- `TranslationEngine`：只负责原文到中文；Partial 走最新覆盖槽（旧译文丢弃），Final 走有界 FIFO 保序、不同句子 Final 不互相覆盖，不关心音频来源。两条路径各由独立 Worker 并行消费。
- `SubtitleCoordinator`：按 GenerationId + Sequence 校验并排序提交，防止旧会话结果污染新会话。
- `GlobalSubtitleOverlay`：只负责显示文本，不参与识别或翻译，位于 `GlobalSubtitle.App` 项目。
- `AppCoordinator`：负责生命周期、GenerationId 递增、设备/配置变更、错误恢复和各模块连接。
- **依赖约束：`GlobalSubtitle.Core` 禁止引用 `System.Windows.Forms`、`SubtitleOverlayForm`、`NotifyIcon` 或任何 UI 控件，只通过接口向外发字幕/状态事件；UI 层放在 `GlobalSubtitle.App`。**
- 模块间用有界 `Channel<T>` 连接（`RawAudioChannel` → `UtteranceChannel` → `TranslationChannel`），不使用共享 `ConcurrentQueue` 或为每个音频块创建 `Task.Run`。UI 更新通过 `BeginInvoke`/`SynchronizationContext`。

## Directory Structure
项目直接建在当前工作目录 `d:/准实时系统翻译`，不另建 `d:/GlobalSubtitle` 顶层目录；解决方案与子项目作为该目录下的子项创建。

```text
d:/准实时系统翻译/
├── GlobalSubtitle.sln
│   # [NEW] 独立解决方案，不引用或修改 d:/iptv/iptv.sln。
├── README.md
│   # [NEW] 使用说明：启动、托盘操作、语言选择、模型路径、Ollama 配置、已知限制。
├── docs/
│   └── GlobalSubtitle-设计说明.md
│       # [NEW] 记录范围、架构、配置项、验证步骤和后续路线。
├── scripts/
│   ├── build-publish.ps1
│   │   # [NEW] 构建并发布 Windows x64 多文件版本，包含运行库、原生 DLL、配置模板。
│   ├── fetch-models.ps1
│   │   # [NEW] 补齐需下载的模型（多语言 base，走代理 127.0.0.1:7890 从 HuggingFace 下载）；small/cantonese 从 d:/iptv/Models 只读复制。
│   ├── test-all.ps1
│   │   # [NEW] 运行全部单元测试和静态检查。
│   └── e2e-check.ps1
│       # [NEW] 端到端验证：本地播放器音频、浏览器音频、字幕置顶、停止恢复。
├── src/
│   ├── GlobalSubtitle.Core/
│   │   ├── GlobalSubtitle.Core.csproj
│   │   │   # [NEW] 核心类库项目，包含音频、识别、翻译、协调和日志模块。
│   │   ├── Models/
│   │   │   └── GlobalSubtitleOptions.cs
│   │   │       # [NEW] 精简配置模型：Audio/Speech/Translation/Subtitle/General，去除 IPTV 视频项。
│   │   ├── Configuration/
│   │   │   ├── OptionsStore.cs
│   │   │   │   # [NEW] 读取、规范化、保存 JSON 配置到 LOCALAPPDATA。
│   │   │   └── ModelLocator.cs
│   │   │       # [NEW] 定位 Whisper 模型和 native runtime，支持外部模型根目录。
│   │   ├── Audio/
│   │   │   ├── ISystemAudioCapture.cs
│   │   │   │   # [NEW] 系统音频采集接口，隔离 WASAPI 实现。
│   │   │   ├── WasapiLoopbackCaptureService.cs
│   │   │   │   # [NEW] NAudio WASAPI 默认设备环回采集、设备枚举、断开恢复。
│   │   │   ├── AudioBuffer.cs
│   │   │   │   # [NEW] 从 IPTV 原样复制的 PCM 环形缓冲区（无第三方依赖），负责累积和切块。
│   │   │   ├── AudioResampler.cs
│   │   │   │   # [NEW] 从 IPTV 适配的重采样器，须按设备 WaveFormat 参数化，统一为 16 kHz 单声道 float。
│   │   │   ├── AudioPipeline.cs
│   │   │   │   # [NEW] 连接采集、重采样、VAD 分段和 utterance 输出；重叠去重。
│   │   │   └── BoundedChannels.cs
│   │   │       # [NEW] 有界 Channel：RawAudioChannel / UtteranceChannel / TranslationChannel，集中定义容量与过载丢弃计数。
│   │   ├── Speech/
│   │   │   ├── WhisperService.cs
│   │   │   │   # [NEW] 从 IPTV 适配，保留 Vulkan/CPU 切换；强制传入用户指定语言、不做自动检测；模型可切换；须带 runtimes 原生 DLL。
│   │   │   └── SpeechRecognitionWorker.cs
│   │   │       # [NEW] 从 IPTV 适配，开启滚动窗口 Partial + Final，携带 GenerationId + Sequence；不做同文本过滤。
│   │   ├── Translation/
│   │   │   ├── ITranslator.cs
│   │   │   │   # [NEW] 翻译接口，兼容当前 IPTV 的同步和流式重载。
│   │   │   ├── HttpTranslator.cs
│   │   │   │   # [NEW] 从 IPTV 适配，调用 OpenAI-compatible HTTP 接口；v1 仅本地 Ollama；支持极简/完整两套 prompt 模板。
│   │   │   ├── OllamaLauncher.cs
│   │   │   │   # [NEW] 从 IPTV 适配：检测 11434 端口，未运行则自动拉起本地 Ollama，检查翻译模型就绪。
│   │   │   └── TranslationWorker.cs
│   │   │       # [NEW] 从 IPTV 适配并改调度：Partial 极简译文最新覆盖，Final 完整译文有界 FIFO 保序 + Sequence 校验 + Final 作废在途 Partial。
│   │   ├── Subtitle/
│   │   │   ├── ISubtitleSink.cs
│   │   │   │   # [NEW] 字幕输出抽象，便于测试和替换显示层。
│   │   │   └── SubtitleCoordinator.cs
│   │   │       # [NEW] 重写（IPTV 原版绑死 VLC/WinForms）：GenerationId + Sequence 校验排序、启停与错误状态。
│   │   ├── Logging/
│   │   │   └── AppLog.cs
│   │   │       # [NEW] 轻量日志，支持日志轮转、错误摘要和调试开关。
│   │   └── Diagnostics/
│   │       └── StatusReporter.cs
│   │           # [NEW] 统一向托盘 UI 报告状态、错误摘要和性能提示。
│   └── GlobalSubtitle.App/
│       ├── GlobalSubtitle.App.csproj
│       │   # [NEW] WinForms 应用项目，引用 GlobalSubtitle.Core。
│       ├── Program.cs
│       │   # [NEW] 单实例检查、高 DPI 设置、启动 ApplicationContext。
│       ├── TrayAppContext.cs
│       │   # [NEW] 托盘常驻、开始/停止、退出、设置入口、状态气泡。
│       ├── UI/
│       │   ├── SubtitleOverlayForm.cs
│       │   │   # [NEW] 重写（IPTV 原版依赖 WinForms 句柄和视频画面锚定）：置顶、无边框、半透明、拖动、点击穿透切换、强制置顶定时器、双缓冲自绘抗闪烁。
│       │   ├── SubtitleOverlayForm.Designer.cs
│       │   │   # [NEW] 字幕条控件布局和样式定义。
│       │   ├── SettingsForm.cs
│       │   │   # [NEW] 音频设备、语言、模型路径、Endpoint、Model、字幕样式设置。
│       │   └── SettingsForm.Designer.cs
│       │       # [NEW] 设置窗口布局。
│       └── Resources/
│           └── tray-icon.ico
│               # [NEW] 托盘图标。
└── tests/
    └── GlobalSubtitle.Tests/
        ├── GlobalSubtitle.Tests.csproj
        │   # [NEW] 独立测试项目。
        ├── AudioPipelineTests.cs
        │   # [NEW] 覆盖重采样、静音切分、最大段长、乱序缓冲和背压。
        ├── SpeechRecognitionWorkerTests.cs
        │   # [NEW] 覆盖滚动 Partial + Final、GenerationId + Sequence、同句覆盖更新（不做同文本过滤）。
        ├── TranslationWorkerTests.cs
        │   # [NEW] 覆盖 Partial 极简译文最新覆盖、Final 完整译文 FIFO 保序、Final 作废在途 Partial、迟到译文丢弃、错误上报。
        ├── OptionsStoreTests.cs
        │   # [NEW] 覆盖配置默认值、迁移、保存和损坏配置恢复。
        └── SubtitleCoordinatorTests.cs
            # [NEW] 覆盖启停、设备变化、语言变化、翻译失败回退原文。
```

## Key Code Structures
仅在多个模块共享且接口必须稳定时定义以下抽象。

```csharp
public interface ISystemAudioCapture : IAsyncDisposable
{
    event Action<AudioDataEventArgs> DataCaptured;
    event Action<AudioCaptureError> CaptureError;
    event Action<AudioDeviceChange> DeviceChanged;
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
    IReadOnlyList<AudioDeviceInfo> EnumerateDevices();
}

public sealed record AudioDataEventArgs(
    ReadOnlyMemory<byte> Data, WaveFormat Format, long Timestamp);
```

注意：`ReadOnlyMemory<byte>` 并不自动解决底层缓冲区生命周期问题。如果数据来自 NAudio 的临时缓冲区，仍必须复制到应用自有缓冲区（v1 采用简单复制，不引入内存池）。`StopAsync` 必须保证采集回调已停止、不再产生新数据；设备变化事件与采集异常事件分开；需防止 Stop/Start 并发导致设备重复初始化。

```csharp
public interface ISubtitleSink
{
    void ShowSubtitle(SubtitleItem item);
    void Clear();
    void SetPaused(bool paused);
    void ApplyStyle(SubtitleDisplayOptions options);
}

public sealed record SubtitleItem(
    string Text,
    bool IsPartial,
    long Sequence,
    long GenerationId);
```

- `SubtitleCoordinator` 依赖 `SubtitleItem` 的 `Sequence`/`GenerationId` 实现"按 Sequence 排序提交"与"Final 作废在途 Partial"；字幕显示层不解析这两个字段的含义，只负责按收到的条目渲染。

```csharp
public sealed record Utterance(
    string Text,
    string Language,
    bool IsPartial,
    long Sequence,
    long GenerationId);
```

- `GenerationId` 表示会话生命周期，`Sequence` 表示会话内音频段顺序，两者不得混用。识别结果、翻译请求/结果均携带这两个字段，异步提交前校验 `GenerationId`，翻译结果按 `Sequence` 排序提交。
- v1 中 `IsPartial` 生效：滚动窗口 Partial 反复更新同一 utterance，新 Partial 覆盖旧文本；Final 到达后固定。不做"相同文本即丢弃"的过滤，避免吞掉合法更新。



## 设计风格
整体采用极简、清晰、低干扰的桌面工具风格。核心界面不是主窗口，而是屏幕底部居中的悬浮字幕条，尽量不遮挡视频和网页内容。

## 页面与区块

### 1. 悬浮字幕条
无边框半透明黑底字幕条，默认底部居中置顶显示。文字白色大字，单行或两行自动换行。支持拖动、点击穿透、透明度调整、显示时长调整。隐藏时不抢占任务栏。

### 2. 托盘菜单
系统托盘常驻，左键显示简洁状态菜单：开始捕获、停止捕获、识别语言切换（中文/英语/日语/韩语/粤语）、显示/隐藏字幕条、强制置顶开关、编辑模式（拖动）开关、设置、退出。菜单只显示当前状态，不做复杂信息堆叠。

### 3. 设置窗口
轻量 WinForms 设置面板。包含音频设备、识别语言、Whisper 模型路径、Ollama Endpoint、翻译模型、字幕字号、颜色、透明度、点击穿透开关、强制置顶开关。分组清晰，修改后立即可见。

## 交互设计
启动时默认进入托盘并显示字幕条空框；开始捕获后显示状态。滚动窗口 Partial 一有结果就显示，同一句子会随新 Partial 反复覆盖更新——文字增长、重复、轻微跳动均为预期行为，用于换取更低延迟；Final 到达后文本固定。Partial 和 Final 都送翻译：Partial 译文覆盖上一条，Final 译文按 Sequence 替换；中文直接显示。识别语言由用户在托盘/设置中强制指定，不做自动检测。翻译失败时保留原文并短暂显示错误提示。字幕显示时长、连续字幕清除时间与新字幕替换策略独立配置，不绑定识别分段长度。点击穿透为默认状态，托盘切换到编辑模式后允许拖动，拖动结束恢复穿透。

## 响应式与多显示器
适配高 DPI；字幕条位置基于当前主屏工作区计算。v1 做基础多显示器支持：字幕条跟随最后拖动到的屏幕（多显示器独立位置配置列为 v2）。置顶按场景验收：普通窗口必须置顶，浏览器 F11 全屏与 YouTube 全屏必须实测通过，Windows 全屏优化场景需实测；强制置顶开启时用 2 秒 Timer 调 `SetWindowPos(HWND_TOPMOST)` 兜底，独占全屏（DirectX 硬件翻转）不保证覆盖。



## Agent Extensions

### SubAgent
- **code-explorer**
  - Purpose: 精确定位 d:/iptv 中可复制、可适配的字幕识别、翻译、音频缓冲和悬浮窗代码。
  - Expected outcome: 输出可复用文件清单、接口边界、耦合点和禁止复制的 IPTV 专属代码。

### Skill
- **test-driven-development**
  - Purpose: 在核心管线实现前先定义失败测试，覆盖音频分段、翻译覆盖、GenerationId 与配置恢复。
  - Expected outcome: 形成可重复运行的核心测试，确保后续实现有明确验收标准。

- **ui-ux-pro-max**
  - Purpose: 规范置顶字幕条、托盘菜单和设置窗口的视觉层级、对比度、间距与无障碍检查。
  - Expected outcome: 字幕条低干扰、高可读，设置界面清晰一致，并通过交付前 UI 检查清单。

- **verification-before-completion**
  - Purpose: 在声称完成前执行单元、集成和端到端验证，覆盖本地播放器音频与浏览器 YouTube 音频。
  - Expected outcome: 提供实际运行证据，确认字幕显示、置顶、停止恢复和错误回退均符合预期。

## TODOS

- [ ] 用 [subagent:code-explorer] 提取可复用字幕模块
- [ ] 搭建独立 WinForms 解决方案与配置模型
- [ ] 用 [skill:test-driven-development] 编写核心管线失败测试
- [ ] 实现 WASAPI 环回采集与音频标准化管线
- [ ] 接入 Whisper 识别与 Ollama 翻译链路
- [ ] 用 [skill:ui-ux-pro-max] 实现置顶字幕条与托盘设置
- [ ] 用 [skill:verification-before-completion] 完成端到端验证与发布脚本

## v1 验收标准

只列功能主链路的核心 8 项；连续长跑与多显示器独立位置列为 v2（见下）。识别准确率与字幕延迟使用固定测试音频实测，不预设统一延迟指标。

| # | 验收项 | 完成标准 |
| --- | --- | --- |
| 1 | 音频来源 | 本地播放器音频与浏览器 YouTube 音频均可捕获并出字幕；不额外连接音频源。 |
| 2 | 音频格式 | 按设备实际采样率/声道/位深正确重采样为 16 kHz 单声道；设备切换后能重建重采样器。 |
| 3 | 识别语言 | 英语、日语、韩语分别用固定音频在强制指定语言下实测通过；中文直接显示不经过翻译；粤语用显式选择路径验证；无自动检测路径。 |
| 4 | 翻译链路 | 本地 Ollama 未运行时能自动拉起、Endpoint 可连接测试；翻译失败回退原文；Partial 极简译文最新覆盖、Final 完整译文不丢失且按 Sequence 保序；Final 到达后迟到的 Partial 译文不会回退字幕。 |
| 5 | GPU/CPU | Vulkan GPU 初始化成功时使用 GPU；初始化失败能记录原因并降级 CPU 继续运行（不承诺 CPU 实时性）。 |
| 6 | 停止恢复 | 停止后不再产生新字幕；重启后旧会话任务不污染新会话；设备变化能恢复或明确报告错误。 |
| 7 | 字幕窗口 | 不抢焦点、可置顶、可拖动；点击穿透与编辑模式切换正常；强制置顶开关开启后 2 秒 Timer 重置顶有效；普通窗口与浏览器全屏实测通过（独占全屏不保证）。 |
| 8 | IPTV 隔离 | 原项目文件与运行行为不发生变化；新解决方案不引用 `d:/iptv/iptv.sln`。 |

## v2 后续路线（不在 v1 范围）

按进程单独抓音、连续 60 分钟长跑稳定性验证、多显示器独立字幕位置配置、字幕历史记录、SRT 导出、多语言字幕同时显示、识别模型不停机热切换（v1 切换需重开会话）、自动检测 Ollama 模型、云端 OpenAI-compatible 地址 + API Key（DPAPI）、完整快捷键体系。（真流式滚动 Partial 已在 v1 启用，不再属于 v2。）

## 建议开发顺序

| 阶段 | 工作内容 | 完成条件 |
| --- | --- | --- |
| 1 | 检查 IPTV 原有代码 | 确认可复制模块、依赖和实际 GPU 后端（本次只读核查已完成）。 |
| 2 | 新建独立解决方案 | 编译成功，不引用 IPTV 工程，Core 不依赖 WinForms。 |
| 3 | WASAPI Loopback | 能持续捕获系统声音并保存 PCM。 |
| 4 | 音频管线 | 重采样、分段、VAD、有界队列与过载计数测试通过。 |
| 5 | Whisper | 强制语言下多语言识别正常，GPU/CPU 降级正常，滚动 Partial + Final 输出正常，模型可切换。 |
| 6 | Ollama | 本地 Ollama 自动拉起、极简/完整双 prompt 翻译、超时、失败回退、Partial 覆盖 + Final FIFO 保序 + Final 作废在途 Partial 正常。 |
| 7 | 字幕窗口 | 置顶、强制置顶 Timer、拖动、穿透切换、DPI、双缓冲抗闪烁测试通过。 |
| 8 | 托盘和设置 | 生命周期、配置持久化、设备变化处理正常。 |
| 9 | 集成测试 | 完成上述 8 项 v1 验收，端到端留痕。 |