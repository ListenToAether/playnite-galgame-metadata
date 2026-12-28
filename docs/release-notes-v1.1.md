# v1.1 更新说明（安全加固与发布流程修复）

v1.1 是 v1.0 之后的安全与工程加固版本，聚焦网络安全边界校验与发布/安装脚本的健壮性，功能与数据源行为不变。

## 安全

- **图片下载 SSRF 防护**：封面、背景图、截图与选择窗口缩略图在下载前统一校验——拒绝 loopback、私网（10/8、172.16/12、192.168/16）、链路本地（169.254/16、fe80::/10）、CGNAT（100.64/10）、组播/保留段等地址字面量，并用各源已知图片 CDN 域名白名单（Ymgal `cdn.ymgal.games`、Kungal `image.kungal.iloveren.link`、Hikarinagi/Shionlib `images.yurari.moe`/`imagesp.yurari.moe`、TouchGAL `cloud.touchgaloss.com`）做二次 host 校验。合法图片与游戏外链不受影响。
- **移除发布脚本的 `-Token` 明文参数**：`upload-repo.ps1`、`make-release.ps1`、`clean-repo.ps1` 不再接受命令行明文 `-Token`，令牌仅从环境变量 `GH_TOKEN` 读取，缺失时改用 `Read-Host -AsSecureString` 掩码交互输入，避免令牌落入 PowerShell 命令历史。
- **补充 TouchGAL 令牌保管提示**：README 明确说明令牌以明文保存在本机 Playnite 插件配置目录，仅随刮削请求发往 `developer.touchgal.com`，不会写入日志/游戏数据/其他服务。

## 发布与构建

- **`upload-repo.ps1` 不再误删 `releases/`**：`releases/` 由“忽略并判删”改为“忽略但永不删除”，远端 GitHub Release 历史产物不再被源码同步扫掉。
- **`make-release.ps1` 改为先传后删且幂等**：新 `.pext` 先以唯一临时名上传，全部 5 个成功后才删除旧同名附件并改名为正式名；重跑会先清理上次残留的临时附件，任何一步失败都不会让 Release 处于“旧附件已删、新附件缺失”的状态。
- **`install-and-restart.cmd` 去除内嵌 PowerShell**：关闭/启动 Playnite 的逻辑抽到独立的 `close-playnite.ps1` 与 `start-playnite.ps1`，`.cmd` 仅调用脚本文件，消除 cmd.exe 对多行 `-Command` 的转义失败；若 Playnite 开启了「关闭时最小化到托盘」，请先手动从托盘退出再运行安装脚本。

## 代码修正

- **选择窗口资源释放**：`Closed` 中补 `_externalCancelReg.Dispose()`，避免长生命周期取消令牌持有已关闭窗口。
- **缩略图回调防护**：后台图片任务完成时用 `target.IsDescendantOf(this)` 判定，跳过已从视觉树移除的旧缩略图元素。
- **TouchGAL 域名统一**：主站 `HomeUrl` 与详情页 `PageUrl`（写入游戏“链接”的地址）统一为 `https://www.touchgal.pro/`（旧域名 `touchgal.com`/`touchgal.ink` 官方已 301 跳转至 `touchgal.pro`）；开发者 API 域名 `developer.touchgal.com` 保持不变。

## 验证

- 源码全部以 C# 5（系统 `csc.exe`）编译通过；SSRF 校验 18 项断言全部通过（拒绝回环/私网/链路本地/组播，放行各源图片域名白名单与合法子域名）。
- 全部 `.ps1` 保持 UTF-8 BOM、CRLF，PowerShell 5.1 语法解析零错误；`.cmd` 无 BOM、纯 ASCII、无内嵌 `-Command`。
- `upload-repo.ps1 -DryRun` 删除清单为 0，不再包含 `releases/`。

## 安装与更新

- 已安装 v1.0 的直接覆盖安装即可，插件设置（含 TouchGAL API Token）保留。
- 版本号规则：`1.x` 格式，后续按 `1.2`、`1.3` 递增。