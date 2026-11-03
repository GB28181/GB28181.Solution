﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>PtzControl 云台控制接口冒烟测试（6 个）。</summary>
    public class ApiPtzControlTests : ApiTestBase
    {
        [Fact]
        public async Task PtzDirect()
        {
            var r = await PostAsync("/v1/PtzControl/PtzDirect", new JObject
            {
                ["deviceid"] = DeviceId,
                ["xyz"] = new JObject { ["x"] = 0, ["y"] = 4, ["z"] = 0 },  // 上
                ["speed"] = 3
            });
            AssertServed(r, "/v1/PtzControl/PtzDirect");
            AssertJson(r, "/v1/PtzControl/PtzDirect");
        }

        [Fact]
        public async Task PtzCommand()
        {
            var r = await PostAsync("/v1/PtzControl/PtzCommand", new JObject
            {
                ["deviceid"] = DeviceId,
                ["command"] = "Up",
                ["speed"] = 3,
                ["preset"] = 0
            });
            AssertServed(r, "/v1/PtzControl/PtzCommand");
            AssertJson(r, "/v1/PtzControl/PtzCommand");
        }

        [Fact]
        public async Task PresetQuery()
        {
            var r = await PostAsync("/v1/PtzControl/PresetQuery", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/PtzControl/PresetQuery");
            AssertJson(r, "/v1/PtzControl/PresetQuery");
        }

        [Fact]
        public async Task HomePosition()
        {
            var r = await PostAsync("/v1/PtzControl/HomePosition", new JObject
            {
                ["deviceid"] = DeviceId,
                ["enabled"] = false
            });
            AssertServed(r, "/v1/PtzControl/HomePosition");
            AssertJson(r, "/v1/PtzControl/HomePosition");
        }

        [Fact]
        public async Task DragZoom()
        {
            var r = await PostAsync("/v1/PtzControl/DragZoom", new JObject
            {
                ["deviceid"] = DeviceId,
                ["zoom_in"] = true,
                ["length"] = 100,
                ["width"] = 80,
                ["mid_point_x"] = 50,
                ["mid_point_y"] = 40,
                ["length_x"] = 20,
                ["length_y"] = 20
            });
            AssertServed(r, "/v1/PtzControl/DragZoom");
            AssertJson(r, "/v1/PtzControl/DragZoom");
        }

        [Fact]
        public async Task KeyFrame()
        {
            var r = await PostAsync("/v1/PtzControl/KeyFrame", new JObject
            {
                ["deviceid"] = DeviceId
            });
            AssertServed(r, "/v1/PtzControl/KeyFrame");
            AssertJson(r, "/v1/PtzControl/KeyFrame");
        }
    }
}
