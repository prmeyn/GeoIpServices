using GeoIpServices.Common;
using GeoIpServices.Common.DTOs;
using GeoIpServices.Services.IpStack;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDbService;
using System.Net;

namespace GeoIpServices.Tests;

/// <summary>Every way a lookup fails, through the real registrations, with the logs read back.</summary>
public sealed class LogPrivacyTests
{
	[Theory]
	[InlineData("203.0.113.77", "203.0.113.x", "http-error")]
	[InlineData("203.0.113.77", "203.0.113.x", "rejected")]
	[InlineData("203.0.113.77", "203.0.113.x", "invalid")]
	[InlineData("203.0.113.77", "203.0.113.x", "not-json")]
	[InlineData("203.0.113.77", "203.0.113.x", "timeout")]
	[InlineData("2001:db8:1:2:a:b:c:d", "2001:db8:1::/48", "http-error")]
	[InlineData("fe80::1234:5678", "fe80::/48", "unused")]
	public async Task A_failed_lookup_logs_the_network_only(string address, string logged, string answer)
	{
		List<string> log = [];
		await using ServiceProvider services = Build(log, answer);

		GeoIpInfo? result = await services.GetRequiredService<IGeoInfoService>().GetGeoIpInfoAsync(IPAddress.Parse(address));

		if (answer is not "timeout")
		{
			MongoService mongo = services.GetRequiredService<MongoService>();
			await mongo.ConnectionRecorded;
			await mongo.MongoClient.DropDatabaseAsync(mongo.DatabaseName);
		}
		Assert.Null(result);
		string all;
		lock (log) { all = string.Join('\n', log); }
		Assert.DoesNotContain("203.0.113.77", all);
		Assert.DoesNotContain("2001:db8:1:2", all);
		Assert.DoesNotContain("5678", all);
		Assert.Contains(logged, all);
	}

	[Theory]
	[InlineData("1.2.3.4", "1.2.3.x")]
	[InlineData("::ffff:1.2.3.4", "1.2.3.x")]
	[InlineData("2001:db8:1:2::", "2001:db8:1::/48")]
	public void Addresses_are_shortened_to_their_network(string address, string expected) =>
		Assert.Equal(expected, IPAddress.Parse(address).ForLog());

	private static ServiceProvider Build(List<string> log, string answer)
	{
		// An unreachable database, so a cache read fails too. Answers that need a working cache are tested
		// through the message helpers and in the integration tests.
		Dictionary<string, string?> settings = TestConfiguration.Valid();
		settings["MongoDbSettings:ConnectionString"] = answer is "timeout"
			? "mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=100&connectTimeoutMS=100"
			: Integration.MongoTestEnvironment.ConnectionString;
		settings["MongoDbSettings:DatabaseName"] = $"GeoIpServices_LogTests_{Guid.NewGuid():N}";

		ServiceCollection services = new();
		services.AddSingleton(TestConfiguration.Build(settings));
		services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(new Capture(log)));
		services.AddMongoDbServices();
		services.AddGeoIpServices();
		services.AddHttpClient(IpStackService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new Answer(answer));
		return services.BuildServiceProvider();
	}

	private sealed class Answer(string answer) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			string ip = request.RequestUri!.AbsolutePath.Trim('/');
			return answer switch
			{
				"http-error" => throw new HttpRequestException($"Could not look up {ip}"),
				"rejected" => Body($$$"""{"success":false,"error":{"code":106,"type":"invalid_ip","info":"The IP {{{ip}}} is invalid."}}"""),
				"invalid" => Body("""{"ip":"9.9.9.9"}"""),
				_ => Body("not json")
			};
		}

		private static Task<HttpResponseMessage> Body(string body) =>
			Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
	}

	private sealed class Capture(List<string> log) : ILoggerProvider, ILogger
	{
		public ILogger CreateLogger(string categoryName) => this;
		public void Dispose() { }
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull
		{
			lock (log) { log.Add(state.ToString() ?? ""); }
			return null;
		}
		public bool IsEnabled(LogLevel logLevel) => true;
		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			lock (log) { log.Add($"{formatter(state, exception)}\n{exception}"); }
		}
	}
}
