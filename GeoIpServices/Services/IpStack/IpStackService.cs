using GeoIpServices.Common;
using GeoIpServices.Common.DTOs;
using GeoIpServices.Services.IpStack.Database;
using GeoIpServices.Services.IpStack.Database.DTOs;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace GeoIpServices.Services.IpStack
{
	/// <summary>
	/// The IpStack provider: serves from the MongoDB cache when it can, and calls the API when it cannot.
	/// </summary>
	internal sealed class IpStackService : IGeoIpProvider
	{
		internal const string HttpClientName = "GeoIpServices.IpStack";

		private readonly ILogger<IpStackService> _logger;
		private readonly IHttpClientFactory _httpClientFactory;
		private readonly IpStackDbService _ipStackDbService;
		private readonly IpStackInitializer _ipStackInitializer;

		/// <summary>
		/// Collapses concurrent lookups of the same address into one upstream call. Without it, N
		/// simultaneous requests for an uncached IP all miss the cache and all spend quota on the same
		/// lookup - which is exactly the traffic pattern the cache exists to protect against.
		/// </summary>
		private readonly ConcurrentDictionary<string, Lazy<Task<GeoIpInfo?>>> _inFlightLookups = new(StringComparer.Ordinal);

		public IpStackService(
			ILogger<IpStackService> logger,
			IHttpClientFactory httpClientFactory,
			IpStackDbService ipStackDbService,
			IpStackInitializer ipStackInitializer)
		{
			_logger = logger;
			_httpClientFactory = httpClientFactory;
			_ipStackDbService = ipStackDbService;
			_ipStackInitializer = ipStackInitializer;
		}

		public GeoIpInfoProvider Provider => GeoIpInfoProvider.IpStack;

		public async Task<GeoIpInfo?> GetGeoIpInfoAsync(IPAddress ipAddress, CancellationToken cancellationToken)
		{
			ArgumentNullException.ThrowIfNull(ipAddress);

			string ip = ipAddress.ToString();

			Lazy<Task<GeoIpInfo?>>? startedByThisCaller = null;
			Lazy<Task<GeoIpInfo?>> lookup = _inFlightLookups.GetOrAdd(
				ip,
				_ => startedByThisCaller = new Lazy<Task<GeoIpInfo?>>(() => LookupAsync(ip)));

			if (ReferenceEquals(lookup, startedByThisCaller))
			{
				// Only the caller that started the lookup retires it, and only once it has actually
				// finished, so a caller that cancels early cannot evict an entry others are still awaiting.
				_ = lookup.Value.ContinueWith(
					_ => _inFlightLookups.TryRemove(new KeyValuePair<string, Lazy<Task<GeoIpInfo?>>>(ip, lookup)),
					CancellationToken.None,
					TaskContinuationOptions.ExecuteSynchronously,
					TaskScheduler.Default);
			}

			// The shared task deliberately does not observe any individual caller's token: one caller
			// cancelling must not fail the lookup for everyone else waiting on the same result.
			return await lookup.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
		}

		private async Task<GeoIpInfo?> LookupAsync(string ip)
		{
			string loggedIp = IPAddress.Parse(ip).ForLog();
			try
			{
				IpStackInfo? cachedValue = await _ipStackDbService.GetByIdAsync(ip, CancellationToken.None).ConfigureAwait(false);
				if (cachedValue is not null)
				{
					return cachedValue.ToGeoIpInfo();
				}

				string responseBody = await FetchAsync(ip).ConfigureAwait(false);

				if (TryReadError(responseBody, out IpStackError? error))
				{
					_logger.LogError(
						"IpStack rejected the request for IP {IpAddress}: error {ErrorCode} ({ErrorType}). {ErrorInfo}",
						loggedIp, error?.Code, error?.Type, error?.Info.ForLog(ip));
					return null;
				}

				IpStackInfo? responseValue = JsonSerializer.Deserialize<IpStackInfo>(responseBody);
				if (responseValue is null
					|| string.IsNullOrEmpty(responseValue.Id)
					// Compared as addresses, not text: an IPv6 address has many spellings (case, zero
					// compression), and IpStack is free to echo it back in a different one.
					|| !IPAddress.TryParse(responseValue.Id, out IPAddress? respondedAddress)
					|| !respondedAddress.Equals(IPAddress.Parse(ip))
					|| string.IsNullOrWhiteSpace(responseValue.CountryCode))
				{
					_logger.LogWarning("IpStack returned an invalid or incomplete response for IP: {IpAddress}", loggedIp);
					return null;
				}

				// Cached under OUR spelling, the one GetByIdAsync looks up - under IpStack's, every later
				// lookup of this address would miss the cache and spend quota again.
				responseValue.Id = ip;

				responseValue.ResponseTimeStampUTC = DateTime.UtcNow;
				await CacheAsync(responseValue, ip, loggedIp).ConfigureAwait(false);

				return responseValue.ToGeoIpInfo();
			}
			catch (HttpRequestException ex)
			{
				_logger.LogError(ex.ForLog(ip), "HTTP request to IpStack failed for IP: {IpAddress}", loggedIp);
				return null;
			}
			catch (TaskCanceledException ex)
			{
				_logger.LogWarning(ex.ForLog(ip), "IpStack request timed out for IP: {IpAddress}", loggedIp);
				return null;
			}
			catch (JsonException ex)
			{
				_logger.LogError(ex.ForLog(ip), "Failed to deserialize the IpStack response for IP: {IpAddress}", loggedIp);
				return null;
			}
			catch (MongoException ex)
			{
				_logger.LogError(ex.ForLog(ip), "Database error while reading cached geo info for IP: {IpAddress}", loggedIp);
				return null;
			}
			catch (TimeoutException ex)
			{
				// The driver surfaces operation timeouts as System.TimeoutException, which derives from
				// neither MongoException nor anything else caught above - so without this a slow database
				// would escape as an unhandled exception rather than degrading to a cache miss.
				_logger.LogError(ex.ForLog(ip), "Database operation timed out while looking up IP: {IpAddress}", loggedIp);
				return null;
			}
		}

		/// <summary>
		/// Contains its own failures. The answer has been paid for, so not being able to keep it is no reason
		/// to withhold it - and a caller told "no answer" tries again, and pays again.
		/// </summary>
		private async Task CacheAsync(IpStackInfo responseValue, string ip, string loggedIp)
		{
			try
			{
				await _ipStackDbService.InsertOrOverwriteAsync(responseValue, CancellationToken.None).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is MongoException or TimeoutException)
			{
				_logger.LogError(ex.ForLog(ip), "Unable to cache geo info for IP: {IpAddress}; the next lookup will call IpStack again", loggedIp);
			}
		}

		private async Task<string> FetchAsync(string ip)
		{
			// Resolved per request so the factory can rotate handlers; a client held for the lifetime of
			// this singleton would pin the connection pool to a stale DNS result.
			using HttpClient httpClient = _httpClientFactory.CreateClient(HttpClientName);

			using HttpResponseMessage response = await httpClient
				.GetAsync($"{ip}{_ipStackInitializer.IpStackSettings.ApiPostfix}", CancellationToken.None)
				.ConfigureAwait(false);

			response.EnsureSuccessStatusCode();

			return await response.Content.ReadAsStringAsync(CancellationToken.None).ConfigureAwait(false);
		}

		/// <summary>
		/// Detects IpStack's error envelope, which arrives with an HTTP 200 status. Without this, an invalid
		/// access key and an exhausted quota are indistinguishable from "this IP is unknown".
		/// </summary>
		private static bool TryReadError(string responseBody, out IpStackError? error)
		{
			error = null;

			IpStackErrorResponse? errorResponse = JsonSerializer.Deserialize<IpStackErrorResponse>(responseBody);
			if (errorResponse?.Success == false)
			{
				error = errorResponse.Error;
				return true;
			}

			return false;
		}
	}
}
