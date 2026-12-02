using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace MyERP.DbMigrator;

class Program
{
    static async Task Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("Volo.Abp", LogEventLevel.Warning)
#if DEBUG
                .MinimumLevel.Override("MyERP", LogEventLevel.Debug)
#else
                .MinimumLevel.Override("MyERP", LogEventLevel.Information)
#endif
                .Enrich.FromLogContext()
            // Fresh DB: EF probes __EFMigrationsHistory before creating it. The probe fails by design
            // and EF logs it as ERR; suppress only that expected event so real DB errors still show.
            .Filter.ByExcluding(e =>
                e.Level == LogEventLevel.Error &&
                e.Properties.TryGetValue("SourceContext", out var sc) &&
                sc.ToString().Contains("Microsoft.EntityFrameworkCore.Database.Command") &&
                e.RenderMessage().Contains("__EFMigrationsHistory"))
            .WriteTo.Async(c => c.File("Logs/logs.txt"))
            .WriteTo.Async(c => c.Console())
            .CreateLogger();

        await CreateHostBuilder(args).RunConsoleAsync();
    }

    public static IHostBuilder CreateHostBuilder(string[] args) =>
        Host.CreateDefaultBuilder(args)
            .AddAppSettingsSecretsJson()
            .ConfigureLogging((context, logging) => logging.ClearProviders())
            .ConfigureServices((hostContext, services) =>
            {
                services.AddHostedService<DbMigratorHostedService>();
            });
}
