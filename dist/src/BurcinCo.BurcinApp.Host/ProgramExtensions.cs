using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using BurcinCo.BurcinApp.Host.Api;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.FeatureManagement;
using Microsoft.FeatureManagement.FeatureFilters;
using Ruya.AspNetCore.Middleware.AppEnvironmentResponseHeaders;
using Ruya.AspNetCore.Diagnostics.GlobalExceptionHandler;
using Ruya.Diagnostics.DistributedTracing;
using Ruya.Extensions.Configuration;
using Ruya.OpenTelemetry;
using Scalar.AspNetCore;
#if (CacheRedis)
using Ruya.Services.DistributedLock.Redis.Extensions;
using StackExchange.Redis;
#endif

namespace BurcinCo.BurcinApp.Host;

internal static class ProgramExtensions
{
	//! do not change the order of these calls without understanding their dependencies.

	public static IHostApplicationBuilder AddDefaultServices(this IHostApplicationBuilder builder)
	{
		builder.Configuration.AddKubernetesConfiguration();
		builder.Configuration.AddEnvironmentVariablesWithPrefix();

		builder.Services.AddGlobalExceptionHandlerService();

		builder.Services.AddControllers()
			.AddJsonOptions(options =>
			{
				options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
				options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
			});

		builder.Services
			.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
			.AddJwtBearer();
		builder.Services
			.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
			.BindConfiguration("Authentication:Schemes:Bearer")
			.Configure(options => options.MapInboundClaims = false)
			.Validate(
				options => !string.IsNullOrWhiteSpace(options.Authority) ||
					!string.IsNullOrWhiteSpace(options.MetadataAddress),
				"Bearer authentication requires Authority or MetadataAddress deployment configuration.")
			.Validate(
				options => !string.IsNullOrWhiteSpace(options.Audience),
				"Bearer authentication requires Audience deployment configuration.")
			.ValidateOnStart();
		builder.Services.AddAuthorization();

		builder.Services.AddMemoryCache();
#if (!CacheExists)
		builder.Services.AddDistributedMemoryCache();
#endif

#if (CacheSqlServer)
		builder.Services.AddDistributedSqlServerCache(options =>
		{
			options.ConnectionString = builder.Configuration.GetConnectionString(builder.Configuration["DistributedCache:SqlServer:ConnectionStringKey"]);
			options.SchemaName = builder.Configuration["DistributedCache:SqlServer:SchemaName"];
			options.TableName = builder.Configuration["DistributedCache:SqlServer:TableName"];
		});
#endif

#if (CacheRedis)
		builder.Services.AddStackExchangeRedisCache(options =>
		{
			options.Configuration = builder.Configuration.GetConnectionString(builder.Configuration["DistributedCache:Redis:ConnectionStringKey"]);
			options.InstanceName = builder.Configuration["DistributedCache:Redis:InstanceName"];
			options.ConfigurationOptions = ConfigurationOptions.Parse(options.Configuration);
			options.ConfigurationOptions.AbortOnConnectFail = true;
		});
		builder.Services.AddRedisDistributedLock();
#endif

		builder.Services.AddHybridCache();

		builder.Services.AddSingleton(TimeProvider.System);

		builder.Services.AddHttpContextAccessor();
		builder.Services.AddServiceDiscovery();

		builder.Services.AddHttpClient();
		builder.Services.ConfigureHttpClientDefaults(http =>
		{
			http.AddServiceDiscovery();
			//http.AddStandardResilienceHandler();
		});

		builder.ConfigureOpenTelemetry();
		builder.Services.AddDistributedTracingService();

		builder.Services.AddResponseCaching();
		builder.Services.AddResponseCompression(options =>
		{
			options.Providers.Add<ZstandardCompressionProvider>();
			options.Providers.Add<BrotliCompressionProvider>();
			options.Providers.Add<GzipCompressionProvider>();
		});
		builder.Services.AddValidation();

		builder.Services.AddFeatureManagement(builder.Configuration.GetSection(FeatureFlags.ConfigurationSectionName))
			//.AddFeatureFilter<TargetingFilter>()
			.AddFeatureFilter<PercentageFilter>()
			.AddFeatureFilter<TimeWindowFilter>();

		builder.Services.AddAppEnvironmentResponseHeaders();

		builder.Services.AddOpenApi();

		builder.Services.AddHostedService<StartupBackgroundService>();
		builder.Services.AddSingleton<StartupHealthCheck>();
		var rabbitConnectionString = builder.Configuration["ConnectionStrings:RabbitMQConnection"]!;
		builder.Services.AddSingleton(_ => new RabbitMqHealthCheckConnectionProvider(rabbitConnectionString));
		builder.Services.AddResourceMonitoring();
		builder.Services.AddHealthChecks()
						.AddResourceUtilizationHealthCheck()
						.AddApplicationLifecycleHealthCheck()
						.AddCheck<StartupHealthCheck>("Startup", tags: ["startup", "ready"])
#if (EntityFrameworkScaffold)
			.AddSqlServer(
				connectionString: builder.Configuration["ConnectionStrings:MsSqlConnection"]!,
				name: "Microsoft SQL",
				failureStatus: Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy,
				tags: ["services", "ready"])
#endif
#if (CacheSqlServer)
			.AddSqlServer(
				connectionString: builder.Configuration["ConnectionStrings:MsSqlCacheConnection"]!,
				name: "Microsoft SQL (Cache)",
				failureStatus: Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded,
				tags: ["services", "ready"])
#endif
#if (CacheRedis)
			.AddRedis(
				redisConnectionString: builder.Configuration["ConnectionStrings:RedisConnection"]!,
				name: "Redis",
				failureStatus: Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded,
				tags: ["services", "ready"])
#endif
			.AddRabbitMQ(
				factory: static sp => sp.GetRequiredService<RabbitMqHealthCheckConnectionProvider>().GetConnectionAsync(),
				name: "RabbitMQ",
				failureStatus: Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded,
				tags: ["services", "ready"])
			;

		return builder;
	}

	//! do not change the order of these calls without understanding their dependencies.
	public static WebApplication ConfigureDefaultPipeline(this WebApplication app)
	{
		app.UseForwardedHeaders();

		if (app.Environment.IsDevelopment())
		{
			app.UseDeveloperExceptionPage();
		}
		else
		{
			app.UseExceptionHandler();
			app.UseHsts();
			app.UseHttpsRedirection();
		}

		app.UseStatusCodePages();
		app.UseRouting();
		app.UseAuthentication();
		app.UseAuthorization();

		app.UseResponseCaching();
		app.UseResponseCompression();

		// app.UseCors();

		app.MapPrometheusScrapingEndpoint();
		app.MapPingEndpoint();
		app.MapMeEndpoint();

		// Health check endpoints (live/ready/startup triad).
		var liveOptions = new HealthCheckOptions { Predicate = _ => false };
		var readyOptions = new HealthCheckOptions { Predicate = h => h.Tags.Contains("ready") };
		var startupOptions = new HealthCheckOptions { Predicate = h => h.Tags.Contains("startup") };
		var healthGroup = app.MapGroup("").AllowAnonymous();
		healthGroup.MapHealthChecks("/health").ShortCircuit();
		healthGroup.MapHealthChecks("/healthz", readyOptions).ShortCircuit();
		healthGroup.MapHealthChecks("/healthz/ready", readyOptions).ShortCircuit();
		healthGroup.MapHealthChecks("/healthz/live", liveOptions).ShortCircuit();
		healthGroup.MapHealthChecks("/healthz/startup", startupOptions).ShortCircuit();

		app.UseMiddlewareForFeature<AppEnvironmentResponseHeadersMiddleware>(AppEnvironmentResponseHeadersSettings.FeatureFlag);

		if (app.Environment.IsDevelopment())
		{
			app.MapOpenApi();
			app.MapScalarApiReference(options =>
			{
				options.WithDefaultHttpClient(ScalarTarget.CSharp, ScalarClient.HttpClient);
				options.EnabledTargets = [ScalarTarget.CSharp, ScalarTarget.PowerShell];
				options.EnabledClients = [ScalarClient.HttpClient, ScalarClient.WebRequest];
			});
		}

		return app;
	}

	private sealed class RabbitMqHealthCheckConnectionProvider(string connectionString) : IAsyncDisposable
	{
		private readonly System.Threading.SemaphoreSlim _gate = new(1, 1);
		private RabbitMQ.Client.IConnection? _connection;

		public async System.Threading.Tasks.Task<RabbitMQ.Client.IConnection> GetConnectionAsync()
		{
			if (_connection is { IsOpen: true })
			{
				return _connection;
			}

			await _gate.WaitAsync().ConfigureAwait(false);
			try
			{
				if (_connection is { IsOpen: true })
				{
					return _connection;
				}

				if (_connection is not null)
				{
					await _connection.DisposeAsync().ConfigureAwait(false);
					_connection = null;
				}

				var factory = new RabbitMQ.Client.ConnectionFactory
				{
					Uri = new Uri(connectionString),
				};
				_connection = await factory.CreateConnectionAsync().ConfigureAwait(false);
				return _connection;
			}
			finally
			{
				_gate.Release();
			}
		}

		public async System.Threading.Tasks.ValueTask DisposeAsync()
		{
			if (_connection is not null)
			{
				await _connection.DisposeAsync().ConfigureAwait(false);
				_connection = null;
			}

			_gate.Dispose();
		}
	}
}
