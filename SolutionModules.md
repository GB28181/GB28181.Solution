# 模块关系说明

> 平台版本：**v2.0.0**（唯一来源：解决方案根目录 `Directory.Build.props` 的 `<Version>`）

> 第一节为原有模块清单（保留原文）。其后的分层、依赖方向与核心业务逻辑为补充说明。

## 模块清单

+ **GB28181.Server** GB28181服务启动和服务承载(HOST)模块,是服务的入口，服务从这里启动.
+ **BuiltInMedia** 内置流媒体模块：RTP 收流、PS 解复用、HTTP-FLV / WebSocket-FLV / HLS / WebRTC 输出，由 Server 按 `mediaServers.json` 决定是否启用.
+ **GB28181.SIPSorcery** GB28181的业务模块，依赖并在逻辑关系上继承 SIPSorcery（NuGet 包 10.x），其中有一部分代码与旧版内嵌 sipsorcery 是重合的，已随升级清除.
+ **Logger4Net** 兼容Log4net日志接口的日志类库，可以在这里扩展log逻辑将日志输入/输出到需要目标
+ **Common** 通用模块，主要提供泛型，网络，流相关的一些操作，以及一些帮助类
+ **SIPSorcery（NuGet 包）** SIP媒体协议栈以及相关的实现，支持WebRTC/WebSocket；通过 NuGet 引用（10.0.17），不再内嵌源码.
+ **SIPSorcery.UnitTests** 即 NuGet 包 SIPSorcery 的单元测试（官方仓库），内嵌副本已随升级移除，仅作参考.
+ **GB28181.WinTool** Windows 桌面客户端，**保留**作为本地采集 / 推流客户端（本机摄像头采集并推流、桌面本地播放、本机音频采集）；平台侧运维功能已全部 Web 化，主要依赖StreamingKit处理流.
+ **StreamingKit** 一个用于多媒体流处理的库，主要用于处理TS/PS流和mp4包.
+ **Testing** 面向GB28181业务开发装测试用例.
+ **Microsoft.AspNetCore.Grpc.HttpApi**  与  **Microsoft.AspNetCore.Grpc.Swagger**  是来自微软AspLabs的REST to GRPC的扩展模块.

## 模块分层

| 层 | 项目 | 职责 | 对外契约 |
| --- | --- | --- | --- |
| 宿主/接入层 | GB28181.Server | 托管进程；对外 gRPC/REST；对接 DMS、NATS、配置服务；内存态消息汇聚 | 上游：`Protos/`；下游：`ISIPServiceDirector`、`ISipMessageCore` |
| 内置媒体层 | BuiltInMedia | 内置 RTP 收流、PS→H264、HTTP-FLV / WebSocket-FLV / HLS / WebRTC 输出（`type=builtin` 时启用） | `BuiltInMediaService`（BackgroundService） |
| 域业务层 | GB28181.SIPSorcery | SIP 信令收发、注册、设备纳管、目录/心跳/告警、点播与回放控制、媒体协商 | 上游：`ISIPTransport`；下游：RTP/RTCP/PS 与 XML 消息体 |
| 协议层 | SIPSorcery（NuGet 10.x） | SIP 协议栈实现 | `SIPTransport` 等 |
| 流处理层 | StreamingKit | TS/PS 流、MP4 打包、H264 SPS/PPS 解析、封装与缩略图 | 媒体处理相关类型 |
| 支撑层 | Common / Logger4Net / GrpcHttpApi / Testing | 通用能力、日志、REST↔gRPC 转码、测试 | — |
| 工具 | GB28181.WinTool | Windows 桌面客户端，**保留**：本地采集 / 推流（本机摄像头采集并推流、桌面解码播放、音频采集）；平台侧运维功能已全部 Web 化 | — |
| 示例 | Streaming | ASP.NET Core + EF Core 脚手架，**不在 GB28181.Solution.sln 中** | — |

关键边界：**Server 从不直接操作 SIP socket**；**SIPSorcery 不知道 gRPC 存在**（唯一例外是通过 `event` 把消息抛给 Server 的 `MessageHub`）。

## 依赖方向

```
GB28181.Server ──► GB28181.SIPSorcery ──► SIPSorcery (NuGet)
      │                    │                  ▲
      ├──► StreamingKit ────┴──► Common       │
      ├──► Logger4Net                         │
      ├──► BuiltInMedia ──► SIPSorcery (NuGet) / Logger4Net
      └──► GrpcHttpApi ◄───────────────────────┘
GB28181.WinTool ──► StreamingKit / GB28181.SIPSorcery（Windows 专用）
Testing         ──► GB28181.Server / GB28181.WinTool
```

落地使用时，改动主要集中在前两层（Server 与 SIPSorcery），底层库基本可复用。

---

# GB28181.Server 业务逻辑

Server 侧只做三件事：**托管进程、把 gRPC 请求转成业务调用、把异步 SIP 结果搬回同步返回值**。

## 启动链路

```
Program.Main
  └─ CreateHostBuilder          # 把 Config/gb28181.xml 挂成配置源
  └─ Startup.ConfigureServices  # DI 注册表（全项目最关键的一张表）
  └─ Startup.Configure          # gRPC / HTTP 管道 + Swagger + HttpApi
  └─ GBService.ExecuteAsync     # BackgroundService
       └─ MainProcess.Run()
            ├─ SIP 主服务        # 订阅事件后 _mainSipService.Start()
            ├─ 注册队列消费      # registry.ProcessRegisterRequest()
            └─ 设备状态巡检      # messageCenter.DeviceStatusReport()  每 8 秒一轮
```

`Startup.ConfigureServices` 就是整个系统的对象图：`ISipStorage`（配置）、`ISIPTransport`（SIP 通道）、`ISIPRegistrarCore`（注册）、`ISipMessageCore`（消息总入口）、`IMemoCache<Camera>`（设备缓存）、`ISIPServiceDirector`（业务门面），外加 5 个 gRPC 服务实现。

`MainProcess.Processing()` 做的事只有一件：把 `ISipMessageCore` 的 11 个事件全部订阅到 `MessageHub`，然后启动监听。

## 配置来源（两级回退）

1. 优先通过 gRPC 从**配置服务**（`systemconfigurationservice:8080`）拉取 `GetIntegratedPlatformConfig`；
2. 失败则回退读取本地 `Config/gb28181.xml`。

判断逻辑写在 `SipStorage.Accounts` 的属性 getter 中，惰性求值。

> `appsettings.json` 的 `SipAccounts` / `Remotes` / `DbConfig` 三段配置目前**没有被任何代码消费**（`DbConfig` 仅被 `services.Configure<DbConfig>()` 注册后无人注入）。

## 监控后台接口（WebAdmin）

`GB28181.WebAdmin` 只做前端宿主：页面在 `Pages/`（由 `Controllers/` 输出），静态资源在 `web/`，接口转发在 `Services/`，自身没有业务后端、也不保存数据。
后台专用接口放在 `GB28181.Server/WebAdmin/`，统一挂在 `/admin/api` 下，和对外公开的 `/open/v1/{Service}/{Method}` 分开：

| 接口 | 说明 | 实现 |
| --- | --- | --- |
| `GET /admin/api/devices` | 设备列表（SIP 注册表 + 已落库通道数） | `WebAdminApi` |
| `GET /admin/api/channels` | 通道列表（直接读 `gb_channel`，不发 SIP 指令） | `WebAdminApi` |
| `POST /admin/api/channels/refresh` | 向在线设备下发目录查询，等待目录落库 | `WebAdminChannelRefreshService` |

约定：`/admin/api` 只服务控制台页面，可以随前端一起调整；需要给外部对接的能力才放进 proto 的 `/open/v1`。

## gRPC 接口实现模式

`Services/` 下 5 个实现套路完全一致，都是「薄封装 + 轮询」：

1. 构造注入 `ISIPServiceDirector`（唯一依赖，说明它们不碰协议细节）；
2. 调用 `_sipServiceDirector.Xxx()`；
3. 要么 `while(true) + Sleep(500)` 轮询 Director 的共享字典，要么 `Task.Wait(1s)`；
4. 结果经 `JsonConvert` 序列化 → 字符串替换补空值 → 反序列化成 proto message 返回。

两个关键设计：

- **会话句柄 = SIP 头部**。`StartLive` 从 200 OK 的 SDP 解析出 ip/port，再把 SIP 的 `CSeq/CallId` 映射成 proto 的 `Sequence/Sessionid` 返回；后续 `Stop` / `PlaybackControl` 都靠 `Hdr.Sessionid` 找回会话，同时往 `VideoSessionAlive` 记一份心跳。
- **PTZ 是硬编码映射**。用 `xyz` 分量（±4）对应上/下/左/右/变倍/停止，速度 `speed × 50`。

## MessageHub：消息汇聚与对外集成

Server 侧唯一有业务含量的类，维护 `DeviceStatuses`、`Catalogs`、`GBSIPTransactions` 三个内存字典，并做两件对外的事：调 DMS 的 gRPC、发 NATS 消息。

| 触发 | 处理逻辑 |
| --- | --- |
| 注册成功 | 记录 `SIPTransaction` 到 `GBSIPTransactions`，**立刻反向发起** `DeviceCatalogQuery`（注册即拉目录） |
| 目录返回 | 遍历目录项，只处理 `DevCataType.Device` 节点：`DeviceDmsRegister`（gRPC AddDevice）+ `DeviceEditEvent`（NATS 发布） |
| 告警 | gRPC 查设备拿 GUID/名称 → 组装 `Event.Alarm` → NATS 发布 → 回 `AlarmResponse` 给设备 |
| 状态巡检 | `while(true)` 每 8 秒对每个设备发 `DeviceStateQuery`，等 500ms 读结果，在线状态发 NATS |

## 空壳与未接线模块

| 文件 | 实际情况 |
| --- | --- |
| `Message/CatalogEventsProc.cs`、`AlarmEventsProc.cs`、`DeviceEventsProc.cs` | 全是**空类**，虽注册进 DI，实际逻辑都在 `MessageHub` |
| `Server/MediaEventSource.cs` | 定义了 `LivePlayRequestReceived` / `PlaybackRequestReceived` 两个事件，但**全解决方案无人订阅**（`?.Invoke` 永远为 null），是给「点播需先通知流媒体服务器」预留的钩子 |
| `Main/ServicesRegistry.cs` | Consul 注册代码完整，但**没有任何调用点**，未接线 |
| `Server/GrpcServer.cs` | 自建 gRPC Server；ASP.NET Core 已内置，按 `Server/README.md` 应移除 |

---

# GB28181.SIPSorcery 业务逻辑

真正的协议交互全部在这一层。

## SIPMessageCore：消息总入口

构造函数把 `ISIPTransport` 的收发事件挂到自己的处理器；`Start()` 按 `SIPAccount` 创建通道（UDP/TCP、GB2312 编码）。

`AddMessageRequest` 按 SIP 方法分派，真正实现的只有 5 个：`REGISTER` / `MESSAGE` / `NOTIFY` / `INVITE` / `ACK`，其余（OPTIONS / INFO / SUBSCRIBE / CANCEL…）全部留空。

`MESSAGE` 是国标业务的「万能载体」：先无条件回 200，再用 XML 消息体**逐个尝试解析**，命中就抛对应事件：

```
KeepAlive → Catalog → RecordInfo → MediaStatus → DeviceStatus
→ DeviceInfo → ConfigDownload → PresetQuery → Alarm     # 依次尝试，命中即抛事件
```

### 同步桥：把异步 SIP 变成同步返回

这是全项目最关键的一处设计，也是 gRPC 层能「等结果」的原因：

- `RealVideoReq` 发包时按 `callId` 把请求登记到 `_syncRequestContext`；
- 收到 200 OK 触发 `AckRequest`：先发 ACK，再把 `(请求, 响应)` 入队到 `_syncResponseContext` 并 `AutoResetEvent.Set()`；
- `WaitRequestResult` 阻塞等待被唤醒，出队返回 `Tuple<SIPRequest, SIPResponse>`。

### SDP 协商

`SetMediaReq` 拼出点播 SDP：`m=video`、格式 `PS + H264`、`a=recvonly`、`y=<随机 ssrc>`；TCP 流时额外加 `TCP/RTP/AVP` + `a=setup:passive/active` + `a=connection:new`。

回放与下载的 SDP 差异：

| 项 | 实时点播 | 回放 | 下载 |
| --- | --- | --- | --- |
| `s=` | `Play` | `Playback` | `Download` |
| 接收地址 | 入参 `receiveIP` | **配置中的 `MediaIP`** | 入参 `localIp` |
| 端口 | 入参 `mediaPort[0]` | **配置中的 `MediaPort`** | 入参 `mediaPort[0]` |
| `t=` | `0 0` | `startTime stopTime` | 同回放 |
| URI | 无 | `DeviceId:0` | `DeviceId:3` |
| 额外属性 | `y=<ssrc>` | — | `a=downloadspeed:2` |

注意：回放的连接地址被**强制写成配置里的流媒体服务器**，传入的 `localIp` / `mediaPort` 被忽略，与实时点播行为不一致。

## 注册与设备纳管

`SIPRegistrarCore` 是标准的生产者-消费者：`AddRegisterRequest` 只做校验（To / Contact / expires）然后入队 + `AutoResetEvent.Set()`；`ProcessRegisterRequest` 单线程出队处理。

核心分支：`_needAuthentication` 为 `false` 时**直接 200 OK 放行**，随后写设备缓存并触发 DMS 注册；为 `true` 时走摘要鉴权，未通过回 401。

`NodeMonitorService`（`ConcurrentDictionary<gbid, ISIPMonitorCore>`）是整个系统**唯一的设备寻址表**，三条路径写入：

1. **目录响应**：`CatalogHandle` 为每个 Device 类型节点建一个设备代理；
2. **注册成功**：`CacheDeviceItem` → `DeviceObjectCache.PlaceIn` 触发 `OnItemAdded` → 用设备 Via 头的 IP/Port 建代理；
3. **后续响应**：`AddMessageResponse` 按 `toUser` 直接索引取用。

因此「注册」与「目录」是互补的两条纳管路径：注册拿到设备地址，目录补齐通道列表。

## SIPMonitorCore：每设备一个「设备代理」

全项目代码量最大的类（约 2160 行），覆盖国标设备控制的全家桶。指令承载方式分三类：

| 类别 | 承载方式 | 典型方法 |
| --- | --- | --- |
| 点播 / 回放 / 下载 | `INVITE` + SDP | `RealVideoReq` / `BackVideoReq` / `VideoDownloadReq` |
| 回放控制 | `INFO` + **MANSRTSP** 文本体 | `Play` / `Pause` / `Scale` / `Range` |
| 设备控制与查询 | `MESSAGE` + 国标 XML | `PtzContrl` / `DeviceStateQuery` / `DeviceConfig` |

### PTZ 指令

拼的是国标 8 字节前端指令，共实现 19 个动作：

```
0xA5 0x0F 0x01 + 命令码 + 水平速度 + 垂直速度 + (变倍 << 4) + 校验和
校验和 = 所有字节累加 % 256，最终逐字节转十六进制字符串

上/下/左/右 = 08/04/02/01      左上/右上/左下/右下 = 0A/09/06/05
变倍放大/缩小 = 10/20           聚焦 +/− = 42/41        光圈开/关 = 44/48
设置/调用/删除预置位 = 81/82/83
```

> 落差提示：这里实现了 19 个动作，但 gRPC 层 `PtzControlImpl` 只暴露了 6 个（上/下/左/右 + 变倍 + 停止）。8 方向斜向、聚焦、光圈、预置位均未接出。

### 回放控制（MANSRTSP，非 XML）

| 操作 | 请求体 |
| --- | --- |
| 倍速 | `PLAY MANSRTSP/1.0` + `Scale: <scale>` |
| 暂停 | `PAUSE MANSRTSP/1.0` + `PauseTime: now` |
| 恢复 | `PLAY MANSRTSP/1.0` + `Range: npt=now-` |
| 拖拽 | `PLAY MANSRTSP/1.0` + `Range: npt=<time>-` |

会话定位一律是 `sessionid → _syncRequestContext[sessionid]` 取回原 INVITE，再复用其 `CallId` / `From`。

### 其他设备能力

统一模板：`QueryItems()` 造一个 `MESSAGE` 请求 → 灌入对应 XML 对象 → `SendRequest`。

| 方法 | XML 类型 | 关键字段 |
| --- | --- | --- |
| `DevicePresetQuery` | `PresetQuery` | `CmdType=PresetQuery` |
| `DeviceConfigQuery` | `DeviceConfigType` | `ConfigType`（BasicParam / VideoParamOpt / SVAC…） |
| `DeviceStateQuery` | `CatalogQuery` | `CmdType=DeviceStatus` |
| `DeviceInfoQuery` | `CatalogQuery` | `CmdType=DeviceInfo` |
| `DeviceReboot` | `Control` | `TeleBoot="Boot"` |
| `DeviceControlSetGuard` / `ResetGuard` | `Control` | `SetGuard` / `ResetGuard` |
| `DeviceControlResetAlarm` | `Control` | `AlarmCmd="ResetAlarm"` |
| `AlarmResponse` | `AlarmInfo` | `Result="OK"`，SN 回填设备上报值 |
| `DeviceEventSubscribe` / `DeviceAlarmSubscribe` | `CatalogQuery` | `CmdType=Alarm` |
| `DeviceConfig` | `DeviceConfig` | `BasicParam`：Name / Expiration / HeartBeatInterval / HeartBeatCount |
| `MakeKeyFrameRequest` | `KeyFrameCmd` | `IFameCmd="Send"`（请求 I 帧） |
| `DeviceCatalogSubscribe(bool)` | — | **空方法，未实现** |
| `MobilePositionQueryRequest` | — | **空方法**，注释为 `// code conflict` |

## SIPServiceDirector：纯门面

每个方法都是同一个模板，不做协议：

```csharp
var target = GetTargetMonitorService(gbid);   // 从 NodeMonitorService 按 gbid 找代理
if (target == null) return false / null;
target.XXX(...);                              // 委托给设备代理
```

它额外承担「结果汇聚」职责：`Catalogs`、`DeviceStatuses`、`RecordInfoes`、`NotifyCatalogItem`、`VideoSessionAlive` 五个公共容器都是给 gRPC 层轮询用的，相当于 SIPSorcery 与 Server 之间的**数据黑板**。

## 媒体流边界

`Net/` 下 RTP/RTCP/RTSP/SDP 与 `AudioPSAnalyze`（PS 流拆包）代码齐全，但服务端侧 RTP 接收逻辑**全部被注释**，只有 `GB28181.WinTool` 真正订阅了 `OnStreamReady` 做播放与落盘。

结论：**服务端本体不做收流**。它只负责把 SDP 协商出的 ip/port 交给外部流媒体服务器。

---

# 本地运行与访问地址

```powershell
# 仓库根目录：接口服务端（82）
dotnet run --project GB28181.Solution/GB28181.Server/GB28181.Server.csproj

# 另开终端：监控后台（60501，只托管 web/ 并反代 /v1、/swagger、/admin/api）
dotnet run --project GB28181.WebAdmin/GB28181.WebAdmin.csproj
```

| 用途 | 本地地址 | 说明 |
| --- | --- | --- |
| **监控后台（后台首页）** | `http://localhost:60501/` | 由 `GB28181.WebAdmin` 托管；入口 `index.html` 会自动跳转 |
| 平台 REST 接口 | `http://localhost:60501/open/v1/{Service}/{Method}` | 由监控后台同源反代到服务端 |
| 后台专用接口 | `http://localhost:60501/admin/api/*` | 实现在 `GB28181.Server/WebAdmin/`，与 `/open/v1` 分开 |
| 接口文档（Swagger） | `http://localhost:60501/swagger` | 可在线试调全部接口 |
| 接口接入说明页 | `http://localhost:60501/index.grpc-api.html` | 页面内链到 Swagger |
| 系统说明 / 使用手册 | `http://localhost:60501/wiki/index.html`、`http://localhost:60501/wiki/manual.html` | 控制台「帮助文档」菜单 |
| SIP 信令 | UDP **5061** | 设备注册 / 上报的目标端口，取自 `Config/gb28181.xml` 的 `LocalPort` |
| 服务端直连（内部） | `http://127.0.0.1:82` | 只提供 REST/gRPC/Swagger，不托管页面 |

> 监控后台端口来自 `GB28181.WebAdmin/appsettings.json` 的 `Urls`；服务端端口来自 `GB28181.Server/appsettings.json` 的 `urls`。
> `GB28181.WebAdmin` 只做前端（静态页面 + 同源反代），后台业务接口在 `GB28181.Server/WebAdmin/`。
> 局域网访问把 `localhost` 换成本机 IP；**设备侧填写的 SIP 服务器地址必须是设备可达的 IP，不能填 `localhost`**。

---

# 对外接口清单

| 服务 | 方法 | 说明 | 实现类 |
| --- | --- | --- | --- |
| `VideoSession` | `StartLive` | 实时点播，返回 ip / port / 会话句柄 | `SSMediaSessionImpl` |
| | `StartPlayback` | 录像回放 | |
| | `Stop` | 停止（按业务类型分派） | |
| | `PlaybackControl` | 暂停 / 继续 / 拖拽 / 倍速 | |
| | `KeepAlive` | 会话心跳保活 | |
| `PtzControl` | `PtzDirect` | 云台控制（xyz 分量映射） | `PtzControlImpl` |
| `VideoOnDemand` | `RecordFileQuery` | 录像文件检索 | `VideoOnDemandImpl` |
| `DeviceCatalog` | `DeviceCatalogQuery` | 设备目录查询 | `DeviceCatalogImpl` |
| | `DeviceCatalogSubscribe` | 目录订阅 | |
| | `DeviceCatalogNotify` | 目录变更通知 | |
| | `GetChannels` | 读取平台已落库的通道（不向设备发指令） | |
| `DeviceFeature` | `DeviceStateQuery` | 设备状态 / 信息查询 | `DeviceFeatureImpl` |

反向调用外部微服务的客户端契约（`Protos/AsClient/`）：

| 服务 | 用途 |
| --- | --- |
| `DevicesManager` | `AddDevice` / `UpdateDevice` / `DeleteDevice` / `QueryGBDeviceByGBIDs` 等，设备资产与查询 |
| `ServiceConfig` | `GetIntegratedPlatformConfig`，拉取平台账号配置 |

REST 调用（gRPC-HTTP 转码，Swagger 位于 `/swagger`）：

```bash
curl -X POST http://localhost:60501/open/v1/PtzControl/PtzDirect \
  -H "Content-Type: application/json" \
  -d '{"xyz":{"X":0,"Y":4,"Z":0},"speed":3,"deviceid":"789782010013200025"}'
```

---

# 关键配置

| 来源 | 内容 | 状态 |
| --- | --- | --- |
| `GB28181.Server/Config/gb28181.xml` | 本级平台 SIP 账号：`LocalID` / `LocalIP` / `LocalPort`、`MediaIP` / `MediaPort`、UDP-TCP、GB2312 | 生效 |
| `GB28181.Server/appsettings.json` | `SipAccounts`、`Remotes`、`DbConfig` 参考配置；Kestrel `urls` | 部分未被消费 |
| 环境变量 | `DeviceManagementServiceAddress`、`GBNatsChannelAddress`、`SystemConfigurationServiceAddress`、`MicroRegistryAddress` | 生效 |
| 配置服务（gRPC） | `SystemConfigurationServiceAddress`，优先级高于 XML | 生效 |
| `Dockerfile` / `charts/development` | 容器化与 k8s 部署 | 就绪 |

---

# 目标框架

解决方案已统一升级到 **net10.0**（WinTool / Testing 为 `net10.0-windows`），Docker 与 CI 同步到 .NET 10。详细变更与待验证项见 [README.md](./README.md#net-10-升级说明)。
