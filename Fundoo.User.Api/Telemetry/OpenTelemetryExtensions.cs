using System.Diagnostics;
using System.Diagnostics.Metrics;
using Npgsql;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Fundoo.User.Api.Telemetry;

public static class OpenTelemetryExtensions
{
    public const string ServiceName = "fundoo-user-api";
    public static readonly ActivitySource ActivitySource = new(ServiceName, "1.0.0");
    public static readonly Meter Meter = new(ServiceName, "1.0.0");

    public static readonly Counter<long> UserRegistrationsCounter =
        Meter.CreateCounter<long>("fundoo.users.registrations", description: "Number of user registrations");

    public static readonly Counter<long> UserLoginsCounter =
        Meter.CreateCounter<long>("fundoo.users.logins", description: "Number of successful logins");

    public static readonly Counter<long> UserLoginFailuresCounter =
        Meter.CreateCounter<long>("fundoo.users.login_failures", description: "Number of failed login attempts");

    public static WebApplicationBuilder AddFundooTelemetry(this WebApplicationBuilder builder)
    {
        var otlpEndpoint = ResolveOtlpEndpoint(builder.Configuration);
        var environmentName = builder.Environment.EnvironmentName;

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName: ServiceName, serviceVersion: "1.0.0")
                .AddAttributes(new Dictionary<string, object>
                {
                    ["deployment.environment"] = environmentName,
                    ["service.namespace"] = "fundoo"
                }))
            .WithTracing(tracing => tracing
                .AddSource(ServiceName)
                .AddAspNetCoreInstrumentation(options =>
                {
                    options.RecordException = true;
                    options.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health");
                })
                .AddHttpClientInstrumentation(options => options.RecordException = true)
                .AddNpgsql()
                .AddOtlpExporter(otlp => otlp.Endpoint = new Uri(otlpEndpoint)))
            .WithMetrics(metrics => metrics
                .AddMeter(ServiceName)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddOtlpExporter(otlp => otlp.Endpoint = new Uri(otlpEndpoint)));

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            logging.ParseStateValues = true;
            logging.SetResourceBuilder(ResourceBuilder.CreateDefault()
                .AddService(serviceName: ServiceName, serviceVersion: "1.0.0"));
            logging.AddOtlpExporter(otlp => otlp.Endpoint = new Uri(otlpEndpoint));
        });

        return builder;
    }

    public static string ResolveOtlpEndpoint(IConfiguration configuration)
    {
        var envEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        if (!string.IsNullOrWhiteSpace(envEndpoint)) return envEndpoint.Trim();

        var configured = configuration["OpenTelemetry:OtlpEndpoint"];
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();

        var isK8s = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST"));
        return isK8s ? "http://signoz-otel-collector:4317" : "http://localhost:4317";
    }
}
