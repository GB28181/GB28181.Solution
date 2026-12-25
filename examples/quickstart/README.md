# Quickstart Demo

零编辑本地 Demo：Server + WebAdmin + 单设备 Simulator。

```bash
python3 examples/quickstart/run.py          # 启动并保持运行
python3 examples/quickstart/run.py --once   # 冒烟后退出
python3 examples/quickstart/run.py --stage live --require-media  # 需要 ffmpeg
```

## 文件

- `run.py`：发布、写隔离配置、端口预检、启动/停止服务、调用 Demo。
- `demo.py`：标准库 HTTP 客户端，登录并执行 `hello` / `live` / `all` 阶段。

## 常用参数

```bash
python3 examples/quickstart/run.py --server-port 18082 --console-port 16051 --sip-port 15061
python3 examples/quickstart/run.py --skip-build
python3 examples/quickstart/run.py --clean
python3 examples/quickstart/demo.py --base-url http://127.0.0.1:18082 --stage hello
```

运行数据在仓库根目录 `.demo-runtime/`，已加入 `.gitignore`。日志包括 `server.log`、`webadmin.log`、`simulator.log`。

默认只验证信令闭环；`--require-media` 需要 ffmpeg 生成样例码流。
