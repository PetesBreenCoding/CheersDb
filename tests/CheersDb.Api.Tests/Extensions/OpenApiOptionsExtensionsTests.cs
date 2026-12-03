using CheersDb.Api.Controllers;
using CheersDb.Api.Extensions;
using CheersDb.Api.Http;
using CheersDb.Api.Settings;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using System.Net;
using System.Text.Json;

namespace CheersDb.Api.Tests.Extensions;

public class OpenApiOptionsExtensionsTests
{
	[Fact]
	public async Task ConfigureDocument_AppliesSettingsAndConfiguresDocumentComponents()
	{
		var info = new OpenApiInfo { Title = "Test API", Version = "2.0" };
		var server = new OpenApiServer { Url = "https://api.example.test" };
		var securityScheme = new OpenApiSecurityScheme
		{
			Name = "TestAuth",
			Scheme = "bearer",
			Type = SecuritySchemeType.Http
		};
		var appSettings = new AppSettings
		{
			OpenApi = new OpenApiAppSettings
			{
				Info = info,
				Servers = [server],
				Security = securityScheme
			}
		};
		OpenApiDocument? configuredDocument = null;

		var builder = WebApplication.CreateBuilder();
		builder.Services.AddOpenApi(options =>
		{
			options.ConfigureDocument(appSettings);
			options.AddDocumentTransformer((document, _, _) =>
			{
				configuredDocument = document;
				return Task.CompletedTask;
			});
		});

		await using var app = builder.Build();
		app.MapOpenApi();
		app.Urls.Add("http://127.0.0.1:0");
		await app.StartAsync(TestContext.Current.CancellationToken);

		var address = app.Services.GetRequiredService<IServer>()
			.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
		using var httpClient = new HttpClient { BaseAddress = new Uri(address) };
		using var response = await httpClient.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);
		response.EnsureSuccessStatusCode();
		using var openApiJson = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

		configuredDocument.Should().NotBeNull();
		configuredDocument!.Info.Should().BeSameAs(info);
		configuredDocument.Servers.Should().ContainSingle().Which.Should().BeSameAs(server);
		configuredDocument.Security.Should().ContainSingle();
		openApiJson.RootElement.GetProperty("security")[0].EnumerateObject().Single().Name.Should().Be("TestAuth");
		configuredDocument.Components.Should().NotBeNull();
		configuredDocument.Components!.SecuritySchemes.Should().ContainKey("TestAuth")
			.WhoseValue.Should().BeSameAs(securityScheme);
		configuredDocument.Components.Responses.Should().ContainKey(nameof(HttpStatusCode.InternalServerError));
		configuredDocument.Components.Headers.Should().ContainKeys(
			HeaderNames.CacheControl,
			HeaderNames.ETag,
			HeaderNames.RetryAfter,
			NonStandardHeaderNames.XRateLimitLimit,
			NonStandardHeaderNames.XRateLimitRemaining,
			NonStandardHeaderNames.XRateLimitReset);
	}

	[Fact]
	public async Task ConfigureDocument_WithMissingOptionalSettings_UsesSafeDefaults()
	{
		var appSettings = new AppSettings();
		OpenApiDocument? configuredDocument = null;

		var builder = WebApplication.CreateBuilder();
		builder.Services.AddOpenApi(options =>
		{
			options.ConfigureDocument(appSettings);
			options.AddDocumentTransformer((document, _, _) =>
			{
				configuredDocument = document;
				return Task.CompletedTask;
			});
		});

		await using var app = builder.Build();
		app.MapOpenApi();
		app.Urls.Add("http://127.0.0.1:0");
		await app.StartAsync(TestContext.Current.CancellationToken);

		using var httpClient = new HttpClient
		{
			BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
				.Features.Get<IServerAddressesFeature>()!.Addresses.Single())
		};
		using var response = await httpClient.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

		response.EnsureSuccessStatusCode();
		configuredDocument.Should().NotBeNull();
		configuredDocument!.Security.Should().ContainSingle();
		configuredDocument.Servers.Should().NotContain(server => server.Url == "https://configured.invalid");
		configuredDocument.Tags.Should().BeNullOrEmpty();
		configuredDocument.Components.Should().NotBeNull();
		configuredDocument.Components!.SecuritySchemes.Should().BeNullOrEmpty();
	}

	[Fact]
	public async Task ConfigureOperations_AddsExamplesHeadersAndResponseMetadata()
	{
		var appSettings = new AppSettings
		{
			OpenApi = new OpenApiAppSettings
			{
				Security = new OpenApiSecurityScheme
				{
					Name = "TestAuth",
					Scheme = "bearer",
					Type = SecuritySchemeType.Http
				}
			}
		};
		OpenApiOperation? configuredOperation = null;

		var builder = WebApplication.CreateBuilder();
		builder.Services.AddControllers().AddApplicationPart(typeof(ProducersController).Assembly);
		builder.Services.AddOpenApi(options =>
		{
			options.ConfigureOperations(appSettings);
			options.AddOperationTransformer((operation, _, _) =>
			{
				if (operation.OperationId == nameof(ProducersController.GetProducerDetails))
					configuredOperation = operation;

				return Task.CompletedTask;
			});
		});

		await using var app = builder.Build();
		app.MapControllers();
		app.MapOpenApi();
		app.Urls.Add("http://127.0.0.1:0");
		await app.StartAsync(TestContext.Current.CancellationToken);

		using var httpClient = new HttpClient
		{
			BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
				.Features.Get<IServerAddressesFeature>()!.Addresses.Single())
		};
		using var response = await httpClient.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

		response.EnsureSuccessStatusCode();
		configuredOperation.Should().NotBeNull();
		configuredOperation!.Security.Should().ContainSingle();
		configuredOperation.Responses.Should().ContainKeys("200", "400", "401", "403", "404", "429", "500");

		var okResponse = configuredOperation.Responses["200"].Should().BeOfType<OpenApiResponse>().Which;
		okResponse.Headers.Should().ContainKeys(
			HeaderNames.CacheControl,
			HeaderNames.ETag,
			NonStandardHeaderNames.XRateLimitLimit,
			NonStandardHeaderNames.XRateLimitRemaining,
			NonStandardHeaderNames.XRateLimitReset);

		foreach (var statusCode in new[] { "200", "400", "404" })
		{
			var responseWithExample = configuredOperation.Responses[statusCode]
				.Should().BeOfType<OpenApiResponse>().Which;
			var jsonMediaType = responseWithExample.Content.Should()
				.ContainKey("application/json").WhoseValue
				.Should().BeOfType<OpenApiMediaType>().Which;
			jsonMediaType.Examples.Should().ContainKey($"{nameof(ProducersController.GetProducerDetails)}{statusCode}");
		}
	}
}
