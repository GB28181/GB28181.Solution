# 教程 02：实时点播

## 目标

在教程 01 的信令闭环上，生成样例码流，完成 INVITE → RTP/PS 收流 → 播放地址 → 停止。

## 前置

- 已完成教程 01。
- 安装 ffmpeg，并确保 `ffmpeg` 在 PATH 中。
- 本机 `8038/tcp`、`9010/udp`、`23046-23076/udp` 可用。

没有 ffmpeg 时仍可运行 `--stage live` 验证点播信令，但不会承诺有媒体帧。

## 运行

```bash
python3 examples/quickstart/run.py --stage live --require-media
```

脚本会：

1. 用 ffmpeg 生成 3 秒 H.264 + MP2 的 MPEG-PS 样例。
2. Simulator 注册并在收到 INVITE 后循环发送样例。
3. Demo 调用 `/open/api/video/live`，获取 session 与 SSRC。
4. 调用 `GetPlayUrl`，并轮询流列表确认媒体流出现。
5. 调用 `/open/api/video/stop` 停止。

## 浏览器验证

控制台打开 `http://127.0.0.1:16051/`，进入设备管理/实时预览。内置流媒体默认输出 HTTP-FLV、HLS、WebRTC；H.264 直通，H.265 需要 ffmpeg 转码。

## 信令成功但无画面

按顺序检查：

1. Demo 是否带 `--require-media` 且通过。
2. `.demo-runtime/server.log` 是否显示 RTP 收流监听。
3. `.demo-runtime/simulator.log` 是否开始发流。
4. 播放地址是否指向浏览器可达地址；本机 Demo 使用 `127.0.0.1`。
5. 浏览器是否支持所选协议；优先试 HTTP-FLV/WebRTC。

## 验证边界

本教程的媒体路径需要 ffmpeg。当前研究环境未安装 ffmpeg，因此默认一键 Demo 只把信令闭环作为已验证主线。
