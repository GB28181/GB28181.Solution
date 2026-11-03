﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>
    /// ServiceConfig 接口冒烟测试（7 个）。该服务在 Startup.cs 中未注册
    /// （MapGrpcService 无对应 Impl），预期全部返回 HTTP 404，用例仅验证接口未被挂载。
    /// </summary>
    public class ApiServiceConfigTests : ApiTestBase
    {
        private const string Base = "/v1/ServiceConfig";

        [Fact]
        public async Task GetGB28181ServiceConfig() => await AssertNotMounted(Base + "/GetGB28181ServiceConfig");

        [Fact]
        public async Task SaveReserveDuration() => await AssertNotMounted(Base + "/SaveReserveDuration");

        [Fact]
        public async Task QueryReserveConfig() => await AssertNotMounted(Base + "/QueryReserveConfig");

        [Fact]
        public async Task QueryResources() => await AssertNotMounted(Base + "/QueryResources");

        [Fact]
        public async Task QueryProductionData() => await AssertNotMounted(Base + "/QueryProductionData");

        [Fact]
        public async Task SetIntegratedPlatformConfig() => await AssertNotMounted(Base + "/SetIntegratedPlatformConfig");

        [Fact]
        public async Task GetIntegratedPlatformConfig() => await AssertNotMounted(Base + "/GetIntegratedPlatformConfig");

        private static async Task AssertNotMounted(string path)
        {
            var r = await PostAsync(path, new JObject());
            // 服务未在 Startup 注册 → gRPC-HTTP 转码对未知路由返回 404
            Assert.Equal(404, (int)r.Item1);
        }
    }
}
