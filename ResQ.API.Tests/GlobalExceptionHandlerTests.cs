using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ResQ.API.Shared.Infrastructure.Interfaces.ASP.Configuration;
using Xunit;

namespace ResQ.API.Tests;

public sealed class GlobalExceptionHandlerTests
{
    public static TheoryData<string, HttpStatusCode> Failures => new()
    {
        { "concurrency", HttpStatusCode.Conflict },
        { "unexpected", HttpStatusCode.InternalServerError }
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task UnhandledExceptionsReturnJsonWithCorsHeaders(string failure, HttpStatusCode expected)
    {
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddCors(options => options.AddPolicy("AllowAllPolicy",
                        policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
                    services.AddProblemDetails();
                    services.AddExceptionHandler<GlobalExceptionHandler>();
                })
                // Same order as Program.cs
                .Configure(app =>
                {
                    app.UseExceptionHandler();
                    app.UseCors("AllowAllPolicy");
                    app.UseRouting();
                    app.UseEndpoints(endpoints => endpoints.MapPost("/fail/{kind}", context =>
                        (string?)context.Request.RouteValues["kind"] == "concurrency"
                            ? throw new DbUpdateConcurrencyException("db internals: table incident_human_actions")
                            : throw new InvalidCastException("secret stack detail")));
                }))
            .StartAsync();

        var request = new HttpRequestMessage(HttpMethod.Post, $"/fail/{failure}");
        request.Headers.Add("Origin", "https://resq-frontend.example.test");
        var response = await host.GetTestClient().SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("*", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("message").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("traceId").GetString()));
        Assert.DoesNotContain("incident_human_actions", body);
        Assert.DoesNotContain("secret stack detail", body);
    }
}
