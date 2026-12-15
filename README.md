# LECTOR 0.2.0

**LECTOR 是集 AI 对话、快捷辅助阅读、句法分析与语法树可视化于一体的桌面阅读工具。** 阅读时随时唤起悬浮对话，对选中文字进行解释、拓展和连续追问；精读长难句时进入句法工作室，通过语义块、语法树和原文联动理解句子结构。支持 Windows 10/11 x64 和 macOS 15 及以上版本。

## 下载安装

| 系统 | 最新安装包 |
| --- | --- |
| Windows 10/11 x64 | [下载安装程序（EXE）](https://github.com/Smash64/Lector/releases/latest/download/LECTOR-Windows-x64-Setup.exe) |
| macOS 15+ · Apple 芯片 | [下载 Apple 芯片版（DMG）](https://github.com/Smash64/Lector/releases/latest/download/LECTOR-macOS-arm64.dmg) |
| macOS 15+ · Intel 芯片 | [下载 Intel 版（DMG）](https://github.com/Smash64/Lector/releases/latest/download/LECTOR-macOS-x64.dmg) |

推送到 `main` 后，GitHub Actions 会自动构建并发布安装包。上面的链接始终指向最近一次成功发布的版本。可在 [发行版](https://github.com/Smash64/Lector/releases) 下载旧版本，或在 [打包进度](https://github.com/Smash64/Lector/actions/workflows/installers.yml) 查看当前构建。

## AI 对话与辅助阅读

在阅读网页、文档或电子书时，通过快捷键唤起悬浮会话，将目标应用公开的选中文字带入草稿，结合 AI 解释生词、理解段落或继续追问。支持截图和 OCR，方便处理图片中的文字。

| 功能 | 阅读中的用法 |
| --- | --- |
| **AI 连续对话** | 围绕同一段文字追问，主工作区与悬浮会话共享消息、草稿和附件，保留阅读上下文 |
| **解释与拓展** | 在悬浮窗中使用快捷按钮调用 AI；可编辑按钮名称和提示词，添加自定义阅读指令 |
| **多种 AI 服务** | 可配置 ChatGPT、Antigravity CLI、Gemini CLI 或 DeepSeek API，按所选服务和模型进行对话与分析 |
| **截图与图片对话** | 将框选截图加入草稿；选择支持图片的模型后，可连同文字一起发送 |
| **OCR 辅助阅读** | 提取屏幕中的文字，校对后复制或加入会话，继续解释与分析 |
| **会话与档案管理** | 保存阅读讨论，搜索、分类和归档，便于回顾与复习 |

**常用对话与阅读快捷键**

| 操作 | Windows | macOS |
| --- | --- | --- |
| 唤起悬浮会话并读取公开选区 | `Alt+Shift+Space` | `⌥⇧Space` |
| 发送对话消息 | `Ctrl+Enter` | `⌘Enter`（也支持 `Ctrl+Enter`） |
| 框选截图加入会话 | `Alt+Shift+S` | `⌥⇧S` |
| 框选并识别文字 | `Alt+Shift+T` | `⌥⇧T` |

外部选区读取取决于目标应用是否公开选中文字。macOS 的选区读取与截图识别需要相应的辅助功能、屏幕录制权限。AI 对话和新句法分析需要配置可用的服务。

## 句法工作室

点击「分析」后，可立即从简易结构图切到语义块或语法树。三种视图共用本地初分和同一份模型回复。预览支持展开、折叠和原文定位。随着分析进行，分组、语法标签和译文会逐步更新。完整结果通过校验后才可导出并写入档案。重新分析时保留原有的完整结果。

对于有明确并列标记的长句，LECTOR 会让各分支参考完整原句，这可能增加模型输入用量。遇到主句后有两项明确并列说明的长句，ChatGPT 和 DeepSeek 可同时处理三部分。CLI 保持最多两路并行。切换视图不会增加请求。超时或网络中断时，长句分支最多自动重试一次。保留原文、账号、模型和语言设置，在同一进程内十分钟内重试可复用已经校验通过的分支。

| 功能 | 用途 |
| --- | --- |
| **简易结构图** | 顺着缩进阅读语法角色、原文和译文，点选一行查看原文位置。历史记录也可在本地生成简图 |
| **语法树可视化** | 用树状结构展示句子、主句、从句及其层级关系，帮助梳理长句的结构 |
| **语义块拆解** | 将句子分块呈现，结合分析说明理解各部分的含义与作用 |
| **原文联动** | 选择结构节点时定位并高亮对应原文，在完整句子与局部结构之间对照阅读 |
| **缩放与平移** | 调整语法树视野，查看较大的句子结构与细节 |
| **句法档案** | 保存分析结果，按分类管理并搜索，便于复习和再次阅读 |
| **导出与分享** | 导出可离线打开的 HTML，以及 SVG、PNG、PDF，用于笔记、打印与分享 |

**语法树示例**

![LECTOR 句法工作室语法树示例](docs/sentence-studio/syntax-tree.png)

**语义块示例**

![LECTOR 句法工作室语义块示例](docs/sentence-studio/semantic-blocks.png)

新分析需要配置可用的 AI 服务；已保存的句法分析可以离线查看。LECTOR 同时提供悬浮阅读、会话、截图与 OCR，方便将阅读中的文字送入分析流程。主工作区与悬浮会话共享本地消息、草稿和附件。

## 在 macOS 上安装

下载与芯片匹配的 DMG。打开磁盘映像，将 LECTOR 拖入「应用程序」。两种安装包均自带 .NET 运行时。

- `⌥⇧空格` 打开悬浮会话并读取目标应用公开的选区，`⌥⇧S` 框选截图，`⌥⇧T` 框选后使用 Apple Vision 提取文字。可在 **设置 → 截图和识别** 打开 macOS 的辅助功能和屏幕录制权限页面。
- 默认数据目录是 `~/Library/Application Support/LECTOR`。会话和句法档案沿用现有格式，ChatGPT 授权和 API 密钥保存在 macOS 钥匙串。
- 句法工作室可导出离线 HTML，以及 SVG、PNG 和 PDF。会话可导入、粘贴和保存图片。
- 测试包使用临时签名。初次打开时如果 Gatekeeper 拦截，可在 **系统设置 → 隐私与安全性** 中查看 LECTOR 的「仍要打开」选项。

在 macOS 上安装 .NET 10 SDK 后，在仓库根目录运行 `./scripts/publish-macos.sh`，由 `codesign` 和 `hdiutil` 生成两个 DMG。可传入 `osx-arm64` 或 `osx-x64` 单独构建，也可通过 `LECTOR_OUTPUT_DIR` 指定输出目录。

## 在 Windows 上运行发布版

运行下载的安装程序后，可从开始菜单打开 LECTOR。安装程序包含 .NET 运行时。

打开 `artifacts/publish/win-x64-chat-plus/LECTOR.exe`。发布版包含 .NET 10 Windows 桌面运行时，运行和分发时请保留同目录文件。

后续更新沿用这个发布目录。变更记录见 [修改日志](CHANGELOG.md)。

Windows OCR 使用系统已安装的语言组件。在 **Settings** 可以选择识别语言。系统 OCR 不可用时，**Review Capture** 仍可用于手工录入文字或将截图加入会话。

Microsoft 支持在有应用包标识的桌面程序中使用 Windows OCR。可用已有签名证书生成完整 MSIX，见 [MSIX 打包](docs/MSIX.md)。

| 操作 | 入口 |
| --- | --- |
| 浏览或批量删除会话 | 顶栏 **会话**显示会话预览卡片。顶栏 **档案**支持全文搜索、按归档状态筛选、创建分类和批量归类。两个页面均可多选删除会话 |
| 在工作区和悬浮会话间切换 | 点击 **悬浮会话** 或 **打开工作区**，当前窗口隐藏。由工作区打开悬浮会话时默认置顶 |
| 用键盘滚动对话 | 在浏览消息时按 **↑** 或 **↓**。在输入框里使用方向键移动光标 |
| 打开悬浮窗并读取选区 | `Alt+Shift+Space`。浮窗可见并置顶时，外部应用公开的选中文字会追加到草稿，可在消息框内校对 |
| 粘贴已复制的文字 | 手动复制目标应用的选区，再点击编写框的剪贴板图标 |
| 保存或发送会话消息 | 点击圆形上箭头或按 `Ctrl+Enter`。连接 AI 服务后可以发送文字，也可在悬浮窗点 **解释** 或 **拓展**。选择支持图片的模型时也可以发送截图 |
| 自定义快捷功能 | 在悬浮窗点 **＋**，编辑现有快捷按钮的名称和提示词，或添加最多四个自定义按钮 |
| 连接 AI | **设置 → AI 服务**，选择 ChatGPT、Antigravity CLI、Gemini CLI 或 DeepSeek API |
| 截图加入会话 | `Alt+Shift+S`、托盘 **截图** 或会话中的截图按钮。框选后，图片直接加入会话草稿 |
| 提取文本 | `Alt+Shift+T`。校对面板可复制识别文字，或将校对文字和可选截图加入会话 |
| 取消 | 框选时按 `Esc`，校对时点击 **取消** |
| 退出 | 在托盘菜单选择 **Exit**。关闭主窗口会隐藏到托盘 |

数据默认写入 `%LOCALAPPDATA%\LECTOR`。会话数据库名为 `conversations.db`。测试或演示可以通过 `--data-dir <绝对路径>` 选用独立目录。同一目录同一时间只允许一个 LECTOR 实例。

在 **设置** 中可切换界面语言和主题，在 **外观和语言 → 字号** 调整对话文字，并按相同比例缩放句法的原文和卡片。默认 AI 服务同时用于对话、快捷功能和句法。各服务会记住各自的模型设置，关闭设置窗口后自动保存。

| 服务 | 配置方式 |
| --- | --- |
| ChatGPT | 在设置中选择「使用 ChatGPT 继续」，并在系统浏览器完成授权。 [ChatGPT 授权与数据范围](docs/SIWC_INTEGRATION.md) |
| Antigravity CLI | 安装官方 Windows CLI，在终端运行 `agy` 并登录。LECTOR 自动查找 `agy.exe`，也可手动选择路径。可用 `agy models` 查看模型 ID。CLI 已配置 Gemini API Key 模式时也可继续使用。 [官方安装和登录](https://antigravity.google/docs/install/?tab=cli) |
| Gemini CLI | 安装 Gemini CLI 和 Node.js，填写 Gemini API Key 或配置 `GEMINI_API_KEY`。也支持已配置的 Vertex AI 环境（`GOOGLE_GENAI_USE_VERTEXAI=true`）。 [官方安装](https://geminicli.com/docs/get-started/installation/) · [认证方式](https://geminicli.com/docs/get-started/authentication/) |
| DeepSeek API | 填写 DeepSeek API Key，或配置 `DEEPSEEK_API_KEY`。点击「测试连接」可验证密钥并读取可用模型。默认使用 DeepSeek Flash，可接收截图。 [模型与能力](https://api-docs.deepseek.com/quick_start/pricing/) |

两个 CLI 接入都用于文字请求。输入 LECTOR 的 API Key 由当前 Windows 用户加密保存，也可以用「移除已保存的密钥」改回环境变量。Antigravity CLI 使用其自己的登录和会话存储机制。

ChatGPT 识图使用获授权账号的套餐额度，取决于模型的图片输入能力。发送前可在草稿中查看或移除图片。 [ChatGPT 授权与数据范围](docs/SIWC_INTEGRATION.md)

## 从源码构建

需要 Windows 10 2004 或更新版本、.NET 10 SDK 和可访问的 NuGet 源。SDK 可放到项目的 `.local/dotnet`，或用 `-DotnetPath` 指定可执行文件。依赖还原及 ChatGPT 连接需要网络，本地会话、捕获和 OCR 可离线使用。

```powershell
.\scripts\test.ps1
.\scripts\run-dev.ps1
.\scripts\publish-win-x64.ps1 -OutputDirectory .\artifacts\publish\win-x64-chat-plus
```

脚本适用于 PowerShell 7，也可直接运行 `dotnet restore LECTOR.sln`、`dotnet build LECTOR.sln -c Release` 和 `dotnet test LECTOR.sln -c Release`。

`-Optimize` 精简调试符号、WinForms 设计器组件和 .NET 桌面运行时语言资源。默认保留英语回退、法语、简体中文和繁体中文。用 `-KeepAllResourceLanguages` 保留全部运行时语言资源，或用 `-ResourceLanguages` 指定文化名称。用 `-IncludeSymbols` 同时发布 LECTOR 的调试符号。Windows OCR 的语言清单仍由操作系统管理。`-Zip` 会逐文件验证归档内容并生成同名 `.sha256` 校验文件。

```powershell
$archive = '.\artifacts\publish\LECTOR-0.2.0-win-x64.zip'
(Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
Get-Content -LiteralPath "$archive.sha256"
```

校验时比较两行开头的 SHA-256 值。

## 项目文档

- [界面与交互技术规格](docs/UI-INTERACTION-SPEC.md)
- [架构与已知限制](docs/ARCHITECTURE.md)
- [Windows 验收矩阵与测试记录](docs/TEST_PLAN.md)
- [数据与隐私](docs/PRIVACY.md)
- [ChatGPT 授权](docs/SIWC_INTEGRATION.md)
