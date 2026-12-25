# GB28181 Standard
# 不做伸手党，一起贡献，开源力量会更强

> **开发者 5 分钟入口**：[零配置本地 Demo](docs/developer/README.md) · [API 使用指南](docs/developer/api-guide.md) · [入门教程系列](docs/developer/tutorials/01-first-device.md)
>
> ```bash
> python3 examples/quickstart/run.py
> ```
# 诚征维护者，I need maintainer 感兴趣的话,联系我。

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

**当前版本：v2.0**

## 系统定位

本项目是一套 **以 GB28181 国标为底座、内置流媒体与 AI 能力的新一代视频监控平台**，开箱即可完成「接设备 → 看直播 → 存录像 → 智能分析 → 业务闭环」的全流程。它同时保留了「信令接入网关 + 微服务接口层」的开放能力：

1. **信令服务端**：作为平台侧接收设备/下级平台的 SIP 信令（注册、心跳、目录、告警、设备状态、录像查询），并主动下发点播、回放、云台、设备控制等指令；
2. **接口服务化**：把国标信令能力包装为 gRPC 接口，并通过 gRPC-HTTP 转码（`/open/v1`）与原生 RESTful Controller（`/open/api`）同时暴露 REST + Swagger；
3. **生态对接**：对接配置服务、设备管理服务（DMS）、消息队列（NATS）；
4. **AI 原生**：内置 `VideoVision` 视觉识别引擎与可插拔的 AI 大模型能力，让监控从「看得见」升级为「看得懂」，识别结果直接落入业务库并在控制台呈现。

平台内置 `GB28181.Simulator`（摄像头 / NVR 模拟器），不接真实设备时也能完成注册、点播、推流与 AI 识别的全链路联调。

## AI 能力（新一代智能监控平台）

平台不是「只做信令转发」的传统网关，而是把 AI 分析做进了平台自身：检测、跟踪、场景识别与大模型理解全部内置，识别结果自动落库，控制台直接查看与检索。

| 能力 | 说明 | 入口 |
| --- | --- | --- |
| **目标检测与跟踪** | ONNX 模型（YOLO）做目标检测，`ByteTrack` 轻量跟踪，支持虚拟线 / ROI 区域进出计数与指标输出 | `/open/api/vision`、控制台「视觉识别」 |
| **场景识别** | 车牌识别、人脸识别、文字识别（OCR）、水表读数识别等场景化能力，由抓帧 → 预处理 → 识别 → 结果解析的流水线完成 | 场景识别任务 |
| **车牌识别闭环** | 识别出的车牌自动写入「车牌识别记录」，可直接登记进出、判定月保 / 临保并联动临保停车单 | 停车场管理 → 车牌识别记录 / 进出记录 |
| **人脸识别闭环** | 人脸库登记（照片 + 归一化特征片），OpenCV LBPH 1:N 比对，场景抓拍后自动匹配人员并写入「人脸识别记录」（含匹配明细与截图） | 人脸管理 → 人脸库 / 人脸识别记录 |
| **AI 大模型** | 兼容 OpenAI 协议的视觉大模型，抓当前帧上传理解，用于场景描述与复杂语义识别；模型与密钥在控制台配置，可随时切换 | 系统管理 → 模型管理 |
| **本地推理、可离线** | 检测 / 跟踪 / LBPH 比对均为本地 ONNX / OpenCV 推理，不依赖云端；只有接入大模型时才需要外部 API | — |

> 识别结果不是「日志式」输出：人脸命中的人员、车牌命中的车辆、进出记录都会落到 SQLite 业务表，被云录像、停车场、人脸管理等模块直接复用，形成「AI 识别 → 业务处置」的闭环。

## 内置流媒体（零依赖，开箱即用）

平台自带 `BuiltInMedia` 流媒体模块，**不安装 ZLMediaKit / SRS / M7S 也能直接收流、转封装和播放**。首次启动的默认「当前使用」就是内置流媒体（`builtin-local`），装好平台即可实时预览，不需要再部署任何第三方组件。

- **收流**：RTP over UDP（PS 封装）；H.264 直通，H.265 自动经 ffmpeg 转成 H.264；支持 G.711 / MP2 音频。
- **输出**：HTTP-FLV、WebSocket-FLV、HLS、WebRTC，另有 JPEG 截图与 TS 录像落盘（`recordings/`）。
- **端口**：HTTP 8038（FLV / HLS / WebRTC 播放与信令）、RTP 9010/udp、WebRTC 23046–23076/udp；与 ZLM 的 8037/9000 错开，可同时运行。
- **同时支持第三方**：ZLM / SRS / M7S / 自定义类型都可以在「系统管理 → 流媒体服务器」里新增、探测并「设为当前」；内置与第三方端口互不冲突。

> H.265 → H.264 转码依赖 `ffmpeg`：Docker 镜像已内置；直接运行源码时需宿主机自行安装。没有 ffmpeg 时 H.265 通道无法转出 H.264。

## 控制台界面

**设备管理**：设备 / 通道列表、在线状态、最近心跳与操作入口。

![设备管理](./docs/console-device-list.png)

**实时预览与云台控制**：浏览器直接预览（H.264 / H.265 通道），右侧为云台方向、预置位、变倍 / 聚焦 / 光圈。

![实时预览与云台控制](./docs/console-device-preview.png)

**流媒体服务器**：内置流媒体开箱在线；也可以在这里新增、探测、设为当前、删除第三方流媒体。

![流媒体服务器](./docs/console-media-servers.png)

**多屏直播 / 视频广场**：多路同屏轮巡与按设备、通道快速找流，均为浏览器直接播放。

**云录像记录**：「监控中心 → 云录像记录」左侧设备列表（在线状态、搜索、全部设备），右侧是该设备的录像记录与录像计划；不选设备即展示全平台记录，正在录制的行带「录制中」标识，每行都可直接在线播放（服务端 TS → MP4 转封装，支持拖动进度）或下载。

**AI 业务页**：视觉识别、车牌识别记录、人脸库 / 人脸识别记录、模型管理，把 AI 识别结果直接呈现在控制台，可检索、可回溯。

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

### Docker 一键部署（Windows / Linux 通用）

仓库根目录执行：

```bash
docker compose up -d --build
```

| 服务 | 容器 | 地址 |
| --- | --- | --- |
| 监控后台 | `webadmin` | `http://<主机IP>:60501/` |
| 服务端 | `gb28181-server` | `http://<主机IP>:82/`、SIP `<主机IP>:5061/udp` |
| 内置流媒体 | `gb28181-server` | `9010/udp`（RTP）、`8038`（FLV/HLS/WebRTC）、`23046-23076/udp`（WebRTC） |

- 首次启动后到控制台「系统管理 → 平台接入配置」把 `LocalIP`、`MediaIP` 改成**主机局域网 IP**，并在「流媒体服务器」里把 `MediaIp`、`PlayBase` 改成同一地址，保存后 `docker compose restart server` 生效；否则设备 / 播放端会拿到不可达地址。
- **Windows**：需要 Docker Desktop（WSL2、Linux 容器）。Docker Desktop 不支持 host 网络，本 compose 已统一用端口映射，请确认 `5061/udp`、`9010/udp` 未被占用。
- **Linux**：命令完全相同，无需额外参数；如需 SIP / 媒体零 NAT，可改用 `WebAdmin/deploy` 下 host 网络 + 预发布产物的方案。
- 运行期数据落在仓库根目录 `state/`（数据库、点播会话）、`recordings/`（录像）、`logs/`，已加入 `.gitignore`；SIP 配置以 `GB28181.Server/Config/gb28181.xml` 挂载进容器。

### 一键部署到远端 Linux 主机（deploy.ps1）

上面是「在仓库根目录用 `docker compose` 起本机容器」；如果开发机是 Windows、另有一台装了 Docker 的 Linux 主机，
用 `WebAdmin/deploy/deploy.ps1` 一条命令即可完成 **编译 → 打包 → 上传 → 远端重建容器 → 冒烟验证**，
目标主机不需要装 .NET SDK，也不用手工拷文件。

```powershell
# 仓库根目录执行；不带参数时发布到 root@192.168.197.31:/opt/gb28181-test，控制台端口 60501
powershell -NoProfile -ExecutionPolicy Bypass -File .\WebAdmin\deploy\deploy.ps1

# 换成自己的主机（-MediaHost 是写进媒体配置、给设备和播放端使用的地址）
powershell -NoProfile -ExecutionPolicy Bypass -File .\WebAdmin\deploy\deploy.ps1 `
  -Target root@192.168.1.10 -RemoteDir /opt/gb28181-test -MediaHost 192.168.1.10
```

**前提**：本机有 .NET SDK（`dotnet publish`）、`tar`、`ssh` / `scp`，并已配置到目标主机的免密登录
（脚本用 `BatchMode=yes`，不会提示输密码）；目标主机已安装 Docker + Compose V2。

| 参数 | 默认值 | 说明 |
| --- | --- | --- |
| `-Target` | `root@192.168.197.31` | 目标主机，格式 `用户@地址` |
| `-RemoteDir` | `/opt/gb28181-test` | 远端部署目录，脚本只写这里 |
| `-HttpPort` | `60501` | 控制台端口（同时承载 `/open/v1`、`/open/api`、`/swagger` 反代） |
| `-ServerPort` | `60500` | 服务端内部端口，仅本机监听、由控制台反代 |
| `-MediaHost` | `192.168.197.31` | 写入 `Config/mediaServers.json` 的主机地址，设备 / 播放端据此拉流 |
| `-PkgName` | `gb28181-test.tar.gz` | 打包文件名 |

脚本的 8 个步骤（日志按 `[1/8]` … `[8/8]` 打印）：

| 步骤 | 动作 |
| --- | --- |
| 1 | 在 `%TEMP%\gb28181-stage` 准备干净的暂存目录（位于仓库之外） |
| 2 | `dotnet publish GB28181.Server`（linux-x64 / Release / 依赖框架，运行时由镜像提供） |
| 3 | `dotnet publish WebAdmin` |
| 4 | 校验产物（`GB28181.Server.dll`、`WebAdmin.dll`、`Pages/main.html` 等）并统计发布页面数 |
| 5 | 写入 Dockerfile、`docker-compose.yml`、`gb28181.xml`；把 `mediaServers.json` 的 host 替换为 `-MediaHost`；把 `appsettings.json` 的 `Protocols` 改成 `Http1AndHttp2`（否则 REST 调用会 400） |
| 6 | 打包 `gb28181-test.tar.gz`（约 80MB） |
| 7 | `scp` 上传到 `/tmp` 并在 `-RemoteDir` 解开：先备份 `server/app/Config` 下控制台改过的配置，清掉旧 `server/`、`webadmin/` 再解包，最后把备份覆盖回去 |
| 8 | 远端 `docker compose -p gb28181test up -d --build --remove-orphans --force-recreate`，随后执行 `verify-platform.sh` 冒烟测试 |

部署完成后的访问地址（host 网络，无端口映射）：

| 用途 | 地址 |
| --- | --- |
| 监控后台 | `http://<主机IP>:60501/`（默认 `admin` / `admin123`，登录后请改密码） |
| 平台接口 | `http://<主机IP>:60501/open/v1/{Service}/{Method}`、`/open/api/{模块}/*`、`/swagger` |
| 服务端（内部） | `http://127.0.0.1:60500/` |
| SIP 信令 | `<主机IP>:5061/udp` |
| 内置流媒体 | `8038`（FLV / HLS / WebRTC）、`9010/udp`（RTP）、`23046-23076/udp`（WebRTC） |

常用运维命令：

```bash
# 看日志
ssh root@<主机IP> "docker logs -f webadmin"
ssh root@<主机IP> "docker logs -f gb28181-test-server"

# 只重启
ssh root@<主机IP> "cd /opt/gb28181-test && docker compose -p gb28181test restart"

# 停止并移除容器（state/、file/、recordings/ 等运行期数据仍保留在 /opt/gb28181-test 下）
ssh root@<主机IP> "cd /opt/gb28181-test && docker compose -p gb28181test down"
```

- **重复部署不会丢配置**：控制台保存的 SIP 配置、流媒体清单、识别配置落在 `state/` 数据库和 `server/app/Config` 下，脚本在解包前备份、解包后还原；`state/`、`file/`、`recordings/`、`logs/` 都不会被清空。
- **不影响主机上其它项目**：使用独立的 compose 工程名 `gb28181test` 与容器名（`webadmin`、`gb28181-test-server`）。
- **只需要模拟设备**：用 `WebAdmin/deploy/deploy-simulator.ps1`（独立工程 `gb28181sim`，默认 `/opt/gb28181-simulator`），可用 `-PlatformHost`、`-MediaIp` 指向平台主机，参数说明见脚本头部注释。
- 这两个 `.ps1` 都是 **ASCII-only**（Windows PowerShell 5.1 按 ANSI 解析无 BOM 的脚本），修改时不要加中文注释。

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

> 边界说明：媒体收流/转码/录像已由内置流媒体模块（`BuiltInMedia`）实现，也可继续对接外部流媒体服务器（ZLM / SRS / M7S）；设备、通道、注册、信令、点播会话与位置树已落 SQLite；SIP 注册支持 Digest 鉴权（`Config/gb28181.xml` 的 `Authentication`）。控制台页面、`/admin/api/*`、`/open/v1/*` 与 `/open/api/*` 均需登录（Cookie 会话），未登录返回 401。配置读取只返回 `hasSipPassword` / `hasApiKey` / `hasSecret` 等配置状态，不返回密码或密钥内容；保存时留空沿用原值。原生 gRPC 与内置媒体播放端口应分别限制在受信网络内。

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

REST 调用示例（gRPC-HTTP 转码，Swagger 位于 `/swagger`；`/open/*` 需先登录）：

```bash
curl -c /tmp/gb28181.cookie -X POST http://localhost:60501/admin/api/auth/login \
  -H "Content-Type: application/json" \
  -d '{"username":"admin","password":"admin123"}'

curl -b /tmp/gb28181.cookie -X POST http://localhost:60501/open/v1/PtzControl/PtzDirect \
  -H "Content-Type: application/json" \
  -d '{"xyz":{"X":0,"Y":4,"Z":0},"speed":3,"deviceid":"789782010013200025"}'
```

