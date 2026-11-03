# GB28181.Server 容器镜像
# 说明：本镜像只做「拷贝已发布产物」，不在 31 上安装 SDK，
#       基础镜像使用与 31 主机一致的 .NET 10 ASP.NET Core 运行时。

FROM mcr.microsoft.com/dotnet/aspnet:10.0

# 内置流媒体 H.265(H.264) 转码依赖 ffmpeg（aspnet 镜像为 Debian 系）
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/*

ENV TZ=Asia/Shanghai
ENV ASPNETCORE_ENVIRONMENT=Development

WORKDIR /app

# 已发布的程序（含 Config/gb28181.xml、appsettings.json）
COPY app/ /app/

# 允许把日志目录挂出来
VOLUME ["/app/Logs"]

EXPOSE 60500
EXPOSE 5061/udp

# 只提供接口；控制台由 GB28181.WebAdmin（60501）托管并反代 /v1
ENTRYPOINT ["dotnet", "GB28181.Server.dll", "--urls", "http://0.0.0.0:60500"]
