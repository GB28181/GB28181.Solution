# 教程 01：第一台设备

## 目标

不接摄像头、不改配置，跑通：登录 → 模拟设备注册 → 目录查询 → 设备信息。

## 运行

```bash
python3 examples/quickstart/run.py --once
```

预期输出：

```text
[ok] login
[ok] device online: 34020000001320000001
[ok] catalog items: 1
[ok] persisted channels: 1
[ok] device info: Quickstart Demo Camera
[done] demo completed
```

保持控制台运行：

```bash
python3 examples/quickstart/run.py
```

打开 `http://127.0.0.1:16051/login.html`，使用 `admin / admin123`。

## 这条链路发生了什么

1. `run.py` 发布 Server、WebAdmin、Simulator 到 `.demo-runtime/`。
2. Server 在回环地址启动 HTTP 与 SIP；Simulator 用 20 位设备编码注册。
3. `demo.py` 登录获取 Cookie，轮询设备在线。
4. 平台向设备发 Catalog 查询，设备异步应答；平台写入通道表。
5. Demo 读取目录、持久化通道和设备信息。

## 排障

| 现象 | 先看 |
|---|---|
| 端口占用 | 脚本会预检 TCP/UDP；停止冲突进程或换 `--server-port/--console-port/--sip-port` |
| 设备不上线 | `.demo-runtime/simulator.log` 是否收到 200；`.demo-runtime/server.log` 是否有 SIP 绑定错误 |
| 目录为空 | Simulator 是否响应 Catalog；平台最多等待 10 秒 |
| API 401 | 是否先登录并携带 Cookie |

## 下一步

进入 [教程 02：实时点播](02-live-stream.md)。
