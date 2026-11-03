﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>DeviceFeature 设备能力接口冒烟测试（10 个）。</summary>
    public class ApiDeviceFeatureTests : ApiTestBase
    {
        [Fact]
        public async Task DeviceStateQuery()
        {
            var r = await PostAsync("/v1/DeviceFeature/DeviceStateQuery", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceFeature/DeviceStateQuery");
            AssertJson(r, "/v1/DeviceFeature/DeviceStateQuery");
        }

        [Fact]
        public async Task DeviceInfoQuery()
        {
            var r = await PostAsync("/v1/DeviceFeature/DeviceInfoQuery", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceFeature/DeviceInfoQuery");
            AssertJson(r, "/v1/DeviceFeature/DeviceInfoQuery");
        }

        [Fact]
        public async Task DeviceReboot()
        {
            var r = await PostAsync("/v1/DeviceFeature/DeviceReboot", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceFeature/DeviceReboot");
            AssertJson(r, "/v1/DeviceFeature/DeviceReboot");
        }

        [Fact]
        public async Task DeviceConfigQuery()
        {
            var r = await PostAsync("/v1/DeviceFeature/DeviceConfigQuery", new JObject
            {
                ["deviceid"] = DeviceId,
                ["config_type"] = "BasicParam"
            });
            AssertServed(r, "/v1/DeviceFeature/DeviceConfigQuery");
            AssertJson(r, "/v1/DeviceFeature/DeviceConfigQuery");
        }

        [Fact]
        public async Task DeviceConfigSet()
        {
            var r = await PostAsync("/v1/DeviceFeature/DeviceConfigSet", new JObject
            {
                ["deviceid"] = DeviceId,
                ["dev_name"] = "apitest",
                ["expiration"] = 3600,
                ["heart_beat_interval"] = 30,
                ["heart_beat_count"] = 3
            });
            AssertServed(r, "/v1/DeviceFeature/DeviceConfigSet");
            AssertJson(r, "/v1/DeviceFeature/DeviceConfigSet");
        }

        [Fact]
        public async Task GuardSet()
        {
            var r = await PostAsync("/v1/DeviceFeature/GuardSet", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceFeature/GuardSet");
            AssertJson(r, "/v1/DeviceFeature/GuardSet");
        }

        [Fact]
        public async Task GuardReset()
        {
            var r = await PostAsync("/v1/DeviceFeature/GuardReset", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceFeature/GuardReset");
            AssertJson(r, "/v1/DeviceFeature/GuardReset");
        }

        [Fact]
        public async Task AlarmReset()
        {
            var r = await PostAsync("/v1/DeviceFeature/AlarmReset", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceFeature/AlarmReset");
            AssertJson(r, "/v1/DeviceFeature/AlarmReset");
        }

        [Fact]
        public async Task GetRegisteredDevices()
        {
            var r = await PostAsync("/v1/DeviceFeature/GetRegisteredDevices", new JObject());
            AssertServed(r, "/v1/DeviceFeature/GetRegisteredDevices");
            var obj = AssertJson(r, "/v1/DeviceFeature/GetRegisteredDevices");
            Assert.NotNull(obj["devices"]);
            Assert.NotNull(obj["total"]);
        }

        [Fact]
        public async Task DeviceCommLog()
        {
            var r = await PostAsync("/v1/DeviceFeature/DeviceCommLog", new JObject
            {
                ["deviceid"] = DeviceId,
                ["limit"] = 50
            });
            AssertServed(r, "/v1/DeviceFeature/DeviceCommLog");
            var obj = AssertJson(r, "/v1/DeviceFeature/DeviceCommLog");
            Assert.NotNull(obj["items"]);
            Assert.NotNull(obj["total"]);
        }
    }
}
