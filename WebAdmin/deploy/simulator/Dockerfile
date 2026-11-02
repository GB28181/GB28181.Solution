# GB28181 模拟设备镜像（测试专用）
# 纯 Python 标准库实现，无第三方依赖
#
# 说明：31 上 Docker Hub 直连不可用（DNS 被污染，registry-1.docker.io 解析到
#       Dropbox/Facebook 的假地址），但 /etc/docker/daemon.json 里配置的镜像站可用，
#       因此这里直接基于 python:3.12-alpine（经镜像站拉取）。

FROM python:3.12-alpine

ENV TZ=Asia/Shanghai
ENV PYTHONUNBUFFERED=1

WORKDIR /app

COPY gb28181_sim.py /app/gb28181_sim.py

ENTRYPOINT ["python3", "/app/gb28181_sim.py"]
