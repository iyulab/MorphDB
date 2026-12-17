using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.OpenApi;
using MorphDB.Core.Abstractions;
using MorphDB.Core.Security;
using MorphDB.Mcp;
using MorphDB.Npgsql;
using MorphDB.Npgsql.Security;
using MorphDB.Service;
using MorphDB.Service.Extensions;
using MorphDB.Service.GraphQL;
using MorphDB.Service.Health;
using MorphDB.Service.Infrastructure;
using MorphDB.Service.Mcp;
using MorphDB.Service.Middleware;
using MorphDB.Service.OData;
using MorphDB.Service.RateLimiting;
using MorphDB.Service.Realtime;
using MorphDB.Service.Security;
using MorphDB.Service.Services;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;

// The container HEALTHCHECK invokes this. It returns before any host is built, so probing costs a
// CLR start and nothing else.
if (args is [HealthProbe.Argument])
{
    return await HealthProbe.RunAsync().ConfigureAwait(false);
}

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

try
{
    Log.Information("Starting MorphDB Service");

    var builder = WebApplication.CreateBuilder(args);

    // Configure Serilog
    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        // The one console sink. appsettings.json used to declare a second one, so every line was written twice.
        .WriteTo.Console(
            outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}",
            formatProvider: CultureInfo.InvariantCulture));

    // Add MorphDB services
    var connectionString = builder.Configuration.GetConnectionString("MorphDB")
        ?? throw new InvalidOperationException("Connection string 'MorphDB' not found.");

    RemovedSettings.EnsureAbsent(builder.Configuration);

    builder.Services.AddMorphDbNpgsql(connectionString, options =>
    {
        options.RedisConnectionString = builder.Configuration.GetConnectionString("Redis");
        // The metadata listener keeps the definition cache current, which is what lets a connection keep
        // its statements prepared: a read is then not planned again on every request.
        options.ConnectionPoolOptions.MaxAutoPrepare = 20;
    });

    // Add CORS for development (allows Electron dev server and other local clients)
    builder.Services.AddCors(options =>
    {
        options.AddPolicy("Development", policy =>
        {
            policy.SetIsOriginAllowed(origin =>
                    new Uri(origin).Host == "localhost" ||
                    new Uri(origin).Host == "127.0.0.1")
                .AllowAnyMethod()
                .AllowAnyHeader()
                .AllowCredentials();
        });
    });

    // Add API services
    builder.Services.AddControllers()
        // Model-binding failures answer the standard envelope, not ProblemDetails (one error shape).
        .ConfigureApiBehaviorOptions(options =>
        {
            options.InvalidModelStateResponseFactory = MorphDB.Service.ErrorHandling.StrictRequestBinding.InvalidModelStateResponse;
        })
        .AddJsonOptions(options =>
        {
            // Fail-loud request envelopes: an unmapped JSON member on an API model is a 400, never a
            // silent drop (see StrictRequestBinding).
            options.JsonSerializerOptions.TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver
            {
                Modifiers = { MorphDB.Service.ErrorHandling.StrictRequestBinding.DisallowUnmappedMembers },
            };
        });

    // One authority for what an escaped exception becomes on the wire. Without it, anything a
    // controller's catch chain does not name is a framework-default 500 with an empty body.
    builder.Services.AddExceptionHandler<MorphDB.Service.ErrorHandling.GlobalExceptionHandler>();
    builder.Services.AddProblemDetails();
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(options =>
    {
        options.SwaggerDoc("v1", new()
        {
            Title = "MorphDB API",
            Version = "v1",
            Description = "Dynamic schema database service API"
        });

        // Two cross-cutting headers, and they answer different questions. The project scope says
        // which schemas a request means; the secret says whether the caller may have them. The
        // second is only required when a deployment has injected a master secret -- with none
        // injected the service authenticates nothing, which is the default shape.
        options.AddSecurityDefinition("ProjectId", new OpenApiSecurityScheme
        {
            Description = "The project a request is scoped to. A schema namespace, not a trust boundary.",
            Name = "X-Project-Id",
            In = ParameterLocation.Header,
            Type = SecuritySchemeType.ApiKey
        });

        options.AddSecurityDefinition("Secret", new OpenApiSecurityScheme
        {
            Description =
                "A connection secret, when one is required. Required on every endpoint except the " +
                "health and metrics probes if Security__MasterSecret is injected; ignored otherwise.",
            Scheme = "bearer",
            Type = SecuritySchemeType.Http
        });

        options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("ProjectId", document)] = [],
            [new OpenApiSecuritySchemeReference("Secret", document)] = []
        });
    });

    // Add HTTP context accessor for project context
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddScoped<IProjectContextAccessor, HttpProjectContextAccessor>();

    // Add OData services for dynamic EDM model generation
    builder.Services.AddSingleton<IEdmModelProvider>(sp =>
        new CachingEdmModelProvider(
            sp.GetRequiredService<IServiceScopeFactory>(),
            TimeSpan.FromMinutes(5)));
    builder.Services.AddScoped<ODataQueryHandler>();

    // Add GraphQL (HotChocolate) with dynamic MorphDB types
    builder.Services
        .AddGraphQLServer()
        .AddMorphDbTypes()
        .AddHttpRequestInterceptor(ProjectExistence.RequireAsync)
        .AddErrorFilter(services => new MorphDB.Service.GraphQL.CallerErrorFilter(
            services.GetRootServiceProvider().GetRequiredService<ILoggerFactory>().CreateLogger<MorphDB.Service.GraphQL.CallerErrorFilter>()))
        .ModifyRequestOptions(opt => opt.IncludeExceptionDetails = builder.Environment.IsDevelopment());

    // Add real-time services (SignalR + PostgreSQL LISTEN/NOTIFY)
    builder.Services.AddMorphDbRealtime();

    // Where webhooks may deliver (Webhooks__AllowedHosts); empty allows any host.
    builder.Services.Configure<WebhookDestinationOptions>(builder.Configuration.GetSection(WebhookDestinationOptions.SectionName));

    // Add webhook delivery services
    builder.Services.AddWebhookDelivery(options =>
    {
        options.PollingInterval = TimeSpan.FromSeconds(5);
        options.MaxRetries = 5;
        options.HttpTimeout = TimeSpan.FromSeconds(30);
    });

    // Add bulk job processor for background import/export processing
    builder.Services.AddBulkJobProcessor(options =>
    {
        options.PollingInterval = TimeSpan.FromSeconds(5);
        options.BatchSize = 5;
    });

    // Connection secrets. The master secret arrives the way POSTGRES_PASSWORD does — from the
    // deployment, before anything can ask for it (Security__MasterSecret) — so the authority to
    // issue credentials never originates inside the API. Its presence is also the switch: with
    // nothing injected the service authenticates nothing, exactly as it did before secrets existed.
    var secretOptions = builder.Configuration.GetSection(SecretOptions.SectionName).Get<SecretOptions>()
        ?? new SecretOptions();
    builder.Services.AddSingleton(secretOptions);

    // People's access tokens, from the issuer the deployment trusts (Security__Tokens__Issuer). The
    // framework's JWT bearer handler checks them; CredentialAuthenticationMiddleware decides when to
    // ask it. Accepting tokens while nothing is enforced would let an anonymous request do anything a
    // token holder could, so that combination is refused here rather than advertised.
    var tokenOptions = builder.Configuration.GetSection(TokenOptions.SectionName).Get<TokenOptions>()
        ?? new TokenOptions();
    if (tokenOptions.IsEnabled && !secretOptions.IsEnforced)
    {
        throw new InvalidOperationException(
            "Security:Tokens:Issuer is set but Security:MasterSecret is not. Tokens are accepted only while " +
            "the service enforces credentials; inject a master secret as well.");
    }

    if (tokenOptions.IsEnabled && string.IsNullOrWhiteSpace(tokenOptions.Audience))
    {
        throw new InvalidOperationException(
            "Security:Tokens:Audience is required when Security:Tokens:Issuer is set.");
    }

    builder.Services.AddSingleton(tokenOptions);

    // The read-only MCP door: off unless MorphDB__Mcp__Enabled, and never on a service that enforces no credential.
    builder.Services.AddMorphDbMcp(builder.Configuration, authenticationEnforced: secretOptions.IsEnforced);
    builder.Services.AddScoped<IMorphReadPort, ServiceReadPort>();
    // AddAuthentication() registers ASP.NET Core Data Protection unconditionally, and the framework then creates
    // a key ring at start-up -- in a container that is a key file under the user profile plus a warning on every
    // start that the keys may not outlive the container. Nothing here protects data with it: the only scheme is
    // JWT bearer (validates, never encrypts), and the service has no cookie authentication, antiforgery, or
    // session affinity. So say so: a key ring held in memory writes nothing and warns about nothing. If a feature
    // that protects data is ever added, replace this with a persisted, shared key ring -- replicas that each
    // made their own keys could not read each other's protected values.
    // The key ring is built at start-up regardless of the provider a caller resolves, so the repository holding its
    // keys is what has to be in memory -- replacing only the provider leaves the start-up key file and warning.
    builder.Services.AddDataProtection();
    builder.Services.AddOptions<KeyManagementOptions>()
        .Configure(options =>
        {
            options.XmlRepository = new InMemoryXmlRepository();
            options.XmlEncryptor = new NullXmlEncryptor(); // in memory, so "unencrypted at rest" has no rest to be at
        });
    builder.Services.AddAuthentication()
        .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, jwt =>
        {
            jwt.Authority = tokenOptions.Issuer;
            jwt.Audience = tokenOptions.Audience;
            jwt.MetadataAddress = tokenOptions.MetadataAddress ?? string.Empty;
            jwt.RequireHttpsMetadata = tokenOptions.RequireHttpsMetadata;
            jwt.MapInboundClaims = false;
            jwt.TokenValidationParameters.ValidIssuer = tokenOptions.Issuer;
            jwt.TokenValidationParameters.ValidateIssuer = true;
            jwt.TokenValidationParameters.ValidateAudience = true;
            jwt.TokenValidationParameters.ValidateLifetime = true;
            jwt.TokenValidationParameters.RequireExpirationTime = true;
            // For clocks that differ. The library's default would take a token for five minutes past its expiry.
            jwt.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(1);
            jwt.TokenValidationParameters.RoleClaimType = tokenOptions.RoleClaim;
        });
    builder.Services.AddSingleton<ISecretService, SecretService>();
    builder.Services.AddSingleton<ProjectAccess>();

    // Add rate limiting
    builder.Services.Configure<RateLimitConfig>(builder.Configuration.GetSection("RateLimiting"));
    builder.Services.AddSingleton<IRateLimiter, MemoryRateLimiter>();

    // Trusted reverse proxy allowlist for X-Forwarded-For/-Proto. Unconfigured (default) means
    // the headers are never consulted — see TrustedProxyOptions for the fail-safe contract.
    builder.Services.Configure<TrustedProxyOptions>(builder.Configuration.GetSection("TrustedProxies"));

    // Apply each project's audit retention window. Keeping the audit table within its declared
    // size is this server's obligation — the caller has no path to that table.
    var auditRetentionOptions = new AuditRetentionOptions();
    builder.Configuration.GetSection("AuditRetention").Bind(auditRetentionOptions);
    builder.Services.AddSingleton(auditRetentionOptions);
    builder.Services.AddHostedService<AuditRetentionService>();
    builder.Services.AddHostedService<MetadataChangeListener>(); // keeps cached table definitions current

    // Add graceful shutdown with request draining (Phase 24: Production Hardening)
    builder.Services.Configure<GracefulShutdownOptions>(builder.Configuration.GetSection("GracefulShutdown"));
    builder.Services.AddSingleton<GracefulShutdownService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<GracefulShutdownService>());

    // Health checks with dependencies.
    // Redis is optional — the schema cache only registers when a connection string is configured
    // (see AddMorphDbNpgsql), so probing a default localhost endpoint would report the service
    // unhealthy for a dependency it is not using, and every probe would block on the connect timeout.
    // It is also a cache: when it is configured but down, reads fall back to the database, so it is
    // not part of readiness.
    var redisConnectionString = builder.Configuration.GetConnectionString("Redis");
    // Both checks read the connection the service itself holds (the connection factory over its
    // NpgsqlDataSource, the Redis multiplexer) rather than a connection string of their own, so a
    // probe can never report on a database or cache other than the one the service is using.
    var healthChecks = builder.Services.AddHealthChecks()
        .AddCheck<PostgresHealthCheck>("postgresql", tags: ["db", "ready"]);

    if (!string.IsNullOrWhiteSpace(redisConnectionString))
    {
        healthChecks.AddCheck<RedisHealthCheck>("redis", tags: ["cache"]);
    }

    // OpenTelemetry configuration
    var serviceName = "MorphDB.Service";
    var serviceVersion = typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.0.0";

    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource
            .AddService(serviceName: serviceName, serviceVersion: serviceVersion)
            .AddAttributes(new Dictionary<string, object>
            {
                ["deployment.environment"] = builder.Environment.EnvironmentName.ToLowerInvariant()
            }))
        .WithTracing(tracing => tracing
            .AddAspNetCoreInstrumentation(options =>
            {
                options.RecordException = true;
                options.Filter = httpContext =>
                {
                    // Don't trace health check endpoints
                    var path = httpContext.Request.Path.Value ?? "";
                    return !path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) &&
                           !path.StartsWith("/metrics", StringComparison.OrdinalIgnoreCase);
                };
            })
            .AddHttpClientInstrumentation()
            .AddOtlpExporter())
        .WithMetrics(metrics => metrics
            .AddMeter(MorphDB.Npgsql.Audit.AuditMetrics.MeterName)
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddRuntimeInstrumentation()
            .AddPrometheusExporter());

    var app = builder.Build();

    if (!secretOptions.IsEnforced)
    {
        OpenServiceLog.Open(app.Logger);
    }

    // Ensure global morphdb schema exists (replaces init.sql for embedded mode)
    await app.Services.EnsureMorphDbSchemaAsync();

    // Configure the HTTP request pipeline
    // The request log sits outside the exception handler, so it records the status the client
    // received. Inside it, every error the handler turns into a 4xx passed it as an exception and was
    // logged as a 500 at Error level, stack and all — counting client mistakes as server failures and
    // hiding the real ones among them.
    app.UseSerilogRequestLogging(options => options.GetLevel = RequestLogLevel.For);
    app.UseExceptionHandler();
    app.UseRequestTracking(); // Graceful shutdown request tracking (Phase 24)

    if (app.Environment.IsDevelopment())
    {
        app.UseCors("Development"); // Enable CORS for development
    }

    // Resolves X-Forwarded-Proto too, so it belongs before HTTPS redirection; resolves
    // X-Forwarded-For, so it must run before anything reads RemoteIpAddress (rate limiting,
    // audit logging). A no-op with no trusted proxies configured (TrustedProxyOptions).
    app.UseConfiguredForwardedHeaders();
    app.UseHttpsRedirection();
    app.UseWebSockets(); // The real-time hub's WebSocket transport (SignalR)
    app.UseSecurityContext();
    app.UseCredentialAuthentication(); // Secrets when one is injected, tokens when an issuer is set; before
                                       // rate limiting and audit logging so a denial is still counted and recorded

    // The OpenAPI document is the service's machine-readable contract; a deployed image serves it
    // like any other read-only surface. Gating it behind Development made the deployed contract a
    // 404 while the code carried it all along. It sits after authentication on purpose: registered
    // ahead of it, these routes answered without a secret while the exemption list (health and
    // metrics only) claimed to be the whole unauthenticated surface.
    app.UseSwagger();
    app.UseSwaggerUI();

    app.UseRateLimiting(); // Rate limiting after auth
    app.UseAuditLogging(); // Audit logging captures all requests including rate-limited ones

    app.MapControllers();
    app.MapMorphDbMcp(); // maps nothing while the door is off
    app.MapGraphQL().WithOptions(options =>
        options.Tool.Enable = app.Environment.IsDevelopment());

    // Health check endpoints
    app.MapHealthChecks("/health", new HealthCheckOptions
    {
        ResponseWriter = HealthReportJson.WriteAsync
    });
    app.MapHealthChecks("/health/live", new HealthCheckOptions
    {
        Predicate = _ => false, // No dependency checks for liveness
        ResponseWriter = HealthReportJson.WriteAsync
    });
    app.MapHealthChecks("/health/ready", new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("ready"),
        ResponseWriter = HealthReportJson.WriteAsync
    });

    // Prometheus metrics endpoint
    app.MapPrometheusScrapingEndpoint("/metrics");

    app.MapMorphHub(); // SignalR hub at /hubs/morph

    // The posture line for a service that enforces nothing is OpenServiceLog.Open, said once above and
    // only while no master secret is injected. A second, unconditional line here told a service that
    // did enforce a credential that it served every caller.

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");

    // Exit non-zero, or the container reports a clean shutdown after a fatal start-up failure and
    // `restart: on-failure` never fires.
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

return 0;

// Needed for WebApplicationFactory in integration tests
public partial class Program { }
