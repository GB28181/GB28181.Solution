﻿using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>VideoOnDemand 录像检索接口冒烟测试（1 个）。</summary>
    public class ApiVideoOnDemandTests : ApiTestBase
    {
        [Fact]
        public async Task RecordFileQuery()
        {
            var r = await PostAsync("/v1/VideoOnDemand/RecordFileQuery", new JObject
            {
                ["deviceid"] = DeviceId,
                ["start_time"] = "1700000000",
                ["end_time"] = "1700003600",
                ["type"] = ""
            });
            AssertServed(r, "/v1/VideoOnDemand/RecordFileQuery");
            AssertJson(r, "/v1/VideoOnDemand/RecordFileQuery");
        }
    }
}
