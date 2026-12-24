using MongoDB.Bson;
using MongoDB.Driver;

namespace GeoIpServices.Tests.Integration;

internal static class MongoTestEnvironment
{
	internal static string ConnectionString =>
		Environment.GetEnvironmentVariable("MONGODB_CONNECTION_STRING") ?? "mongodb://localhost:27017";

	private static readonly Lazy<bool> Availability = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

	/// <summary>GitHub Actions, like most CI systems, sets CI=true.</summary>
	internal static bool IsRequired => string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);

	internal static bool IsAvailable => Availability.Value;

	private static bool Probe()
	{
		try
		{
			MongoClientSettings settings = MongoClientSettings.FromConnectionString(ConnectionString);
			settings.ServerSelectionTimeout = TimeSpan.FromSeconds(3);
			settings.ConnectTimeout = TimeSpan.FromSeconds(3);

			new MongoClient(settings)
				.GetDatabase("admin")
				.RunCommand<BsonDocument>(new BsonDocument("ping", 1));

			return true;
		}
		catch (Exception)
		{
			return false;
		}
	}
}

/// <summary>
/// A <see cref="FactAttribute"/> that skips instead of failing when no MongoDB server is reachable, so the
/// suite still runs on a machine without one. Not in CI, where a skipped test would read as a passed one:
/// there the test runs and fails.
/// </summary>
public sealed class MongoFactAttribute : FactAttribute
{
	public MongoFactAttribute()
	{
		if (!MongoTestEnvironment.IsRequired && !MongoTestEnvironment.IsAvailable)
		{
			Skip = $"MongoDB is not reachable at {MongoTestEnvironment.ConnectionString}.";
		}
	}
}
