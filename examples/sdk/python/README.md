# Python 最小 SDK

仅使用 Python 标准库。先启动本地 Demo：

```bash
python3 examples/quickstart/run.py
```

另开终端：

```bash
python3 examples/sdk/python/hello_device.py
python3 examples/sdk/python/live_stream.py
```

`gb28181_client.py` 封装登录 Cookie、设备等待、目录、通道、设备信息、点播、播放地址和停止。默认连接 `http://127.0.0.1:18082`，可用 `--base-url` 指向其它环境。
