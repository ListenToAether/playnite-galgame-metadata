﻿# v1.0 更新说明（稳定性、准确性与安全修复正式版）

> 版本编号说明：自 v1.0 起，本项目正式启用 1.x 正式版版本号格式（后续按 `1.1`、`1.2` 依次递增），构建、打包与发布脚本的默认版本号均已设为 `1.0`。

本版本针对标题匹配串号、链接与平台字段错误、成人内容开关失效、限流与网络异常处理、设置保存/取消行为、选择窗口内存占用以及构建/安装脚本通用性做了系统性修复与真实场景测试。

## 匹配与防串号

- **修复相似度公式错误**：修正了 Dice 系数分母计算（原实现把 `"abc"` 与 `"ab"` 算成 `1.0` 完全匹配）；单字符子串不再获得 0.85 高分，子串包含得分改为按长度占比平滑计算，低于自动确认阈值。
- **自动匹配双阶段核对**：标题相似度极高（≥0.88）才直接采用；否则自动拉取候选详情核对完整标题与别名（支持“中文名搜日文原名、详情别名含中文名”），确认分数 ≥0.85 才写入。
- **修复“唯一候选低分也强行接受”**：只要站点只返回 1 个结果就忽略 `AcceptBestGuess` 的旧逻辑已移除，关闭“接受最相近结果”时弱匹配会明确报错而不乱填。
- **修复链接 ID 劫持**：5 个来源的 `TryParseId` 全部改为严格校验协议（http/https）、Host 白名单（含官方子域名）与 URL 路径边界，杜绝第三方跳转链接、其他网站的 `?gid=` 参数或伪装域名触发错误的“精确 ID 直抓”。TouchGAL 支持真实详情页 `/<8位ID>` 链接与当前主站新域名 `touchgal.pro`。

## 字段与链接修复

- **VNDB 链接 404 修复**：修正 Hikarinagi、Shionlib 拼接 VNDB 链接时漏掉 `v` 前缀的问题（原先生成的 `https://vndb.org/4` 均为 404 死链，现已正确生成 `https://vndb.org/v4`）。
- **平台映射三重修复**：
  - 补齐 NextMoe、Hikarinagi、Shionlib 的平台原始码（`swi`→Switch、`lin`→Linux、`xb3`→Xbox 360 等）与常见别名/全名（`PS Vita`、`Nintendo Switch` 等）；
  - 修复 `psp` 被错标为初代 PlayStation 的问题（现正确映射为 PSP），并补全 PSV、PS2~PS5 等映射；
  - 向 Playnite 传递正确的内置规格 ID（`MetadataSpecProperty` 传 `pc_windows`/`macintosh`/`sony_psp` 等预设 ID），对 Android/iOS 使用 `MetadataNameProperty`，不再因为传入显示名与预设不匹配导致 Mac/Linux/Android/iOS 被静默丢弃。
- **厂商与标签角色修正**：
  - Shionlib 按 `role`（开发/发行/本地化）区分开发商与发行商/本地化，修复发行商混入开发商且发行商为空的问题；
  - Kungal 补全 `brand`（品牌）与 `circle`（社团）角色的开发商提取；开发者厂商别名不再混入游戏别名（TouchGAL）；
  - Hikarinagi 自动跳过 `spoiler` 剧透标签；Ymgal 不再因职务写法差异（如“剧本”“原画设计”“监督”）丢弃主要 STAFF 人名（仍跳过“其他”备注桶）。
- **简介与日期修正**：Kungal“使用原文”模式按作品原始语言 `olang` 优先而非固定日语优先；TouchGAL 尊重标题语言设置、发售日仅取 `releaseDate`（不再用站点发布时间 `publishTime` 冒充发售日）；日期解析增加当月天数校验并支持中文日期格式（`2024年7月15日`），避免非法日期（如 2 月 31 日）构造 `ReleaseDate` 抛出异常。
- **链接质量**：统一通过安全校验（仅允许 http/https，拒绝 `javascript:`/`file:`）并限制最多 12 条；Kungal 链接严格按「本站 → VNDB → Bangumi → Steam → 官网 → 商店」排序，每个来源最多一条，剔除补丁压缩包下载直链（`.7z`/`.zip` 等）。

## 成人内容（R18）开关与图片处理

- 五个来源统一落实「包含成人作品」开关：
  - Ymgal 补上此前完全未实现的开关（搜索过滤与详情拦截）；
  - Kungal 详情请求不再写死 `nsfw=true`，搜索与详情兼顾 `content_rating=r18` 与 `content_limit=nsfw`；关闭开关时过滤 `explicit` 封面/横幅/截图但保留 `suggestive` 截图避免背景候选清零；
  - Hikarinagi 修复封面选择忽略 `options` 及 `BannerUrl` 绕过过滤的问题；
  - Shionlib 过滤未开启时的 NSFW 截图与封面，背景取过滤后第一张图，搜索增加 `resources=any` 以覆盖无下载资源的条目（关键词长度限制兼容各站 400/422 上限，Ymgal `pageSize` 上限 20 一并保护）。

## 网络、限流与异常处理

- **统一异常模型**：网络断连、超时（.NET `HttpClient` 45 秒超时抛出的 `TaskCanceledException`）在底层自动重试（最多 3 次递增退避）后统一包装为带类型的 `ScrapeException`，用户主动取消仍以取消异常直接抛出不被吞。
- **修活 401/404 分支**：各源改用可返回非 2xx 响应体的 `Http.GetAsync`，恢复 Ymgal 401/403 Token 失效自动刷新重试、TouchGAL 401 令牌无效友好提示与 404 不存在回退、Shionlib `400101` 识别。
- **遵循官方限流配额并支持退避**：Kungal 匿名限速调整为 2.1 秒/次（低于官方匿名 30 次/分上限）；TouchGAL 调整为 1.05 秒/次（低于默认 60 次/分限额）；Ymgal 限流（429）不再误当作 Token 失效清缓存重试；内置 `Retry-After` 退避（等待上限 60 秒，超长日配额耗尽直接报限流不空等）；遇到限流/鉴权失败立即停止候选回退重试，绝不放大请求风暴。
- **超时不再静默**：区分“用户主动取消”与“请求超时”，超时会在非后台刮削时弹出右下角错误通知并写日志，不再无声无息返回空数据；Hikarinagi 的开发商/标签子接口遇到非 404 故障时抛出错误而非返回空列表，防止空数据覆盖库中原有字段；加载失败时所有字段统一返回 `null`。
- **网络诊断提示**：TouchGAL 无法连接时给出检查网络或开启 Windows 系统代理（插件默认使用系统代理）的明确指引。限速器改为无槽位泄漏队列，取消请求后不会留下“幽灵预约延迟”。
- **MiniJson 安全加固**：严格 JSON 语法校验（截断/畸形 JSON 不再被当作合法空对象），限制最大嵌套深度为 128 层，杜绝深层嵌套 JSON 造成整个 Playnite 进程 `StackOverflowException` 闪退；修复对象数字键名路径取值。

## 设置与手动选择窗口

- **设置「取消」真正生效**：实现完整的 `BeginEdit` 快照、`EndEdit` 确认保存、`CancelEdit` 回滚内存（Playnite 关闭/取消设置窗口时会调用 `CancelEdit`）。不再每敲一个字符就写盘；TouchGAL Token 改用 `PasswordBox` 掩码输入。
- **手动窗口性能与交互优化**：
  - 缩略图按显示尺寸解码（封面宽 124px、背景预览宽 480px），不再缓存全尺寸原图位图，大幅降低 32 位 Playnite 进程的内存占用与 OOM 风险；
  - 图片下载限制并发数（3 并发）并带平滑间隔，关闭窗口即自动取消所有未完成的后台加载任务；
  - 修复加载候选 B 时确认按钮状态残留可点的竞态；每个候选记住用户选过的背景图，切走再切回不丢失；
  - 左栏候选在详情加载后自动补全封面缩略图与开发商/年份（解决 TouchGAL 搜索列表无封面/厂商导致的盲选问题）；
  - 默认勾选状态尊重设置中的「下载背景图片」选项；新增「重试」按钮；设置窗口 `Owner` 防遮挡、支持 Esc 跳过当前来源。

## 构建、安装、发布脚本与测试（去本机化）

- **去本机硬编码**：新增 `tools/common-env.ps1`，自动探测编译器（Roslyn 优先，自动回退到 Windows 自带 `csc.exe`）、.NET 引用程序集（Reference Assemblies 优先，运行库目录回退）与 Playnite 安装目录 / `Playnite.SDK.dll`（参数 > 运行中进程 > 注册表 > 常见路径 > 项目内置引用副本），不再要求 `%TEMP%\galtool` 或写死 `D:\playnite`。
- **原子构建与打包护栏**：`build.ps1` 在临时目录编译验证后再原子替换 `dist`，自动生成 `AssemblyInfo.cs` 写入程序集版本（`1.0.0.0`）；`pack.ps1` 打包前强校验 5 个包齐全且版本一致、清理旧 `.pext`、不再打包 `.pdb`；`make-release.ps1` 同名附件先删旧再传（热修同 tag 不再被 skip）、只在 404 时新建 Release。
- **安全脚本护栏**：`upload-repo.ps1` 与 `clean-repo.ps1` 加入 DryRun/预览与输入 `YES` 强确认、敏感文件与构建产物过滤，去掉“除 4 个白名单外全删”的危险逻辑；`upload-repo.ps1` 在空目录时拒绝执行；远端 API 调用只在 404 才视为资源不存在。
- **原子安装与安全启动器**：`install.ps1` 改为先复制到暂存目录、再 rename 旧目录到备份、再替换并支持异常自动回滚，运行中 Playnite 未加 `-Force` 时拒绝覆盖；`install-and-restart.cmd` 先检查产物齐全，再优雅关闭桌面版/全屏版 Playnite（最多等 15 秒不强杀丢数据），安装完成后自动定位真实路径启动并确认进程运行；`.cmd` 文件全部改为无 BOM 纯 ASCII + CRLF，消除编码乱码。
- **真实测试取代“假通过”**：新增离线/在线回归测试套件 `tools/tests/run-tests.ps1`；`Harness.exe` 支持自动从本机 Playnite 配置读取 TouchGAL Token 或传 `--token` / 环境变量 `TOUCHGAL_API_TOKEN`，无 Token 时明确跳过而非必失败，`only` 拼错返回非零；`Probe.cs` 检查 `GetName` 非空真实计失败；`UiSmoke.exe` 默认运行本地图片服务器驱动的离线真实窗口流程断言（支持 `--online` 跑在线测试）并返回真实退出码；`test-i18n.ps1` / `test-settings-view.ps1` 加入语言切换与布局真实断言。

## 安装与更新说明

> **最新下载页（永远指向最新版本）**：<https://github.com/ListenToAether/playnite-galgame-metadata/releases/latest>
>
> **推荐安装方式 — 直接把 `.pext` 拖进 Playnite**：
> 下载本页面下方的 5 个 `.pext` 文件（或只下载你需要的几个），**直接把 `.pext` 文件拖拽到桌面上的 Playnite 窗口中松开**，在弹出的安装提示中确认即可。安装完成后重启 Playnite，即可在「设置 → 元数据」的来源列表中勾选使用（也可以在 Playnite 菜单「附加组件 → 安装附加组件」中选择 `.pext` 文件安装，效果相同）。

- 已安装旧版本的，直接覆盖安装即可，插件设置（含 TouchGAL API Token）会保留。
- 版本号规则：自 `1.0` 起正式启用 `1.x` 格式，后续版本按 `1.1`、`1.2` 依次递增。
- 最低要求 Playnite SDK `6.15.0`（Playnite 10.x 兼容）。
