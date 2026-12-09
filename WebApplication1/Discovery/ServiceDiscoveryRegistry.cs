using System.Collections.Concurrent;
using System.Net;
using Yarp.ReverseProxy.LoadBalancing;

namespace Fundoo.ApiGateway.Discovery;

/// <summary>
/// Dynamic Service Discovery registry supporting:
/// - Kubernetes DNS (resolving service hostnames to all active Pod IPs)
/// - Configuration-defined endpoints (appsettings.json / environment variables)
/// - Runtime self-registration / deregistration API
/// </summary>
public class ServiceDiscoveryRegistry
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<ServiceDiscoveryRegistry> _logger;
    private readonly ConcurrentDictionary<string, List<ServiceInstanceInfo>> _services = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<string>> _manualInstances = new(StringComparer.OrdinalIgnoreCase);

    public string DiscoveryMode { get; }
    public string LoadBalancingPolicy { get; private set; }

    public static readonly IReadOnlyList<ServiceRouteDefinition> Routes = new[]
    {
        new ServiceRouteDefinition { RouteId = "user-v1-auth-route", ServiceName = "user-service", PathPattern = "/api/v1/auth/{**catch-all}" },
        new ServiceRouteDefinition { RouteId = "user-auth-route", ServiceName = "user-service", PathPattern = "/api/auth/{**catch-all}" },
        new ServiceRouteDefinition { RouteId = "user-route", ServiceName = "user-service", PathPattern = "/api/users/{**catch-all}", RewritePattern = "/api/auth/{**catch-all}" },
        new ServiceRouteDefinition { RouteId = "notes-route", ServiceName = "notes-service", PathPattern = "/api/notes/{**catch-all}" },
        new ServiceRouteDefinition { RouteId = "labels-route", ServiceName = "notes-service", PathPattern = "/api/labels/{**catch-all}" },
        new ServiceRouteDefinition { RouteId = "collaborator-route", ServiceName = "notes-service", PathPattern = "/api/collaborator/{**catch-all}" },
        new ServiceRouteDefinition { RouteId = "collaborator-root-route", ServiceName = "notes-service", PathPattern = "/api/collaborator" },
        new ServiceRouteDefinition { RouteId = "notifications-route", ServiceName = "notification-service", PathPattern = "/api/notifications/{**catch-all}" },
        new ServiceRouteDefinition { RouteId = "swagger-user-route", ServiceName = "user-service", PathPattern = "/swagger-user/{**catch-all}", RewritePattern = "/swagger/{**catch-all}" },
        new ServiceRouteDefinition { RouteId = "swagger-notes-route", ServiceName = "notes-service", PathPattern = "/swagger-notes/{**catch-all}", RewritePattern = "/swagger/{**catch-all}" },
        new ServiceRouteDefinition { RouteId = "swagger-notification-route", ServiceName = "notification-service", PathPattern = "/swagger-notification/{**catch-all}", RewritePattern = "/swagger/{**catch-all}" }
    };

    public event Action? Changed;

    public ServiceDiscoveryRegistry(IConfiguration configuration, ILogger<ServiceDiscoveryRegistry> logger)
    {
        _configuration = configuration;
        _logger = logger;

        var isKubernetes = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"))
            || string.Equals(_configuration["ServiceDiscovery:Mode"], "Kubernetes", StringComparison.OrdinalIgnoreCase);

        DiscoveryMode = isKubernetes ? "Kubernetes-DNS" : "Config-And-Registry";
        LoadBalancingPolicy = NormalizePolicy(_configuration["LoadBalancer:Policy"] ?? LoadBalancingPolicies.RoundRobin);

        InitializeDefaults();
    }

    private void InitializeDefaults()
    {
        var defaults = DiscoveryMode == "Kubernetes-DNS"
            ? new Dictionary<string, string[]>
            {
                ["user-service"] = new[] { "http://user-service:80" },
                ["notes-service"] = new[] { "http://notes-service:80" },
                ["notification-service"] = new[] { "http://notification-service:80" }
            }
            : new Dictionary<string, string[]>
            {
                ["user-service"] = new[] { "http://localhost:5249" },
                ["notes-service"] = new[] { "http://localhost:5023" },
                ["notification-service"] = new[] { "http://localhost:5003" }
            };

        foreach (var (serviceName, defaultUrls) in defaults)
        {
            var configured = _configuration.GetSection($"ServiceDiscovery:Services:{serviceName}:Instances").Get<string[]>();
            var urls = configured is { Length: > 0 } ? configured : defaultUrls;

            var instances = urls
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select((url, idx) => new ServiceInstanceInfo
                {
                    InstanceId = $"{serviceName}-cfg-{idx + 1}",
                    ServiceName = serviceName,
                    Address = url.TrimEnd('/'),
                    IsHealthy = true,
                    Source = DiscoveryMode == "Kubernetes-DNS" ? "KubernetesService" : "Config"
                })
                .ToList();

            _services[serviceName] = instances;
        }
    }

    public async Task RefreshDnsAsync(CancellationToken ct = default)
    {
        if (DiscoveryMode != "Kubernetes-DNS")
        {
            return;
        }

        var changed = false;

        foreach (var serviceName in new[] { "user-service", "notes-service", "notification-service" })
        {
            try
            {
                IPAddress[] addresses = Array.Empty<IPAddress>();
                var sourceLabel = "Kubernetes-DNS";

                try
                {
                    addresses = await Dns.GetHostAddressesAsync($"{serviceName}-headless", ct);
                    if (addresses.Length > 0)
                    {
                        sourceLabel = "Kubernetes-Headless-DNS";
                    }
                }
                catch
                {
                    // Headless service optional; fall back to ClusterIP service DNS
                }

                if (addresses.Length == 0)
                {
                    addresses = await Dns.GetHostAddressesAsync(serviceName, ct);
                }

                var discovered = new List<ServiceInstanceInfo>();

                if (addresses.Length > 0)
                {
                    var port = _configuration.GetValue<int?>($"ServiceDiscovery:Services:{serviceName}:Port") ?? 80;
                    for (var i = 0; i < addresses.Length; i++)
                    {
                        var ip = addresses[i].ToString();
                        var uri = addresses[i].AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                            ? $"http://[{ip}]:{port}"
                            : $"http://{ip}:{port}";

                        discovered.Add(new ServiceInstanceInfo
                        {
                            InstanceId = $"{serviceName}-pod-{i + 1}",
                            ServiceName = serviceName,
                            Address = uri,
                            IsHealthy = true,
                            Source = sourceLabel
                        });
                    }
                }
                else
                {
                    discovered.Add(new ServiceInstanceInfo
                    {
                        InstanceId = $"{serviceName}-svc-1",
                        ServiceName = serviceName,
                        Address = $"http://{serviceName}:80",
                        IsHealthy = true,
                        Source = "KubernetesService"
                    });
                }

                // Append any manually registered instances
                if (_manualInstances.TryGetValue(serviceName, out var manual))
                {
                    foreach (var addr in manual)
                    {
                        if (!discovered.Any(d => string.Equals(d.Address, addr, StringComparison.OrdinalIgnoreCase)))
                        {
                            discovered.Add(new ServiceInstanceInfo
                            {
                                InstanceId = $"{serviceName}-reg-{discovered.Count + 1}",
                                ServiceName = serviceName,
                                Address = addr,
                                IsHealthy = true,
                                Source = "ManualRegistry"
                            });
                        }
                    }
                }

                // Preserve existing health states where address matches
                if (_services.TryGetValue(serviceName, out var existing))
                {
                    foreach (var item in discovered)
                    {
                        var prev = existing.FirstOrDefault(e => string.Equals(e.Address, item.Address, StringComparison.OrdinalIgnoreCase));
                        if (prev != null)
                        {
                            item.IsHealthy = prev.IsHealthy;
                            item.LastCheckedUtc = prev.LastCheckedUtc;
                            item.LastHealthMessage = prev.LastHealthMessage;
                        }
                    }

                    var oldSet = string.Join(",", existing.Select(e => e.Address).OrderBy(x => x));
                    var newSet = string.Join(",", discovered.Select(e => e.Address).OrderBy(x => x));
                    if (oldSet != newSet)
                    {
                        changed = true;
                    }
                }
                else
                {
                    changed = true;
                }

                _services[serviceName] = discovered;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "DNS lookup failed for {ServiceName}, keeping existing endpoints.", serviceName);
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public IReadOnlyDictionary<string, List<ServiceInstanceInfo>> GetAllServices()
    {
        return _services.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Select(v => new ServiceInstanceInfo
            {
                InstanceId = v.InstanceId,
                ServiceName = v.ServiceName,
                Address = v.Address,
                IsHealthy = v.IsHealthy,
                Source = v.Source,
                LastCheckedUtc = v.LastCheckedUtc,
                LastHealthMessage = v.LastHealthMessage
            }).ToList(),
            StringComparer.OrdinalIgnoreCase);
    }

    public void RegisterInstance(string serviceName, string address)
    {
        var normalizedAddress = address.Trim().TrimEnd('/');
        var manualList = _manualInstances.GetOrAdd(serviceName, _ => new List<string>());
        lock (manualList)
        {
            if (!manualList.Contains(normalizedAddress, StringComparer.OrdinalIgnoreCase))
            {
                manualList.Add(normalizedAddress);
            }
        }

        var list = _services.GetOrAdd(serviceName, _ => new List<ServiceInstanceInfo>());
        lock (list)
        {
            if (!list.Any(i => string.Equals(i.Address, normalizedAddress, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(new ServiceInstanceInfo
                {
                    InstanceId = $"{serviceName}-reg-{list.Count + 1}",
                    ServiceName = serviceName,
                    Address = normalizedAddress,
                    IsHealthy = true,
                    Source = "ManualRegistry"
                });
            }
        }

        Changed?.Invoke();
    }

    public bool DeregisterInstance(string serviceName, string address)
    {
        var normalizedAddress = address.Trim().TrimEnd('/');
        if (_manualInstances.TryGetValue(serviceName, out var manualList))
        {
            lock (manualList)
            {
                manualList.RemoveAll(a => string.Equals(a, normalizedAddress, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (_services.TryGetValue(serviceName, out var list))
        {
            int removed;
            lock (list)
            {
                removed = list.RemoveAll(i => string.Equals(i.Address, normalizedAddress, StringComparison.OrdinalIgnoreCase));
            }

            if (removed > 0)
            {
                Changed?.Invoke();
                return true;
            }
        }

        return false;
    }

    public void UpdateHealth(string serviceName, string address, bool isHealthy, string? message)
    {
        if (!_services.TryGetValue(serviceName, out var list)) return;

        var changed = false;
        lock (list)
        {
            var instance = list.FirstOrDefault(i => string.Equals(i.Address, address, StringComparison.OrdinalIgnoreCase));
            if (instance != null)
            {
                if (instance.IsHealthy != isHealthy)
                {
                    changed = true;
                }
                instance.IsHealthy = isHealthy;
                instance.LastCheckedUtc = DateTime.UtcNow;
                instance.LastHealthMessage = message;
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    public bool SetLoadBalancingPolicy(string policy)
    {
        var normalized = NormalizePolicy(policy);
        if (normalized == null) return false;

        LoadBalancingPolicy = normalized;
        Changed?.Invoke();
        return true;
    }

    private static string NormalizePolicy(string policy)
    {
        return policy.Trim().ToLowerInvariant() switch
        {
            "roundrobin" => LoadBalancingPolicies.RoundRobin,
            "leastrequests" => LoadBalancingPolicies.LeastRequests,
            "poweroftwochoices" => LoadBalancingPolicies.PowerOfTwoChoices,
            "random" => LoadBalancingPolicies.Random,
            "firstalphabetical" => LoadBalancingPolicies.FirstAlphabetical,
            _ => LoadBalancingPolicies.RoundRobin
        };
    }

    public void NotifyChanged() => Changed?.Invoke();
}
