namespace Fundoo.ApiGateway.Discovery;

public class ServiceInstanceInfo
{
    public string InstanceId { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public bool IsHealthy { get; set; } = true;
    public string Source { get; set; } = "Config";
    public DateTime LastCheckedUtc { get; set; } = DateTime.UtcNow;
    public string? LastHealthMessage { get; set; }
}

public class ServiceRouteDefinition
{
    public string RouteId { get; set; } = string.Empty;
    public string ServiceName { get; set; } = string.Empty;
    public string PathPattern { get; set; } = string.Empty;
    public string? RewritePattern { get; set; }
}

public class RegisterInstanceRequest
{
    public string ServiceName { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
}

public class SetLoadBalancerPolicyRequest
{
    public string Policy { get; set; } = "RoundRobin";
}
