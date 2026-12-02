# XKE Bandwidth Component

独立.NET10/Windows x64 C#组件，主XKE项目没有ProjectReference依赖。当前为0.1.0开发候选，不是正式发布或XKE已接入。

## 安全默认值

- 源地址、网卡、兜底地址、地址池和bypass规则为空，不预设学校网段或免认证网关。
- 默认仅指定应用代理，系统代理关闭；公共DoH/DNS及HTTPS探测目标为可替换默认值。
- HTTP/SOCKS仅允许IPv4回环监听，控制通过当前用户命名管道，协议版本1。
- 不修改系统DNS、网关、路由、Clash、TUN、证书、开机启动、服务或计划任务；不自动UAC。
- 地址优先复用已有配置。CLI显式准备只支持已有静态网卡/同网段，使用IP Helper附加地址与SkipAsSource；DHCP拒绝自动更改。无权限返回need_admin，不弹UAC。不通过假配置宣称免认证。

## 构建/测试

```powershell
dotnet build components/bandwidth/Xke.Bandwidth.sln
dotnet test components/bandwidth/Xke.Bandwidth.sln
pwsh -File components/bandwidth/tools/smoke.ps1
pwsh -File components/bandwidth/tools/publish.ps1
```

验证用repo-local DOTNET_CLI_HOME=.dotnet_cli。publish输出ignored artifacts/bandwidth/packages，生成自包含单EXE与component.json；清单SHA256不是可信签名，不能成为XKE执行任意文件的充分依据。

## 独立运行

```text
Xke.BandwidthHost init --data <组件数据目录>
Xke.BandwidthHost inspect
Xke.BandwidthHost serve --data <同一目录>
Xke.BandwidthHost config --data <同一目录>
Xke.BandwidthHost save --config <配置JSON> --data <同一目录>
Xke.BandwidthHost check --data <同一目录>
Xke.BandwidthHost start --data <同一目录>
Xke.BandwidthHost stop --data <同一目录>
Xke.BandwidthHost shutdown --data <同一目录>
```

serve不自动启动代理。start须已配置的物理网卡/源地址；默认先通过源地址绑定的HTTPS验证。system_proxy_enabled=true是全局模式，已有代理/PAC时start须额外--replace-proxy显式确认。stop先有条件恢复代理再关闭监听，恢复失败保留转发和日志。

addresses-inspect/addresses-apply/addresses-clean是独立显式CLI，需要--interface <name-or-id>；apply还需--ips <逗号列表>。使用同一--data恢复清单；运行代理期间状态目录租约阻止地址修改。不得删除清单后强行清理地址。地址管理原生增删尚未在真实网卡执行，仅原生只读布局及假平台测试通过。

默认数据目录%LOCALAPPDATA%/XKE/Bandwidth，配置与恢复日志不含学校账号、凭据和课表；不与旧aggproxy共享清单。

## 控制协议

管道名：xke-bandwidth- + SHA256(绝对数据目录.ToUpperInvariant() UTF8)前24位十六进制大写。
一行JSON请求/响应，最大64Ki字符，深度32；同用户ACL，一次串行控制连接，30秒空闲请求超时。不是同用户恶意进程沙箱。

请求：{"protocol_version":1,"operation":"hello"}
响应：{"ok":true,"data":...}；失败{"ok":false,"error":"..."}。
操作hello/status/config/save(config字段)/check（可传interface_name/ips但不保存）/start(replace_existing_proxy布尔)/sysproxy(enabled布尔)/stop/shutdown。托管模式可指定随机--pipe并通过环境XKE_BANDWIDTH_CONTROL_TOKEN要求每条请求携带token，临时令牌不记录到配置或日志。托管可传--parent <pid> --parent-start <UTC ticks>，父进程退出时停止；PID复用检查。

正常serve带同EXE恢复观察进程watch，非服务、不提权，宿主退出后只恢复本数据目录的代理租约。当前用户全局代理锁避免不同组件根同时接管。强杀整个进程树或断电不承诺即时恢复，下一次recover处理日志；外部工具改过代理端点则不覆盖；仅修改PAC/绕过字段时保留这些新字段，但恢复仍指向本组件的代理端点，避免停服后遗留死端口。未做真实注册表崩溃恢复实测，测试用假代理；smoke只验证未改真实代理。

## 当前能力与限制

已实现HTTP普通转发、HTTPS CONNECT、SOCKS5 CONNECT、源地址轮询、绑定源IP和Windows接口、真实字节统计、HTTPS探测、地址掉线检测、仅显式同接口兜底、系统代理租约、独立管道控制及有限地址管理。

已提供XKE WebHost可选HTTP适配（原生能力+活动会话校验），仅在宿主显式配置可信组件目录/外部摘要时启动；默认没有信任pin；本地可用tools/integrate-local.ps1显式批准包摘要，构建带AssemblyMetadata pin的DesktopHost并部署到固定components/bandwidth目录。普通不带pin构建仍禁用。已验证本地桌面读取真实组件状态/配置，但未开启聚合或改变系统网络。尚不支持：SOCKS UDP/BIND、IPv6聚合、UDP DNS解析、其他轮询策略、热改运行配置、正式桌面动态部署及真实前端联调。明确拒绝相应选项，不假成功。dns_servers为保留契约字段，当前doh/system不消费它；不做隐藏UDP回退。

本机回环代理无独立应用鉴权，限当前机器使用，不能暴露局域网。长连接、并发、大文件、真实校园网吞吐与Clash/TUN组合仍需验收。系统代理模式不等于全流量/TUN，不解密HTTPS。不保证代理链兼容或单连接提速。
