# 开发者上手路径评估

## 合同与基线

- 目标：开发者从发现项目到 5 分钟内零编辑运行，并完成首次 API 调用。
- 读者：第一次接触 GB28181 的后端/集成开发者。
- 范围：README、Wiki、API 契约、Simulator、部署入口、示例与验证脚本。
- 基线：`develop@9b03b71cdcd72158ee568067fbb727fab1ba2264`，研究开始时工作树干净。
- 本机环境：.NET SDK 10.0.301；未发现 Docker 与 ffmpeg 可执行文件。
- 授权：本地新增/修改文档与示例，运行隔离 Demo；不推送、不部署远端。

## 覆盖矩阵

| 维度 | 现有资产 | 状态 | 证据/缺口 |
|---|---|---|---|
| 项目入口 | README、Wiki 首页 | 部分 | README 有运行命令，但开发者路径不突出 |
| 快速运行 | 根 docker-compose、dotnet run | 部分 | Compose 不含 Simulator；本机无 Docker，不能验证该主线 |
| 设备模拟 | GB28181.Simulator、Python 部署模拟器 | 部分 | 默认配置指向固定远端 IP；PS/TS 样例由远端脚本生成 |
| API 说明 | Wiki api-doc、Swagger、proto | 部分 | 静态手册与 Swagger 并存；鉴权后旧 curl/脚本需登录 Cookie |
| 首次调用示例 | README 单条 curl、verify 脚本 | 受阻 | verify-platform.sh / verify-simulator.sh 未登录，当前会 401 |
| 媒体 Demo | 内置流媒体、Simulator PS/RTP | 部分 | 需要样例码流；本机无 ffmpeg，不能把出图作为已验证默认路径 |
| 真实设备指南 | Wiki quickstart/manual | 部分 | quickstart 仍称平台不收流，与 BuiltInMedia 现状冲突 |
| 开发者教程系列 | 无 examples/demo 目录 | 缺失 | 需要分阶段、可复现、明确验收的教程 |

## 关键阻塞

1. **没有一键闭环**：平台、控制台、模拟器分散在不同入口，开发者需要自行拼地址、端口和码流。
2. **默认值不可移植**：Simulator 配置中的平台/本机/媒体地址不是本机回环地址。
3. **文档与实现漂移**：内置流媒体已存在，但新手指南仍把第三方流媒体写成必装项。
4. **鉴权变更未贯穿示例**：`/open/*` 已要求登录，旧验证脚本仍匿名调用。
5. **媒体样例不可得**：仓库不携带 PS/TS 样例，远端部署脚本才生成，零配置出图不成立。

## 交付决策

- 主线采用 .NET 10 + Python 标准库：`examples/quickstart/run.py` 在隔离目录发布并启动 Server、WebAdmin、Simulator，自动执行首次 API Demo。
- 默认 Demo 只验证信令闭环：登录 → 设备在线 → 目录 → 设备信息/状态；不假装已有视频画面。
- 媒体教程把 ffmpeg 或 Docker 作为明确前置，生成样例后再验证出图。
- 文档入口：`docs/developer/README.md`；API 指南：`docs/developer/api-guide.md`；教程：`docs/developer/tutorials/01-first-device.md`、`02-live-stream.md`、`03-real-device.md`。
- 修复旧 verify 脚本，使其先登录并携带 Cookie。

## 验收标准

- 一条命令启动默认 Demo，无需手工编辑配置。
- Demo 输出登录成功、设备在线、目录通道和 API 调用结果。
- 未登录访问 `/open/*` 返回 401。
- 文档中的命令、端口、路径与脚本一致。
- 未实测的媒体/Docker/真实设备路径明确标注前置条件。

## 实施与验证记录

- 已新增 `examples/quickstart/run.py`、`demo.py`、示例 README；开发者入口、API 指南、三篇教程位于 `docs/developer/`。
- `run.py --once` 实测通过：登录、设备上线、目录 1 个通道、持久化通道 1 个、设备信息返回。
- `run.py --once --stage live` 实测通过：INVITE 协商成功，返回 FLV/HLS 播放地址，停止成功；本机无 ffmpeg，未验证媒体帧。
- 调试中修复两个 Demo 阻塞：遗留进程占用 SIP UDP 端口；TCP TIME_WAIT 导致预检误报。`run.py` 现增加端口预检与 SIP 启动失败检测。
- 调试中修复一个平台缺陷：多通道 INVITE 200 OK 被目录通道节点接收，导致发起节点等待器超时；`SIPMessageCore` 成功/失败响应路由改为优先按 Call-ID 匹配会话节点。
- 旧 `verify-platform.sh` / `verify-simulator.sh` 已补登录 Cookie，并通过 `bash -n` 语法检查；本机无 Docker，未运行容器级验证。
- README、Wiki quickstart 与 API 文档已同步内置流媒体和登录契约。

## 第二阶段：Docker、SDK 与 CI

- 已新增 `examples/docker-demo/`：bridge 固定子网、Server/WebAdmin/Simulator compose、Simulator Dockerfile 与 ffmpeg 样例入口；本机无 Docker，未做本地容器实测。
- 已新增 Python SDK：`examples/sdk/python/gb28181_client.py`、`hello_device.py`、`live_stream.py`；连接本地 Demo 实测通过。
- 已新增 C# SDK：`examples/sdk/csharp/Gb28181Client.cs`、`Program.cs`；`dotnet run --stage all` 实测通过。
- 已新增 `examples/media/generate-sample.sh` 与 `.github/workflows/developer-demo.yml`；CI 覆盖本地一键 Demo、SDK 构建和 Docker 容器冒烟，推送后生效。
- Quickstart Demo 增加持久化通道等待，避免目录异步落库导致新手看到 0 通道；修正后 `--once` 再次通过。
- CI YAML、compose YAML、shell 语法和文档链接检查通过；Docker 运行态仍待 CI 验证。

## CI 首次运行修复

- 首次 Developer Demo CI 失败：quickstart 与 docker-demo 均在 `--require-media` 阶段报“信令成功但未观察到媒体流”。
- 根因 1：Demo/SDK 硬编码 `ipaddr=127.0.0.1`，Docker 中 Simulator 将 RTP 发给自身；`RtpReceiveIp.Choose` 在请求地址为空时未回退到当前流媒体服务器 `MediaIp`。
- 根因 2：内置媒体流名为 SSRC 的 8 位大写十六进制，Demo/SDK 用十进制 SSRC 查询播放地址和流列表。
- 修复：`ipaddr` 留空由服务端选择；`RtpReceiveIp.Choose` 增加 `MediaIp` 回退；Demo/SDK 统一将 SSRC 转为 `X8` 流名。本地点播信令与播放地址验证通过。
- 开发者文档已转换为 WebAdmin Wiki 页面：`developer.html`、`developer-api.html`、三篇教程与 `developer-examples.html`，并加入 WikiController 路由和导航。
- Wiki 上线验证：重新发布 WebAdmin 后，登录态访问全部开发者 Wiki 页面与 CSS 均返回 200。
- CI 最终验证：GitHub Actions Developer Demo 运行 `51711528576` 成功，quickstart 与 docker-demo 两个 job 均通过，覆盖媒体样例、SDK 与 Docker 容器冒烟。
