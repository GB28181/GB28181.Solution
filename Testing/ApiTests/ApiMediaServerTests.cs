﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>MediaServer 流媒体服务器管理接口冒烟测试（8 个）。</summary>
    public class ApiMediaServerTests : ApiTestBase
    {
        [Fact]
        public async Task ListMediaServers()
        {
            var r = await PostAsync("/v1/MediaServer/ListMediaServers", new JObject());
            AssertServed(r, "/v1/MediaServer/ListMediaServers");
            var obj = AssertJson(r, "/v1/MediaServer/ListMediaServers");
            Assert.NotNull(obj["servers"]);
        }

        [Fact]
        public async Task GetActiveMediaServer()
        {
            var r = await PostAsync("/v1/MediaServer/GetActiveMediaServer", new JObject());
            AssertServed(r, "/v1/MediaServer/GetActiveMediaServer");
            AssertJson(r, "/v1/MediaServer/GetActiveMediaServer");
        }

        [Fact]
        public async Task ProbeMediaServer()
        {
            var r = await PostAsync("/v1/MediaServer/ProbeMediaServer", new JObject
            {
                ["id"] = "builtin-local"
            });
            AssertServed(r, "/v1/MediaServer/ProbeMediaServer");
            AssertJson(r, "/v1/MediaServer/ProbeMediaServer");
        }

        [Fact]
        public async Task ProbeAllMediaServers()
        {
            var r = await PostAsync("/v1/MediaServer/ProbeAllMediaServers", new JObject());
            AssertServed(r, "/v1/MediaServer/ProbeAllMediaServers");
            AssertJson(r, "/v1/MediaServer/ProbeAllMediaServers");
        }

        [Fact]
        public async Task SaveMediaServer()
        {
            // 新增一个临时测试服务器（id 留空由服务端生成），随后在 Delete 用例中删除
            var name = "apitest-" + System.DateTime.Now.Ticks;
            var r = await PostAsync("/v1/MediaServer/SaveMediaServer", new JObject
            {
                ["id"] = "",
                ["name"] = name,
                ["type"] = "custom",
                ["api_base"] = "http://127.0.0.1:1",
                ["media_ip"] = "192.168.197.31",
                ["rtp_port"] = 0,
                ["app"] = "rtp",
                ["remark"] = "apitest 临时服务器，测试后删除"
            });
            AssertServed(r, "/v1/MediaServer/SaveMediaServer");
            AssertJson(r, "/v1/MediaServer/SaveMediaServer");

            // 查找刚创建服务器的 id 并删除（保持环境干净）
            var list = await PostAsync("/v1/MediaServer/ListMediaServers", new JObject());
            var obj = AssertJson(list, "/v1/MediaServer/ListMediaServers");
            string id = null;
            foreach (var s in obj["servers"] ?? new JArray())
            {
                if (s["name"]?.ToString() == name) { id = s["id"]?.ToString(); break; }
            }
            if (!string.IsNullOrEmpty(id))
            {
                var del = await PostAsync("/v1/MediaServer/DeleteMediaServer", new JObject { ["id"] = id });
                AssertServed(del, "/v1/MediaServer/DeleteMediaServer");
            }
        }

        [Fact]
        public async Task DeleteMediaServer()
        {
            // 删除不存在的 id：接口应正常响应（业务失败而非 5xx）
            var r = await PostAsync("/v1/MediaServer/DeleteMediaServer", new JObject
            {
                ["id"] = "apitest-nonexist"
            });
            AssertServed(r, "/v1/MediaServer/DeleteMediaServer");
            AssertJson(r, "/v1/MediaServer/DeleteMediaServer");
        }

        [Fact]
        public async Task SetActiveMediaServer()
        {
            // 切回当前已是 active 的 builtin-local，避免改变运行状态
            var r = await PostAsync("/v1/MediaServer/SetActiveMediaServer", new JObject
            {
                ["id"] = "builtin-local"
            });
            AssertServed(r, "/v1/MediaServer/SetActiveMediaServer");
            AssertJson(r, "/v1/MediaServer/SetActiveMediaServer");
        }

        [Fact]
        public async Task ListStreams()
        {
            var r = await PostAsync("/v1/MediaServer/ListStreams", new JObject());
            AssertServed(r, "/v1/MediaServer/ListStreams");
            var obj = AssertJson(r, "/v1/MediaServer/ListStreams");
            Assert.NotNull(obj["streams"]);
        }
    }
}
