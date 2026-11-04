# WebAdmin 镜像（从源码构建）
# 说明：ASP.NET Core 进程同时承担「控制台静态页面托管」与「/open/v1、/open/api 反向代理」，
#       不需要 nginx。

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY WebAdmin/WebAdmin.csproj WebAdmin/
RUN dotnet restore WebAdmin/WebAdmin.csproj
COPY WebAdmin/ WebAdmin/
RUN dotnet publish WebAdmin/WebAdmin.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ENV TZ=Asia/Shanghai
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 60501
ENTRYPOINT ["dotnet", "WebAdmin.dll", "--urls", "http://0.0.0.0:60501"]
