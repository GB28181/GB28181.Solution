﻿using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Test.GB28181.Service.Api
{
    /// <summary>
    /// 对外 REST 接口冒烟测试公共基类：POST JSON 到平台控制台（60501，反代 /v1 到 GB28181.Server）。
    /// 覆盖所有 proto 中带 google.api.http 注解的对外接口；已注册服务断言 HTTP &lt; 500，
    /// 未注册服务（DevicesManager / ServiceConfig）断言 HTTP 404（服务未挂载）。
    /// </summary>
    public abstract class ApiTestBase
    {
        // 平台控制台地址（部署在 192.168.197.31）
        protected const string BaseUrl = "http://192.168.197.31:60501";

        // 在线测试设备：自研模拟器（本机 5062）
        protected const string DeviceId = "34020000001320000001";
        // EasyGBD 直连设备通道（本机 5063，可点播）
        protected const string EasyGbdChannel = "34020000001310000001";

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        /// <summary>POST JSON body，返回 (HTTP 状态码, 响应文本)。对外接口统一挂在 /open/v1 前缀下。</summary>
        protected static async Task<Tuple<HttpStatusCode, string>> PostAsync(string path, JObject body)
        {
            string json = (body ?? new JObject()).ToString(Formatting.None);
            var resp = await Http.PostAsync(BaseUrl + "/open" + path,
                new StringContent(json, Encoding.UTF8, "application/json"));
            return Tuple.Create(resp.StatusCode, await resp.Content.ReadAsStringAsync());
        }

        /// <summary>断言接口已挂载并正常响应：HTTP &lt; 500（200 业务响应或 4xx 参数/业务错误，排除 5xx 服务端异常）。</summary>
        protected static void AssertServed(Tuple<HttpStatusCode, string> r, string path)
        {
            Assert.True((int)r.Item1 < 500,
                $"POST {path} 返回 HTTP {(int)r.Item1}（5xx 服务端异常），body={r.Item2}");
        }

        /// <summary>断言响应 JSON 可解析（接口返回了合法 JSON）。</summary>
        protected static JObject AssertJson(Tuple<HttpStatusCode, string> r, string path)
        {
            JObject obj;
            try
            {
                obj = JObject.Parse(r.Item2);
            }
            catch (Exception ex)
            {
                Assert.Fail($"POST {path} 响应非 JSON：{r.Item2}（{ex.Message}）");
                throw;
            }
            Assert.NotNull(obj);
            return obj;
        }
    }
}
