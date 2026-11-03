﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>DeviceCatalog 设备目录接口冒烟测试（4 个）。</summary>
    public class ApiDeviceCatalogTests : ApiTestBase
    {
        [Fact]
        public async Task DeviceCatalogQuery()
        {
            var r = await PostAsync("/v1/DeviceCatalog/DeviceCatalogQuery", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceCatalog/DeviceCatalogQuery");
            AssertJson(r, "/v1/DeviceCatalog/DeviceCatalogQuery");
        }

        [Fact]
        public async Task DeviceCatalogSubscribe()
        {
            var r = await PostAsync("/v1/DeviceCatalog/DeviceCatalogSubscribe", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/DeviceCatalog/DeviceCatalogSubscribe");
            var obj = AssertJson(r, "/v1/DeviceCatalog/DeviceCatalogSubscribe");
            Assert.NotNull(obj["message"]);
        }

        [Fact]
        public async Task DeviceCatalogNotify()
        {
            var r = await PostAsync("/v1/DeviceCatalog/DeviceCatalogNotify", new JObject());
            AssertServed(r, "/v1/DeviceCatalog/DeviceCatalogNotify");
            AssertJson(r, "/v1/DeviceCatalog/DeviceCatalogNotify");
        }

        [Fact]
        public async Task GetChannels()
        {
            var r = await PostAsync("/v1/DeviceCatalog/GetChannels", new JObject
            {
                ["deviceid"] = ""
            });
            AssertServed(r, "/v1/DeviceCatalog/GetChannels");
            var obj = AssertJson(r, "/v1/DeviceCatalog/GetChannels");
            Assert.NotNull(obj["channels"]);
            Assert.NotNull(obj["total"]);
        }
    }
}
