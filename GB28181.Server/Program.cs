using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GB28181.Service
{
    public class Program
    {
        public static async Task Main(string[] args)
        {

            AppDomain.CurrentDomain.UnhandledException += new UnhandledExceptionEventHandler(CurrentDomain_UnhandledException);

            //CreateHostBuilder(args).Build().Run();

            var host = CreateHostBuilder(args).Build();

            //pre-working before app starting
            //using (var scope = host.Services.CreateScope())
            //{
            //    var builder = new ConfigurationBuilder();
            //    builder.SetBasePath(Directory.GetCurrentDirectory());
            //    builder.AddXmlFile("Config/gb28181.xml", false, reloadOnChange: true);
            //    var config = builder.Build();      
            //    Console.WriteLine(config["sipaccount:ID"]);
            //    var sect = config.GetSection("sipaccounts");

            //    // var myDbContext = scope.ServiceProvider.GetRequiredService<YourDbContext>();
            //    //await myDbContext.Database.MigrateAsync();
            //}

            await host.RunAsync();
        }

        private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject != null)
            {
                if (e.ExceptionObject is Exception exceptionObj)
                {
                    throw exceptionObj;
                }
            }
        }

        // Additional configuration is required to successfully run gRPC on macOS.
        // For instructions on how to configure Kestrel and gRPC clients on macOS, visit https://go.microsoft.com/fwlink/?linkid=2099682
        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                 .ConfigureLogging((context, logging) =>
                 {
                     logging.ClearProviders();
                     logging.AddConsole();

                     // ASP.NET Core 自带的请求日志（Hosting.Diagnostics / EndpointMiddleware 等）默认是 Information，
                     // 每个请求好几条会刷屏；框架日志统一压到 Warning，只保留异常与生命周期信息。
                     // appsettings.Development.json 里把 Microsoft 改成了 Information，此处用代码规则兜底覆盖。
                     logging.AddFilter("Microsoft", LogLevel.Warning);
                     logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);

                     // 统一日志目录 + 保留天数（appsettings.json: Logging:LogFile）
                     IConfigurationSection logFileSection = context.Configuration.GetSection("Logging:LogFile");
                     int retentionDays = 7;
                     if (int.TryParse(logFileSection["RetentionDays"], out int parsedDays))
                     {
                         retentionDays = parsedDays;
                     }
                     long maxFileSizeBytes = 0;
                     if (long.TryParse(logFileSection["MaxFileSizeMB"], out long parsedMb) && parsedMb > 0)
                     {
                         maxFileSizeBytes = parsedMb * 1024 * 1024;
                     }
                     GB28181.Logger4Net.FileLogger.Configure(logFileSection["Directory"], retentionDays, maxFileSizeBytes);
                     GB28181.Logger4Net.FileLogger.StartRetentionCleanup();

                     // 框架日志也并入同一个日志文件夹（只写文件，控制台已由 Console Provider 输出）
                     logging.AddProvider(new GB28181.Server.Main.MsFileLoggerProvider());
                 })
                .ConfigureHostConfiguration(config =>
                {
                    config.SetBasePath(Directory.GetCurrentDirectory());
                    //config.AddJsonFile($"appsettings.json", true, reloadOnChange: true);
                    config.AddXmlFile("Config/gb28181.xml", false, reloadOnChange: true);
                })
                .ConfigureAppConfiguration(config =>
               {
                   config.AddEnvironmentVariables();
                   if (args != null)
                   {
                       config.AddCommandLine(args);
                   }
               })
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseStartup<Startup>();
                });
    }
}
