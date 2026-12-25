# C# 最小 SDK

仅使用 .NET 基础库。先启动本地 Demo：

```bash
python3 examples/quickstart/run.py
```

另开终端：

```bash
dotnet run --project examples/sdk/csharp -- --stage all
```

`Gb28181Client` 使用 `HttpClient` + `CookieContainer` 维护登录态，封装设备等待、目录、通道、设备信息、点播、播放地址和停止。默认连接 `http://127.0.0.1:18082`，可用 `--base-url` 指向其它环境。
