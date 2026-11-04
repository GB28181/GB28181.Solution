# 更新记录

## v2.0

- 版本号统一到 `Directory.Build.props`，解决方案升级到 .NET 10
- 新增监控后台（WebAdmin）：登录鉴权、设备 / 通道、实时预览、录像回放、云台、事件、系统管理
- 新增 BuiltInMedia 内置流媒体：RTP/PS 收流、H.265→H.264 转码、录像落盘、FLV/HLS/WebRTC 分发
- 新增 VideoVision 视频内容识别：YOLO 检测、ByteTrack 跟踪、虚拟线 / ROI 计数、AI 大模型识别
- 对外接口：8 组 gRPC 服务、46 个方法；REST 提供 `/open/v1`（gRPC-HTTP 转码）与 `/open/api`（原生 RESTful）
- 新增 GB28181.Simulator 设备模拟器、Docker 一键部署（`docker-compose.yml`）
- 支持 GB/T 28181-2022（`GbVersion=GB-2022`）
- 设备、通道、注册、信令、点播会话、用户与审计落 SQLite（`state/`），重启不丢

## 历史

- Prepare to Remove GPL Related Source code
