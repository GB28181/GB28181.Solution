# API 使用指南

## 1. 先登录

`/open/v1/*` 与 `/open/api/*` 复用控制台 Cookie 会话。未登录返回 HTTP 401。

```bash
BASE=http://127.0.0.1:18082
curl -c /tmp/gb28181.cookie -X POST "$BASE/admin/api/auth/login" \
  -H 'Content-Type: application/json' \
  -d '{"username":"admin","password":"admin123"}'
```

后续请求携带 Cookie：

```bash
curl -b /tmp/gb28181.cookie -X POST "$BASE/open/v1/DeviceFeature/GetRegisteredDevices" \
  -H 'Content-Type: application/json' -d '{}'
```

平台配置里的 `Authentication` 只控制 SIP 设备注册鉴权，与 HTTP API 登录无关。

## 2. 两种 REST 形态

| 形态 | 路径 | 返回 | 适合 |
|---|---|---|---|
| gRPC-HTTP 转码 | `/open/v1/{Service}/{Method}` | proto JSON，字段通常 camelCase | 与 gRPC 契约一致的服务调用 |
| 原生 REST | `/open/api/{module}/...` | `{respCode, respMsg, data}` | 资源式接口、通道列表、视觉能力 |

Swagger 位于 `/swagger`，主要展示 gRPC 转码接口；原生 REST 以本文和 `WebAdmin/Pages/wiki/api-doc.html` 为准。

## 3. 最小开发者链路

| 步骤 | 接口 | 请求要点 |
|---|---|---|
| 登录 | `POST /admin/api/auth/login` | 保存 `gb_console` Cookie |
| 等设备上线 | `POST /open/v1/DeviceFeature/GetRegisteredDevices` | 轮询 `devices[].online` |
| 查询目录 | `POST /open/v1/DeviceCatalog/DeviceCatalogQuery` | `{"deviceid":"设备20位编码"}`，设备异步应答，最多等 10 秒 |
| 读已落库通道 | `GET /open/api/channels?deviceid=...` | 不向设备发 SIP，读 SQLite |
| 查设备信息 | `POST /open/v1/DeviceFeature/DeviceInfoQuery` | `{"deviceid":"..."}` |
| 实时点播 | `POST /open/api/video/live` | `{"gbid":"通道编码","ipaddr":"","port":9010}`；`ipaddr` 留空由服务端按当前流媒体配置选择，端口必须大于 0 |
| 获取播放地址 | `POST /open/v1/MediaServer/GetPlayUrl` | `{"stream":"SSRC的8位大写十六进制"}`，例如十进制 `100000001` → `05F5E101` |
| 停止点播 | `POST /open/api/video/stop` | `{"gbid":"通道编码","sessionid":"...","businessType":0}` |

可执行示例见 `examples/quickstart/demo.py`：

```bash
python3 examples/quickstart/demo.py --base-url http://127.0.0.1:18082 --stage hello
python3 examples/quickstart/demo.py --base-url http://127.0.0.1:18082 --stage live
```

## 4. 错误处理

- HTTP 401：未登录或会话过期，重新登录。
- `respCode=404` / `设备未注册或不可寻址`：先确认设备在线，再查目录。
- 目录为空：设备可能只支持主动上报，或 10 秒内未应答；检查 Simulator/设备日志。
- 点播成功但无画面：信令与媒体是两条链；确认样例码流、RTP 端口、播放地址和浏览器协议支持。

## 5. 安全边界

- 配置读取只返回 `hasSipPassword` / `hasApiKey` / `hasSecret` 等状态，不返回秘密内容；保存时留空沿用原值。
- 原生 gRPC 服务路径和内置媒体播放端口需分别限制在受信网络内。
- 默认账号仅用于本地 Demo；对外部署前修改密码并启用 HTTPS。
- 当前没有长期服务 Token；自动化集成可先登录并维护 Cookie 会话，细粒度权限需另行设计。
