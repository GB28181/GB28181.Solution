﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>VideoSession 实时点播/回放/下载/保活接口冒烟测试（6 个）。</summary>
    public class ApiVideoSessionTests : ApiTestBase
    {
        [Fact]
        public async Task StartLive()
        {
            var r = await PostAsync("/v1/VideoSession/StartLive", new JObject
            {
                ["gbid"] = DeviceId,
                ["ipaddr"] = "192.168.197.31",
                ["port"] = 9010,
                ["trans_proto"] = 1   // UDP
            });
            AssertServed(r, "/v1/VideoSession/StartLive");
            var obj = AssertJson(r, "/v1/VideoSession/StartLive");
            Assert.NotNull(obj["status"]);
        }

        [Fact]
        public async Task StartPlayback()
        {
            var r = await PostAsync("/v1/VideoSession/StartPlayback", new JObject
            {
                ["gbid"] = DeviceId,
                ["ipaddr"] = "192.168.197.31",
                ["port"] = 9010,
                ["trans_proto"] = 1,
                ["begin_time"] = "1700000000",
                ["end_time"] = "1700003600"
            });
            AssertServed(r, "/v1/VideoSession/StartPlayback");
            AssertJson(r, "/v1/VideoSession/StartPlayback");
        }

        [Fact]
        public async Task StartDownload()
        {
            var r = await PostAsync("/v1/VideoSession/StartDownload", new JObject
            {
                ["gbid"] = DeviceId,
                ["ipaddr"] = "192.168.197.31",
                ["port"] = 9010,
                ["trans_proto"] = 1,
                ["begin_time"] = "1700000000",
                ["end_time"] = "1700003600"
            });
            AssertServed(r, "/v1/VideoSession/StartDownload");
            AssertJson(r, "/v1/VideoSession/StartDownload");
        }

        [Fact]
        public async Task Stop()
        {
            var r = await PostAsync("/v1/VideoSession/Stop", new JObject
            {
                ["gbid"] = DeviceId,
                ["hdr"] = new JObject { ["sessionid"] = "apitest-session" },
                ["business_type"] = 0
            });
            AssertServed(r, "/v1/VideoSession/Stop");
            AssertJson(r, "/v1/VideoSession/Stop");
        }

        [Fact]
        public async Task PlaybackControl()
        {
            var r = await PostAsync("/v1/VideoSession/PlaybackControl", new JObject
            {
                ["gbid"] = DeviceId,
                ["hdr"] = new JObject { ["sessionid"] = "apitest-session" },
                ["playback_type"] = 3,   // Scale
                ["scale"] = 2.0,
                ["start_time"] = 0
            });
            AssertServed(r, "/v1/VideoSession/PlaybackControl");
            AssertJson(r, "/v1/VideoSession/PlaybackControl");
        }

        [Fact]
        public async Task KeepAlive()
        {
            var r = await PostAsync("/v1/VideoSession/KeepAlive", new JObject
            {
                ["gbid"] = DeviceId,
                ["hdr"] = new JObject { ["sessionid"] = "apitest-session" }
            });
            AssertServed(r, "/v1/VideoSession/KeepAlive");
            var obj = AssertJson(r, "/v1/VideoSession/KeepAlive");
            Assert.NotNull(obj["status"]);
        }
    }
}
