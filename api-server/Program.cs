using Npgsql;
using Senzy.Api.Features.Banking;
using Senzy.Api.Features.Health;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Senzy.Api.Common;
using Senzy.Api.Features.Identity;
using Senzy.Api.Features.Profiles;
using Senzy.Api.Features.Activity;
using Senzy.Api.Features.Configuration;
using Senzy.Api.Features.Telemetry;
using Senzy.Api.Features.Ledger;
using Senzy.Api.Features.Payments;
using Senzy.Api.Features.Funding;
using Senzy.Modules.Payments;
using Senzy.Modules.Funding;
using Senzy.Api.Features.Notifications;
using Senzy.Api.Features.Operations;
using Senzy.Api.Features.Reconciliation;
using Senzy.Api.Features.Reporting;
using Senzy.Modules.Ledger;
using Senzy.Modules.Wallets;
using Senzy.Api.Infrastructure.Outbox;
using Senzy.Api.Infrastructure.Persistence;
using Senzy.Api.Infrastructure.RateLimiting;
using Senzy.Infrastructure.Transactions;
using Senzy.Infrastructure.Banking;

var builder = WebApplication.CreateBuilder(args);

var sandboxBankingEnabled = builder.Environment.IsDevelopment()
    && builder.Configuration.GetValue("Features:SandboxBanking", true);

builder.Services.AddOpenApi();
builder.Services.Configure<StubBankingOptions>(builder.Configuration.GetSection("Banking:Stub"));
builder.Services.AddSingleton<IBankingProvider, StubBankingProvider>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = ApiErrors.Customize);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

var connectionString = builder.Configuration.GetConnectionString("Postgres");
var dataSource = NpgsqlDataSource.Create(
    connectionString
        ?? "Host=localhost;Port=5433;Database=senzy;Username=senzy;Password=senzy");
builder.Services.AddSingleton(dataSource);

builder.Services.AddDbContext<SenzyDbContext>(options =>
    options.UseNpgsql(
        dataSource,
        npgsql => npgsql.MigrationsAssembly(typeof(SenzyDbContext).Assembly.GetName().Name)));
builder.Services.AddScoped<ITransactionContext, EfTransactionContext>();

builder.Services.AddIdentityApiEndpoints<ApplicationUser>(options =>
{
  options.User.RequireUniqueEmail = true;
  options.Password.RequiredLength = 8;
  options.Password.RequireDigit = false;
  options.Password.RequireLowercase = false;
  options.Password.RequireUppercase = false;
  options.Password.RequireNonAlphanumeric = false;
  options.Lockout.MaxFailedAccessAttempts = 5;
  options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
}).AddEntityFrameworkStores<SenzyDbContext>();

builder.Services.ConfigureApplicationCookie(options =>
{
  options.Cookie.Name = "senzy.session";
  options.Cookie.HttpOnly = true;
  options.Cookie.SameSite = SameSiteMode.Strict;
  options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
      ? CookieSecurePolicy.SameAsRequest
      : CookieSecurePolicy.Always;
  options.ExpireTimeSpan = TimeSpan.FromHours(8);
  options.Events.OnRedirectToLogin = context =>
  {
    context.Response.StatusCode = 401;
    return Task.CompletedTask;
  };
  options.Events.OnRedirectToAccessDenied = context =>
  {
    context.Response.StatusCode = 403;
    return Task.CompletedTask;
  };
});

builder.Services.Configure<BearerTokenOptions>(IdentityConstants.BearerScheme, options =>
{
  options.BearerTokenExpiration = TimeSpan.FromMinutes(15);
  options.RefreshTokenExpiration = TimeSpan.FromDays(7);
});

builder.Services.AddAntiforgery(options =>
{
  options.HeaderName = "X-CSRF-TOKEN";
  options.Cookie.Name = "senzy.csrf";
  options.Cookie.SameSite = SameSiteMode.Strict;
  options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
      ? CookieSecurePolicy.SameAsRequest
      : CookieSecurePolicy.Always;
});

var protection = builder.Services.AddDataProtection().SetApplicationName("Senzy");
if (builder.Configuration["DataProtection:KeyPath"] is { Length: > 0 } keyPath)
{
  protection.PersistKeysToFileSystem(new DirectoryInfo(keyPath));
}

builder.Services.AddScoped<ISessionValidator, SessionValidator>();
builder.Services.AddScoped<ILedgerPostingStore, LedgerPostingStore>();
builder.Services.AddScoped<LedgerPostingEngine>();
builder.Services.AddScoped<ILedgerPostingService, LedgerPostingService>();
builder.Services.AddScoped<SandboxWalletService>();
builder.Services.AddScoped<PaymentService>();
builder.Services.AddScoped<FundingService>();
builder.Services.AddScoped<WalletPolicy>(services => new WalletPolicy(
    services.GetRequiredService<IWalletPolicyStore>(),
    services.GetRequiredService<TimeProvider>(),
    services.GetRequiredService<WalletPolicyEngine>(),
    builder.Configuration.GetValue("Operations:DailyOutboundLimitMinor", 1_000_000L)));
builder.Services.AddScoped<IWalletPolicyStore, WalletPolicyStore>();
builder.Services.AddScoped<IWalletBalanceReader, WalletBalanceStore>();
builder.Services.AddScoped<IWalletMovementStore, WalletMovementStore>();
builder.Services.AddSingleton<WalletPolicyEngine>();
builder.Services.AddScoped<IWalletPolicy>(services => services.GetRequiredService<WalletPolicy>());
builder.Services.AddScoped<IWalletMovementService, WalletMovementService>();
builder.Services.AddScoped<WalletMovementCoordinator>();
builder.Services.AddScoped<RecipientDirectory>();
builder.Services.AddScoped<IRecipientDirectory>(services =>
    services.GetRequiredService<RecipientDirectory>());
builder.Services.AddScoped<ReconciliationService>();
builder.Services.AddScoped<TransactionHistoryService>();
builder.Services.AddScoped<OutboxDispatcher>();
builder.Services.AddScoped<Senzy.Api.Features.Notifications.NotificationEventHandler>();
builder.Services.AddScoped<IPaymentFailureInjector, NoopPaymentFailureInjector>();
builder.Services.AddScoped<IFundingFailureInjector, NoopFundingFailureInjector>();

var workerRole = builder.Configuration.GetValue("Workers:Role", "all");
var workersEnabled = workerRole.Equals("all", StringComparison.OrdinalIgnoreCase)
    || workerRole.Equals("worker", StringComparison.OrdinalIgnoreCase);

if (workersEnabled)
{
  builder.Services.AddHostedService<OutboxWorker>();
  builder.Services.AddHostedService<FundingWorker>();
  builder.Services.AddHostedService<ReconciliationWorker>();
}

builder.Services.AddAuthorization();

var proxyAddress = builder.Configuration["ReverseProxy:KnownProxy"];
IPAddress? knownProxy = null;
if (!string.IsNullOrWhiteSpace(proxyAddress) && !IPAddress.TryParse(proxyAddress, out knownProxy))
{
  throw new InvalidOperationException("ReverseProxy:KnownProxy must be an IP address.");
}

// Disable the middleware options used by ASPNETCORE_FORWARDEDHEADERS_ENABLED.
builder.Services.PostConfigure<ForwardedHeadersOptions>(options => options.ForwardedHeaders = ForwardedHeaders.None);

var origins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173", "http://localhost:4001", "http://localhost:8081"];

builder.Services.AddCors(options =>
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(origins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials()));

var redisOptions = RedisRequestRateLimiter.Configure(builder.Configuration.GetConnectionString("RateLimitRedis"));
if (redisOptions is not null)
{
  builder.Services.AddSingleton(_ => new RedisRequestRateLimiter(redisOptions, builder.Configuration));
}

builder.Services.AddRateLimiter(options =>
{
  options.AddPolicy("database-reads", _ =>
      RateLimitPartition.GetConcurrencyLimiter(
          "database-reads",
          _ => new ConcurrencyLimiterOptions
          {
            PermitLimit = builder.Configuration.GetValue("Database:ReadConcurrencyLimit", 10),
            QueueLimit = builder.Configuration.GetValue("Database:ReadConcurrencyQueueLimit", 30),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
          }));

  options.AddPolicy("database-writes", _ =>
      RateLimitPartition.GetConcurrencyLimiter(
          "database-writes",
          _ => new ConcurrencyLimiterOptions
          {
            PermitLimit = builder.Configuration.GetValue("Database:WriteConcurrencyLimit", 20),
            QueueLimit = builder.Configuration.GetValue("Database:WriteConcurrencyQueueLimit", 40),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
          }));

  foreach (var policy in new[] { RequestRateLimit.Auth, RequestRateLimit.Telemetry, RequestRateLimit.Payments })
  {
    options.AddPolicy(policy.Name, context => redisOptions is null
        ? policy.LocalPartition(context, builder.Configuration)
        : RateLimitPartition.GetNoLimiter(policy.Name));
  }

  options.OnRejected = async (context, _) =>
      await ApiErrors.Problem(429, "rate_limited", "Too many requests. Try again shortly.")
          .ExecuteAsync(context.HttpContext);
});

var app = builder.Build();

if (args.Contains("--migrate"))
{
  await using var scope = app.Services.CreateAsyncScope();
  await scope.ServiceProvider.GetRequiredService<SenzyDbContext>().Database.MigrateAsync();
  return;
}

if (knownProxy is not null)
{
  var forwarding = new ForwardedHeadersOptions
  {
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    ForwardLimit = 1
  };
  forwarding.KnownIPNetworks.Clear();
  forwarding.KnownProxies.Clear();
  forwarding.KnownProxies.Add(knownProxy.IsIPv4MappedToIPv6 ? knownProxy.MapToIPv4() : knownProxy);
  app.UseWhen(
      context => context.Connection.RemoteIpAddress is not null,
      branch => branch.UseForwardedHeaders(forwarding));
}

app.Use(async (context, next) =>
{
  var traceId = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier;
  context.Response.Headers["X-Correlation-ID"] = traceId;
  context.Response.Headers.CacheControl = "no-store";

  using var scope = app.Logger.BeginScope(new Dictionary<string, object> { ["TraceId"] = traceId });
  var timer = Stopwatch.StartNew();
  await next(context);

  app.Logger.LogInformation(
      "HTTP {Method} {Path} returned {Status} in {ElapsedMs}ms",
      context.Request.Method,
      context.Request.Path,
      context.Response.StatusCode,
      timer.ElapsedMilliseconds);
});

app.UseExceptionHandler(handler => handler.Run(async context =>
{
  var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
  var status = error is BadHttpRequestException
      ? 400
      : error is NpgsqlException
          ? 503
          : 500;

  await ApiErrors.Problem(
          status,
          status == 400 ? "invalid_request" : status == 503 ? "service_unavailable" : "server_error",
          status == 400 ? "The request body is invalid." : "The request could not be completed. Try again.")
      .ExecuteAsync(context);
}));

app.UseStatusCodePages();
app.UseCors();
app.UseAuthentication();

app.Use(async (context, next) =>
{
  if (context.User.Identity?.IsAuthenticated == true)
  {
    if (!await context.RequestServices.GetRequiredService<ISessionValidator>().IsValidAsync(context.User))
    {
      await ApiErrors.Problem(401, "invalid_session", "Your session has expired. Sign in again.")
          .ExecuteAsync(context);
      return;
    }

    var cookie = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
    var isBearer = context.Request.Headers.Authorization.ToString()
        .StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
    var isSafeMethod = context.Request.Method is "GET" or "HEAD" or "OPTIONS";

    if (cookie.Succeeded && !isBearer && !isSafeMethod)
    {
      var origin = context.Request.Headers.Origin.ToString();
      if (origin.Length > 0 && !origins.Contains(origin, StringComparer.OrdinalIgnoreCase))
      {
        await ApiErrors.Problem(403, "origin_denied", "This origin is not allowed.")
            .ExecuteAsync(context);
        return;
      }

      try
      {
        await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
      }
      catch (AntiforgeryValidationException)
      {
        await ApiErrors.Problem(400, "csrf_invalid", "Refresh this page and try again.")
            .ExecuteAsync(context);
        return;
      }
    }
  }

  await next(context);
});

if (app.Services.GetService<RedisRequestRateLimiter>() is { } sharedRateLimits)
{
  app.Use(sharedRateLimits.EnforceAsync);
}

app.UseRateLimiter();
app.UseAuthorization();

app.MapHealthRoutes();
app.MapConfigurationRoutes(sandboxBankingEnabled);
app.MapIdentityRoutes();
app.MapProfileRoutes();
app.MapActivityRoutes();
app.MapTelemetryRoutes();
app.MapPaymentRoutes();
app.MapNotificationRoutes();
app.MapOperationsRoutes();

if (app.Environment.IsDevelopment())
{
  app.MapOpenApi();
}

if (sandboxBankingEnabled)
{
  app.MapBankingRoutes();
  app.MapFundingRoutes();
}

app.Run();

public partial class Program;
