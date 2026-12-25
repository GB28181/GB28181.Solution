# 开发者入口

目标：第一次接触 GB28181 的开发者，在 5 分钟内零编辑跑通平台、模拟设备和首次 API 调用。

在线 Wiki 入口：WebAdmin 启动后访问 `/wiki/developer.html`。

## 5 分钟快速开始

前置：.NET 10 SDK、Python 3。无需 Docker、ffmpeg、摄像头或手工改配置。

```bash
python3 examples/quickstart/run.py
```

脚本会在 `.demo-runtime/` 隔离目录发布并启动：

- Server API：`http://127.0.0.1:18082`
- WebAdmin 控制台：`http://127.0.0.1:16051/login.html`，默认 `admin / admin123`
- 单设备 Simulator：自动注册并响应目录/状态/信息查询

默认执行 `hello` Demo：登录 → 等待设备在线 → 查询目录 → 读取持久化通道 → 查询设备信息。完成后服务保持运行，按 `Ctrl+C` 停止。

只跑一次冒烟并退出：

```bash
python3 examples/quickstart/run.py --once
```

## 文档地图

| 文档 | 适合谁 | 内容 |
|---|---|---|
| [API 使用指南](api-guide.md) | 后端/集成开发者 | 登录、Cookie、REST/gRPC 转码、核心接口、错误与安全边界 |
| [教程 01：第一台设备](tutorials/01-first-device.md) | 第一次跑平台 | 零配置信令闭环与排障 |
| [教程 02：实时点播](tutorials/02-live-stream.md) | 已跑通信令 | ffmpeg 样例、INVITE、播放地址、停止与媒体验收 |
| [教程 03：接入真实设备](tutorials/03-real-device.md) | 现场/集成 | 设备侧参数、地址可达性、注册鉴权、目录与点播检查 |
| [示例目录](../../examples/quickstart/README.md) | 想直接改代码 | `run.py` / `demo.py` 参数与扩展点 |
| [Python SDK](../../examples/sdk/python/README.md) | Python 集成 | 标准库客户端与设备/点播示例 |
| [C# SDK](../../examples/sdk/csharp/README.md) | .NET 集成 | HttpClient Cookie 客户端与示例 |
| [Docker Demo](../../examples/docker-demo/README.md) | 容器体验 | bridge 网络一键 Demo；待 CI 容器验证 |

## 当前验证边界

- 已验证：本地 .NET 10 一键 Demo 的登录、设备上线、目录、持久化通道、设备信息；点播信令与停止；Python/C# SDK 真实调用。
- 可选验证：安装 ffmpeg 后运行 `--stage live --require-media`，生成样例并验证实时流。
- 已通过 CI：Docker 一键 Demo、媒体样例与 SDK 冒烟已在 GitHub Actions Developer Demo 运行 `51711528576` 中通过。
- 未作为默认承诺：真实摄像头互通、生产部署。相关路径见教程前置条件。

## 安全默认值

Demo 只监听回环地址，SIP 注册鉴权关闭仅用于本机模拟。`/open/*` HTTP API 已要求控制台登录；不要将默认账号和 Demo 端口暴露到公网。
