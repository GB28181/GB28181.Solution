# GB28181.WebAdmin 容器镜像
# 说明：ASP.NET Core 进程同时承担「控制台静态页面托管」与「/v1 接口反向代理」，
#       不需要 nginx，也不在目标主机安装 SDK。

FROM mcr.microsoft.com/dotnet/aspnet:10.0

ENV TZ=Asia/Shanghai

WORKDIR /app

# 已发布的程序（含 Pages/ 页面、web/ 静态资源、appsettings.json）
COPY app/ /app/

EXPOSE 60501

ENTRYPOINT ["dotnet", "WebAdmin.dll", "--urls", "http://0.0.0.0:60501"]
