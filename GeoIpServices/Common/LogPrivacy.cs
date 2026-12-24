using System.Net;
using System.Net.Sockets;

namespace GeoIpServices.Common
{
	/// <summary>
	/// What may be written to a log about a visitor. An IP address is personal data, and logs are copied to
	/// more places than the cache and are not deleted with it.
	/// </summary>
	internal static class LogPrivacy
	{
		/// <summary>The network the address is in: its first three parts for IPv4, the /48 for IPv6.</summary>
		internal static string ForLog(this IPAddress address)
		{
			if (address.IsIPv4MappedToIPv6)
			{
				address = address.MapToIPv4();
			}
			byte[] bytes = address.GetAddressBytes();
			if (address.AddressFamily == AddressFamily.InterNetwork)
			{
				return $"{bytes[0]}.{bytes[1]}.{bytes[2]}.x";
			}
			Array.Clear(bytes, 6, 10);
			return $"{new IPAddress(bytes)}/48";
		}

		/// <summary>Text from IpStack or the database, without the address it may quote back.</summary>
		internal static string? ForLog(this string? text, string ip) =>
			text?.Replace(ip, IPAddress.Parse(ip).ForLog(), StringComparison.OrdinalIgnoreCase);

		/// <summary>The exception itself when it does not quote the address, otherwise its full text without it.</summary>
		internal static Exception ForLog(this Exception exception, string ip)
		{
			string text = exception.ToString();
			string safe = text.ForLog(ip)!;
			return safe == text ? exception : new RedactedException(safe);
		}

		/// <summary>Stands in for an exception in a log, stack trace included.</summary>
		private sealed class RedactedException(string text) : Exception(text)
		{
			public override string ToString() => Message;
		}
	}
}
