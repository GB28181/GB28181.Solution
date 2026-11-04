# 说明

## gRPC Server

- ASP.NET Core 已内置 gRPC 宿主，`Server/GrpcServer.cs` 这套自建 Server 已无调用点，属历史遗留，可删除。
- 服务启动后按 proto 定义提供服务，其他服务可直接通过 gRPC 调用。
- REST 调试地址：`http://localhost:82/open/v1/PtzControl/PtzDirect`，参数示例：
  `{"xyz":{"X":0,"Y":4,"Z":0},"speed":3,"deviceid":"789782010013200025"}`
  （控制台 60501 上也有 `/open/v1` 同源反代，Swagger 在 `/swagger`。）

## MediaEventSource

- 为「点播前先通知流媒体服务器」预留的扩展点，目前全解决方案无人订阅（`?.Invoke` 恒为 null）。
- 项目早期结构遗留，欢迎提改进建议。
