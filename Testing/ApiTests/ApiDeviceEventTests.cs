﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>DeviceEvent 设备事件/订阅接口冒烟测试（7 个）。</summary>
    public class ApiDeviceEventTests : ApiTestBase
    {
        [Fact]
        public async Task AlarmSubscribe()
        {
            var r = await PostAsync("/v1/DeviceEvent/AlarmSubscribe", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceEvent/AlarmSubscribe");
            AssertJson(r, "/v1/DeviceEvent/AlarmSubscribe");
        }

        [Fact]
        public async Task EventSubscribe()
        {
            var r = await PostAsync("/v1/DeviceEvent/EventSubscribe", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceEvent/EventSubscribe");
            AssertJson(r, "/v1/DeviceEvent/EventSubscribe");
        }

        [Fact]
        public async Task AlarmNotify()
        {
            var r = await PostAsync("/v1/DeviceEvent/AlarmNotify", new JObject());
            AssertServed(r, "/v1/DeviceEvent/AlarmNotify");
            var obj = AssertJson(r, "/v1/DeviceEvent/AlarmNotify");
            // gRPC-HTTP 转码输出 camelCase：has_alarm → hasAlarm
            Assert.NotNull(obj["hasAlarm"] ?? obj["has_alarm"]);
        }

        [Fact]
        public async Task VoiceBroadcastNotify()
        {
            var r = await PostAsync("/v1/DeviceEvent/VoiceBroadcastNotify", new JObject());
            AssertServed(r, "/v1/DeviceEvent/VoiceBroadcastNotify");
            var obj = AssertJson(r, "/v1/DeviceEvent/VoiceBroadcastNotify");
            Assert.NotNull(obj["hasItem"] ?? obj["has_item"]);
        }

        [Fact]
        public async Task MobilePositionSubscribe()
        {
            var r = await PostAsync("/v1/DeviceEvent/MobilePositionSubscribe", new JObject
            {
                ["deviceid"] = DeviceId,
                ["interval"] = 10,
                ["is_stop"] = false
            });
            AssertServed(r, "/v1/DeviceEvent/MobilePositionSubscribe");
            AssertJson(r, "/v1/DeviceEvent/MobilePositionSubscribe");
        }

        [Fact]
        public async Task MobilePositionNotify()
        {
            var r = await PostAsync("/v1/DeviceEvent/MobilePositionNotify", new JObject());
            AssertServed(r, "/v1/DeviceEvent/MobilePositionNotify");
            var obj = AssertJson(r, "/v1/DeviceEvent/MobilePositionNotify");
            Assert.NotNull(obj["hasItem"] ?? obj["has_item"]);
        }

        [Fact]
        public async Task AudioPublishNotify()
        {
            var r = await PostAsync("/v1/DeviceEvent/AudioPublishNotify", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceEvent/AudioPublishNotify");
            AssertJson(r, "/v1/DeviceEvent/AudioPublishNotify");
        }
    }
}
