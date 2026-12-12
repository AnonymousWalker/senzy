using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Senzy.Api.Common;

internal sealed class RequestRateLimit(
    string name,
    int defaultPermitLimit,
    Func<HttpContext, string?> partition,
    string? permitLimitKey = null)
{
  public static readonly RequestRateLimit Auth = new(
      "auth",
      30,
      context =>
      {
        var address = context.Connection.RemoteIpAddress;
        return (address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address)?.ToString() ?? "unknown";
      },
      "RateLimits:AuthPermitLimit");

  public static readonly RequestRateLimit Payments = new(
      "payments",
      60,
      ActorPartition,
      "RateLimits:PaymentsPermitLimit");

  public static readonly RequestRateLimit Telemetry = new("telemetry", 60, ActorPartition);

  public string Name => name;
  public string? Partition(HttpContext context) => partition(context);

  public int PermitLimit(IConfiguration configuration) =>
      permitLimitKey is null ? defaultPermitLimit : configuration.GetValue(permitLimitKey, defaultPermitLimit);

  public RateLimitPartition<string> LocalPartition(HttpContext context, IConfiguration configuration) =>
      RateLimitPartition.GetFixedWindowLimiter(
          (this == Telemetry ? context.User.Identity?.Name : Partition(context)) ?? "unknown",
          _ => new FixedWindowRateLimiterOptions
          {
            PermitLimit = PermitLimit(configuration),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
          });

  private static string? ActorPartition(HttpContext context) =>
      context.User.Identity?.IsAuthenticated == true
          ? context.User.FindFirstValue(ClaimTypes.NameIdentifier)
          : null;
}

internal static class RequestRateLimitMetadata
{
  public static TBuilder RequireRequestRateLimit<TBuilder>(this TBuilder builder, RequestRateLimit limit)
      where TBuilder : IEndpointConventionBuilder =>
      builder.WithMetadata(limit)
          .RequireRateLimiting(limit.Name)
          .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
}
