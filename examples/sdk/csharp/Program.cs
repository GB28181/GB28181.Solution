using System.Text.Json;
using Gb28181.SdkDemo;

var baseUrl = "http://127.0.0.1:18082";
var stage = "hello";
var deviceId = "34020000001320000001";
var channelId = "34020000001310000001";

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--base-url": baseUrl = args[++i]; break;
        case "--stage": stage = args[++i]; break;
        case "--device-id": deviceId = args[++i]; break;
        case "--channel-id": channelId = args[++i]; break;
        default: throw new ArgumentException($"unknown argument: {args[i]}");
    }
}

using var client = new Gb28181Client(baseUrl);
await client.LoginAsync();
Console.WriteLine("[ok] login");

if (stage is "hello" or "all")
{
    var device = await client.WaitDeviceAsync(deviceId);
    Console.WriteLine("[ok] device: " + device.GetRawText());
    Console.WriteLine("[ok] catalog: " + (await client.CatalogQueryAsync(deviceId)).GetRawText());
    Console.WriteLine("[ok] channels: " + (await client.ChannelsAsync(deviceId)).GetRawText());
    Console.WriteLine("[ok] info: " + (await client.DeviceInfoAsync(deviceId)).GetRawText());
}

if (stage is "live" or "all")
{
    var live = await client.StartLiveAsync(channelId);
    Console.WriteLine("[ok] live: " + live.GetRawText());
    var data = live.GetProperty("data");
    var sessionId = data.GetProperty("sessionid").GetString();
    var stream = uint.Parse(data.GetProperty("ssrc").GetRawText()).ToString("X8");
    try
    {
        Console.WriteLine("[ok] play: " + (await client.PlayUrlAsync(stream)).GetRawText());
    }
    finally
    {
        if (!string.IsNullOrEmpty(sessionId))
        {
            Console.WriteLine("[ok] stop: " + (await client.StopLiveAsync(channelId, sessionId)).GetRawText());
        }
    }
}

Console.WriteLine("[done] csharp sdk demo completed");
