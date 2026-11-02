﻿using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using GB28181.Servers;
using Microsoft.Extensions.DependencyInjection;

namespace GB28181.Server.Main
{
    public partial class MainProcess
    {
        private ServiceProvider _serviceProvider = null;

        //for test
        private async Task VideoSessionKeepAlive()
        {
            await Task.Run(() =>
            {
                var mockCaller = _serviceProvider.GetService<ISIPServiceDirector>();
                while (true)
                {
                    // 并发字典可以直接遍历；过期的会话停掉并从保活表移除
                    foreach (var kv in mockCaller.VideoSessionAlive)
                    {
                        TimeSpan ts = (DateTime.Now - kv.Value).Duration();
                        if (ts.Seconds > 30)
                        {
                            string[] parts = kv.Key.Split(',');
                            if (parts.Length == 2)
                            {
                                mockCaller.Stop(parts[0], parts[1]);
                            }
                            mockCaller.VideoSessionAlive.TryRemove(kv.Key, out _);
                        }
                    }
                }
            });
        }

        //for test
        private async Task WaitUserCmd()
        {
            await Task.Run(() =>
             {
                 while (true)
                 {
                     Console.WriteLine("\ninput command : I -Invite, E -Exit");
                     var inputkey = Console.ReadKey();
                     switch (inputkey.Key)
                     {
                         case ConsoleKey.I:
                             {
                                 var mockCaller = _serviceProvider.GetService<ISIPServiceDirector>();
                                 //mockCaller.MakeVideoRequest("42010000001180000184", new int[] { 5060 }, EnvironmentVariables.LocalIp);
                             }
                             break;
                         case ConsoleKey.E:
                             Console.WriteLine("\nexit Process!");
                             break;
                         default:
                             break;
                     }
                     if (inputkey.Key == ConsoleKey.E)
                     {
                         return 0;
                     }
                     else
                     {
                         continue;
                     }
                 }
             });
        }

    }
}
