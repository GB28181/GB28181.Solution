# GB28181 Standard
# 不做伸手党，一起贡献，开源力量会更强

> **注意：Dev 分支未经充分测试**，仅供开发与联调使用；请勿直接用于生产环境，上线前请自行完成完整验证。

+ GB28181 开源的目标是：通过代码复用，适当降低工作难度和减少业务代码的重复性，并非替代你的开发工作；代码一直在更新，**并不是生产就绪的**，往往须要根据自己的项目和产品架构做调整和适配。
+ 最新国标是 GB/T 28181-2022，代码已支持 2022 版（平台配置 `GbVersion` 可填 `GB-2022`）；仓库内附 2016 版文档供参考：【[GB28181-2016](docs/GBT%2028181-2016%20公共安全视频监控联网系统信息传输、交换、控制技术要求-目录版.pdf)】
+ 项目非常年轻，诚邀请大家能一起完善，希望每一个对本项目感兴趣的朋友，都能成为本项目的共同作者或者贡献者
+ 仓库体积较大，为加快 clone 速度，建议使用浅克隆：

```bash
git clone https://github.com/GB28181/GB28181.Solution.git --depth=1
```
## 运行环境(environment)

~~~ bash
running in docker
running on Linux
running on net10.0 
~~~

+ [GB28181.Solution的模块说明](./SolutionModules.md)
+ [内置设备模拟器 GB28181.Simulator](./GB28181.Simulator)（模拟摄像头 / NVR 注册、目录、点播与推流，配合 `WebAdmin/deploy/docker-compose.simulator.yml`）
+ [可以协同测试的Linux/Windows版工具](https://github.com/GB28181/GB28181-Simulation-Tool)
+ [Wiki](https://github.com/GB28181/GB28181.Solution/wiki) 和 [相关资源](https://gb28181.github.io/Awesome)
+ [FAQ:常见的一些问题](https://github.com/GB28181/GB28181.Solution/wiki/FAQ:%E5%B8%B8%E8%A7%81%E7%9A%84%E4%B8%80%E4%BA%9B%E9%97%AE%E9%A2%98)
+ [项目的技术需求和 TODO 列表](https://github.com/GB28181/GB28181.Solution/wiki/%E9%A1%B9%E7%9B%AE%E9%9C%80%E6%B1%82%E5%92%8CTODO%E5%88%97%E8%A1%A8)
+ [WinTool视频播放测试指南](https://github.com/GB28181/GB28181.Solution/wiki/WinTool%E8%A7%86%E9%A2%91%E6%92%AD%E6%94%BE%E6%B5%8B%E8%AF%95%E6%8C%87%E5%8D%97)
+ [使用WinTool推流到SRS并通过VLC观看](https://github.com/GB28181/GB28181.Solution/wiki/%E4%BD%BF%E7%94%A8WinTool%E6%8E%A8%E6%B5%81%E5%88%B0SRS%E5%B9%B6%E9%80%9A%E8%BF%87VLC%E8%A7%82%E7%9C%8B)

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

---

# 系统说明

> 本节描述本项目「实现了什么、不做什么、如何对外提供服务」。模块级的实现细节见 [SolutionModules.md](./SolutionModules.md)。

**当前版本：v2.0.0** —— 版本号唯一来源是 [Directory.Build.props](./Directory.Build.props) 的 `<Version>`。

## 系统定位

本项目是一个 **GB28181 信令接入网关 + 微服务接口层**，而不是一套完整的视频监控系统。它负责三件事：

1. **信令服务端**：作为平台侧接收设备/下级平台的 SIP 信令（注册、心跳、目录、告警、设备状态、录像查询），并主动下发点播、回放、云台、设备控制等指令；
2. **接口服务化**：把国标信令能力包装为 gRPC 接口，并通过 gRPC-HTTP 转码（`/open/v1`）与原生 RESTful Controller（`/open/api`）同时暴露 REST + Swagger；
3. **生态对接**：对接配置服务、设备管理服务（DMS）、消息队列（NATS）。

Windows 客户端 `GB28181.WinTool` 保留为本地采集 / 推流客户端（本机摄像头采集推流、桌面本地播放、本机音频采集）；平台侧运维功能（设备纳管 / 实时预览 / 录像回放 / 云台 / 事件）已全部 Web 化。

关键边界：信令层只与设备协商 SDP；收流既可由内置流媒体模块（`BuiltInMedia`，支持 RTP/PS 收流、H.265→H.264 转码、录像落盘与 FLV/HLS/WebRTC 分发）完成，也可交给外部流媒体服务器（ZLM / SRS / M7S）。

平台侧还内置 `VideoVision` 视频内容识别模块（YOLO 检测、ByteTrack 跟踪、虚拟线 / ROI 计数、AI 大模型识别），通过 `/open/api/vision` 与控制台「视觉识别」页使用；`GB28181.Simulator` 是不接真实设备时联调用的摄像头 / NVR 模拟器。

## 本地运行与访问地址

```powershell
# 仓库根目录：先启动接口服务端（默认 82，只提供 REST/gRPC）
dotnet run --project GB28181.Server/GB28181.Server.csproj

# 另开一个终端：启动监控后台（默认 60501，只托管页面并把 /open/v1、/open/api、/swagger、/admin/api 反代到服务端）
# --no-launch-profile 让端口取自 appsettings.json 的 Urls；不加该参数会用 Properties/launchSettings.json 里的 49317/49318
dotnet run --project WebAdmin/WebAdmin.csproj --no-launch-profile
```

启动后的本机访问地址（监控后台端口取自 `WebAdmin/appsettings.json` 的 `Urls`，服务端端口取自 `GB28181.Server/appsettings.json` 的 `urls`）：

| 用途 | 本地地址 |
| --- | --- |
| **监控后台（登录页）** | `http://localhost:60501/login.html` |
| **监控后台（后台首页）** | `http://localhost:60501/`（等价于 `/main.html`，未登录会跳登录页） |
| 平台 REST 接口 | `http://localhost:60501/open/v1/{Service}/{Method}`（由监控后台**同源反代**） |
| 平台 RESTful 接口 | `http://localhost:60501/open/api/{模块}/*`（原生 Controller，如 `/open/api/vision`） |
| 接口文档（Swagger） | `http://localhost:60501/swagger` |
| 接口文档 | `http://localhost:60501/wiki/api-doc.html` |
| 系统说明 / 使用手册 | `http://localhost:60501/wiki/index.html`、`http://localhost:60501/wiki/manual.html`、`http://localhost:60501/wiki/quickstart.html` |
| 服务端直连（内部） | `http://localhost:82/`（只提供 REST/gRPC/Swagger，不托管页面） |
| SIP 信令 | UDP **5061**（设备注册 / 上报的目标端口，取自 `Config/gb28181.xml` 的 `LocalPort`） |

> - **后台登录（默认超级管理员）**：用户名 `admin`，密码 `admin123`；首次登录后请在「系统管理 → 用户管理」修改密码。
>   账号、角色与系统操作日志保存在服务端数据库（随 `state/` 持久化目录挂载），服务重启或重建容器不丢失；登录会话有效期 12 小时。
> - **控制台保存的配置落库**：平台接入配置（SIP 编码/IP/端口）、流媒体服务器清单、图像识别配置都保存在服务端数据库
>   （同 `state/` 持久化目录），重新发布、重建容器都不会被包内默认值覆盖；`Config/gb28181.xml`、`Config/mediaServers.json`
>   只是运行期镜像（SIP 初始化仍读 xml，保存时会自动回写）。升级前的旧文件会在首次读取时自动导入。
> - 局域网内访问把 `localhost` 换成本机 IP（例如 `http://192.168.1.10:60501/`）；**设备注册时填的 SIP 服务器地址必须是设备可达的 IP，不能填 `localhost`**。
> - 监控后台与接口在同一个端口（60501）上，由 WebAdmin 反向代理；服务端 82 仅需本机可达。
> - WebAdmin **只做前端宿主**：页面在 `Pages/`（由 `Controllers/` 输出），静态资源在 `web/`，接口转发在 `Services/`；没有业务后端。后台接口实现在 `GB28181.Server/WebAdmin/`，统一挂在 `/admin/api` 下，与对外的 `/open/v1`、`/open/api` 公开接口分开。
> - 日志出现 `SIPUDPChannel Initialise ... 每个套接字地址只允许使用一次` → 5061 被占用（已有实例或其它程序），先停掉再启动。

## 实现范围与外部依赖

```mermaid
flowchart LR
    DEV["前端设备<br/>摄像机 / 下级平台"]
    subgraph SOL["GB28181.Solution（本项目实现）"]
        direction TB
        SRV["GB28181.Server<br/>宿主 · gRPC/REST · 外部集成"]
        SIP["GB28181.SIPSorcery<br/>SIP 信令业务 · 设备指令"]
        VV["VideoVision<br/>视频内容识别"]
        SRV <--> SIP
        SRV --> VV
    end
    DMS["设备管理服务<br/>gRPC · 设备资产"]
    MS["流媒体服务器<br/>RTP/PS 接收"]

    DEV -- "SIP 信令" --> SOL
    SRV -- "gRPC" --> DMS
    SIP -- "SDP 协商 ip/port" --> MS
```

### 刻意不做的事

- 不做上下级平台级联：`appsettings.json` 的 `Remotes`（supDomain/subDomain）未被代码消费。

> 边界说明：媒体收流/转码/录像已由内置流媒体模块（`BuiltInMedia`）实现，也可继续对接外部流媒体服务器（ZLM / SRS / M7S）；设备、通道、注册、信令、点播会话与位置树已落 SQLite；SIP 注册支持 Digest 鉴权（`Config/gb28181.xml` 的 `Authentication`）。控制台页面与 `/admin/api/*` 需要登录（Cookie 会话），对外 REST 接口 `/open/v1/*` 仍无鉴权，不要直接暴露到公网。

## 对外接口

服务端提供 8 组 gRPC 服务、共 46 个方法，同时通过 gRPC-HTTP 转码暴露为 REST（`/open/v1/{Service}/{Method}`）；另有能力对等的原生 RESTful 接口 `/open/api/{catalog|device|event|media-server|platform|ptz|record|video|vision}/*`（完整清单见 [接口文档](./WebAdmin/Pages/wiki/api-doc.html) 与 Swagger）。

| 服务 | 方法 | 说明 |
| --- | --- | --- |
| `VideoSession` | `StartLive` | 实时点播，返回 ip / port / 会话句柄 |
| | `StartPlayback` | 录像回放 |
| | `StartDownload` | 录像下载 |
| | `Stop` | 停止（按业务类型分派） |
| | `PlaybackControl` | 暂停 / 继续 / 拖拽 / 倍速 |
| | `KeepAlive` | 会话心跳保活 |
| `PtzControl` | `PtzDirect` | 云台方向 / 变倍控制（xyz 分量映射） |
| | `PtzCommand` | 云台命令（方向 / 变倍 / 聚焦 / 光圈 / 预置位 / 停止） |
| | `PresetQuery` | 预置位查询 |
| | `HomePosition` | 看守位开关 |
| | `DragZoom` | 拉框缩放 |
| | `KeyFrame` | 关键帧请求 |
| `VideoOnDemand` | `RecordFileQuery` | 录像文件检索 |
| `DeviceCatalog` | `DeviceCatalogQuery` / `DeviceCatalogSubscribe` / `DeviceCatalogNotify` / `GetChannels` | 目录查询 / 订阅 / 通知 / 已落库通道 |
| `DeviceFeature` | `DeviceStateQuery` / `DeviceInfoQuery` / `DeviceReboot` / `DeviceConfigQuery` / `DeviceConfigSet` / `GuardSet` / `GuardReset` / `AlarmReset` / `GetRegisteredDevices` / `DeviceCommLog` | 设备状态 / 信息 / 重启 / 配置查询与下发 / 布撤防 / 告警复位 / 已注册设备 / 通信日志 |
| `DeviceEvent` | `AlarmSubscribe` / `EventSubscribe` / `AlarmNotify` / `VoiceBroadcastNotify` / `MobilePositionSubscribe` / `MobilePositionNotify` / `AudioPublishNotify` | 报警与事件订阅、报警 / 语音广播 / 移动位置拉取、语音广播下发 |
| `MediaServer` | `ListMediaServers` / `GetActiveMediaServer` / `ProbeMediaServer` / `ProbeAllMediaServers` / `SaveMediaServer` / `DeleteMediaServer` / `SetActiveMediaServer` / `ListStreams` / `GetSnap` / `GetPlayUrl` | 流媒体服务器增删改查与探测、流列表、截图、播放地址 |
| `PlatformConfig` | `GetPlatformConfig` / `SavePlatformConfig` | 平台自身接入配置（Config/gb28181.xml）的读取与保存 |

REST 调用示例（gRPC-HTTP 转码，Swagger 位于 `/swagger`）：

```bash
curl -X POST http://localhost:60501/open/v1/PtzControl/PtzDirect \
  -H "Content-Type: application/json" \
  -d '{"xyz":{"X":0,"Y":4,"Z":0},"speed":3,"deviceid":"789782010013200025"}'
```

