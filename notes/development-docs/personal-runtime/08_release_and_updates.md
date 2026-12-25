# 发布与自动更新（2026-10-17起）

## 2026-12-25 v1.0.8 发布候选与 .NET 10 LTS（最新）

用户确认迁移 .NET 10，由维护方统领整体发布验收。13 个源码/测试项目改为 net10.0/net10.0-windows；保留历史解决方案名和已发布 Windows Run 注册项名称以免升级产生重复记录。CI 使用 SDK 10.0.405，正式包固定三套 win-x64 .NET 10.0.16 运行时，发布门禁继续拒绝版本不符、私有配置、未验证资源。Vite 由受影响的 8.3.3 更新至 8.4.6，npm 与 NuGet 审计未报告已知漏洞。Tensor 9.0.0 官方包在 net10.0 目标选用 lib/net9.0 资产，核对 NuGet 原文件后更新精确 SHA256；不跳过 OCR 哈希检查。许可证说明更新为实际运行时包，补 AngleSharp、Velopack MIT 声明。新增 CI 合成空白张量实际原生模型推理测试，不使用真实学校验证码。

版本一致性 Directory.Build.props、frontend/package.json、package-lock.json 为 1.0.8；发布说明 .github/release-notes/1.0.8.md。前端444通过，类型/lint/runtime build/隔离HTTP集成通过；后端全解决方案586项通过（584项常规测试、1项原生OCR、1项固定端口测试）；82项发布门禁通过。真实自包含六资产包已由 Velopack 1.2.161 生成，Setup 约109 MiB，Portable 与 full 包各约101.5 MiB，路径 artifacts/releases/1.0.8；三套runtime10.0.16及更新包/feed/校验全部确认。便携包解压到仓库外独立空数据根，通过真实 desktop launcher 启动，app_version=1.0.8、sessions=0、build=0b8019ea01c1144a、update_supported=true，窗口就绪并正常关闭；固定端口回归单独通过。开发版使用同一自包含发布内容但未安装，原 %LOCALAPPDATA%/.XKE/data、桌面设置均保留；health sessions=1、build一致，PID15040。真实账户恢复已验证；未安装正式包，未覆盖安装版，未声称已做新机安装、正式在线跨版本更新或真实 Authenticode 签名。公开发布仍由 GitHub Actions 按原机制构建、草稿上传回验并正式公开。2026-12-25 21:01 用户明确确认提交、推送并正式发布 v1.0.8；仅允许审核范围中的源码、测试、依赖锁定、发布配置及脱敏说明进入发布提交。先 main 验证通过，再创建一致标签并由 Actions 发布；不得覆盖历史发布、包含本地缓存/配置或安装替换用户现有版本。


## 2026-10-20 V1.0.2正式发布

用户已授权本轮必要源码提交、同步main、v1.0.2标签与GitHub Actions发布。本次内容为可信账号本地验证码自动识别、完整刷新扫描与原生窗口内容就绪；首次人工门槛、手动回退、原数据根保留。先跑CI验证，再构建草稿并下载回验七个资产，完成后公开；本地候选不直接替代Actions产物。

产品版本统一Directory.Build.props与前端锁文件1.0.2；本次可维护的用户更新说明在.github/release-notes/1.0.2.md，工作流要求版本对应说明存在并追加统一安装/环境/校验信息。模型和四个官方CRT由锁定来源及SHA256构建准备，源码不提交二进制模型或个人研究数据。此前“候选不提交/发布”是验收阶段限制，已由本次明确授权覆盖；无关冻结改动仍不提交。最终结果以GitHub Releases和对应Actions为准，不预先宣称发布成功。

## 2026-10-18 V1.0.1修复版

v1.0.0已合入main但标签验证失败，尚无公开Release，原标签保留以追溯。CI复现网络凭据仅以文件时间戳识别变更的缺口：快速替换可保持时间戳，维护错误地沿用本次流程。已用等长/等时间戳负例稳定复现并修复为加密文件SHA256摘要，网络凭据读取/摘要/原子保存共享有限锁条带，不解密轮询、不改存储格式。版本递增1.0.1，不覆盖失败标签；后续以v1.0.1触发同一Actions流程。当前无Authenticode签名，不宣称已做真实学校或新机器验收。

## 2026-10-18 Actions正式发布流程

用户已授权本轮必要源码提交、合入main、推送和首个V1.0.0公开发布；本条覆盖下方历史“尚未授权/未执行”的阶段描述，不授予后续自动发布许可。原计划1.0.0已因校验缺口取消公开；当前修复版为1.0.1，不覆盖或伪造已发布版本。

.github/workflows/release.yml提供Windows2022验证：锁文件安装、依赖审计、源码/测试类型、零警告lint、前端测试/runtime构建、完整.NET测试、隔离HTTP集成和80项发布门禁。PR/main执行验证；正式v标签验证通过后才进入独立contents:write发布任务。官方Actions按已核对的完整commit SHA固定；版本必须与Directory.Build.props一致，且标签源码必须已合入origin/main，不允许重复版本或降低稳定版本。

Actions需要仓库secret XKE_CAMPUS_SELF_SERVICE_CONFIG，只允许endpoint和timeout_seconds；必须经现有白名单验证。该地址是发布包的服务入口，不是服务端密钥，不能混入账户/密码/token/Cookie。正式CI要求此最小配置以保留校园网自助摘要功能，普通本地打包脚本仍可不配置；未配置不影响单纯网络连接，但不能把缺摘要的包当完整CI正式包。

发布保留既有六资产，额外提供SHA256SUMS.txt。先创建草稿并上传，重新下载七资产逐一比对本地SHA256，全部一致才取消draft并标latest；任何失败都停在未公开草稿，不覆盖旧资产。下载哈希校验不等同Authenticode签名，当前仍未签名。真实跨版本升级、缺WebView2新机安装等仍按既有验收边界说明，不由CI成功冒充。

本地可用tools/test-frontend-integration.ps1运行显式合成宿主和真实HTTP闭环；固定合成桌面证明仅存在测试宿主/测试transport，集成同时验证无证明的桌面写请求403，未放宽生产策略。构建/签名/发布状态以对应Actions运行和Release实际资产为准。

## 2026-10-17 校园网账户摘要发布配置

本校测试包必须显式传入`-CampusSelfServiceConfigPath`，由Read-CampusReleaseConfig仅接收并重建endpoint/timeout_seconds，账号、密码和token仍在用户本地填写；不复制整个私有开发文件。未传配置的通用包会明确输出账户摘要不可用的警告，不能把“校园网连接可用”当成自助摘要已配置。

完整合成打包用例已增加带校园网配置的分支，校验发布目录/便携包/更新包都包含最小配置，合计80项门禁；包中任意凭据/额外字段仍拒绝。实际私有地址不写入本文。最后同卷移动改用原生PowerShell Move-Item，保留前置空输出与目录范围检查，解决本机Directory.Move访问拒绝；同样保留并发非空目标拒绝用例。

## 当前边界

用户最新要求：版本定为 **1.0.2**，支持检查、自动下载与安装；个人本地软件不另建更新服务器。公开仓库已核对为 https://github.com/Gust-feng/XKE ，此前已公开V1.0.1；本轮V1.0.2按上述用户授权执行。任何已公开版本均须对应正确源码标签与Actions校验结果。

本轮新增的是GitHub Releases + Velopack **1.2.161**，不是恢复已退役的云控制/遥测/旧Updater。用户账号、密码、Cookie、课表与校园网缓存都不发给GitHub，也不打包。只读取公开Release元数据与更新资产；SDK GitBase/GithubSource不向GitHub传本地staging ID。无需GitHub登录或PAT。

## 使用行为

- 系统标题旁的小版本入口打开应用更新面板，可查看项目主页/发布记录、检查、下载、立即更新并重启以及自动更新开关。
- 自动模式首次约30秒检查，此后约6小时检查一次；手动检查发现版本后，自动模式可在下一轮后台循环下载，不等待6小时。网络故障不阻断登录、课表或校园网。
- 下载由C#持有，不绑定面板/HTTP连接存活时间；关闭面板继续下载，真正退出会取消并排空在途工作。前端仅在面板可见时串行读取状态。
- 下载完成不强退正在使用的软件；可立即重启安装，或在真正退出/下次启动应用。关闭到托盘不安装。关闭自动模式会取消其后台工作，不自动应用已经下载的包；显式“立即更新并重启”仍可安装。
- VelopackApp.Run在自定义Main首行、WPF/数据访问/互斥之前处理安装器hook。关闭SDK无条件startup auto-apply，由本机偏好决定；正常退出先排空宿主，再启动官方独立更新器等待进程退出。
- 安装/便携版必须包含Velopack启动器、Update.exe、current及sq.version。直接运行bin/Debug不是受管理安装，不允许自我覆盖，只显示版本/开发状态；首次使用正式版前退出开发版，避免单实例保护唤回旧窗口。
- 只接受正式稳定前向更新；固定PackageId=XKE、channel=win、公开项目来源，无降级、预发布或任意更新URL。要求包路径为普通文件名、大小有效且SHA256完整，复用SDK校验下载；SDK原本跳过已有完整缓存，包装层会复验并移除损坏的下载缓存后重下。校验失败不标ready，不替换当前程序。
- SHA256是完整性校验，不是独立代码签名；当前包未配置Authenticode签名。不要声称完成了真实GitHub跨版本发布验收或应用健康检查回滚。

## API 与职责

- GET `/api/app/updates`：current_version、repository_url、release_url、latest_version、status、progress、error、checked_at。
- POST `/api/app/updates/check`、`/download`、`/apply`：同一状态模型。download只排队启动，HTTP不等待整个大包；apply排队安全退出，不在API线程直接杀进程。
- 桌面模式所有上述入口要求原生X-XKE-Desktop证明，不依赖学校session。自动更新开关为机器设置`auto_update_enabled`，DPAPI本地保存；默认启用，用户可关闭。
- Core/Releases只编排状态/节流/取消；DesktopHost/Updates接Velopack，WebHost只提供受控入口及独立worker；不引入新的更新服务器或通用远程执行入口。
- 主产品版本唯一来源Directory.Build.props Version=1.0.2。前端版本读API，不拿npm版本猜最新版本。health新增app_version/update_supported，方便验证实际运行包。

## 构建候选包

```powershell
npm --prefix frontend run build
pwsh -NoProfile -File tools/package-desktop.ps1
```

默认输出`artifacts/releases/1.0.2`，必须不存在或为空。固定三套.NET runtime pack **8.0.32** 自包含，local vpk与SDK固定1.2.161；WebView2由官方`--framework webview2` bootstrap处理，便携版仍需要可用的WebView2 Runtime。必要校园网自助地址可通过CampusSelfServiceConfigPath显式最小字段生成，但不是连接校园网的前提；默认不注入私有课表服务或DPAPI文件。

公开发布前须维护THIRD-PARTY-NOTICES.txt，依赖版本升级时更新其中许可/通知。此文件不替项目自身选择开源许可证，打包预检与归档检查要求其存在。

脚本仅接收严格runtime前端资源，独立staging生成，校验包/元数据/归档内容与hash后同卷移动；无.env、账号缓存、日志、token、协议抓包/研究资料。发布资源JSON与sq.version是程序元数据，不是个人缓存。

当前标准产物：

- `XKE-win-Setup.exe`：安装版。
- `XKE-win-Portable.zip`：便携版，解压后运行根目录XKE.exe，不单拷贝current里的exe。
- `XKE-1.0.2-full.nupkg`：自动更新完整包。
- `releases.win.json`：更新feed，不能遗漏。
- `assets.win.json`、`RELEASES`：官方打包元数据。

## 发布到GitHub

1. 先获得当前改动提交/推送的明确授权；按文件审查敏感边界，不全仓库盲目暂存，不把旧main标成新版本。
2. 让Directory.Build.props的版本对应正确源码commit，创建一致的正式tag（当前`v1.0.2`），标题`V1.0.2`，不标prerelease。
3. 上传上述全部6个资产；只上传ZIP/Setup而漏掉full.nupkg和releases.win.json，客户端不能自动更新。
4. 后续同一PackageId/channel以递增版本发布，比如1.0.3；不覆盖已有同版本资产。无需另搭更新接口。
5. 本地已验证的候选包不是已经公开的GitHub Release。源码许可证由用户确定，不擅自替项目选择。

## 验证边界

- 专用Windows测试覆盖真实Velopack SDK坏包校验、坏完整缓存重下、包身份/路径/稳定版本与未安装环境。
- Core/HTTP测试覆盖非阻塞下载、取消、6小时节流、显式安装与关闭自动模式、本机证明和不依赖学校登录。
- 合成独立PackId微型便携程序已真实完成1.0.0→1.0.1的校验下载、退出替换与自动重启，外部合成数据保持；不是实际XKE账号或GitHub发布端到端验收。
- 候选包已在仓库之外、临时数据根启动，确认版本1.0.0、update_supported=true、无账号会话并正常关闭，不借用开发目录；没有改真实注册表/账号。当前开发版已重启但不自我覆盖。
- 最终证据：Windows SDK 13项、后端83项、前端214项、发布门禁79项通过；汇总见任务板顶部与ignored artifacts/v1.0.0-verification.json。
- GitHub线上发布/真实XKE跨版本更新、缺WebView2新机安装及代码签名未验收；不将本地合成升级等同全部验收。

官方参考：https://docs.velopack.io/integrating/overview 、https://docs.velopack.io/packaging/bootstrapping 。

## 正式界面查看（2026-10-17后续）

用户已切到artifacts/desktop-release-preview/1.0.0的正式便携版，根启动器XKE.exe；开发/正式JS和CSS完全一致，能力状态须真实。原数据根不搬移，具体进程及核对见任务板顶部；不代表已公开发布。
