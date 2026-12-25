# Docker 一键 Demo

> 状态：已通过 GitHub Actions Developer Demo CI（运行 `51711528576`）的容器冒烟；本机研究环境无 Docker，未做本地容器实测。

## 启动

```bash
docker compose -f examples/docker-demo/docker-compose.yml up -d --build
```

访问：

- 控制台：`http://127.0.0.1:60501/login.html`，默认 `admin / admin123`
- API：`http://127.0.0.1:82`
- 内置媒体播放：`http://127.0.0.1:8038`

## API 冒烟

```bash
python3 examples/quickstart/demo.py --base-url http://127.0.0.1:82 --stage all --require-media
```

## 停止

```bash
docker compose -f examples/docker-demo/docker-compose.yml down
```

## 网络设计

- Server 容器地址 `172.28.0.10`：Simulator 注册和 RTP 发流使用它。
- Simulator 容器地址 `172.28.0.20`：模拟设备 SIP 源地址。
- 浏览器使用 `127.0.0.1` 映射端口；播放基址配置为 `http://127.0.0.1:8038`。
- 固定子网 `172.28.0.0/24` 如与本机网络冲突，请修改 compose 与两份配置中的地址。

## 运行数据

`.runtime/` 保存 state、recordings、logs，已加入 `.gitignore`。Simulator 镜像启动时用 ffmpeg 生成样例 PS 码流。
