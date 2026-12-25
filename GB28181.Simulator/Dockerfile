FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY GB28181.Simulator/GB28181.Simulator.csproj GB28181.Simulator/
RUN dotnet restore GB28181.Simulator/GB28181.Simulator.csproj
COPY GB28181.Simulator/ GB28181.Simulator/
RUN dotnet publish GB28181.Simulator/GB28181.Simulator.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:10.0
ENV TZ=Asia/Shanghai
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app/publish .
COPY examples/docker-demo/simulator-entrypoint.sh /app/entrypoint.sh
ENTRYPOINT ["sh", "/app/entrypoint.sh"]
