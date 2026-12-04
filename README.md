# 同圆CAD翻译助手（CadTranslate V1.0.0）

面向建筑工程设计行业的 AutoCAD 智能翻译插件，支持 **AutoCAD 2018–2024（.NET Framework 4.6.2+）** 与 **AutoCAD 2025–2026（.NET 8）**。

插件围绕真实建筑、结构、暖通、给排水、电气与总图施工图场景设计：支持多实体类型翻译、多行碎文字整段语义合并理解、设计说明真定宽 `MText` 重排、基于真实包围盒宽度的防重叠自适应、直接内嵌 5,607 条 6 大工程专业词库与 0ms 本地精确快译、独立功能区语言切换、模型列表自动拉取、原生 `ACAD_TABLE` 合并格与行高安全适配，以及后台非阻塞实时进度浮窗与写回前校对预览。

## 核心特性

### 1. 工程图纸多实体支持
- **基础文字**：`DBText`（单行文字）、`MText`（多行文字）
- **工程标注与图块**：`MLeader`（多重引线 MText）、`BlockReference` 内的 `AttributeReference`（图签、房间名称、门窗表等块属性，兼容多行属性）、带自定义附注的 `Dimension`（自动保护 `<>` 测量值占位符）
- **原生表格**：`ACAD_TABLE`（`CADTRANSLATETABLE`），自动合并单元格去重，跳过公式、字段、DataLink 与只读锁定单元格

### 2. 整段语义理解与防重叠排版（V0.8.1 核心升级）
- **整段语义合并（`ParagraphMerger`）**：自动识别同一段落/栏目内被折成多行或拆碎的单行文字，保留编号条文（`1.`/`2.`/`注：` 等）与自然段落 `\P` 边界，将同一长句的断行无缝拼接为完整语义统一送译，彻底消除逐行割裂翻译。
- **设计说明真定宽 `MText` 重排（`CADTRANSLATENOTE`）**：自动测量原段落物理总宽度与行距，将拆散的多行说明重建为单个定宽 `MText`（锁定 `Width` 自动换行，并在同一事务中擦除旧实体，支持一次 `UNDO` 完整还原）；对原本未设宽（`Width == 0`）的 `MText` 亦自动按实测宽度设定定宽折行。
- **普通文字防重叠自适应**：写回后基于 AutoCAD 真实 `GeometricExtents` 实测宽度自动收缩单行 `WidthFactor`、温和微调字号并修正非左对齐锚点；配合精炼施工图英文提示词，有效解决英文变长与相邻比例/图元重叠的问题。
- **无损格式保护与工程编号过滤**：`MTextFormatProtector` 无损保护 `\f`/`\H`/`\C`/`\P`/`\L`/`%%c`/`%%d`/`%%p`/`\U+XXXX`/`<>` 等控制码；自动跳过纯标高（`±0.000`）、轴号、比例（`1:100`）、管径（`DN150`）、混凝土/钢筋代号（`C30`/`HRB400`/`KL1(2)`）。
- **专业领域与双语对照**：支持 7 类工程专业动态提示词与图层消歧；支持替换原文、双语换行（`\P`）与双语同行（`/`）。

### 3. 直接内嵌的专业词库与高速执行
- **直接内嵌 5,607 条术语**：建筑、暖通、电气、结构、给排水、图面常用 6 大专业中/英/俄词库直接作为 `EmbeddedResource` 编入 DLL（含 335 条中俄词条自动启用），旧版遗留空词库自动恢复填充，独立 `NETLOAD` 同样零缺失。
- **双模式词库 + 0ms 本地精确直译**：支持智能词库提示注入与占位符严格锁定（含单字防误替换保护）；开启本地快译后，完全命中词库的常规房间/图例标签（如“办公室”“卫生间”“楼梯间”）无需网络往返即刻 0ms 出结果。
- **多维度执行提速**：修复 `.NET 4.8` 默认 2 连接并发上限并启用 HTTP 压缩与无 `Expect100Continue`；默认并发提至 4（最高 8）、单批 12（最高 30）；散落单实体自动合批减少 API 往返；词库文档与匹配器按时间戳内存缓存；`DispatcherTimer` + `Idle` 双驱动单事务批量写回，仅在任务结束时执行一次 `Regen`。

### 4. 界面与交互体验
- **独立功能区语言切换按钮（`CADTRANSLATELANG`）**：顶部页签最左侧提供带动态语言徽章（如 `中 → 英`、`英 → 中`、`中 → 俄`）的下拉按钮，一键切换 6 种中/英/俄方向及输出模式，或打开快捷切换面板；设置窗口内不再堆叠语言下拉框。
- **接口与认证体验升级**：API Key 置顶于模型名称上方；模型名称支持点击/失焦自动调用 `/models`（及本地 Ollama `/api/tags`）拉取列表下拉选择，同时支持随时手动输入；保存设置改为直写 `HKCU\Environment` 注册表 + 进程环境，彻底消除保存卡顿。
- **非模态实时进度浮窗与写回前校对窗口**：实时查看进度/快译缓存计数并一键中止；写回前校对窗口支持双击编辑单条译文与字高（及批量设字高，手动修改后严格锁定不缩小）并单次事务写回。

## 命令一览

| 命令 | Ribbon 入口 | 说明 |
|---|---|---|
| `CADTRANSLATELANG` | 翻译语言（下拉按钮） | 一键切换中/英/俄翻译方向与 4 种输出模式（含双语分图层） |
| `CADTRANSLATESTD` | 图纸标准（下拉按钮） | 一键切换国标（GB）/ 美标（US / AIA-NCS）/ 欧标（EU / Eurocode-BS-ISO）规范、美标全大写开关及多标准术语词库 |
| `CADTRANSLATE` | 普通文字翻译 | 框选文字、引线、块属性、图块定义内部静态文字及标注附注（支持碎行合并与线框假表格净宽防穿线） |
| `CADTRANSLATENOTE` | 设计说明翻译 | 多行设计说明整段合并理解并重建为定宽 `MText` 锁定总宽 |
| `CADTRANSLATETABLE` | 翻译表格 | 翻译原生 AutoCAD `ACAD_TABLE`（合并单元格去重 + 行高安全适配 + 双语分图层整表克隆） |
| `CADTRANSLATEALL` | 全图与批量 → 全图过滤 | 按模型空间/图纸空间布局/图层勾选与保护白名单一键翻译整张图纸 |
| `CADTRANSLATEBATCH` | 全图与批量 → 批量翻译 | 基于 `ReadDwgFile` 免开图跨图纸全局去重后台批处理整个文件夹 DWG 并生成汇总 Excel |
| `CADTRANSLATEEXPORT` | 全图与批量 → 导出 Excel | 导出带句柄与哈希的离线审校 `.xlsx`（支持纯离线提取或 AI 初译预填） |
| `CADTRANSLATEIMPORT` | 全图与批量 → 导入 Excel | 将专职译员审改后的 `.xlsx` 一键精准回填 DWG 并沉淀至人工确认记忆库 |
| `CADTRANSLATELAYER` | 双语图层（下拉按钮） | 针对双语分图层模式一键切换「仅显译文 / 仅显原文 / 双语同显」（绝不误关墙线轴网） |
| `CADTRANSLATEQA` | 图纸质检 | 出图前质检雷达：全空间漏译残留定位补译 + SHX 字体 `???` 问号乱码检测与一键修复 |
| `CADTRANSLATEHISTORY` | 翻译历史 | 查看本张图纸本地历史翻译记录，支持修改译文写回、单条撤销还原、定位图元与一键导出 Excel（`.xlsx`） |
| `CADTRANSLATESTYLE` | 字高调节 | 打开“字高调节”面板：在防重叠自适应（默认）、缩放比例（0.1–2.5）与文字高度（0–999，支持拾取图纸字高）三选一调节 |
| `CADTRANSLATECANCEL` | 中止翻译 | 立即中止当前图纸正在执行的后台翻译任务 |
| `CADTRANSLATECONFIG` | 翻译设置 | 配置模型服务、自动获取模型、专业领域、双语分图层、图块穿透、排版与并发参数 |
| `CADTRANSLATEGLOSSARY` | 词库与记忆 → 专业词库 | 管理内置 8 类 5,970+ 条多标准术语词库，支持分类启停与 JSON/CSV 导入导出 |
| `CADTRANSLATETM` | 词库与记忆 → 翻译记忆库 | 管理跨图纸项目级持久翻译记忆库（TM），支持人工审定锁定与团队共享 JSON 导入导出 |
| `CADTRANSLATELOG` | 打开日志 | 打开 `%LocalAppData%\CadTranslate\logs` 脱敏审计日志目录 |
| `CADTRANSLATEABOUT` | 关于插件 | 打开关于与当前配置摘要窗口 |

## 编译、测试与打包

环境基线：`.NET SDK 8` + `AutoCAD 2025`（Legacy 目标默认引用官方 `AutoCAD.NET 22.0.0` 编译，无需本机安装 AutoCAD 2018；若本机已安装也可传参覆盖）。

一键执行单元测试、双目标 Release 编译、同步 `Bundle\CadTranslate.bundle` 并打包独立安装包 `dist\TongYuan-CAD-Translate-Setup-1.0.0.exe`：

```powershell
.\scripts\build-bundle.ps1 -PackInstaller
```

仅编译并同步 Bundle（不生成安装程序）：

```powershell
.\scripts\build-bundle.ps1
```

单独运行单元测试（无需启动 AutoCAD）：

```powershell
dotnet test .\tests\CadTranslate.Tests\CadTranslate.Tests.csproj -c Release
```

如 AutoCAD 安装路径不同，可传参覆盖：

```powershell
.\scripts\build-bundle.ps1 -AutoCAD2025Dir "D:\Autodesk\AutoCAD 2025" -AutoCAD2018Dir "D:\Autodesk\AutoCAD 2018"
```

## 部署方式

### 独立安装程序（推荐）
直接双击运行 `dist\TongYuan-CAD-Translate-Setup-1.0.0.exe`（安装程序仅依赖系统自带 `.NET Framework 4.5`，支持自动检测本机 AutoCAD 2018–2026 与对应 `.NET` 运行时环境；若缺少 `.NET Framework 4.6.2+/4.8` 或 `.NET 8.0 Desktop Runtime x64`，将直接提示缺失项并提供微软官方下载链接，同时支持升级自动备份/回滚、系统“已安装的应用”卸载与 `/S` 静默部署）。

### Bundle 手动部署
将 `Bundle\CadTranslate.bundle` 整体复制到：

```text
C:\ProgramData\Autodesk\ApplicationPlugins\CadTranslate.bundle
```

重启 AutoCAD（2018–2026）后将自动加载对应版本 DLL 并显示 **同圆CAD翻译助手** 功能区页签。

### 开发调试（`NETLOAD`）
- AutoCAD 2025–2026：`NETLOAD` 加载 `bin\Release\net8.0-windows\CadTranslate.dll`
- AutoCAD 2018–2024：`NETLOAD` 加载 `Legacy\bin\Release\net462\CadTranslate.dll`

## 配置文件说明

配置文件位于 `%AppData%\CadTranslate\settings.json`，词库位于 `%AppData%\CadTranslate\glossary.json`（首次加载或旧版空文件时自动由 DLL 内嵌词库初始化），API Key 存储于当前 Windows 用户环境变量（默认 `CAD_TRANSLATE_API_KEY`，直写注册表零卡顿），不会写入 JSON 文件；若接入本机 `http://127.0.0.1:...`（如 Ollama / vLLM）可留空 API Key。
