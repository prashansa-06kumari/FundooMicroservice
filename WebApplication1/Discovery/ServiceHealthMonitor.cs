namespace Fundoo.ApiGateway.Discovery;

/// <summary>
/// Periodically refreshes Kubernetes DNS service discovery and checks /health on every discovered instance.
/// Unhealthy instances are automatically excluded by the Load Balancer until they recover.
/// </summary>
public class ServiceHealthMonitor : BackgroundService
{
    private readonly ServiceDiscoveryRegistry _registry;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ServiceHealthMonitor> _logger;

    public ServiceHealthMonitor(
        ServiceDiscoveryRegistry registry,
        IHttpClientFactory httpClientFactory,
        ILogger<ServiceHealthMonitor> logger)
    {
        _registry = registry;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _registry.RefreshDnsAsync(stoppingToken);
                await ProbeAllInstancesAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Service health monitor cycle failed: {Message}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    private async Task ProbeAllInstancesAsync(CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("HealthProbe");
        client.Timeout = TimeSpan.FromSeconds(3);

        var services = _registry.GetAllServices();
        foreach (var (serviceName, instances) in services)
        {
            foreach (var inst in instances)
            {
                try
                {
                    var response = await client.GetAsync($"{inst.Address}/health", ct);
                    var healthy = response.IsSuccessStatusCode;
                    _registry.UpdateHealth(
                        serviceName,
                        inst.Address,
                        healthy,
                        healthy ? $"HTTP {(int)response.StatusCode} OK" : $"HTTP {(int)response.StatusCode}");
                }
                catch (Exception ex)
                {
                    _registry.UpdateHealth(serviceName, inst.Address, false, ex.Message);
                }
            }
        }
    }
}
