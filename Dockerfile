# GB28181.Server 镜像（从源码构建）
# 说明：内置流媒体的 H.265→H.264 转码与截图依赖 ffmpeg；
#       控制台由 WebAdmin（60501）托管并反代 /open/v1。

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish GB28181.Server/GB28181.Server.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0

# 内置流媒体转码 / 截图依赖 ffmpeg（aspnet 镜像为 Debian 系）
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/*

ENV TZ=Asia/Shanghai

WORKDIR /app
COPY --from=build /app/publish .

# 接口 / SIP 信令 / 内置流媒体（RTP、HTTP-FLV·HLS·WebRTC、WebRTC 媒体）
EXPOSE 82
EXPOSE 5061/udp
EXPOSE 9010/udp
EXPOSE 8038
EXPOSE 23046-23076/udp

ENTRYPOINT ["dotnet", "GB28181.Server.dll", "--urls", "http://0.0.0.0:82"]
