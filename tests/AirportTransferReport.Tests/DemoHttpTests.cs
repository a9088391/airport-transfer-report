using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AirportTransferReport.Tests;

public sealed class DemoHttpTests
{
    [Fact]
    public async Task Explicit_demo_reports_scheduled_dates_and_current_state_counts()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", "Demo"));
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-06");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("[{\"serviceDate\":\"2026-12-05\",\"valid\":2,\"cancelled\":1},{\"serviceDate\":\"2026-12-06\",\"valid\":0,\"cancelled\":1}]",
            await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("2026-12-05", "2026-12-05", "[{\"serviceDate\":\"2026-12-05\",\"valid\":2,\"cancelled\":1}]")]
    [InlineData("2026-12-04", "2026-12-07", "[{\"serviceDate\":\"2026-12-04\",\"valid\":1,\"cancelled\":0},{\"serviceDate\":\"2026-12-05\",\"valid\":2,\"cancelled\":1},{\"serviceDate\":\"2026-12-06\",\"valid\":0,\"cancelled\":1},{\"serviceDate\":\"2026-12-07\",\"valid\":1,\"cancelled\":0}]")]
    [InlineData("2026-12-01", "2026-12-03", "[]")]
    [InlineData("2027-01-01", "2027-01-31", "[]")]
    [InlineData("0001-01-01", "0001-01-01", "[{\"serviceDate\":\"0001-01-01\",\"valid\":1,\"cancelled\":0}]")]
    [InlineData("9999-12-31", "9999-12-31", "[{\"serviceDate\":\"9999-12-31\",\"valid\":0,\"cancelled\":1}]")]
    public async Task Demo_filters_inclusive_service_dates_and_preserves_order_on_repeated_reads(string from, string to, string expected)
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", "Demo"));
        using var client = factory.CreateClient();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await client.GetAsync($"/api/reports/daily?from={from}&to={to}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expected, await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("?from=2026-12-05&to=2026-02-30")]
    [InlineData("?from=2026-12-06&to=2026-12-05")]
    [InlineData("?from=2026-12-05&from=2026-12-05&to=2026-12-06")]
    [InlineData("?from=2026-12-05&to=2026-12-06&to=2026-12-06")]
    public async Task Demo_uses_the_same_date_validation(string query)
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", "Demo"));
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/reports/daily" + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("")]
    [InlineData("SqlServer")]
    public async Task Sql_default_and_explicit_selection_require_a_database(string source)
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", source).UseSetting("ConnectionStrings:Reports", ""));
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/reports/daily?from=2026-12-05&to=2026-12-06");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_source_stops_startup()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseSetting("ReportSource", "Unknown"));
        var exception = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.Equal("ReportSource must be Demo or SqlServer.", exception.Message);
    }
}
