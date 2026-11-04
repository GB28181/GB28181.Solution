# WebAPI (REST) 到 gRPC

本项目使用 AspLabs 的 `Microsoft.AspNetCore.Grpc.HttpApi`，在 gRPC 服务之外自动生成 REST 接口：
proto 里的 `google.api.http` 注解会转成 `/open/v1/{Service}/{Method}`，参数用 JSON 传。

> 现状（v2.0）：服务端默认 82，Swagger 在 `/swagger`；控制台（60501）同源反代 `/open/v1`。
> 另有原生 RESTful `/open/api/*`（`GB28181.Server/OpenApi/Controllers/`），与本转码接口并存。

## 1. 修改 proto

- 引入 `import "google/api/annotations.proto";`，文件位于 `GB28181.Server/OpenApi/Protos/google/api/`
- 给 rpc 加 http 注解（复杂参数用 post + `body: "*"`）：

```proto
rpc PtzDirect (PtzDirectRequest) returns (PtzDirectReply) {
  option (google.api.http) = {
    post: "/open/v1/PtzControl/PtzDirect"
    body: "*"
  };
}
```

## 2. 服务端接线

`Startup.ConfigureServices` 里已调用 `services.AddGrpcHttpApi()`，`Configure` 里用 `endpoints.MapGrpcService<T>()` 注册；
新增服务只要加一个 proto + 实现类 + 一行 `MapGrpcService` 即可。

## 3. 本地调试

`dotnet run --project GB28181.Server/GB28181.Server.csproj`（默认 82）；
启动配置见 `GB28181.Server/Properties/launchSettings.json`，IIS Express 仅 Windows 历史配置，可忽略。
