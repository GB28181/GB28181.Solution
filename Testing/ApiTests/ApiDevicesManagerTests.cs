﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>
    /// DevicesManager 设备管理接口冒烟测试（12 个）。该服务在 Startup.cs 中未注册
    /// （DeviceManageImpl 注释未加载），预期全部返回 HTTP 404，用例仅验证接口未被挂载。
    /// </summary>
    public class ApiDevicesManagerTests : ApiTestBase
    {
        private const string Base = "/v1/DevicesManager";

        [Fact]
        public async Task AddDevice() => await AssertNotMounted(Base + "/AddDevice");

        [Fact]
        public async Task DeleteDevice() => await AssertNotMounted(Base + "/DeleteDevice");

        [Fact]
        public async Task UpdateDevice() => await AssertNotMounted(Base + "/UpdateDevice");

        [Fact]
        public async Task QueryDevice() => await AssertNotMounted(Base + "/QueryDevice");

        [Fact]
        public async Task QueryDeviceById() => await AssertNotMounted(Base + "/QueryDeviceById");

        [Fact]
        public async Task CheckDuplicate() => await AssertNotMounted(Base + "/CheckDuplicate");

        [Fact]
        public async Task QueryChannelDevices() => await AssertNotMounted(Base + "/QueryChannelDevices");

        [Fact]
        public async Task QueryParentDeviceByChildID() => await AssertNotMounted(Base + "/QueryParentDeviceByChildID");

        // 契约异常：QueryDeviceProfile 在 proto 中的 HTTP 路径与 AddDevice 冲突（/v1/DevicesManager/AddDevice）
        [Fact]
        public async Task QueryDeviceProfile() => await AssertNotMounted(Base + "/AddDevice");

        [Fact]
        public async Task RefreshDeviceProfile() => await AssertNotMounted(Base + "/RefreshDeviceProfile");

        [Fact]
        public async Task SearchGlobalDevices() => await AssertNotMounted(Base + "/SearchGlobalDevices");

        [Fact]
        public async Task QueryGBDeviceByGBIDs() => await AssertNotMounted(Base + "/QueryGBDeviceByGBIDs");

        private static async Task AssertNotMounted(string path)
        {
            var r = await PostAsync(path, new JObject());
            // 服务未在 Startup 注册 → gRPC-HTTP 转码对未知路由返回 404
            Assert.Equal(404, (int)r.Item1);
        }
    }
}
