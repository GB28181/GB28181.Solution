# GB28181.Solution 架构研究

## 合同与基线

- 研究目标：形成覆盖全仓库的产品、运行时、数据恢复、AI Capability 与安全控制研究，给出可追溯的模块边界、核心链路、验证结果和未确认事项。
- 读者：接手负责人、架构师、功能开发者、集成方与安全负责人。
- 范围：当前工作树的全部项目、部署入口和测试；业务代码只读，仅新增本研究文档。
- 仓库：`GB28181/GB28181.Solution`。
- 固定基线：`develop@b76e56486aa948d0aeaffa702f94369501b645c2`（2026-11-25T13:59:35+08:00）。
- 研究日期：2026-12-21；研究开始时工作树无 tracked/untracked 变更。
- 基线差异：开始研究时 `origin/develop` 已比本地多 10 个提交（先前人工同步形成的合并历史）；为保持证据稳定，本研究固定在上述本地提交，不声称覆盖其后合并提交的净差异。
- 验证授权：只运行通过安全预检的本地构建、测试和假 Provider 验证；不连接真实设备、外部控制台、DMS、NATS、AI Provider 或生产服务。
- 证据标签：**文档声明**、**源码确认**、**测试设计**、**本地实测**、**外部验收**。除特别说明外，本文路径与行号均指向固定基线。

## 范围与覆盖矩阵

| 专题 | 涉及模块/范围 | 状态 | 证据 | 边界、风险与未确认 |
|---|---|---|---|---|
| 项目地图与核心注册链 | Server、SIPSorcery 业务层、DeviceCommRegistry、SQLite、DeviceFeature | 完整 | 本文项目地图与核心垂直链路 | 仅静态链路 + 构建；未做真实设备注册验收 |
| 产品能力 | 全部业务模块、WebAdmin、Simulator、WinTool | 完整 | 本文产品能力；Startup、WebAdmin API、Simulator、WinTool 项目文件 | 控制台实际交互与真实设备旅程未做外部验收 |
| 运行时与集成 | Server、BuiltInMedia、StreamingKit、GrpcHttpApi、Cache、Logger、Common、部署 | 完整 | 本文运行时与集成；Startup、媒体服务、代理、Docker/Chart | 外部媒体、DMS、NATS、ffmpeg、K8s 未实测 |
| 数据与恢复 | SQLite、内存缓存、配置镜像、录像、日志、会话 | 完整 | 本文数据与恢复；schema v25、写队列、持久化与文件生命周期 | 数据库备份恢复、故障注入和迁移实测缺失 |
| AI Capability | VideoVision、Server 视觉业务、模型配置 | 完整 | 本文 AI Capability；本地推理、LLM 客户端、任务池与结果存储 | 模型准确率、Provider、成本与真实推理未验证 |
| 安全控制 | SIP Digest、控制台会话、公开 API、媒体端口、供应链 | 完整 | 本文安全控制；鉴权源码、公开配置返回、CI 与许可证 | 未做攻击测试、鉴权绕过或依赖漏洞扫描 |
| 测试与交付 | Testing、CI、构建 | 完整 | 本文验证记录；93 个 Fact/Theory 标记、CI、Debug 构建 | 真实 API 测试不执行；数据/AI/安全负向测试缺失 |

## 项目地图

### 技术栈与入口

- **源码确认**：解决方案以 .NET 10 为主，平台版本基线为 2.0，个别项目可用自身 Version 覆盖；`Directory.Build.props:3-19`。
- **源码确认**：`GB28181.Server/Program.cs:13-36` 是平台宿主入口，加载 XML 配置并启动 ASP.NET Core；`GB28181.Server/Startup.cs:50-71` 注册 SIP、持久化、视觉和内置媒体服务。
- **源码确认**：`WebAdmin/Program.cs` 是控制台前端宿主入口；`GB28181.Simulator/Program.cs` 是设备模拟器入口；`GB28181.WinTool/Program.cs` 是 Windows 客户端入口。
- **源码确认**：协议与传输包括 SIP、SDP、RTP/RTCP、PS/TS、HTTP-FLV、WebSocket-FLV、HLS、WebRTC、gRPC、REST 与 NATS；模块职责见 `SolutionModules.md:25-56`。

### 全仓库模块清单

| 模块 | 所有者职责 | 主要依赖/边界 |
|---|---|---|
| GB28181.Server | 宿主、公开 gRPC/REST、控制台 API、SQLite、后台任务 | 调用 SIP 业务层、BuiltInMedia、VideoVision；可选 DMS/NATS |
| GB28181.SIPSorcery | GB28181 注册、目录、心跳、告警、点播、回放、媒体协商 | 依赖 SIPSorcery NuGet；不拥有 HTTP/gRPC 接口 |
| SIPSorcery NuGet | 上游 SIP/SDP/RTP/WebRTC 协议栈 | 外部包 10.0.17，不是仓库内嵌源码 |
| BuiltInMedia | RTP 收流、PS 解复用、转封装、播放、录像 | 独立 TCP/UDP 端口；可调用 ffmpeg；暴露媒体钩子 |
| StreamingKit | TS/PS、MP4、H264 等流处理工具 | 被 Server/WinTool 等复用 |
| VideoVision | ONNX/OpenCV 检测跟踪、场景识别、视觉大模型流水线 | 本地推理与外部 OpenAI 兼容 Provider 两种信任边界 |
| WebAdmin | 控制台页面与静态资源、同源反向代理 | 不实现业务后端；业务 API 在 Server |
| GB28181.Simulator | 模拟摄像头/NVR 注册、目录、点播与推流 | 独立进程，用于联调，不是生产设备 |
| GB28181.WinTool | Windows 本地采集、推流和播放 | Windows 专用客户端 |
| GB28181.Cache | 进程内缓存抽象与实现 | 不代表持久化权威数据 |
| Common | 通用网络、流与辅助代码 | 横切基础库 |
| Logger4Net | 日志接口与文件日志 | 文件系统副作用与保留策略 |
| GrpcHttpApi | 微软 AspLabs 的 gRPC HTTP/Swagger 扩展 | REST 转码边界 |
| Testing | xUnit、API 冒烟与协议/媒体实验测试 | 多数 API 测试依赖外部部署与设备 |
| charts / Docker / deploy | 容器、Kubernetes 与远端部署描述 | 部署外部副作用，不属于本地测试 |

## 核心垂直链路：REGISTER 到设备查询

### 调用链

1. **入口**：SIP 传输收到 REGISTER 后，`SIPMessageCore.RegisterHandle` 更新远端地址映射、确保设备监控节点存在，再把请求交给 Registrar；`GB28181.SIPSorcery/Servers/SIPMessage/SIPMessageCore.cs:924-931`。【源码确认】
2. **格式校验与排队**：`SIPRegistrarCore.AddRegisterRequest` 校验方法、To、Contact 和过期时间，创建非 INVITE 事务并进入有界队列；队列满返回 480；`GB28181.SIPSorcery/Servers/SIPRegistrar/SIPRegistrarCore.cs:154-209`。【源码确认】
3. **身份**：Registrar 从平台 SIP 配置读取是否鉴权和平台口令。关闭鉴权时直接 200；开启时走 SIP Digest，失败返回 401/403；`GB28181.SIPSorcery/Servers/SIPRegistrar/SIPRegistrarCore.cs:139-151`、`331-413`。当前模型是“设备编码 + 平台共享口令”，不是独立设备账号库。【源码确认】
4. **执行与外部副作用**：成功且非注销时先返回 200，再更新 `DeviceCommRegistry` 并触发注册事件；`MessageHub` 保存 SIP 事务并按离线跃变或 10 分钟节流主动查询目录；`SIPRegistrarCore.cs:367-390`、`520-539`，`GB28181.Server/Main/MessageHub.cs:470-514`。注销 `expires=0` 立即标记离线且不查目录。【源码确认】
5. **运行时数据**：`DeviceCommRegistry` 持有设备状态、最近注册/心跳和通信摘要；注册与日志通过事件异步通知持久化层；`GB28181.SIPSorcery/Servers/DeviceCommRegistry.cs:56-107`、`286-333`。【源码确认】
6. **持久化与恢复**：`DevicePersistenceService` 启动时确保 SQLite、回填设备历史并关闭孤儿会话，运行时每 5 秒排空注册/日志/目录/会话队列；SIP 线程不直接写磁盘；`GB28181.Server/Data/DevicePersistenceService.cs:14-55`、`117-209`。【源码确认】
7. **返回**：`DeviceFeatureImpl.GetRegisteredDevices` 从内存快照生成 gRPC/REST 响应，通道数从内存目录或 SQLite 通道表补充；`GB28181.Server/OpenApi/Services/DeviceFeatureImpl.cs:278-335`。启动回填保留历史时间，但在线状态仍由实时快照计算，不直接信任数据库中的旧在线值；`DeviceCommRegistry.cs:335-370`。【源码确认】

### 边界与失败恢复

| 所有者 | 跨边界契约 | 允许与禁止的路径 | 执行点 | 失败表现 | 验证证据 | 当前与规划 |
|---|---|---|---|---|---|---|
| SIPMessageCore | SIP 请求 → Registrar | 入站 REGISTER 统一入 Registrar；HTTP 层不直接写 SIP socket | RegisterHandle | 地址映射或监控节点异常进入日志 | `SIPMessageCore.cs:924-931` | 当前实现 |
| SIPRegistrarCore | 校验、Digest、SIP 响应 | 未通过校验/鉴权不得登记在线；注销不得触发目录查询 | AddRegisterRequest / Register | 400/401/403/480/500；异常尝试返回 500 | `SIPRegistrarCore.cs:154-209`、`331-413`、`557-570` | 当前实现 |
| DeviceCommRegistry | 内存快照 + 注册/日志事件 | SIP 线程只写内存并发事件；不得做磁盘 IO | TouchDevice / MarkOffline | 有界内存日志；事件订阅异常被隔离 | `DeviceCommRegistry.cs:56-107`、`286-402` | 当前实现 |
| DevicePersistenceService | 队列 → SQLite | 磁盘写集中在后台循环；启动恢复历史，退出尽量排空 | ExecuteAsync / StopAsync | 单轮异常记录后下一轮继续；队列有界，长期不可写会丢旧事件 | `DevicePersistenceService.cs:25-55`、`117-191` | 当前实现；备份恢复缺口见数据与恢复专题 |
| DeviceFeatureImpl | 内存/SQLite → gRPC/REST | 查询不主动打扰设备；通道数可回落持久化表 | GetRegisteredDevices | 单项异常记录后返回当前 reply | `DeviceFeatureImpl.cs:278-335` | 当前实现 |

## 维度、边界与关键方案

### 产品能力

#### 主体、角色与权限

- **设备/下级平台**：通过 SIP REGISTER、MESSAGE、INVITE/BYE 与 RTP/PS 接入；设备身份由国标编码表示，REGISTER 可使用平台共享口令的 Digest 鉴权。
- **控制台用户**：内置 `admin`、`operator`、`viewer` 三种角色，权限项覆盖监控中心、停车场、人脸和系统管理共 21 个菜单路径；`GB28181.Server/WebAdmin/Security/UserStore.cs:45-89`、`97-145`。【源码确认】
- **开放 API 调用方**：使用 gRPC、`/open/v1` 转码 REST 或 `/open/api` 原生 REST；Startup 只给 `/admin/api` 加控制台会话中间件，公开 API 没有 `[Authorize]` 角色契约；`GB28181.Server/Startup.cs:299-325`。【源码确认】
- **外部集成**：DMS 是可选设备资产服务，未配置时跳过；NATS 用于历史报警/状态消息；Consul 仅有 `ServicesRegistry` 类，仓库内未发现调用方；`GB28181.Server/Main/MessageHub.cs:47-67`、`277-329`，`GB28181.Server/Main/ServicesRegistry.cs:9-43`。【源码确认】

#### 当前用户旅程与实现边界

| 旅程 | 当前实现 | 所有者与证据 | 未验证/规划 |
|---|---|---|---|
| 接设备 | REGISTER → Digest/直接 200 → 在线快照 → 节流目录查询 → 通道软删除同步 | Registrar、MessageHub、DevicePersistenceService；核心垂直链路 | 真实 2016/2022 设备与 NAT 外部验收未做 |
| 看直播/回放 | 公开 gRPC/REST 发起点播、回放、下载、保活和停止；SIP 层协商媒体；控制台提供单屏、多屏与视频广场 | `GB28181.Server/OpenApi/Controllers/VideoController.cs:32-340`；`Startup.cs:309-325` | 浏览器、多设备、弱网未实测 |
| 媒体分发与录像 | RTP/PS → H264 直通或 H265 ffmpeg 转码 → FLV/HLS/WebRTC；首关键帧开始 TS 落盘，60 秒无流回收 | `BuiltInMedia/BuiltInMediaService.cs:32-60`、`168-235`；`BuiltInMedia/RecordSession.cs:11-20`、`74-179` | PS relay 未实现；`BuiltInMedia/FUTURE.md:71-87` 标为规划边界 |
| 云录像计划 | 每通道保存 7×48 半小时 slots，控制台 CRUD 有页面权限 | `GB28181.Server/Data/GbDatabase.cs:477-493`；`WebAdmin/WebAdminApi.cs:506-560` | 全仓库引用仅 Repository、schema 与 CRUD；未发现按计划启停录像的调度器，不能认定为已执行能力 |
| 智能分析 | 通道单任务抽帧、检测跟踪、区域/越线事件；车牌/人脸/OCR/水表单次场景识别；大模型按需抓帧 | `VideoVision/Pipeline/VisionTask.cs:15-46`、`170-329`；`GB28181.Server/OpenApi/Controllers/VisionController.cs:469-618` | 准确率、漏报误报、成本、模型负载未做外部验收 |
| 业务闭环 | 识别事件、车牌、人脸、停车、工单进入 SQLite；报警和设备离线可自动建工单 | `GbDatabase.cs:670-837`；`GB28181.Server/Main/MainProcess.cs:92-103` | 自动处置规则与人工流程仅做静态确认 |
| 平台级联 | 本平台向上级 SIP 注册，保存共享通道与运行状态，启动和配置变更可加载 | `MainProcess.cs:110-113`；`Services/CascadeService.cs:12-26`；`WebAdminApi.cs:636-769` | **文档校准**：`README.md:261-265`“不做级联”与当前代码不一致，应以源码为当前实现，实际级联媒体转发仍未完成 |
| 联调 | 独立 Simulator 模拟注册、目录、心跳、报警、点播、回放、位置与 PS/RTP；WinTool 是 Windows 采集推流客户端 | `GB28181.Simulator/Program.cs:12-17`、`85-168`；`SimulatedDevice.cs:15-17`；`GB28181.WinTool.csproj:1-49` | Simulator 不是自动化测试；未启动真实联调环境 |

### 运行时与集成

#### 进程与协议拓扑

```text
摄像机/NVR ──SIP/UDP──► GB28181.Server ──HTTP/gRPC◄── API 调用方
                         │  ├─ GB28181.SIPSorcery（SIP 域业务）
                         │  ├─ BuiltInMedia（RTP/PS、FLV/HLS/WebRTC、TS 文件）
                         │  ├─ VideoVision（ONNX/OpenCV/LLM）
                         │  └─ SQLite / Logs / Config 镜像
浏览器 ──HTTP──► WebAdmin ──同源反代 /open/*、/admin/api、/swagger──► Server
Simulator（独立进程）────SIP/RTP──────────────────────► Server
外部可选：DMS(gRPC)、NATS、第三方媒体、OpenAI 兼容端点、ffmpeg 子进程
```

- **Server 生命周期**：`GBService` 调用 `MainProcess.Run/Stop`，MainProcess 启动 SIP、Registrar、状态上报和级联；`GB28181.Server/GBService.cs:24-40`，`MainProcess.cs:49-74`、`83-128`。【源码确认】
- **DI 所有权**：SIPTransport、事务引擎、MessageHub、SIPServiceDirector、VisionTaskManager 等是进程单例；公开 gRPC 服务为 Scoped；`Startup.cs:103-141`。这避免事件重复订阅和事务分裂，但也使内存状态集中于单进程，未见多实例共享/选主设计。【源码确认】
- **WebAdmin 边界**：只托管页面和反代，不拥有业务数据；代理使用流式请求/响应、330 秒超时并关闭 HttpClient Cookie 容器；`WebAdmin/Program.cs:4-34`，`WebAdmin/Services/BackendProxyService.cs:20-84`。【源码确认】
- **媒体故障域**：BuiltInMedia 每 5 秒读取内置配置并比较签名，变更时停止并重建 RTP/HTTP 监听；异常记录后进入下一轮；`BuiltInMediaService.cs:32-60`、`168-235`。ffmpeg 用于 HEVC、音频 AAC 和截图，慢消费时丢旧帧以保护收流线程；`BuiltInMedia/HevcToH264Transcoder.cs:40-80`。【源码确认】
- **缓存**：AppCache 是单进程 IMemoryCache，10 万条容量、过期和 30% 压缩驱逐，另维护 key 注册表；`GB28181.Cache/AppCache.cs:10-35`、`70-149`。它不是跨实例持久层。【源码确认】
- **基础库**：StreamingKit 提供 PS/TS、MP4、H264 与缩略图工具；Common 提供通用容器、网络与流辅助；Logger4Net 提供统一按天/大小滚动文件日志；GrpcHttpApi 是源码内嵌的 AspLabs 实验性 REST 转码扩展，见其 `README.md:1-18`、`72-111`。【源码确认/文档声明】

#### 部署边界

- 根 Docker Compose 启动 Server 与 WebAdmin，映射 82、60501、SIP/RTP/HTTP/WebRTC 端口，并挂载 `state`、`recordings`、`logs` 和 Config；`docker-compose.yml:21-58`。Server 镜像包含 ffmpeg；`Dockerfile:5-29`。【源码确认】
- `charts/development` 仍使用 `extensions/v1beta1`，只声明单个 TCP 80/8080 服务，values 含旧 v6.0.1.0 标记；未表达当前双进程、UDP SIP/RTP、WebRTC 端口和持久卷；`charts/development/templates/deployment.yaml:1-25`、`service.yaml:1-15`、`values.yaml:4-37`。因此它不能视为当前 Compose 架构的等价生产部署描述。【源码确认】

### 数据与恢复

#### 权威归属与生命周期

| 数据 | 权威位置 | Projection/镜像 | 删除与恢复 | 证据 |
|---|---|---|---|---|
| 设备、通道、注册、SIP 追溯、播放会话 | `state/gb28181.db` | DeviceCommRegistry、目录缓存与 API DTO | 启动回填历史；通道完整分页到齐后软删除；注册默认 30 天、追溯默认 7 天清理 | `GbDatabase.cs:229-320`；`DevicePersistenceService.cs:284-445` |
| 用户、角色、会话、系统/操作日志 | 同一 SQLite | 当前 Cookie 用户与菜单权限 | 会话过期/登出/改密清理；用户角色物理删除；日志独立保留策略 | `GbDatabase.cs:352-438`；`UserStore.cs:590-735` |
| 平台接入配置 | `gb_system_config.platform_config` | `Config/gb28181.xml` | 首读 XML 导入；保存先写 XML 再写库，库失败回滚 XML；启动库覆盖 XML；写前 `.bak` | `PlatformConfigStore.cs:33-105`、`108-200`、`206-269` |
| 媒体与视觉配置 | SQLite 配置键和 `gb_vision_model` | `Config/mediaServers.json`、`vision.json`、内存缓存 | 数据库为准；旧 JSON 一次导入；镜像失败按各 Store 策略降级 | `VisionConfigStore.cs:10-157`；`MediaServerStore.cs:920-944` |
| 云录像 | TS 文件及会话索引 | 管理 API 扫描文件并关联 SSRC/通道；播放时转 MP4 缓存 | 首 I 帧创建、60 秒空闲封文件；未找到录像自动保留期/备份实现 | `RecordSession.cs:11-20`；`WebAdminApi.cs:563-634` |
| LLM 最近结果 | Server 进程内字典 | API 列表与快照 | 每通道 30 条，只有最近 10 条保留 JPEG；重启消失 | `GB28181.Server/OpenApi/Controllers/VisionController.cs:509-525`、`543-603` |
| 文件日志 | Logs 下按日文件 | 控制台与文件双输出 | 默认 7 天、50MB 滚动，后台清理 | `Logger4Net/FileLogger.cs:17-46`、`152-209` |

**规模事实**：`GbDatabase.cs` 含 **31 个 CREATE TABLE**（含 `schema_version`），schema 当前为 **v25**；迁移逐版本在事务中执行并记录版本；`GbDatabase.cs:19-20`、`69-225`。【源码确认】

#### 写入、事务与故障恢复

- SIP 侧注册/目录队列上限 200，信令追溯上限 2000，超出丢最旧；后台每 5 秒写入。这保护 SIP 线程和内存，但磁盘长期不可写会丢失部分历史事件；`DevicePersistenceService.cs:25-55`、`230-266`。【源码确认】
- 全进程 SQLite 写操作进入单写线程，调用方同步等待结果；使用 WAL、5 秒 busy timeout、`synchronous=NORMAL`，异常保留堆栈并允许后续任务继续；`Data/SqliteWriteQueue.cs:13-44`、`127-205`。该全局 Channel **无界**，与 SIP 入口有界队列是不同背压层级，突发管理 API 写入时缺少全局排队上限。【源码确认】
- 启动恢复设备历史并收尾残留 PLAYING；退出尽量排空并标记 SERVER_STOP；运行中按设备离线、保活消失、24 小时上限对账会话；`DevicePersistenceService.cs:117-191`、`459-573`。【源码确认】
- 目录只有在 SumNum 到齐且 10 秒静默后才做差集软删除，10 分钟未完整则丢弃本轮，避免分页误删；`DevicePersistenceService.cs:284-399`。【源码确认】
- **恢复缺口**：发现 XML 单文件备份、旧数据库/JSON 迁移和挂载卷持久化，未发现 SQLite 在线备份、定期快照、恢复命令或恢复演练。代码注释中的“统一备份”应理解为统一存储以便外部备份，而不是已经实现备份系统。【源码确认】

### AI Capability

| 维度 | 当前实现与所有者 | 边界与失败降级 | 验证/缺口 |
|---|---|---|---|
| 模型 | YOLO ONNX 检测、ByteTrackLite 跟踪、PP-OCRv4、本地 Haar、OpenCV LBPH；`VideoVision.csproj:15-37`、`FaceLibraryMatcher.cs:28-38` | 本地模型缺失返回不可用；场景可选择回退 LLM | 未运行真实模型，未验证模型文件许可、准确率与性能 |
| Agent/工具权限 | 无自主 Agent、工具调用循环或主动动作决策；HTTP 请求触发抓帧、推理与业务写入 | `VisionTaskManager` 每通道单任务；公开 API 可直接启动/停止 | 无 Agent 评估体系；API 鉴权见安全专题 |
| 上下文与记忆 | 单图 + system prompt + 用户 prompt；最近 LLM 结果仅进程内，每通道 30 条 | 无跨请求检索增强或持久对话记忆；重启丢失 | `VisionLlmClient.cs:38-135`；`GB28181.Server/OpenApi/Controllers/VisionController.cs:509-525` |
| 外部 Provider | OpenAI 兼容 `/chat/completions`，JPEG base64 与提示词上传，Bearer ApiKey；`VisionLlmClient.cs:60-107` | 配置化超时；错误内容截断；无 Provider 白名单/ egress 代理约束 | 未调用真实 Provider；图像、人脸、车牌属于敏感出域数据 |
| 人工审批 | 单次识别由调用方触发；没有独立人工审批或出域确认步骤 | 识别可继续写车牌、人脸、停车与工单业务表 | 自动业务结果未做准确率与人工复核验收 |
| 资源预算 | 同模型 1–4 个 Session，借用等待；任务抽帧、限频渲染、断流有限重连；`VisionInferencePool.cs:11-22`、`155-242` | 限制模型副本与每通道任务，未见全局任务数、每日 token/金额预算 | 只有 `CostMs` 耗时；无 token、费用、配额或准确率指标 |
| 可观测性 | FPS、检测指标、最近事件、LLM CostMs/错误和快照 | 本地错误可回退 LLM；LLM 失败作为结果返回 | 未找到模型质量评估集、漂移监测或负向测试 |
| 本地优先 | OCR/车牌/水表、人脸检测优先本地，找不到时按 engine 决策回退；`LocalSceneRecognizer.cs:38-95` | 本地不产生 Provider 费用；LLM 仅在选择/回退时出域 | 场景 Prompt 只是模型指令，不等于结构化输出保证 |

### 安全控制

| 威胁/边界 | 当前控制与拒绝路径 | 主要剩余风险 | 证据 |
|---|---|---|---|
| 未注册/伪造 SIP 设备 | 可启用 Digest，失败 401/403；格式错误 400，队列满 480 | 鉴权可关闭；所有设备共享平台口令，未见逐设备凭证和速率限制 | `SIPRegistrarCore.cs:139-209`、`331-413` |
| 控制台暴力登录/会话盗用 | PBKDF2-SHA256 10 万次、随机盐、固定时间比较；32 字节随机会话 token，12 小时过期，停用账号/角色拒绝 | 首次固定 admin/admin123；Cookie 未设置 Secure，HTTPS 重定向被注释；未见登录限流 | `UserStore.cs:45-63`、`595-735`；`SecurityApi.cs:62-86`；`Startup.cs:267-307` |
| 未登录访问控制台 API | `/admin/api/*` 无有效用户返回 401；写操作按页面权限 403 | auth 路径自行鉴权；桥接 Cookie 可信后直接成为超管 | `ConsoleAuthMiddleware.cs:21-50`；`WebAdminApi.cs:1477-1510`；`WebAdminSessionBridge.cs:35-80` |
| 越权读控制台数据 | 多数写接口显式 `RequirePagePermission` | 多数普通 GET 只经过“已登录”检查，未逐页校验角色；权限模型不是统一读写 RBAC | `WebAdminApi.cs:29-165` 与写接口对照；`Startup.cs:299-325` |
| 页面未登录访问 | AuthGate 无 token 跳登录，401 清 Cookie | Server 不可达时页面 fail-open；API 仍由 Server 拒绝；静态资源先于 AuthGate | `WebAdmin/Middleware/AuthGateMiddleware.cs:41-87`、`113-140`；`WebAdmin/Program.cs:38-53` |
| 公开 API 未授权控制/读密 | `/open/v1`、`/open/api` 不经过 ConsoleAuth | **高风险**：平台配置 GET 返回 `sipPassword`；视觉模型列表返回含 ApiKey 的完整配置；保存/删除、设备重启、云台和点播也可公开调用 | `PlatformConfigController.cs:34-72`；`GB28181.Server/OpenApi/Controllers/VisionController.cs:340-448`；`VisionModelRepository.cs:38-70`、`189-201` |
| 媒体未授权观看/截图 | 流不存在返回 404，HLS 未就绪 503 | 内置 8038 直接按 SSRC 提供 FLV/HLS/WebRTC/截图/流列表，无会话/token 检查；知道 SSRC 即可访问 | `BuiltInHttpServer.cs:90-180`、`183-292` |
| SQL/文件与进程边界 | 多数 SQLite 写使用参数化 SQL；配置写备份；ffmpeg 参数通过 ProcessStartInfo 组装 | 未做通用注入/路径遍历审计和攻击测试；管理 API 与媒体面暴露扩大 blast radius | `SqliteWriteQueue.cs`；`CloudRecordService` 调用点 `WebAdminApi.cs:605-634` |
| 敏感数据持久化 | SQLite 集中挂载卷，账号密码哈希化 | SIP 口令、级联口令、模型 ApiKey、人脸照片/chip、车牌和截图存库；未发现字段级加密或专门保留策略 | `GbDatabase.cs:500-523`、`583-645`、`724-837` |
| 供应链与许可证 | 直接 NuGet 依赖固定版本；SIPSorcery 为 10.0.17；内嵌组件带许可证 | GrpcHttpApi 自述实验性；CodeQL 仍针对 master/net6 且 action v1，未覆盖 develop；README 同时声明 MIT/BSD 与部分 GPL，发布前需按实际文件/依赖审计 | `VideoVision.csproj`；`GrpcHttpApi/README.md:72-111`；`.github/workflows/codeql-analysis.yml:8-16`、`31-66`；`README.md:44-50` |

以上安全结论均为**源码确认的静态风险**，未进行漏洞利用、渗透或真实账号测试。

### 关键跨边界设计汇总

| 边界 | 所有者 | 契约与允许路径 | 失败表现与恢复 | 当前/规划 |
|---|---|---|---|---|
| SIP ↔ Server | SIPServiceDirector / MessageHub | SIP event、事务和目录对象；Server 不直接操作 socket | 外部 DMS/NATS 失败与本地目录缓存隔离 | 当前 |
| Server ↔ BuiltInMedia | BuiltInMediaHooks / MediaServerStore | SSRC→通道、关键帧请求、录像目录、观众数 | 配置变更重建监听；ffmpeg 不可用只影响相关转码/截图 | 当前 |
| SIP 线程 ↔ SQLite | DevicePersistenceService | 有界事件队列，后台单线程写 | 丢最旧历史事件；启动/退出对账 | 当前 |
| 管理 API ↔ SQLite | SqliteWriteQueue / Repositories | 同步等待的全局单写队列，WAL | 无界排队；错误回抛，写线程继续 | 当前 |
| WebAdmin ↔ Server | BackendProxyService | 同源 HTTP 反代，Cookie 会话属于 Server | 连接失败 502；页面门卫 fail-open，API fail-closed | 当前 |
| 本地 AI ↔ 外部 LLM | VisionLlmClient | 单图 base64 + prompt + Bearer，超时返回结果 | 本地优先，LLM 失败不伪装成功；无 Provider 故障预算 | 当前 |
| 数据库 ↔ 文件 | Platform/Media/Vision Store | SQLite 权威，XML/JSON 镜像，旧文件一次导入 | 平台配置库失败回滚 XML；视觉镜像失败保留库值 | 当前 |
| 单机 ↔ 多实例 | Server 单例集合与静态缓存 | 状态存进程内存和本地 SQLite | 未发现共享缓存、分布式锁、选主或多实例会话协调 | 当前边界；未见有依据的集群规划 |

## 架构决策索引

| 决策 | 所属章节 | 价值与影响 | 源码/专题位置 |
|---|---|---|---|
| SIPSorcery 使用 NuGet 10.0.17，GB28181 业务独立分层 | 项目地图、运行时 | 上游协议栈可升级，国标业务由本项目拥有；目录名不代表内嵌上游源码 | `GB28181.SIPSorcery.csproj:20-30`；`SolutionModules.md:12-19` |
| Server 单例拥有 SIP 事务与事件聚合 | 核心链路、运行时 | 避免事务分裂和重复订阅；形成单进程状态边界 | `Startup.cs:103-141` |
| SIP 线程与磁盘 IO 解耦 | 核心链路、数据恢复 | 保实时信令，但磁盘长期故障会丢最旧历史事件 | `DevicePersistenceService.cs:14-55` |
| SQLite 权威，XML/JSON 为运行镜像 | 数据恢复 | 统一迁移和卷持久化；各 Store 的写入补偿策略不同 | Platform/Vision/Media Store 专题 |
| 全局单写队列 + WAL | 数据恢复 | 降低 SQLITE_BUSY；管理写入无界排队是背压缺口 | `SqliteWriteQueue.cs:13-44` |
| 通道目录完整后软删除 | 数据恢复 | 防止分页误删并保留别名/封面 | `DevicePersistenceService.cs:284-399`；schema v20 |
| 内置媒体与第三方媒体并存 | 产品、运行时 | 内置端口常驻，配置签名变化即重建；ffmpeg 隔离在子进程 | `BuiltInMediaService.cs:77-235` |
| WebAdmin 仅作前端宿主与反代 | 运行时、安全 | 业务与登录权威集中 Server；页面和 API 的失败策略不同 | `WebAdmin/Program.cs`；AuthGate/ConsoleAuth |
| 本地 AI 优先，OpenAI 兼容按需调用 | AI Capability | 降低外部依赖；出域图片与 ApiKey 成为独立信任边界 | LocalSceneRecognizer / VisionLlmClient |
| 控制台与公开 API 分离鉴权 | 安全控制 | `/admin/api` 有会话/RBAC，`/open/*` 当前为开放集成面 | Startup、Platform/Vision Controller |
| Simulator 作为独立联调进程 | 产品、测试 | 可跑通信令和媒体链，但不能替代自动回归 | Simulator Program / Testing |
| Docker Compose 为当前完整部署描述 | 运行时 | 双进程、UDP 端口和卷齐全；旧 Chart 只作历史参考 | docker-compose / charts 专题 |

## 验证记录

### 安全预检

- CI 标准命令为 `dotnet build GB28181.Server/GB28181.Server.csproj --framework net10.0 -c Debug/Release`，Windows CI 还构建整个解决方案；`.github/workflows/dotnetcore.yml:23-30`、`.github/workflows/dotnetcore-win.yml:26-30`。
- 项目文件未发现自定义生命周期脚本、数据库迁移或容器启动步骤。NuGet 还原访问包源并写 `bin/obj`，构建不启动业务进程。API 测试、媒体测试和原生编解码测试逐个检查外部副作用后才选择候选。
- 未执行部署脚本、Docker Compose、真实 SIP/RTP、DMS/NATS、AI Provider、远端控制台或生产数据库操作。

### 本地实测

| 命令/检查 | 真实结果 | 结论 |
|---|---|---|
| `dotnet --version` | `10.0.301`，macOS arm64 环境 | 环境符合 net10.0 编译要求 |
| Server Debug：`dotnet build GB28181.Server/GB28181.Server.csproj --framework net10.0 -c Debug` | **成功，0 错误、313 警告** | CI 同类构建通过；不等于功能验收 |
| Server Release：`dotnet build GB28181.Server/GB28181.Server.csproj --framework net10.0 -c Release --no-restore` | **成功，0 错误、313 警告** | Release 构建通过 |
| 窄测试：`dotnet test Testing/Testing.csproj --framework net10.0-windows --filter FullyQualifiedName=Testing.BasicTypes.TestMockData` | 首次 `NETSDK1100`：macOS 构建 Windows 目标需 EnableWindowsTargeting | 首次未进入测试执行 |
| 同一窄测试加 `-p:EnableWindowsTargeting=true` | 测试项目及引用编译成功；testhost 因缺少 `Microsoft.WindowsDesktop.App 10.0.0 arm64` 而 Abort | **0 个测试执行/通过**；未安装额外运行时 |
| 全解决方案 Release：`dotnet build GB28181.Solution.sln -c Release -p:EnableWindowsTargeting=true` | **成功，0 错误、82 警告** | 14 个项目构建通过；警告数受增量编译影响，不能与全量日志直接比较 |
| 源码计数 | `GbDatabase.cs` 31 个 CREATE TABLE；Testing 20 个文件共 93 个 Fact/Theory 标记 | 计数是静态事实，不代表 93 个测试均可执行 |

构建警告包含 NuGet 版本解析/裁剪、废弃 API、平台兼容性和既有代码分析告警；本研究未为降低警告修改业务代码。

### 未执行与测试设计

- `Testing/ApiTests/ApiTestBase.cs:12-35` 将 API 测试硬编码到远端控制台；`ApiDeviceFeatureTests.cs:32-100` 等包含重启、配置修改、布撤防和告警复位等真实副作用。因此 **全部远端 API 冒烟未执行**。
- 测试项目目标为 `net10.0-windows`，并排除两个 SIPSorcery 升级后不可编译的旧测试；`Testing/Testing.csproj:3-31`。CI 当前展示构建步骤，未展示 `dotnet test`。
- 未找到 DevicePersistence、GbDatabase、Vision、Face/Plate/Parking/WorkOrder、ConsoleAuth、PasswordHasher 或 UserStore 的专门测试；安全控制表中的拒绝路径主要来自源码，不是负向实测。
- 未做依赖漏洞扫描、许可证全量扫描、渗透测试、真实模型准确率/性能评测、数据库故障注入、备份恢复演练或真实设备/浏览器外部验收。

## 未确认事项、阻塞与下一步

### 按优先级的后续事项

1. **公开接口与敏感配置**：在将 Server 或媒体端口暴露给非受信网络前，先明确 `/open/*` 的认证契约并对 SIP/LLM 密钥做脱敏；当前源码已确认可读密钥和公开控制面。这属于后续修复决策，本研究未修改。
2. **可重复本地验收**：用独立临时端口、临时 SQLite 和 Simulator 跑 REGISTER/Digest/目录/点播/停止/重启恢复；视觉 Provider 使用本地假 HTTP 服务，不触达真实账户。现有 API 测试需先去除硬编码远端和真实设备副作用。
3. **数据保障**：定义 SQLite + 录像 + 配置的一致性备份、保留和恢复流程，并做故障注入；评估全局无界写队列的背压与观测。
4. **能力/文档校准**：统一 README 的级联声明、录像计划“保存”与“执行”的口径；若采用 K8s，重写当前 Chart 的进程、端口和卷模型。
5. **质量与供应链**：为数据、AI、安全增加本地负向测试；让 CodeQL 覆盖 develop 并升级 action；发布前完成混合许可证和模型文件许可审计。
6. **扩展边界**：多实例部署前需先设计 SIP 事务归属、内存状态、SQLite 写入、媒体端口和会话协调；仓库内未找到有依据的集群实施规划。

### 三轮检查点

| 阶段 | 阶段产物 | 证据 | 验证结果 | 未确认/阻塞 | 后续条件 |
|---|---|---|---|---|---|
| 第一轮：基线与垂直链路 | 合同、固定提交、全仓库地图、REGISTER 链、初版矩阵 | 入口→鉴权→内存→SQLite→gRPC 全链路径 | Server Debug 通过；远端测试安全阻断 | 真实注册与恢复未验收 | 已完成并进入第二轮 |
| 第二轮：全项目专题 | 产品、运行时、数据、AI、安全、边界和完整矩阵 | 全模块清单均有路径/行号或明确缺口 | 静态覆盖完成；无外部能力冒充实测 | 外部 Provider、设备、备份、负向测试缺口已列明 | 已完成并进入第三轮 |
| 第三轮：聚合与验证 | ADR 索引、最终主文档、扩展构建与测试记录 | 本文所有章节与覆盖矩阵 | Server Debug/Release、全解决方案 Release 通过；窄测试因 WindowsDesktop 运行时缺失未执行 | 功能、安全和性能外部验收未做 | 默认三轮研究结束；追加修复或外部验收需单独授权 |

## 后续安全修复：公开 API 与配置脱敏

> 本节记录研究完成后的工作树变更。前文研究基线仍为 `b76e564`；随后本地分支已快进到 `4d01db0562066817860b06dc0c316a61ccba11f7`。本节所述安全修改尚未提交，不能归入上述固定提交。

- `ConsoleAuthMiddleware` 将 `/open/v1/*` 与 `/open/api/*` 纳入现有控制台 Cookie 会话校验，未登录返回 401；`/admin/api/auth/*` 仍负责登录、登出和当前用户。
- 原生 REST 平台配置不再返回 `sipPassword`，改为 `hasSipPassword`；gRPC `PlatformConfigReply` 移除原密码字段并新增 `has_sip_password`。原生 REST 与 gRPC 保存时空白密码均沿用原值。
- 视觉模型清单与整体视觉配置只返回 `hasApiKey`，不返回 ApiKey；编辑保存或测试连接时空白 Key 沿用已保存值。
- 流媒体清单、当前项和探测结果只返回 `hasSecret`（gRPC 为 `secret_configured`），不返回 Secret；保存时空白密钥沿用原值。
- 平台配置、模型管理、流媒体编辑页不回显秘密，使用密码输入框和持久说明；设备侧对照仅显示“已配置/未设置”。
- `README.md`、`WebAdmin/Pages/wiki/api-doc.html` 与 `Testing/README.md` 已同步认证和密钥契约；新增 `Testing/Security/test_open_api_security.py` 作为可重复 HTTP 安全冒烟。

### 修复验证

- RED：修复前 4 个测试共 8 处失败，证实未登录 200、秘密字段泄露及缺少配置状态；媒体密钥用例随后单独建立并失败。
- GREEN：最终 `python3 Testing/Security/test_open_api_security.py` **5/5 通过**，覆盖未登录 401、SIP/LLM/流媒体读取脱敏、原生 REST/gRPC 契约及空白密钥保留。
- 浏览器实测：登录隔离 WebAdmin 后，SIP 密码输入为空并显示“已配置密码但不回显内容”；模型与流媒体编辑页同样不显示秘密。
- 测试服务使用独立发布目录、临时 SQLite、回环地址和高端口；测试后已停止进程并删除临时发布目录。
- 剩余边界：本次认证范围为 `/open/*` HTTP 路径。原生 gRPC 服务路径、内置媒体 8038 播放/截图端口以及开放接口的细粒度权限仍需独立访问控制；这些不在本次修改中。

**最终结论边界**：这是固定提交上的全仓库静态架构研究 + 本地构建验证。它证明了代码结构与编译状态，不构成生产就绪、真实设备互通、安全无漏洞或 AI 准确率结论。研究信心指数：**9/10**；扣分项是外部运行时、故障恢复和负向路径未实测。
