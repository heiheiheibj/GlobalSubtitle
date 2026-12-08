# GlobalSubtitle — Windows 实时系统混音字幕

捕获 Windows 默认播放设备的系统混音（WASAPI Endpoint Loopback），Whisper 本地识别，Ollama 本地翻译，独立置顶字幕条实时显示中文字幕。**独立项目，不依赖也不修改 `d:/iptv`。**

## 自动更新

主程序托盘右键菜单有“版本 vX.Y.Z”和“检查更新...”，启动 8 秒后也会静默检查一次；环境助手窗口底部也有“检查更新...”。机制照搬 IPTV 项目：读取 GitHub Releases 最新版 → 版本比较 → **仅自动下载带有效 SHA-256 的 HTTPS 补丁** → 哈希校验 → 启动 PowerShell 替换脚本（等待两个进程退出 → 覆盖文件 → 启动助手 → 助手再拉起主程序）。补丁**同时更新主程序和环境助手**，跳过版本会记住。

发布新版本：

```
powershell -File scripts/publish-patch.ps1
```

生成 `publish/GlobalSubtitle-patch-<版本>.zip`（只含两个小 EXE 与独立依赖，不含模型）。在 GitHub 创建一个 tag 为 `v<版本>` 的 Release 并上传该 zip；GitHub 自动提供 asset 的 `sha256:` digest，客户端据此校验。没有任何 Release 时检查更新只写日志，不打扰用户；API 被限流时降级只提示不自动安装。

## 安装包（给小白用户）

运行 `powershell -File scripts/build-installer.ps1` 生成完整安装包：`publish/GlobalSubtitle-安装包/`（约 924 MB，含两个 Whisper 模型；**该包用于网盘分发，不放 GitHub Release**）。目录结构：

```
GlobalSubtitle-安装包/
├─ GlobalSubtitle.Installer.exe   ← 安装向导（自包含单文件，本身是安装包）
└─ payload/                       ← 主程序 + 助手 + 全部依赖 + 模型
```

用户双击 `GlobalSubtitle.Installer.exe`：选择安装目录 → 可选创建桌面/开始菜单快捷方式 → 安装（复制文件、显示进度）→ 完成后自动启动环境助手，助手配置好 Ollama 后再拉起字幕程序。批量部署可用静默参数：

```
GlobalSubtitle.Installer.exe --dir "D:\GlobalSubtitle" --no-shortcut --no-launch
```

## 一键环境助手（推荐小白用户）

日常使用统一双击 `GlobalSubtitle.Setup.exe`（与 `GlobalSubtitle.App.exe` 放同一目录），它检测完环境后会自动拉起字幕主程序。

发布用的助手是**框架依赖版**：`publish/setup/` 目录总共约 **0.2 MB**，其中 `GlobalSubtitle.Setup.exe` 只有 152 KB，.NET 依赖以独立文件形式放在同目录（`Setup.dll` / `.deps.json` / `.runtimeconfig.json`）。**必须把这个目录里的文件一起拷到 `GlobalSubtitle.App.exe` 所在目录**，不要只拷 EXE（只拷 EXE 会双击无反应）。助手故意不引用 Core，不会把 Whisper 原生库带进来。重新生成：

```
dotnet publish src/GlobalSubtitle.Setup/GlobalSubtitle.Setup.csproj -c Release -r win-x64 --self-contained false -o publish/setup
```

主程序本身只做一次轻量兜底检查，发现环境未就绪会自动转给助手并退出，不再弹窗问用户怎么装。助手会自动完成全部环境准备，无需手动安装 Ollama 或拉模型：

1. 检测显卡：有 NVIDIA(CUDA) / AMD 时提示可直接 GPU 加速；只有 CPU 时先明确告知“会明显变慢”，由用户决定是否继续
2. 查找 Ollama：PATH、常见安装路径、以及程序目录里的 `ollama-portable/`（便携版）
3. 没找到就询问是否自动下载安装：从 ModelScope 候选源下载，失败自动回退 GitHub 官方直链（约 1.7 GB）→ 解压到程序目录 → `ollama pull hy-mt3` → 启动服务，**全程有进度显示**
4. 已完成时直接提示就绪并自动启动字幕主程序

便携版与模型都放在 EXE 同目录 `ollama-portable/`（模型在 `ollama-portable/models`），不写系统盘；主程序启动时也会优先在这个目录找 Ollama。

## 快速开始

```
1. dotnet build GlobalSubtitle.slnx（或 powershell -File scripts/test-all.ps1）
2. 确保模型就位（见下），本地 Ollama 可用（未运行会自动拉起）
3. 运行 src/GlobalSubtitle.App/bin/Debug/net8.0-windows/GlobalSubtitle.App.exe
4. 托盘图标右键 →「开始字幕」
```

## 模型下载（GitHub 上不存放模型文件）

GitHub 仓库和 Release 里**只有代码与轻量补丁包（不含模型）**，请按下面方式获取模型，放到 `GlobalSubtitle.App.exe` 同目录的 `Models\` 文件夹（源码开发时为 `src/GlobalSubtitle.App/bin/Debug/net8.0-windows/Models/`）：

| 文件 | 获取方式 | 大小 |
| --- | --- | --- |
| `ggml-small.bin`（默认，必需） | HuggingFace whisper.cpp 官方仓库：[下载链接](https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin)；或运行 `powershell -File scripts/fetch-models.ps1` 自动下载（国内需代理 127.0.0.1:7890） | 465 MB |
| `ggml-base.bin`（低配备选） | 同仓库：[下载链接](https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin)；`fetch-models.ps1` 也会下载 | 142 MB |
| `ggml-small-cantonese.bin`（粤语可选） | 社区微调模型，无稳定官方源；从下方**完整离线安装包（网盘）**里取，或自己准备同类粤语 ggml 模型 | 181 MB |

**禁止使用 `.en` 英语专用模型**（随包模型均为多语言权重）。只有中文/英文需求时，下载 `ggml-small.bin` 一个文件即可；粤语识别才需要粤语模型，不装不影响其它语言。

## 完整离线安装包（含模型）

GitHub 不托管 646 MB 的模型文件。完整安装包（安装向导 + 主程序 + 助手 + 全部依赖 + 两个模型，约 924 MB）放在网盘：

> **网盘链接：待补充**（拿到链接后填在这里；如有提取码一并写明）

网盘包与 GitHub 源码/补丁是同一套程序，只是把模型也打进去了，适合完全离线或不想手动下模型的用户。GitHub README 支持放任何公开下载链接，网盘链接照常贴在这里即可。

## 关键设计（详见 PLAN.md）

- **延迟优先**：滚动窗口 Partial（同句新草稿覆盖旧草稿，允许文字跳动/重复），Final 后固定
- **强制语言**：托盘手动指定识别语言，不做自动检测；选中文→直接显示，选外语→全部翻译
- **翻译双 Worker**：Partial 极简 prompt（最新覆盖）/ Final 完整 prompt（有界 FIFO 保序）；Final 落地即作废同句在途 Partial，迟到译文不会回退字幕
- **GenerationId + Sequence 贯穿**：停止/重启/设备/语言/模型变化递增 GenerationId，旧任务物理清空
- **采集回调轻量**：只做 PCM 复制 + 格式转换入有界缓冲；静默失效 = N 秒无数据 + 设备枚举变化 → 重建采集
- **字幕窗口**：双缓冲自绘抗闪烁、`WS_EX_NOACTIVATE|WS_EX_TOOLWINDOW` 不抢焦点、默认点击穿透、托盘「编辑模式」拖动、「强制置顶」2 秒 Timer `SetWindowPos(HWND_TOPMOST)` 兜底（独占全屏不保证）

## 已知限制

- 无 Vulkan GPU 时 CPU 模式约 9 倍慢（11 秒音频约 100 秒），仅保证功能可用，不保证实时性
- 独占全屏（DirectX 硬件翻转）无法覆盖
- 按 60 分钟长跑、多显示器独立位置等稳定性项在 v2

## 热键

| 热键 | 功能 |
| --- | --- |
| 三连左 Ctrl | 开始 / 停止字幕 |
| Ctrl+Alt+Shift+M | 解锁拖动字幕条 / 锁定（拖动中字幕内容暂停刷新） |
| Ctrl+Alt+Shift+L | 循环切换识别语言（zh → en → ja → ko → yue） |
| Ctrl+Alt+Shift+D | 循环切换显示模式（只译文 / 双语 / 只原文） |

所有操作反馈显示在字幕条右下角（金色角标，停 3 秒消失）；等待类提示（如切换语言重载模型）常驻至完成，避免空框被误认为死机。

## 目录

```
src/GlobalSubtitle.Core   音频采集/重采样/分段/Whisper/翻译/字幕协调（无 UI 依赖）
src/GlobalSubtitle.App    WinForms 托盘/字幕窗/设置窗/AppCoordinator
src/GlobalSubtitle.Setup   环境助手 EXE：一键检测 GPU / 下载解压 Ollama / 拉模型 / 启动服务
tests/GlobalSubtitle.Tests 单元测试（翻译队列/分段/配置/重采样）
scripts/                  fetch-models.ps1 / build-publish.ps1 / test-all.ps1
PLAN.md                   设计方案与决策依据
```
