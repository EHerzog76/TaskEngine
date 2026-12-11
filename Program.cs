using Elastic.CommonSchema.Serilog;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Context;
using TaskEngine.Auth;
using TaskEngine.Services;
using System.Diagnostics;
using System.Net.Http.Headers;

namespace TaskEngine;

public class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var serviceName = builder.Environment.ApplicationName;
        var serviceVersion = typeof(Program).Assembly
            .GetName()
            .Version?
            .ToString() ?? "unknown";
        
        var isProduction = builder.Environment.IsProduction();

        ConfigureLogging(builder);
        try
        {
            Log.Information("Starting {ServiceName}", serviceName);

            var configuredOtlpEndpoint =
                builder.Configuration["OpenTelemetry:Endpoint"] ?? Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
            var otlpEndpointEnabled = Uri.TryCreate(
                string.IsNullOrWhiteSpace(configuredOtlpEndpoint)
                    ? "http://localhost:4317" : configuredOtlpEndpoint,
                UriKind.Absolute,
                out var parsedOtlpEndpoint)
                ? parsedOtlpEndpoint
                : throw new InvalidOperationException("The OpenTelemetry OTLP endpoint must be a valid absolute URI.");
            var otlpEndpoint = parsedOtlpEndpoint; //.ToString();

            //
            // Graceful shutdown timeout
            //
            builder.Services.Configure<HostOptions>(options =>
            {
                options.ShutdownTimeout = TimeSpan.FromSeconds(60);
            });

            //
            // Kestrel
            //
            string CertDir = Environment.GetEnvironmentVariable("CERT_DIR") ?? "/etc/tls";
            string certPath = Path.Combine(CertDir, "tls.crt");
            string keyPath = Path.Combine(CertDir, "tls.key");
            var tlsCertificateProvider = new TaskEngine.Services.TlsCertificateProvider(certPath, keyPath);

            // Fail fast if the files exist but are corrupt; run HTTP-only if they are absent.
            tlsCertificateProvider.Initialize();

            builder.WebHost.ConfigureKestrel((context, serverOptions) =>
                {
                    // Kestrel Performance & Security Optimizations via Env Vars
                    serverOptions.AddServerHeader = false; // Hide Kestrel fingerprint

                    serverOptions.Limits.MaxConcurrentConnections = 100;
                    if (long.TryParse(Environment.GetEnvironmentVariable("KESTREL_MAX_CONCURRENT_CONNECTIONS"), out var maxConn))
                        serverOptions.Limits.MaxConcurrentConnections = maxConn;

                    serverOptions.Limits.MaxConcurrentUpgradedConnections = 100;
                    if (long.TryParse(Environment.GetEnvironmentVariable("KESTREL_MAX_UPGRADED_CONNECTIONS"), out var maxUpgraded))
                        serverOptions.Limits.MaxConcurrentUpgradedConnections = maxUpgraded;

                    serverOptions.Limits.MaxRequestBodySize = 30 * 1024 * 1024; // Default is ~30MB; tighten for small JSON payloads
                    if (long.TryParse(Environment.GetEnvironmentVariable("KESTREL_MAX_REQUEST_BODY_SIZE"), out var maxBody))
                        serverOptions.Limits.MaxRequestBodySize = maxBody; // Default is ~30MB; tighten for small JSON payloads
                    
                    // Override KESTREL_MAX_REQUEST_BODY_SIZE with MAX_FILE_SIZE_BYTES for clarity in TaskEngine context
                    if (long.TryParse(Environment.GetEnvironmentVariable("MAX_FILE_SIZE_BYTES"), out var maxFileSize))
                        serverOptions.Limits.MaxRequestBodySize = maxFileSize; // Default is ~30MB; tighten for small JSON payloads

                    serverOptions.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(120);
                    if (int.TryParse(Environment.GetEnvironmentVariable("KESTREL_KEEP_ALIVE_SECONDS"), out var keepAlive))
                        serverOptions.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(keepAlive);

                    serverOptions.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
                    if (int.TryParse(Environment.GetEnvironmentVariable("KESTREL_REQUEST_HEADERS_TIMEOUT_SECONDS"), out var headerTimeout))
                        serverOptions.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(headerTimeout);
                    
                    int HttpPort = int.TryParse(Environment.GetEnvironmentVariable("HTTP_PORT"), out var p1) ? p1 : 8080;
                    int HttpsPort = int.TryParse(Environment.GetEnvironmentVariable("HTTPS_PORT"), out var p2) ? p2 : 8443;
                    serverOptions.ListenAnyIP(HttpPort); // HTTP port is always available for health checks and redirects
                    if (tlsCertificateProvider.IsAvailable)
                    {
                        serverOptions.ListenAnyIP(HttpsPort, listenOptions =>
                        {
                            // The selector is the only Kestrel hook that runs per handshake,
                            // which is what allows the provider to swap certificates in place.
                            listenOptions.UseHttps(https =>
                            {
                                https.ServerCertificateSelector = (context, name) =>
                                    tlsCertificateProvider.GetCertificate();
                            });
                        });
                    }
                });

            //
            // Proxy-, Ingress-Support
            //
            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders =
                    ForwardedHeaders.XForwardedFor |
                    ForwardedHeaders.XForwardedProto |
                    ForwardedHeaders.XForwardedHost;

                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
            });

/*
            // OpenTelemetry logging
            //
            builder.Logging.AddOpenTelemetry(options =>
            {
                options.IncludeFormattedMessage = true;
                options.IncludeScopes = true;
                options.ParseStateValues = true;

                options.AddOtlpExporter(otlp =>
                {
                    otlp.Endpoint = otlpEndpoint;
                    otlp.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.Grpc;
                });
            });
*/
            //
            // Dependency Injection (DI) for services
            // Add services to the container.
            //
#region Dependency Injection (DI) for services
            builder.Services.AddOpenTelemetry()
                .ConfigureResource(resource =>
                {
                    resource.AddService(
                        serviceName: serviceName,
                        serviceVersion: serviceVersion);
                })
                .WithTracing(tracerProviderBuilder =>
                {
                    tracerProviderBuilder
                        .AddSource(serviceName)
                        .AddAspNetCoreInstrumentation(options =>
                        {
                            options.RecordException = true;

                            options.Filter = context =>
                                !context.Request.Path.StartsWithSegments("/health");
                        })
                        .AddHttpClientInstrumentation(options =>
                        {
                            options.RecordException = true;
                        });
                    if (isProduction)
                    {
                        tracerProviderBuilder.SetSampler(new TraceIdRatioBasedSampler(0.01));
                    }
                    else
                    {
                        tracerProviderBuilder.SetSampler( new AlwaysOnSampler());
                    }
                    tracerProviderBuilder.AddOtlpExporter(otlpOptions =>
                        {
                            otlpOptions.Endpoint = otlpEndpoint;
                            otlpOptions.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.Grpc;
                        });
                })
                .WithMetrics(metricsBuilder =>
                {
                    metricsBuilder
                        .AddAspNetCoreInstrumentation()
                        .AddHttpClientInstrumentation()
                        .AddRuntimeInstrumentation()
                        .AddOtlpExporter(otlpOptions =>
                        {
                            otlpOptions.Endpoint = otlpEndpoint;
                            otlpOptions.Protocol = OpenTelemetry.Exporter.OtlpExportProtocol.Grpc;
                        });
                });
            builder.Services.AddProblemDetails();
            builder.Services.AddHealthChecks()
                .AddCheck(
                    "self",
                    () => HealthCheckResult.Healthy(),
                    tags: ["live"]);
            //
            // Readiness checks
            //
            // Example:
            //
            // .AddSqlServer(
            //     connectionString,
            //     tags: ["ready"])
            //
            // .AddRedis(
            //     redisConnectionString,
            //     tags: ["ready"])

            builder.Services.AddControllers();
            //if (app.Environment.IsDevelopment()) {
                // Deprecated ???: builder.Services.AddEndpointsApiExplorer();
                // Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
                builder.Services.AddOpenApi();
            //}
            
            // Select Basic or OIDC authentication from the Authorization header.
            var oidcAuthority = builder.Configuration["OIDC_AUTHORITY"];
            var oidcAudience = builder.Configuration["OIDC_AUDIENCE"];
            var oidcSkipTlsVerification = builder.Configuration.GetValue("OIDC_SKIP_TLS_VERFY", false);
            var oidcEnabled = !string.IsNullOrWhiteSpace(oidcAuthority);
            if (oidcEnabled && string.IsNullOrWhiteSpace(oidcAudience))
            {
                throw new InvalidOperationException(
                    "OIDC_AUDIENCE must be configured when OIDC_AUTHORITY is set.");
            }
            if (oidcEnabled && oidcSkipTlsVerification)
            {
                Log.Warning(
                    "OIDC TLS certificate verification is disabled. This setting is insecure and should only be used for testing.");
            }

            var authenticationBuilder = builder.Services
                .AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = "BasicOrBearer";
                    options.DefaultChallengeScheme = "BasicOrBearer";
                })
                .AddPolicyScheme("BasicOrBearer", "Basic or OIDC bearer authentication", options =>
                {
                    options.ForwardDefaultSelector = context =>
                    {
                        var authorization = context.Request.Headers.Authorization.ToString();
                        return AuthenticationHeaderValue.TryParse(authorization, out var header) &&
                               header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) &&
                               oidcEnabled
                            ? JwtBearerDefaults.AuthenticationScheme
                            : "BasicAuthentication";
                    };
                })
                .AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>("BasicAuthentication", _ => { });

            if (oidcEnabled)
            {
                authenticationBuilder.AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.Authority = oidcAuthority;
                    options.Audience = oidcAudience;
                    options.RequireHttpsMetadata = builder.Configuration.GetValue(
                        "OIDC_REQUIRE_HTTPS_METADATA", true);
                    options.MapInboundClaims = false;
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        NameClaimType = "sub",
                        RoleClaimType = builder.Configuration["OIDC_ROLE_CLAIM"] ?? "role"
                    };
                    if (oidcSkipTlsVerification)
                    {
                        options.BackchannelHttpHandler = new HttpClientHandler
                        {
                            ServerCertificateCustomValidationCallback =
                                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
                        };
                    }
                });
            }

            // 2. Register Background Queue & Worker via DI
            builder.Services.AddSingleton<ITaskTracker, InMemoryTaskTracker>();
            builder.Services.AddSingleton<IBackgroundTaskQueue, BackgroundTaskQueue>();
            builder.Services
                .AddOptions<TaskEngineOptions>()
                .Bind(builder.Configuration.GetSection("TaskEngine"))
                .Configure(options =>
                {
                    var configuredMaxConcurrent = builder.Configuration["MAX_CONCURRENT_PROCESSES"];
                    if (configuredMaxConcurrent is not null)
                    {
                        if (!int.TryParse(configuredMaxConcurrent, out var maxConcurrent))
                        {
                            throw new InvalidOperationException(
                                "MAX_CONCURRENT_PROCESSES must be a valid integer.");
                        }

                        options.MaxConcurrentProcesses = maxConcurrent;
                    }
                })
                .Validate(
                    options => options.MaxConcurrentProcesses > 0,
                    "MAX_CONCURRENT_PROCESSES must be greater than zero.")
                .Validate(
                    options => options.MaxRuntime > 0,
                    "TaskEngine:MaxRuntime must be greater than zero.")
                .Validate(options => options.MaxAllowedRuntime >= options.MaxRuntime,
                    "TaskEngine:MaxAllowedRuntime must be greater than or equal to TaskEngine:MaxRuntime.")
                .Validate(
                    options => options.HousekeepingInterval > TimeSpan.Zero,
                    "TaskEngine:HousekeepingInterval must be greater than zero.")
                .Validate(
                    options => options.TaskRetentionPeriod > TimeSpan.Zero,
                    "TaskEngine:TaskRetentionPeriod must be greater than zero.")
                .ValidateOnStart();
            builder.Services.AddSingleton<QueuedProcessWorker>();
            builder.Services.AddSingleton<ITaskProcessController>(
                serviceProvider => serviceProvider.GetRequiredService<QueuedProcessWorker>());
            builder.Services.AddHostedService(
                serviceProvider => serviceProvider.GetRequiredService<QueuedProcessWorker>());
            builder.Services.AddHostedService<TaskHousekeepingService>();
#endregion

            var app = builder.Build();

            //
            // Shutdown state
            //
            var isShuttingDown = false;
            app.Lifetime.ApplicationStarted.Register(() =>
            {
                Log.Information("Application started");
            });
            app.Lifetime.ApplicationStopping.Register(() =>
            {
                isShuttingDown = true;
                Log.Information("Application stopping, readiness probe will fail");
            });
            app.Lifetime.ApplicationStopped.Register(() =>
            {
                Log.Information("Application stopped");
            });

#region Middleware Pipeline
            //
            // Forwarded Headers
            //
            app.UseForwardedHeaders();

            //
            // Correlation ID Middleware
            //
            app.Use(async (context, next) =>
            {
                var correlationId =
                    context.Request.Headers["X-Correlation-ID"]
                        .FirstOrDefault()
                    ?? Guid.NewGuid().ToString("N");

                context.Response.Headers["X-Correlation-ID"] =
                    correlationId;

                using (LogContext.PushProperty(
                        "correlation.id",
                        correlationId))
                {
                    await next();
                }
            });

            //
            // Reject new requests during shutdown
            //
            app.Use(async (context, next) =>
            {
                if (isShuttingDown)
                {
                    context.Response.StatusCode =
                        StatusCodes.Status503ServiceUnavailable;

                    await context.Response.WriteAsJsonAsync(new
                    {
                        Error = "Service is shutting down"
                    });

                    return;
                }

                await next();
            });

            //
            // Request logging
            //
            app.UseSerilogRequestLogging(options =>
            {
                options.EnrichDiagnosticContext =
                    (diagnosticContext, httpContext) =>
                    {
                        diagnosticContext.Set(
                            "trace.id",
                            httpContext.TraceIdentifier);

                        diagnosticContext.Set(
                            "span.id",
                            Activity.Current?.SpanId.ToString());

                        diagnosticContext.Set(
                            "client.ip",
                            httpContext.Connection.RemoteIpAddress?.ToString());

                        diagnosticContext.Set(
                            "url.path",
                            httpContext.Request.Path);

                        diagnosticContext.Set(
                            "http.request.method",
                            httpContext.Request.Method);

                        diagnosticContext.Set(
                            "host.name",
                            httpContext.Request.Host.Value);

                        diagnosticContext.Set(
                            "user_agent.original",
                            httpContext.Request.Headers.UserAgent.ToString());
                    };
            });

            app.UseRouting();
            // Enable Auth Middleware (Order matters!)
            app.UseAuthentication();
            app.UseAuthorization();

            // Configure the HTTP request pipeline.
            //
            // Exception handling
            //
            app.UseExceptionHandler();
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
                app.MapOpenApi();
            }
#endregion

            app.MapControllers();
            //
            // Liveness
            //
            app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
                {
                    Predicate = check => check.Tags.Contains("live")
                    /* Predicate = _ => false // Bypasses all active dependencies to check pure process life */
                });

            //
            // Readiness
            //
            app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
                {
                    Predicate = _ => { return !isShuttingDown; },
                    ResultStatusCodes = {
                        [HealthStatus.Healthy] = StatusCodes.Status200OK,
                        [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
                    }
                });
            //
            // Combined health endpoint
            //
            app.MapHealthChecks("/health");

            //
            // Sample endpoint
            //
            app.MapGet(
                "/api/v1/ping",
                async (
                    ILogger<Program> logger,
                    CancellationToken cancellationToken) =>
                {
                    logger.LogInformation(
                        "Ping endpoint called");

                    await Task.Delay(
                        TimeSpan.FromMilliseconds(10),
                        cancellationToken);

                    return Results.Ok(new
                    {
                        Status = "Healthy",
                        Timestamp = DateTimeOffset.UtcNow
                    });
                });

            await app.RunAsync();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Application terminated unexpectedly");
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    private static void ConfigureLogging(WebApplicationBuilder builder)
    {
        //var elasticUri = Environment.GetEnvironmentVariable("ELASTICSEARCH_URI") ?? "http://localhost:9200";
        //var indexPrefix = Environment.GetEnvironmentVariable("ELASTIC_INDEX_PREFIX") ?? "logs-taskengine";

        Log.Logger = new LoggerConfiguration()
            .ReadFrom.Configuration(builder.Configuration)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("host.name", Environment.MachineName)
            .Enrich.WithThreadId()
            .Enrich.WithProperty("Application", "TaskEngine")
            .Enrich.WithProperty("Environment", Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production")
            .WriteTo.Console(new EcsTextFormatter())
            .CreateLogger();
        // .Enrich.WithProperty("service.name", builder.Environment.ApplicationName)
        /* .WriteTo.Elasticsearch(new ElasticsearchSinkOptions(new Uri(elasticUri))
            {
                AutoRegisterTemplate = true,
                IndexFormat = $"{indexPrefix}-{DateTime.UtcNow:yyyy-MM}"
            })
        */
        builder.Host.UseSerilog();
    }
}