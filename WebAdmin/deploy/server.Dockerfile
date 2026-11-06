# GB28181.Server 容器镜像
# 说明：本镜像只做「拷贝已发布产物」，不在 31 上安装 SDK。
#
# 运行基座为什么用 Ubuntu 22.04（而不是官方 aspnet:10.0 的 Debian 12）：
#   VideoVision 的 OpenCvSharp4.runtime.linux-x64 自带 native 库依赖旧 soname：
#   libavcodec.so.58 / libavformat.so.58 / libavutil.so.56 / libswscale.so.5 /
#   libtiff.so.5 / libtesseract.so.4 / libopenexr(libIlmImf-2_5.so.25) / gtk2 等；
#   Debian 12 只有新版本（libavcodec59 / libtiff6 / libtesseract5），装不上，
#   运行时会报 NativeMethods 类型初始化失败。Ubuntu 22.04 的软件源正好提供这些 soname，
#   因此用 jammy 作基座，并从官方 aspnet 镜像复制 .NET 10 运行时文件。

FROM ubuntu:22.04

# 复用官方 .NET 10 ASP.NET Core 运行时（framework-dependent 发布只需运行时文件）
COPY --from=mcr.microsoft.com/dotnet/aspnet:10.0 /usr/share/dotnet /usr/share/dotnet
ENV DOTNET_ROOT=/usr/share/dotnet
ENV PATH=/usr/share/dotnet:$PATH

# ffmpeg：内置流媒体 H.265/H.264 转码，同时提供 libavcodec58 等依赖
# 其余为 OpenCvSharp native 库依赖（tesseract / gtk2 / tiff / openexr）
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        ca-certificates tzdata libicu70 libssl3 zlib1g \
        ffmpeg \
        libtesseract4 libgtk2.0-0 libgdk-pixbuf-2.0-0 libtiff5 libopenexr25 \
    && rm -rf /var/lib/apt/lists/*

ENV TZ=Asia/Shanghai
ENV ASPNETCORE_ENVIRONMENT=Development
# native 库随发布产物放在 /app（libOpenCvSharpExtern.so）
ENV LD_LIBRARY_PATH=/app

WORKDIR /app

# 已发布的程序（含 Config/gb28181.xml、appsettings.json）
COPY app/ /app/

# 允许把日志目录挂出来
VOLUME ["/app/Logs"]

EXPOSE 60500
EXPOSE 5061/udp

# 只提供接口；控制台由 WebAdmin（60501）托管并反代 /v1
ENTRYPOINT ["dotnet", "GB28181.Server.dll", "--urls", "http://0.0.0.0:60500"]
