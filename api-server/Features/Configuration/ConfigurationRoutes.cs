namespace Senzy.Api.Features.Configuration;

public sealed record ClientConfiguration(
    bool RegistrationEnabled,
    bool ActivityEnabled,
    bool TelemetryEnabled,
    bool SandboxBankingEnabled);

public static class ConfigurationRoutes
{
  public static bool IsRegistrationEnabled(IConfiguration configuration, IHostEnvironment environment) =>
      environment.IsDevelopment() && configuration.GetValue("Features:Registration", true);

  public static void MapConfigurationRoutes(this WebApplication app, bool sandboxBankingEnabled)
  {
    app.MapGet(
        "/v1/config",
        (IConfiguration config, IHostEnvironment environment) =>
            TypedResults.Ok(new ClientConfiguration(
                IsRegistrationEnabled(config, environment),
                config.GetValue("Features:Activity", true),
                config.GetValue("Features:Telemetry", true),
                sandboxBankingEnabled)))
        .AllowAnonymous()
        .WithName("GetClientConfiguration")
        .WithTags("Configuration");
  }
}
