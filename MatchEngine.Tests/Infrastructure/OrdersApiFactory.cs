using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace MatchEngine.Tests.Infrastructure;

public sealed class OrdersApiFactory : WebApplicationFactory<Program>
{
    private readonly string _connectionString;

    public OrdersApiFactory(string connectionString)
    {
        _connectionString = connectionString;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.ConfigureAppConfiguration((context, configuration) =>
        {
            configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["MATCHENGINE_SQL_CONNECTION"] = _connectionString
                });
        });

        builder.ConfigureServices(services =>
        {
            services.Configure<MvcOptions>(options =>
            {
                options.Filters.Add(new ThrowingTestActionFilter());
            });
        });
    }
}