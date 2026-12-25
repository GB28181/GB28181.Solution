# 媒体样例

生成 3 秒 H.264 + MP2 的 MPEG-PS 样例，供 Simulator 点播发流：

```bash
bash examples/media/generate-sample.sh /tmp/sample.ps
```

`examples/quickstart/run.py --stage live` 在检测到 ffmpeg 时会自动生成样例；Docker Simulator 镜像启动时也会生成。没有 ffmpeg 时，默认 Demo 只验证信令，不承诺媒体帧。
