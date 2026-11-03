﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>PlatformConfig 平台配置接口冒烟测试（2 个）。Save 用当前值回填，不改变实际配置。</summary>
    public class ApiPlatformConfigTests : ApiTestBase
    {
        [Fact]
        public async Task GetPlatformConfig()
        {
            var r = await PostAsync("/v1/PlatformConfig/GetPlatformConfig", new JObject());
            AssertServed(r, "/v1/PlatformConfig/GetPlatformConfig");
            var obj = AssertJson(r, "/v1/PlatformConfig/GetPlatformConfig");
            Assert.NotNull(obj["success"]);
        }

        [Fact]
        public async Task SavePlatformConfig()
        {
            // 先取当前配置，字段回填提交（值不变，避免改动运行配置）
            var get = await PostAsync("/v1/PlatformConfig/GetPlatformConfig", new JObject());
            AssertServed(get, "/v1/PlatformConfig/GetPlatformConfig");
            var cfg = AssertJson(get, "/v1/PlatformConfig/GetPlatformConfig");

            string Str(string k) => cfg[k]?.ToString() ?? "";
            var body = new JObject
            {
                ["local_id"] = Str("local_id"),
                ["local_ip"] = Str("local_ip"),
                ["local_port"] = cfg["local_port"] ?? 5061,
                ["remote_port"] = cfg["remote_port"] ?? 5060,
                ["authentication"] = cfg["authentication"] ?? false,
                ["sip_username"] = Str("sip_username"),
                ["sip_password"] = Str("sip_password"),
                ["msg_protocol"] = Str("msg_protocol"),
                ["stream_protocol"] = Str("stream_protocol"),
                ["msg_encode"] = Str("msg_encode"),
                ["keepalive_interval"] = cfg["keepalive_interval"] ?? 5000,
                ["keepalive_number"] = cfg["keepalive_number"] ?? 3,
                ["media_ip"] = Str("media_ip"),
                ["media_port"] = cfg["media_port"] ?? 9000
            };

            var r = await PostAsync("/v1/PlatformConfig/SavePlatformConfig", body);
            AssertServed(r, "/v1/PlatformConfig/SavePlatformConfig");
            AssertJson(r, "/v1/PlatformConfig/SavePlatformConfig");
        }
    }
}
