using Microsoft.Extensions.Primitives;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;

namespace Fundoo.ApiGateway.Discovery;

/// <summary>
/// Dynamically feeds YARP routes and load-balanced cluster destinations
/// from ServiceDiscoveryRegistry, automatically updating whenever endpoints or health states change.
/// </summary>
public class DynamicProxyConfigProvider : IProxyConfigProvider, IDisposable
{
    private readonly ServiceDiscoveryRegistry _registry;
    private volatile DynamicProxyConfig _config;

    public DynamicProxyConfigProvider(ServiceDiscoveryRegistry registry)
    {
        _registry = registry;
        _config = BuildConfig();
        _registry.Changed += OnRegistryChanged;
    }

    public IProxyConfig GetConfig() => _config;

    private void OnRegistryChanged()
    {
        var oldConfig = _config;
        _config = BuildConfig();
        oldConfig.SignalChange();
    }

    private DynamicProxyConfig BuildConfig()
    {
        var routes = ServiceDiscoveryRegistry.Routes.Select(r =>
        {
            var transforms = new List<IReadOnlyDictionary<string, string>>
            {
                new Dictionary<string, string>
                {
                    ["ResponseHeader"] = "X-Gateway-Service",
                    ["Append"] = r.ServiceName,
                    ["When"] = "Always"
                },
                new Dictionary<string, string>
                {
                    ["ResponseHeader"] = "X-LoadBalancer-Policy",
                    ["Append"] = _registry.LoadBalancingPolicy,
                    ["When"] = "Always"
                }
            };

            if (!string.IsNullOrWhiteSpace(r.RewritePattern))
            {
                transforms.Add(new Dictionary<string, string>
                {
                    ["PathPattern"] = r.RewritePattern
                });
            }

            return new RouteConfig
            {
                RouteId = r.RouteId,
                ClusterId = r.ServiceName,
                Match = new RouteMatch { Path = r.PathPattern },
                Transforms = transforms
            };
        }).ToList();

        var services = _registry.GetAllServices();
        var clusters = services.Select(kv =>
        {
            var healthy = kv.Value.Where(i => i.IsHealthy).ToList();
            // Fallback to all instances if all health checks fail so traffic isn't blackholed during startup
            var active = healthy.Count > 0 ? healthy : kv.Value;

            var destinations = active.ToDictionary(
                inst => inst.InstanceId,
                inst => new DestinationConfig { Address = inst.Address });

            return new ClusterConfig
            {
                ClusterId = kv.Key,
                LoadBalancingPolicy = _registry.LoadBalancingPolicy,
                HttpRequest = new ForwarderRequestConfig
                {
                    ActivityTimeout = TimeSpan.FromSeconds(30)
                },
                Destinations = destinations
            };
        }).ToList();

        return new DynamicProxyConfig(routes, clusters);
    }

    public void Dispose()
    {
        _registry.Changed -= OnRegistryChanged;
    }

    private sealed class DynamicProxyConfig : IProxyConfig
    {
        private readonly CancellationTokenSource _cts = new();

        public DynamicProxyConfig(IReadOnlyList<RouteConfig> routes, IReadOnlyList<ClusterConfig> clusters)
        {
            Routes = routes;
            Clusters = clusters;
            ChangeToken = new CancellationChangeToken(_cts.Token);
        }

        public IReadOnlyList<RouteConfig> Routes { get; }
        public IReadOnlyList<ClusterConfig> Clusters { get; }
        public IChangeToken ChangeToken { get; }

        public void SignalChange() => _cts.Cancel();
    }
}
