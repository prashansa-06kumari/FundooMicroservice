using Fundoo.ApiGateway.Discovery;
using Fundoo.ApiGateway.Telemetry;
using Microsoft.AspNetCore.Mvc;
using Ocelot.DependencyInjection;
using Ocelot.Middleware;
using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);

// OpenTelemetry (Traces, Metrics, Logs -> SigNoz / OTLP)
builder.AddFundooTelemetry();

builder.Configuration.AddJsonFile("ocelot.json", optional: true, reloadOnChange: true);

builder.Services.AddHttpClient("HealthProbe");

// Service Discovery & Dynamic Load Balancer Registry
builder.Services.AddSingleton<ServiceDiscoveryRegistry>();
builder.Services.AddSingleton<IProxyConfigProvider, DynamicProxyConfigProvider>();
builder.Services.AddHostedService<ServiceHealthMonitor>();

// YARP Reverse Proxy backed by Dynamic Service Discovery & Load Balancing
builder.Services.AddReverseProxy();

// Ocelot fallback for any additional gateway routes (e.g. Swagger Hub in Kubernetes)
builder.Services.AddOcelot(builder.Configuration);

var app = builder.Build();

app.MapGet("/health", (ServiceDiscoveryRegistry registry) => Results.Ok(new
{
    status = "Healthy",
    service = "Fundoo API Gateway",
    discoveryMode = registry.DiscoveryMode,
    loadBalancerPolicy = registry.LoadBalancingPolicy,
    otlpEndpoint = OpenTelemetryExtensions.ResolveOtlpEndpoint(app.Configuration),
    services = registry.GetAllServices().ToDictionary(
        kv => kv.Key,
        kv => new
        {
            totalInstances = kv.Value.Count,
            healthyInstances = kv.Value.Count(i => i.IsHealthy),
            instances = kv.Value.Select(i => new { i.InstanceId, i.Address, i.IsHealthy, i.Source })
        })
}));

app.MapGet("/gateway/discovery", (ServiceDiscoveryRegistry registry) => Results.Ok(new
{
    discoveryMode = registry.DiscoveryMode,
    loadBalancerPolicy = registry.LoadBalancingPolicy,
    services = registry.GetAllServices()
}));

app.MapPost("/gateway/discovery/refresh", async (ServiceDiscoveryRegistry registry, CancellationToken ct) =>
{
    await registry.RefreshDnsAsync(ct);
    return Results.Ok(new
    {
        message = "Service discovery refreshed.",
        discoveryMode = registry.DiscoveryMode,
        services = registry.GetAllServices()
    });
});

app.MapPost("/gateway/discovery/register", ([FromBody] RegisterInstanceRequest request, ServiceDiscoveryRegistry registry) =>
{
    if (string.IsNullOrWhiteSpace(request.ServiceName) || string.IsNullOrWhiteSpace(request.Address))
    {
        return Results.BadRequest(new { message = "ServiceName and Address are required." });
    }

    registry.RegisterInstance(request.ServiceName, request.Address);
    return Results.Ok(new
    {
        message = $"Registered '{request.Address}' for service '{request.ServiceName}'.",
        services = registry.GetAllServices()
    });
});

app.MapDelete("/gateway/discovery/deregister", ([FromQuery] string serviceName, [FromQuery] string address, ServiceDiscoveryRegistry registry) =>
{
    var removed = registry.DeregisterInstance(serviceName, address);
    return removed
        ? Results.Ok(new { message = $"Deregistered '{address}' from '{serviceName}'." })
        : Results.NotFound(new { message = "Instance not found." });
});

app.MapGet("/gateway/loadbalancer", (ServiceDiscoveryRegistry registry) => Results.Ok(new
{
    activePolicy = registry.LoadBalancingPolicy,
    supportedPolicies = new[] { "RoundRobin", "LeastRequests", "PowerOfTwoChoices", "Random", "FirstAlphabetical" },
    clusters = registry.GetAllServices().ToDictionary(
        kv => kv.Key,
        kv => kv.Value.Select(i => new { i.InstanceId, i.Address, i.IsHealthy, i.LastCheckedUtc, i.LastHealthMessage }))
}));

app.MapPost("/gateway/loadbalancer/policy", ([FromBody] SetLoadBalancerPolicyRequest request, ServiceDiscoveryRegistry registry) =>
{
    registry.SetLoadBalancingPolicy(request.Policy);
    return Results.Ok(new
    {
        message = $"Load balancer policy updated to '{registry.LoadBalancingPolicy}'.",
        activePolicy = registry.LoadBalancingPolicy
    });
});

app.MapReverseProxy();

await app.UseOcelot();

app.Run();
