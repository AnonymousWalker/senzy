using System.Security.Cryptography;
using System.Text;
using Senzy.Api.Common;
using StackExchange.Redis;

namespace Senzy.Api.Infrastructure.RateLimiting;

internal sealed class RedisRequestRateLimiter(
    ConfigurationOptions options,
    IConfiguration configuration) : IDisposable
{
  private const int TimeoutMs = 1000;
  private const int WindowMs = 60_000;
  private const int ReadinessKeyTtlMs = 1_000;
  private const string KeyPrefix = "senzy:rate-limit:v1";
  private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(TimeoutMs);

  private const string AcquireScript = """
      local count = tonumber(redis.call('GET', KEYS[1]) or '0')
      if count >= tonumber(ARGV[1]) then
        return 0
      end
      if count == 0 then
        redis.call('SET', KEYS[1], 1, 'PX', ARGV[2])
      else
        redis.call('INCR', KEYS[1])
      end
      return 1
      """;

  private readonly ConnectionMultiplexer connection = ConnectionMultiplexer.Connect(options);

  public static ConfigurationOptions? Configure(string? connectionString)
  {
    if (string.IsNullOrWhiteSpace(connectionString))
    {
      return null;
    }

    var options = ConfigurationOptions.Parse(connectionString);
    options.AbortOnConnectFail = false;
    options.BacklogPolicy = BacklogPolicy.FailFast;
    options.ConnectRetry = 0;
    options.ConnectTimeout = TimeoutMs;
    options.AsyncTimeout = TimeoutMs;
    return options;
  }

  public async Task EnforceAsync(HttpContext context, RequestDelegate next)
  {
    var policy = context.GetEndpoint()?.Metadata.GetMetadata<RequestRateLimit>();
    if (policy?.Partition(context) is { } partition)
    {
      var partitionHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(partition)));
      var key = $"{KeyPrefix}:{policy.Name}:{partitionHash}";

      bool acquired;
      try
      {
        acquired = await TryAcquireAsync(
            key,
            policy.PermitLimit(configuration),
            WindowMs,
            context.RequestAborted);
      }
      catch (Exception error) when (error is RedisException or TimeoutException)
      {
        await ApiErrors.Problem(503, "service_unavailable", "The rate limit store is unavailable.")
            .ExecuteAsync(context);
        return;
      }

      if (!acquired)
      {
        await ApiErrors.Problem(429, "rate_limited", "Too many requests. Try again shortly.")
            .ExecuteAsync(context);
        return;
      }
    }

    await next(context);
  }

  public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
  {
    var key = $"{KeyPrefix}:health:{Guid.NewGuid():N}";
    try
    {
      return await TryAcquireAsync(key, 1, ReadinessKeyTtlMs, cancellationToken);
    }
    catch (Exception error) when (error is RedisException or TimeoutException)
    {
      return false;
    }
  }

  private async Task<bool> TryAcquireAsync(
      RedisKey key,
      int permitLimit,
      int keyTtlMs,
      CancellationToken cancellationToken)
  {
    var result = await connection.GetDatabase()
        .ScriptEvaluateAsync(AcquireScript, [key], [permitLimit, keyTtlMs])
        .WaitAsync(Timeout, cancellationToken);
    return (int)result == 1;
  }

  public void Dispose() => connection.Dispose();
}
