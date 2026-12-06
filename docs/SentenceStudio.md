# Sentence Studio V2

从 Lector 标题旁打开「句法」。工作区显示图标和文字，对话区显示图标。打开后铺满当前窗口的内容区，返回箭头回到进入前的页面。

## 使用

1. 打开「句法」后，粘贴原文。工作室会合并复制时带入的段内换行，保留空行分隔的段落。预览和分析使用整理后的同一份文本，并清理可识别的脚注编号，例如 `des chambres5 que` 中的 `5`。
2. 「AI 分析」沿用聊天的模型和推理强度，让 GPT 通读整句。结果区会先显示能在原文中核实的主干，随后可显示第一条从属关系。整份回复校验完成后，语义块和语法树即可展开、聚焦和导出。再次分析相同原文和设置时，会直接读取本版保存的完整分析。点「重新分析」可请求新结果，等待期间仍可阅读已有结构。
3. 用左、右箭头或 `Ctrl+←`、`Ctrl+→` 折叠或展开结构。层级不齐时，第一次前进只对齐到当前最深层，第一次后退只对齐到最浅的未展开分支。层级对齐后，再按一次进退一级。点击节点的「+」或双击节点只打开它的下一级。折叠时显示完整原文，展开后父级用 `où …` 等形式简写已显示的子级范围。点击结构项会高亮对应原文，选择原文也会定位对应成分。
4. 用工具栏的填充图标切换语义块和语法树。结构全屏按钮或 `F11` 会铺满当前显示器，按 `Esc` 或再次按 `F11` 恢复原窗口和双栏布局。语法树从左到右展开，支持触摸板横向平移。 [Windows 横向滚轮消息](https://learn.microsoft.com/en-us/windows/win32/inputdev/wm-mousehwheel)
5. 左上角的返回箭头回到原页面。再次打开工作室会恢复当前分析、层级、选区和阅读位置，已发出的分析可在后台完成。可随时通过「编辑原文」切换到另一段文字。
6. 「下载结构」首次默认选 PDF，之后沿用上次成功导出的格式。PDF、SVG、EMF 和语义块 PNG 按当前展开状态导出，包括滚动范围外的已展开节点。PDF 需要本机的 Microsoft Edge 或 Google Chrome。也可以选择 HTML，在一个离线文件里保存原文、语法树和语义块。HTML 打开时恢复当前视图、展开、选中和聚焦状态，之后可在浏览器里切换视图、双向高亮、展开折叠、聚焦与缩放。页面使用保存时已有的分析。选择格式和保存位置后才在本机生成文件。
7. 「历史」按最近分析时间显示已保存的原文预览。每段原文只保留一份原文和结构分析，重新分析时更新该条记录。点击预览即可打开，点击该行最左侧的「×」即可删除记录。

## 现有组件与接入

LECTOR 使用 .NET 10、WPF、SQLite 和共享的会话 ViewModel。升级前，既有 AI 提供器通过 `IAiProvider` 接收请求，流式文本由 Markdown 和 LaTeX 控件排版。ASCII 句法由快捷提示词生成，属于普通聊天文本。

- **分析服务**。`SentenceAnalysisService` 发送整理后的完整原文。模型返回层级、句法类型、关系说明和原文主干。`SentenceOutlineReader` 在本机核对引文和字符位置。主干预览只使用已完整收到并能唯一定位的行。正式结果在整份回复完成后校验并写入历史。
- **长引文**。整理后长度在 800 至 1,600 个 UTF-16 代码单元之间时，模型可以只传连续引文的首尾，工作室从原文还原中间的文字和标点。跨插入语的主干仍保留省略号。较短和更长的输入沿用原有整句提示。遇到短引文有歧义时，工作室在本次请求的时限内最多重试一次，要求给出完整引文。
- **模型与校验**。`SentenceAnalysisValidator` 检查字符范围、Unicode 边界、唯一性、父子包含关系和循环。`LegacyAnalysisAdapter` 兼容旧结构 JSON、Markdown 和 ASCII 标签，导入可以唯一定位的结构。
- **状态与视图**。`SentenceStudioState` 维护层级、展开折叠、节点与原文选择、聚焦范围。`SentenceStudioView` 使用可选择的文档视图、可调分隔线和虚拟化结构列表。宽屏使用双栏，窄窗使用上下布局，两个结构视图均可占满阅读区。
- **图形**。`SentenceGraphLayout` 计算树节点和连接线的位置，`SentenceGraphView` 管理节点选择、缩放、平移和视口，`SentenceGraphLines` 通过独立绘制层显示连接线。

## 统一数据模型

| 对象 | 主要字段与职责 |
| --- | --- |
| `SentenceAnalysis` | 原文、语言、翻译、下面各层、元数据及原始回复 |
| `SentenceSegment` | 句段编号、类型、字符范围、父子引用、对应翻译 |
| `SyntaxNode` | 句法类型和功能、范围、父子引用、可选原文主干 `Head`、解释、可信度 |
| `WordToken` | 位置、词元、词性、形态键值、词语对应结构 |
| `DependencyEdge` | 支配词、从属词、关系、解释和可信度 |
| `Annotation` | 指向句法节点或词语的语义、篇章、修辞、语境等注释 |
| `AnalysisMetadata` | 来源、可知的模型、语言、时间、版本及校验结果 |

范围使用 .NET UTF-16 的半开区间 `[startOffset, startOffset + length)`。原文由工作室提供，校验后的片段从原文切取。结构上的有效引用和语言分析本身的可信度分别保存。详见 [AI JSON Schema](SentenceStudio.schema.json)。

在线分析的输入上限为 12,000 个 UTF-16 代码单元，模型每层最多校验 600 项。图形和结构列表设有展示上限，长文可用聚焦模式查看指定范围。主窗口与悬浮窗口共享一份工作室状态，在本次 LECTOR 运行期间保留。

## 构建和运行

使用 Windows 和 .NET 10 SDK。在项目根目录还原和运行测试。

```powershell
dotnet restore LECTOR.sln
dotnet test LECTOR.sln -c Release
dotnet run --project tests/LECTOR.SentenceStudio.UiProbe -c Release
.\scripts\run-dev.ps1
```

如需隔离本地数据，可通过 `run-dev.ps1 -DataDirectory <绝对路径>` 启动。正式版本沿用 `artifacts/publish/win-x64-chat-plus/LECTOR.exe`。

## 关键界面

Windows 界面探针使用不激活前台的 WPF 测试窗口、测试语料和模拟 AI。传入 `-- --screenshots` 可生成语义块和语法树截图。
