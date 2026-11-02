# GB28181 Standard
# 不做伸手党，一起贡献，开源力量会更强

> **注意：Dev 分支未经充分测试**，仅供开发与联调使用；请勿直接用于生产环境，上线前请自行完成完整验证。

+ GB28181开源的目标是：通过代码复用，适当降低工作难度和减少业务代码的重复性，并非替代你的开发工作或者让你几乎不用开发工作。
+ 最新国标是：【[GB28181-2016](docs/GBT%2028181-2016%20公共安全视频监控联网系统信息传输、交换、控制技术要求-目录版.pdf)】
+ 项目非常年轻，诚邀请大家能一起完善，希望每一个对本项目感兴趣的朋友，都能成为本项目的共同作者或者贡献者
+ 注意：**代码一直在更新，GB28181系列项目，并不是生产就绪的，往往须要根据自己的项目和产品架构，做适当的调整和适配！！**
+ 仓库体积较大，为加快clone速度，建议以下两种方式之一：

1、`git clone https://github.com/GB28181/GB28181.Solution.git --depth=1`

2、 使用加速镜像clone 参考如下命令

```bash
git clone https://hub.fastgit.org/GB28181/GB28181.Solution.git
cd GB28181.Solution
git remote remove origin
git remote add origin https://github.com/GB28181/GB28181.Solution.git
```
## 运行环境(environment)

~~~ bash
running in docker
running on Linux
running on net10.0 
~~~

+ [GB28181.Solution的模块说明](./SolutionModules.md)
+ [可以协同测试的Linux/Windows版工具](https://github.com/GB28181/GB28181-Simulation-Tool)
+ [Wiki](https://github.com/GB28181/GB28181.Solution/wiki) 和 [相关资源](https://gb28181.github.io/Awesome)
+ [FAQ:常见的一些问题](https://github.com/GB28181/GB28181.Solution/wiki/FAQ:%E5%B8%B8%E8%A7%81%E7%9A%84%E4%B8%80%E4%BA%9B%E9%97%AE%E9%A2%98)
+ [WinTool视频播放测试指南](https://github.com/GB28181/GB28181.Solution/wiki/WinTool%E8%A7%86%E9%A2%91%E6%92%AD%E6%94%BE%E6%B5%8B%E8%AF%95%E6%8C%87%E5%8D%97)
+ [使用WinTool推流到SRS并通过VLC观看](https://github.com/GB28181/GB28181.Solution/wiki/%E4%BD%BF%E7%94%A8WinTool%E6%8E%A8%E6%B5%81%E5%88%B0SRS%E5%B9%B6%E9%80%9A%E8%BF%87VLC%E8%A7%82%E7%9C%8B)
## 说明(instruction)

+ Mainly on `develop` branch ,in order to support .NET 10 (net10.0).
  + develop分支为主分支(默认分支).
+ The Windows client (`GB28181.WinTool`) is **kept and maintained** as the local capture / streaming client: local camera capture & push, local playback, audio capture.
  + WinTool **保留**，作为**本地采集 / 推流客户端**（本机摄像头采集并推流、桌面本地播放、本机音频采集）；
  + 平台侧运维功能（设备纳管 / 实时预览 / 录像回放 / 云台 / 事件）已全部 Web 化，见下文「系统说明」。
+ you can refer to other branch in this repo , `PRs` are always welcome.
+ provide grpc interface for other microservice

## 一些要做的事情(TODO List)

项目希望达到的目标功能,看这里：[项目的技术需求和TODO列表](https://github.com/GB28181/GB28181.Solution/wiki/%E9%A1%B9%E7%9B%AE%E9%9C%80%E6%B1%82%E5%92%8CTODO%E5%88%97%E8%A1%A8)

## 模块在系统内架构关系

下图展示 GB28181.Server 在整个系统架构中设定的、与其他服务的模块关系以及交互方式设计：

 ![GB28181.Server-Assembly-Relationship](./docs/GB28181.Server-Assembly-Relationship.png)

*需要注意：图示中的架构设计，不一定适合你的项目需求和你的系统架构设计要求，往往需要根据你的项目实际做修改和调整*

*欢迎共同讨论，共同进步，PR*

## 讨论、成为共同作者、近距离贡献

微信扫描二维码，添加好友，进入微信讨论群(注明：GB28181-公司-姓名，添加量较多，不是这个格式不通过)：

![qrcode](./docs/crazybber.jpg)


## Inspired By

+ [Gb28181_Platform](https://github.com/mackenbaron/Gb28181_Platform)

+ [sipsorcery](https://github.com/sipsorcery/sipsorcery)

## License

MIT & BSD v3 and later

***注意：项目中用到的 [SIPSorcery](https://github.com/sipsorcery/sipsorcery)类库中的部分代码，明确使用了[GPL License](http://www.opensource.org/licenses/gpl-license.php)，详情请检索代码文件。***

关于GPL的更多了解：[开源中国GPL](https://www.oschina.net/question/12_2826)、[百科 GPL](https://baike.baidu.com/item/GPL/2357903)


## 其他

+ [GB28181.Solution的模块说明](./SolutionModules.md)
+ [可以协同测试的Linux/Windows版工具](https://github.com/GB28181/GB28181-Simulation-Tool)
+ [wiki](https://github.com/GB28181/GB28181.Solution/wiki)
+ [FAQ:常见的一些问题](https://github.com/GB28181/GB28181.Solution/wiki/FAQ:%E5%B8%B8%E8%A7%81%E7%9A%84%E4%B8%80%E4%BA%9B%E9%97%AE%E9%A2%98)
+ [WinTool视频播放测试指南](https://github.com/GB28181/GB28181.Solution/wiki/WinTool%E8%A7%86%E9%A2%91%E6%92%AD%E6%94%BE%E6%B5%8B%E8%AF%95%E6%8C%87%E5%8D%97)
+ [使用WinTool推流到SRS并通过VLC观看](https://github.com/GB28181/GB28181.Solution/wiki/%E4%BD%BF%E7%94%A8WinTool%E6%8E%A8%E6%B5%81%E5%88%B0SRS%E5%B9%B6%E9%80%9A%E8%BF%87VLC%E8%A7%82%E7%9C%8B)

---

# 系统说明

> 本节描述本项目「实现了什么、不做什么、如何对外提供服务」。模块级的实现细节见 [SolutionModules.md](./SolutionModules.md)。

**当前版本：v2.0.0** —— 版本号唯一来源是解决方案根目录的 [Directory.Build.props](./Directory.Build.props) 的 `<Version>`，文档、控制台（`GB28181.WebAdmin/web/config/appsettings.js`）与程序集版本均引用该值。

## 系统定位

本项目是一个 **GB28181 信令接入网关 + 微服务接口层**，而不是一套完整的视频监控系统。它负责三件事：

1. **信令服务端**：作为平台侧接收设备/下级平台的 SIP 信令（注册、心跳、目录、告警、设备状态、录像查询），并主动下发点播、回放、云台、设备控制等指令；
2. **接口服务化**：把国标信令能力包装为 gRPC 接口，并通过 gRPC-HTTP 转码同时暴露 REST + Swagger；
3. **生态对接**：对接配置服务、设备管理服务（DMS）、消息队列（NATS）。

关键边界：**本项目从不直接处理媒体流**。它只与设备协商 SDP，把协商出的 `ip/port` 交给外部流媒体服务器去接收 RTP/PS。

## 本地运行与访问地址

```powershell
# 仓库根目录：先启动接口服务端（默认 82，只提供 REST/gRPC）
dotnet run --project GB28181.Solution/GB28181.Server/GB28181.Server.csproj

# 另开一个终端：启动监控后台（默认 60501，只托管页面并把 /v1、/swagger、/admin/api 反代到服务端）
dotnet run --project GB28181.WebAdmin/GB28181.WebAdmin.csproj
```

启动后的本机访问地址（监控后台端口取自 `GB28181.WebAdmin/appsettings.json` 的 `Urls`，服务端端口取自 `GB28181.Server/appsettings.json` 的 `urls`）：

| 用途 | 本地地址 |
| --- | --- |
| **监控后台（后台首页）** | `http://localhost:60501/`（等价于 `/main.html`） |
| 平台 REST 接口 | `http://localhost:60501/v1/{Service}/{Method}`（由监控后台**同源反代**） |
| 后台专用接口 | `http://localhost:60501/admin/api/*`（设备列表 / 通道列表 / 刷新目录） |
| 接口文档（Swagger） | `http://localhost:60501/swagger` |
| 接口接入说明页 | `http://localhost:60501/index.grpc-api.html` |
| 系统说明 / 使用手册 | `http://localhost:60501/wiki/index.html`、`http://localhost:60501/wiki/manual.html` |
| 服务端直连（内部） | `http://localhost:82/`（只提供 REST/gRPC/Swagger，不托管页面） |
| SIP 信令 | UDP **5061**（设备注册 / 上报的目标端口，取自 `Config/gb28181.xml` 的 `LocalPort`） |

> - 局域网内访问把 `localhost` 换成本机 IP（例如 `http://192.168.1.10:60501/`）；**设备注册时填的 SIP 服务器地址必须是设备可达的 IP，不能填 `localhost`**。
> - 监控后台与接口在同一个端口（60501）上，由 `GB28181.WebAdmin` 反向代理；服务端 82 仅需本机可达。
> - `GB28181.WebAdmin` **只做前端宿主**：页面在 `GB28181.WebAdmin/Pages/`（由 `Controllers/` 输出），静态资源在 `web/`，接口转发在 `Services/`；没有业务后端。后台接口实现在 `GB28181.Server/WebAdmin/`，统一挂在 `/admin/api` 下，与对外的 `/v1` 公开接口分开。
> - 日志出现 `SIPUDPChannel Initialise ... 每个套接字地址只允许使用一次` → 5061 被占用（已有实例或其它程序），先停掉再启动。

## 实现范围与外部依赖

```mermaid
flowchart LR
    DEV["前端设备<br/>摄像机 / 下级平台"]
    subgraph SOL["GB28181.Solution（本项目实现）"]
        direction TB
        SRV["GB28181.Server<br/>宿主 · gRPC/REST · 外部集成"]
        SIP["GB28181.SIPSorcery<br/>SIP 信令业务 · 设备指令"]
        SRV <--> SIP
    end
    DMS["设备管理服务<br/>gRPC · 设备资产"]
    MS["流媒体服务器<br/>RTP/PS 接收"]

    DEV -- "SIP 信令" --> SOL
    SRV -- "gRPC" --> DMS
    SIP -- "SDP 协商 ip/port" --> MS
```

### 刻意不做的事

| 不做的事 | 依据 |
| --- | --- |
| 不接收 / 转发 / 转码视频流 | 服务端只把 SDP 协商出的 ip/port 交给外部流媒体服务器；`SIPMonitorCore` 中 RTP 接收与 `OnStreamReady` 已注释 |
| 不做录像存储与检索服务 | 仅下发 `RecordQuery` XML 并解析设备返回的录像列表，不落地任何录像文件 |
| 没有数据库持久化 | 默认 XML 存储；设备、目录、会话全在进程内存字典中 |
| 不做鉴权 | `Authentication` 默认 `false`；鉴权分支的账号是临时构造的，实际不可用 |
| 不做上下级平台级联 | `appsettings.json` 的 `Remotes`（supDomain/subDomain）无任何代码消费；`SIPMessageCore.Initialize(..., _platformList, ...)` 是空方法 |
| 不做设备层级 / 资产模型 | 交给外部设备管理服务（DMS） |

> 配置现状提示：`appsettings.json` 的 `SipAccounts` 段没有被任何代码绑定；`DbConfig` 仅用 `services.Configure<DbConfig>()` 注册后无人注入读取。真实 SIP 账号来自 `Config/gb28181.xml` 或 gRPC 配置服务。

## 对外接口

服务端提供 8 组 gRPC 服务、共 41 个方法，同时通过 gRPC-HTTP 转码暴露为 REST（完整清单见 [接口接入说明](../GB28181.WebAdmin/web/wiki/api.html) 与 Swagger）。

| 服务 | 方法 | 说明 |
| --- | --- | --- |
| `VideoSession` | `StartLive` | 实时点播，返回 ip / port / 会话句柄 |
| | `StartPlayback` | 录像回放 |
| | `Stop` | 停止（按业务类型分派） |
| | `PlaybackControl` | 暂停 / 继续 / 拖拽 / 倍速 |
| | `KeepAlive` | 会话心跳保活 |
| `PtzControl` | `PtzDirect` | 云台控制（xyz 分量映射） |
| `VideoOnDemand` | `RecordFileQuery` | 录像文件检索 |
| `DeviceCatalog` | `DeviceCatalogQuery` / `DeviceCatalogSubscribe` / `DeviceCatalogNotify` / `GetChannels` | 目录查询 / 订阅 / 通知 / 已落库通道 |
| `DeviceFeature` | `DeviceStateQuery` | 设备状态与信息查询 |
| `PlatformConfig` | `GetPlatformConfig` / `SavePlatformConfig` | 平台自身接入配置（Config/gb28181.xml）的读取与保存 |

`Protos/AsClient/` 下是**反向调用外部微服务**的客户端契约：`DevicesManager`（设备资产）、`ServiceConfig`（平台配置）。

REST 调用示例（gRPC-HTTP 转码，Swagger 位于 `/swagger`）：

```bash
curl -X POST http://localhost:60501/v1/PtzControl/PtzDirect \
  -H "Content-Type: application/json" \
  -d '{"xyz":{"X":0,"Y":4,"Z":0},"speed":3,"deviceid":"789782010013200025"}'
```

## .NET 10 升级说明

整个解决方案已从 `net6.0` / `netcoreapp3.1` / `netstandard2.1` 统一升级到 **net10.0**。

| 项目 | 原目标框架 | 新目标框架 |
| --- | --- | --- |
| GB28181.Server | net6.0 | net10.0 |
| GB28181.SIPSorcery | netstandard2.1 | net10.0 |
| sipsorcery / src / SIPSorcery | netstandard2.1 | net10.0 |
| sipsorcery / test / unit | netcoreapp3.1;net461;net5.0;net6.0 | net10.0 |
| sipsorcery / test / integration | netcoreapp3.1;net461;net5.0;net6.0 | net10.0 |
| Common | netstandard2.1 | net10.0 |
| Logger4Net | netstandard2.1 | net10.0 |
| StreamingKit | netstandard2.1 | net10.0 |
| GB28181.WinTool | net6.0-windows | net10.0-windows |
| Testing | net6.0-windows | net10.0-windows |
| Streaming | netcoreapp3.1 | net10.0 |
| GrpcHttpApi（HttpApi / Swagger） | net6.0 | net10.0 |

**同步升级的包**

- 统一到 `10.0.0`：`Microsoft.Extensions.*`、`System.Configuration.ConfigurationManager`、`System.Text.Encoding.CodePages`、`Microsoft.Windows.Compatibility`、EF Core 系列（Streaming 项目）
- 测试工具链：`Microsoft.NET.Test.Sdk` → 17.12.0、`xunit` → 2.9.2、`xunit.runner.visualstudio` → 2.8.2、`Moq` → 4.20.72
- `System.Data.SQLite` → 1.0.119、`Newtonsoft.Json` → 13.0.3

**移除的过时项**

- `System.ValueTuple`、`System.Net.WebSockets.Client`（.NET 10 已内置）
- `Microsoft.CodeAnalysis.FxCopAnalyzers`（已废弃，改用 SDK 内置分析器）
- `DotNetCliToolReference`（dotnet-xunit，SDK 已不再支持）、`xunit.runner.console`
- `LangVersion 8.0` 限制，以及 3 处空转的 `NETCOREAPP3_1` DefineConstants

**基础设施**

- 3 个 Dockerfile：`dotnet/core/{sdk,aspnet}:3.1-buster*` → `dotnet/sdk:10.0` / `dotnet/aspnet:10.0`
- CI：`dotnetcore.yml`、`dotnetcore-win.yml` → .NET 10.0.x
- 修复 `GB28181.Solution.sln` 中 `SIPSorcery.UnitTests` 的错误项目路径（原指向 `sipsorcery\test\`，实际在 `sipsorcery\test\unit\`）

**保留原版本的第三方依赖**（仍兼容 net10.0，未强制升级）：`Grpc.AspNetCore` 2.49.0、`Grpc.AspNetCore.Server` 2.47.0、`Grpc.Tools` 2.47.0、`Consul` 1.6.10.7、`NATS.Client` 1.0.1、`MyNatsClient` 0.19.1、`MySql.Data` 8.0.30、`Portable.BouncyCastle` 1.9.0、`DnsClient` 1.6.1、`Swashbuckle.AspNetCore` 6.4.0。

## 升级后待验证清单

1. `GB28181.WinTool` 引用的本地 DLL（AForge、DirectShowLib-2005、Tao.Sdl）为 .NET Framework 时代程序集，需确认在 net10.0-windows 下仍可解析；
2. `GrpcHttpApi` 是 AspLabs 的源码内联副本，`InterceptorPipelineBuilder` 等类使用 ASP.NET Core 内部 API，跨大版本升级后可能需适配；如需长期维护，建议改用官方 `Microsoft.AspNetCore.Grpc.JsonTranscoding` + `Microsoft.AspNetCore.Grpc.Swagger`；
3. `Serilog.Sinks.XUnit` 2.0.4 在 net10.0 下可能有兼容性告警；
4. 建议执行 `dotnet restore GB28181.Solution.sln && dotnet build GB28181.Solution.sln -c Release` 后按实际报错收敛。

## 已知问题与风险

| 级别 | 问题 | 影响 |
| --- | --- | --- |
| 高 | 4 个回调直接抛异常 | `OnDeviceInfoReceived` / `OnMediaStatusReceived` / `OnPresetQueryReceived` / `OnDeviceConfigDownloadReceived` 在 `MessageHub` 中是 `NotImplementedException`，而 `MainProcess` 全部订阅了 |
| 高 | gRPC 层无界轮询 | `DeviceCatalogQuery` / `RecordFileQuery` 是 `while(true) + Sleep(500)`，结果不返回会永久占用线程池线程 |
| 中 | 同步桥只能一个等待者 | `AutoResetEvent` + 队列，`WaitRequestResult` 无超时，并发点播可能拿错结果 |
| 中 | 单字段会话被覆盖 | `SIPMonitorCore._reqSession` 为所有控制方法共用的单字段，同一设备并发多会话会串 |
| 中 | 状态巡检无法退出 | `DeviceStatusReport` 的 `while(true)` 无退出条件，`Stop()` 也未取消其令牌 |
| 中 | 注册算法是简化版 | 绑定表逻辑几乎全被注释，仅适配 `Authentication=false` |
| 低 | 返回码不可靠 | `BackVideoContinuePlayingControlReq(sessionid)` 成功返回 `false`、异常返回 `true` |
| 低 | 硬编码残留 | 默认设备号、`D:\audio.g711`、拉框缩放坐标、看守位参数 |
| 低 | 全内存态 | 设备/目录/会话全在进程字典，重启即丢；`DeviceObjectCache.FindOut` 未实现 |
| 低 | 静态事件累积订阅 | `SipStorage.RPCGBServerConfigReceived` 是 `static event`，多次启动会累积 |
