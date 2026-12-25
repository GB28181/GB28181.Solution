using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Gb28181.SdkDemo;

public sealed class Gb28181Client : IDisposable
{
    private readonly HttpClient _http;

    public Gb28181Client(string baseUrl)
    {
        var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true };
        _http = new HttpClient(handler) { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task LoginAsync(string username = "admin", string password = "admin123")
    {
        using var response = await _http.PostAsJsonAsync("admin/api/auth/login", new { username, password });
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!doc.RootElement.TryGetProperty("success", out var success) || !success.GetBoolean())
        {
            throw new InvalidOperationException("login failed");
        }
    }

    public async Task<JsonElement> RegisteredDevicesAsync() => await PostAsync("open/v1/DeviceFeature/GetRegisteredDevices", new { });

    public async Task<JsonElement> WaitDeviceAsync(string deviceId, int timeoutSeconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            var reply = await RegisteredDevicesAsync();
            if (reply.TryGetProperty("devices", out var devices))
            {
                foreach (var item in devices.EnumerateArray())
                {
                    if (item.GetProperty("deviceId").GetString() == deviceId && item.GetProperty("online").GetBoolean())
                    {
                        return item.Clone();
                    }
                }
            }
            await Task.Delay(1000);
        }
        throw new TimeoutException($"device not online: {deviceId}");
    }

    public Task<JsonElement> CatalogQueryAsync(string deviceId) => PostAsync("open/v1/DeviceCatalog/DeviceCatalogQuery", new { deviceid = deviceId });
    public Task<JsonElement> DeviceInfoAsync(string deviceId) => PostAsync("open/v1/DeviceFeature/DeviceInfoQuery", new { deviceid = deviceId });
    public Task<JsonElement> StartLiveAsync(string channelId, string receiveIp = "127.0.0.1", int receivePort = 9010)
        => PostAsync("open/api/video/live", new { gbid = channelId, ipaddr = receiveIp, port = receivePort });
    public Task<JsonElement> PlayUrlAsync(string stream) => PostAsync("open/v1/MediaServer/GetPlayUrl", new { stream });
    public Task<JsonElement> StopLiveAsync(string channelId, string sessionId)
        => PostAsync("open/api/video/stop", new { gbid = channelId, sessionid = sessionId, businessType = 0 });

    public async Task<JsonElement> ChannelsAsync(string deviceId)
    {
        using var response = await _http.GetAsync($"open/api/channels?deviceid={Uri.EscapeDataString(deviceId)}");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private async Task<JsonElement> PostAsync(string path, object payload)
    {
        using var response = await _http.PostAsJsonAsync(path, payload);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    public void Dispose() => _http.Dispose();
}
