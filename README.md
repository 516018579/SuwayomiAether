# Suwayomi Aether

一个基于 **Avalonia 12.1 + .NET 11** 的 Suwayomi 桌面客户端：磨砂玻璃界面、极光背景、克制的动效，以及把日文漫画气泡**自动框选并翻译成中文**的 AI 视觉翻译引擎。

![书架](docs/images/library-server.png)

## 亮点

| 能力 | 说明 |
| --- | --- |
| 🪟 磨砂玻璃 | 窗口级 `AcrylicBlur`（可开关）+ 应用内玻璃卡片（半透明填充 / 1px 发丝边 / 顶部高光），详情页封面使用真实 `BlurEffect` 做背景虚化 |
| 🌌 极光背景 | 自绘 `AuroraBackdrop`，四团径向渐变缓慢漂移（33ms 帧同步），强度可调 |
| 🎬 动效 | 页面切换 280ms `CrossFade`、卡片悬停上浮 + 缩放、气泡逐条弹入、阅读器顶栏/底栏 240ms 淡入淡出并在 2.6s 后自动隐藏 |
| 🔍 本地 OCR | 内置 **Sdcb.SimdPaddleOCR**（PP-OCRv6 Small，纯 C# 推理、模型随包嵌入），离线找出文字与气泡位置；不需要系统语言包、不需要显卡、不消耗 token。识别结果可直接叠层显示，也可交给纯文本模型翻译 |
| 🌐 AI 漫画翻译 | 兼容 OpenAI Chat Completions 的视觉模型（通义千问 VL / 智谱 GLM-4V / Gemini / Ollama / 自定义），默认先用**本地 OCR**（PaddleOCR PP-OCRv6，纯托管、模型内嵌）识别文字，再把纯文本交给模型翻译：不耗 token、不要求模型能读图；关闭该开关则退回「视觉模型直接看整页」的老路。两种方式都会把结果叠加成可点击的翻译层 |
| 📚 Suwayomi 接入 | GraphQL 客户端，兼容新旧版本 `NodeList` 与数组两种列表形态，读取书架、章节、图源、扩展 |
| 📖 书架详情 | 上半固定（封面 / 简介 / 操作），下半只有章节列表滚动；章节列表同样支持**方块网格 / 详细列表**两种视图（标题行右侧按钮切换），方块视图悬停显示完整标题与进度 |
| 🕘 阅读历史 | 侧边栏「历史」直接读取服务端章节进度，**同一部作品的多次阅读折叠成一行**（显示最近读的那话 + 「N 话」角标，点角标展开看其它话）（`chapters(filter: { lastReadAt: { greaterThan: "0" } }, order: [{ by: LAST_READ_AT, byType: DESC }], first: 60)`，一次请求带出 `manga { title thumbnailUrl source }`），按最近阅读倒序展示封面 / 话名 / 已读页码 / 相对时间，一键「继续阅读」回到那话；服务端不可用时自动回退到本机缓存的历史记录 |
| 📖 阅读模式 | 条漫（竖向连续滚动，默认）/ 单页 / 双页并排，工具栏一键切换并记住选择。条漫与 WebUI 一致：**上下话无缝拼接**，快滚到顶部 / 底部时自动把上一话、下一话接到上面 / 下面，每页图片之间**没有间隙**（直接首尾相接），只在每话之间插入一个「第 N 话」分隔条；上一话**不会预加载**，只有在本话顶部继续向上滚动时才会把上一话接到上方；跳页时遮罩只等到「目标页 + 它前面两张」解码完成就隐藏（目标页已缓存则无遮罩、瞬间到位，没有任何固定延时）；切换话数会自动回到该话第 1 页；页码、进度条与页轨随之切换到当前话；图片按视口虚拟加载，远处位图自动释放；图片解码后高度变化会自动重新锚定滚动位置，页码不会自行跳动；右下角常驻「选择章节」按钮（列表图标）可随手跳任意一话，面板内带搜索框与「当前 / 已读」标记；右上角「AI 翻译」一次翻译整话（逐页识别 + 逐页调用模型，底部提示条显示 `[当前页/总页数]` 进度），旁边的「清除翻译」会清掉本章已保存的翻译并中断正在进行的整话翻译；切换上一话 / 下一话时会先盖上一层**不透明遮罩**，等新话首图解码完成后才一次性替换；若目标页（或新话首图）已在内存缓存中，则直接瞬间切换、**不显示任何载入动画**；切话后自动回到新话第 1 页 |
| 🧩 扩展管理 | 读取服务端真实扩展图标，按语言排序，支持安装 / 更新 / 卸载 / 全部更新一键升级 / 刷新仓库，操作结果就地提示 |
| 🧪 离线演示 | 不连服务端也能浏览 12 部示例漫画与 3 张示例内页；翻译始终走你在设置里配置的模型 |

## 界面

| 书架 | 详情（头部固定，章节列表独立滚动） |
| --- | --- |
| ![书架](docs/images/library-server.png) | ![详情](docs/images/detail-sticky.png) |

| 阅读器 · 条漫（默认） | 阅读器 · 双页并排 |
| --- | --- |
| ![条漫](docs/images/reader-chapter-nav.png) | ![双页](docs/images/reader-spread.png) |

| 发现（默认「全部图源」，也可选单个图源；**切换图源会自动载入该图源的热门列表**） | 扩展（真实图标 + 安装/更新/卸载） | 设置 |
| --- | --- | --- |
| ![发现](docs/images/browse-all.png) | ![扩展](docs/images/extensions-server.png) | ![设置](docs/images/settings-server.png) |

| AI 翻译层 | 加载骨架屏 |
| --- | --- |
| ![翻译](docs/images/translation.png) | ![加载](docs/images/loading.png) |

## 快速开始

```powershell
dotnet build src\SuwayomiClient\SuwayomiClient.csproj
dotnet run --project src\SuwayomiClient\SuwayomiClient.csproj
```

首次启动默认进入**演示模式**：内置 12 部示例漫画，直接可读、可翻译。

发布：

```powershell
# 框架依赖发布：体积小，目标机需安装 .NET 11 桌面运行时
dotnet publish src\SuwayomiClient\SuwayomiClient.csproj -c Release -r win-x64 --self-contained false

# NativeAOT 发布：单文件原生 exe（约 115 MB），目标机不需要 .NET 运行时；需要 MSVC 生成工具
dotnet publish src\SuwayomiClient\SuwayomiClient.csproj -p:PublishProfile=FolderProfile
```

AOT 版本对反射敏感：XAML 一律使用编译绑定（`{CompiledBinding}` / 带类型转换的 `$parent[UserControl].((vm:XxxViewModel)DataContext)`），JSON 一律走
`System.Text.Json` 源生成上下文（`AppJsonContext`）或 `JsonText` 结构化拼装，新增这类代码时不要退回反射。

连接真实服务端：

1. `设置 → Suwayomi 服务`，把右上角的「演示模式」开关关掉（开关会显示为 **连接服务端**）；
2. 填入地址（默认 `http://localhost:4567`，支持 HTTP Basic Auth）；
3. 点 `测试连接` —— 结果显示在页面右上角的胶囊条里（成功会带服务端名称与版本号）；
4. 点右上角 `保存并应用` —— 会立刻重新拉取书架，不再需要重启。

> 演示模式开启时客户端**不会**访问上面的地址，设置页里会有黄色提示条说明这一点。
> 书架顶部会显示「已连接服务端 / 离线演示」与「服务端书架 / 示例数据」两个徽标，用来确认当前数据来源。

## AI 翻译

### 工作流程

1. 阅读器把当前页的**原始图片字节**发给视觉模型；
2. 模型返回严格 JSON：`{"blocks":[{"box":[x,y,w,h],"original":"…","translated":"…","kind":"speech","vertical":true,"confidence":0.96}]}`，坐标是 0–1 归一化；
3. 客户端解析（容忍 ```json 围栏、裸数组、千分位坐标），排序后交给 `TranslationOverlay`；
4. 翻译层按页面实际渲染矩形等比映射，逐条弹入；点击气泡可查看原文；
5. 结果写入 `<应用目录>\data\translations\{mangaId}-{chapterId}.json`，翻页不重复请求。

### 已适配的服务

| 提供方 | 默认 Base URL | 默认模型 |
| --- | --- | --- |
| 通义千问 Qwen-VL | `https://dashscope.aliyuncs.com/compatible-mode/v1` | `qwen-vl-max` |
| 智谱 GLM-4V | `https://open.bigmodel.cn/api/paas/v4` | `glm-4v-plus` |
| 月之暗面 | `https://api.moonshot.cn/v1` | `moonshot-v1-32k` |
| OpenAI | `https://api.openai.com/v1` | `gpt-4o-mini` |
| Gemini（OpenAI 兼容层） | — | — |
| Ollama | `http://localhost:11434/v1` | `llava` |
| 自定义 | 任意 OpenAI 兼容端点 | 任意 |

> 只填 Base URL / 模型 / API Key，其余由预设带出。`设置 → AI 漫画翻译 → 测试` 可先验证连通性。

### 成本与速度

- 一页一次请求，单页通常 2–6s；
- 温度默认 0.2，输出上限 3000 token；
- 失败重试 2 次（429 / 5xx 指数退避）；部分端不支持 `response_format` 时自动降级重试；
- 阅读器提供 `整话` 批量翻译，并对每页显示耗时与模型名。

## 交互速查

| 操作 | 快捷键 / 手势 |
| --- | --- |
| 翻页 | `→` `↓` `PageDown` `Space` / 滚轮下 |
| 上一页 | `←` `↑` `PageUp` / 滚轮上 |
| 上一话 / 下一话 | 右下角竖向排列的图标按钮（自上而下：选择章节、上一话、页码、下一话；页码分三行显示「当前页—总页数」），或 `[` `]` |
| 选择章节 | 右下角竖列最上方的列表图标，或 `L`；弹出面板（宽 440，方块视图每行 8 格）默认用**方块网格**显示章节，打开即定位到当前话（当前话高亮、**已读章节整格变灰**，悬停显示完整标题与进度），右上角按钮可在方块 / 列表两种视图间切换，两种视图都支持按话号 / 标题搜索；点任意一话直接跳转，`Esc` 关闭 |
| 跨话阅读 | 条漫滚到接近底部 / 顶部，自动把下一话 / 上一话拼接到下方 / 上方，无需切换 |
| 翻译整话 | `T` 或右上角「AI 翻译」：从当前话第 1 页逐页识别并翻译，进度显示在底部提示条 |
| 显示/隐藏翻译层 | `O` 或「翻译层」 |
| 阅读工具栏 | 常驻显示，不再自动隐藏 |
| 阅读历史 | 侧边栏「历史」：列表来自服务端 `lastReadAt`（每页 40 条，滚到底自动加载下一页），按作品折叠成一行；点「继续阅读」打开最近读的那话，点「N 话」展开该作品读过的其它话（每条可直接跳转）；列表是 `ListBox` + `VirtualizingStackPanel` **虚拟滚动**（只实例化可见行），按 `first`/`offset` **分页、滚到底自动加载下一页**，首屏一页若不足以撑出滚动条会自动再补两页；「刷新」重新拉取；服务端数据为只读（移除 / 清空只在离线回退的本机记录上可用） |
| 搜索记忆 | 发现页搜索框聚焦时弹出下拉列表，列出最近 12 条关键词（写入 `data/settings.json`），点一条即可重搜，`Escape` 或点击别处收起 |
| 复制标题 | 在书架上右键任意漫画标题（或直接右键顶部大图卡片）即可把标题复制到剪贴板，底部会提示 2 秒 |
| 跳页 | 点击底部页轨中任意一格（悬停显示「页号 / 总页数」；进度条默认约 6 DIP 高、距窗口底边约 10 DIP，鼠标接近底部（约 84 DIP 内）会加高到约 11 DIP 并向上生长，离开即复原；格子亮度表示该页是否已在本地缓存） |
| 移动窗口 | 在阅读器顶部 64px 内按住拖动 |
| 退出阅读 | `Esc` |

## 架构

```
src/SuwayomiClient
├─ Models/           Manga / Chapter / SourceInfo / AppSettings（ProviderPreset 预设表）
├─ Services/
│  ├─ SuwayomiApi.cs        GraphQL 客户端（容错解析、按版本降级的查询）
│  ├─ ImageCache.cs         avares:// 与 http(s) 图片缓存（内存 + 磁盘 SHA1）
│  ├─ DemoLibrary.cs        离线示例书库（12 部示例漫画 + 3 张示例内页）
│  └─ Ai/                   AiTranslator（提示词、重试、解析）、TranslationStore、模型
├─ Controls/
│  ├─ AuroraBackdrop.cs     极光背景自绘
│  ├─ PageSurface.cs        保持图片宽高比并让叠加层像素对齐
│  ├─ TranslationOverlay.cs 气泡绘制、自适应字号、弹入动画、点击翻转
│  ├─ BusyIndicator.cs      点阵旋转加载指示器（自绘）
│  ├─ Skeleton.cs           骨架占位块（自绘流光）
│  └─ Icon.cs               描边图标（StreamGeometry，1.6px 圆头）
├─ Styles/          Theme.axaml（色彩/字号/圆角）、Styles.axaml（控件样式）、Icons.axaml
├─ ViewModels/      MainWindow / Library / MangaDetail / Reader / Browse / Extensions / Settings
└─ Views/           对应的 axaml（页面切换由 TransitioningContentControl + CrossFade 承担）
```

技术栈：

| 组件 | 版本 | 说明 |
|---|---|---|
| .NET | **11.0**（SDK 11.0.100） | `net11.0`，框架依赖 / NativeAOT 双发布 |
| Avalonia | **12.1.6** | Desktop / Themes.Fluent / Fonts.Inter；12.x 起不再单独发布 `Avalonia.Diagnostics` |
| CommunityToolkit.Mvvm | 8.4.2 | 源生成器（`[ObservableProperty]` / `[RelayCommand]`） |
| Sdcb.SimdPaddleOCR | 2.0.0 + ChineseV6Small 1.0.0 | 本地 OCR，纯托管推理 |
| SkiaSharp | 4.156.0（`tools/AetherTools`） | 资产生成器 |

设计约束：

- 全部配色走语义 token（`TextSecondaryBrush`、`AccentSoftBrush`…），并覆盖 Fluent 的 `SystemAccentColor`，使开关/选中态与品牌紫一致；
- 图标手写 `StreamGeometry`，不用 emoji 充当结构图标；
- 列表页均有骨架/空态/错误态；
- 不依赖第三方 UI 控件库，动画只用 Avalonia 原生 `Transition`。

## 已知限制

- 自动翻译以**页**为单位，竖排日文识别依赖视觉模型能力；`翻译层` 的坐标由模型给出，极端情况（斜排文字、大面积拟声词）可能偏移；
- 真实图源的内页可能是横向分镜（如 800×625），阅读器会按原比例留黑边显示；
- 阅读器的 `FitMode / 右到左 / 纵向连续` 设置项已在模型中预留，界面尚未暴露；
- 扩展的安装、更新需在 Suwayomi WebUI 完成（客户端只做展示，与服务端保持一致）；
- 仅在 Windows 11 + .NET 11（SDK 11.0.100）上验证；默认框架依赖发布需要本机安装 .NET 11 桌面运行时，改用 NativeAOT 发布则不需要。

### 窗口与滚动

- 无边框窗口按屏幕工作区自适应：启动时若默认尺寸大于可用桌面会等比缩小并居中，最大化对齐工作区（拖到任务栏也不会被遮住）；
- 列表页滚动条常显（悬停加深），滚轮可直接滚动；章节很多时可用滚轮或拖动滚动条。

## 本地数据

全部运行时数据都写在**应用目录**下（绿色便携，卸载时删掉即可），首次启动会自动从旧的 `%APPDATA%\SuwayomiAether` 迁移一次设置：

| 路径 | 内容 |
| --- | --- |
| `data\settings.json` | 服务端地址 / 账号、AI 提供方与模型、阅读与外观偏好 |
| `data\translations\{mangaId}-{chapterId}.json` | 每话的翻译结果（含气泡坐标） |
| `data\img\*.img` | 封面与内页图片缓存（SHA1 命名） |

设置页「本地存储」一节会显示当前实际路径，并提供「清空图片缓存 / 清空翻译缓存」。

## 加载状态

- 书架首次载入显示**骨架屏**（顶部 hero 占位 + 6 张卡片占位，带流光），加载完成后无缝替换，不会有布局跳动；
- 详情页章节、发现页检索、扩展页列表、阅读器内页各有旋转指示器与文案；
- 按钮在请求期间会切换文案（`测试连接 → 测试中…`）并禁用，避免重复提交。

## 目录说明

- `tools/AetherTools/` — C# 编写的开发工具：`dotnet run --project tools/AetherTools -- assets [outDir]` 重新生成封面、示例内页与图标（SkiaSharp 4，无需 Python）
- `tools/capture.ps1` / `page-shot.ps1` / `click.ps1` / `keys.ps1` — DPI 感知的截图与自动化脚本（开发自用）
- `shots/` — 开发过程中的对比截图
- `nuget.config` — 指向华为云 NuGet 镜像（本机无法直连 nuget.org）
