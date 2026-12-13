using System.Net;
using DnsUpdater.Models;
using DnsUpdater.Services.RouterWatchdog;

namespace DnsUpdater.Tests.Services.RouterWatchdog
{
	public class IskratelWanStatusParserTests
	{
		public const string ConnectedInterfaceOutput =
			"35: ppp0.1: <POINTOPOINT,MULTICAST,NOARP,UP,LOWER_UP> mtu 1450 qdisc pfifo_fast state UNKNOWN group default qlen 3\n" +
			"    inet 100.127.131.212 peer 100.127.128.1/32 scope global ppp0.1\n" +
			"       valid_lft forever preferred_lft forever\n";

		[Test]
		public void ParseComposite_SplitsSectionsAndExitCodes()
		{
			var output = string.Join('\n',
				IskratelWanStatusParser.WanMarker,
				"wan output",
				$"{IskratelWanStatusParser.WanExitMarker}0",
				IskratelWanStatusParser.PppMarker,
				"connected",
				$"{IskratelWanStatusParser.PppExitMarker}0",
				IskratelWanStatusParser.UptimeMarker,
				"123.45 999.00",
				$"{IskratelWanStatusParser.UptimeExitMarker}0");

			var result = IskratelWanStatusParser.ParseComposite(output);

			Assert.That(result.WanOutput, Does.Contain("wan output"));
			Assert.That(result.WanExitCode, Is.Zero);
			Assert.That(result.PppOutput, Does.Contain("connected"));
			Assert.That(result.PppExitCode, Is.Zero);
			Assert.That(result.UptimeOutput, Does.Contain("123.45"));
			Assert.That(result.UptimeExitCode, Is.Zero);
		}

		[Test]
		public void ParseComposite_MissingMandatoryExitMarker_IsNotReportedAsSuccess()
		{
			var output = string.Join('\n',
				IskratelWanStatusParser.WanMarker,
				"wan output",
				IskratelWanStatusParser.UptimeMarker,
				"1.00 2.00",
				$"{IskratelWanStatusParser.UptimeExitMarker}0");

			var result = IskratelWanStatusParser.ParseComposite(output);

			Assert.That(result.WanExitCode, Is.Null);
		}

		[Test]
		public void ParseComposite_MalformedUptimeIsStillAvailableAsSection()
		{
			var output = string.Join('\n',
				IskratelWanStatusParser.WanMarker,
				"wan output",
				$"{IskratelWanStatusParser.WanExitMarker}0",
				IskratelWanStatusParser.UptimeMarker,
				"not-a-number",
				$"{IskratelWanStatusParser.UptimeExitMarker}0");

			var result = IskratelWanStatusParser.ParseComposite(output);

			Assert.That(result.WanExitCode, Is.Zero);
			Assert.That(result.UptimeOutput, Does.Contain("not-a-number"));
		}

		[Test]
		public void ParseComposite_EmptyOutputHasNoSections()
		{
			var result = IskratelWanStatusParser.ParseComposite(null);

			Assert.That(result.WanOutput, Is.Null);
			Assert.That(result.WanExitCode, Is.Null);
			Assert.That(result.PppOutput, Is.Null);
			Assert.That(result.UptimeOutput, Is.Null);
		}

		[Test]
		public void ParseLocalAddress_ReturnsLocalAddressNotPppPeerAddress()
		{
			var (address, detail) = IskratelWanStatusParser.ParseLocalAddress(ConnectedInterfaceOutput);

			Assert.That(address, Is.EqualTo(IPAddress.Parse("100.127.131.212")));
			Assert.That(detail, Is.Null);
			Assert.That(address, Is.Not.EqualTo(IPAddress.Parse("100.127.128.1")));
		}

		[Test]
		public void ParseLocalAddress_WithStateUnknown_StillReturnsAddress()
		{
			var (address, _) = IskratelWanStatusParser.ParseLocalAddress(ConnectedInterfaceOutput);

			Assert.That(address, Is.Not.Null);
		}

		[Test]
		public void ParseLocalAddress_AcceptsAddressWithoutPeer()
		{
			var (address, _) = IskratelWanStatusParser.ParseLocalAddress(
				"2: ppp0.1: <POINTOPOINT,UP> mtu 1450\n    inet 203.0.113.7/32 scope global ppp0.1\n");

			Assert.That(address, Is.EqualTo(IPAddress.Parse("203.0.113.7")));
		}

		[Test]
		[TestCase("")]
		[TestCase("Device \"ppp0.1\" does not exist.")]
		[TestCase("    inet 999.1.1.1 peer 100.1.1.1/32 scope global ppp0.1")]
		[TestCase("    inet6 fe80::1/64 scope link")]
		public void ParseLocalAddress_ReturnsNullForMissingOrMalformedOutput(string output)
		{
			var (address, detail) = IskratelWanStatusParser.ParseLocalAddress(output);

			Assert.That(address, Is.Null);
			Assert.That(detail, Is.Not.Null.And.Not.Empty);
		}

		[Test]
		public void ParsePppStatus_InterpretsVerifiedValues()
		{
			Assert.That(IskratelWanStatusParser.ParsePppStatus("connected\n"), Is.EqualTo(WanConnectionState.Connected));
			Assert.That(IskratelWanStatusParser.ParsePppStatus("CONNECTED"), Is.EqualTo(WanConnectionState.Connected));
			Assert.That(IskratelWanStatusParser.ParsePppStatus("disconnected\n"), Is.EqualTo(WanConnectionState.Disconnected));
			Assert.That(IskratelWanStatusParser.ParsePppStatus("not connected"), Is.EqualTo(WanConnectionState.Disconnected));
		}

		[Test]
		[TestCase(null)]
		[TestCase("")]
		[TestCase("something-else")]
		public void ParsePppStatus_ReturnsUnknownForMissingOrUnexpectedOutput(string? output)
		{
			Assert.That(IskratelWanStatusParser.ParsePppStatus(output), Is.EqualTo(WanConnectionState.Unknown));
		}

		[Test]
		public void ParseUptime_ReadsFirstProcUptimeValue()
		{
			var uptime = IskratelWanStatusParser.ParseUptime("12345.67 99999.00\n");

			Assert.That(uptime, Is.EqualTo(TimeSpan.FromSeconds(12345.67)));
		}

		[Test]
		[TestCase(null)]
		[TestCase("")]
		[TestCase("not-a-number 99999.00")]
		[TestCase("-1.00 99999.00")]
		public void ParseUptime_ReturnsNullForMissingOrMalformedOutput(string? output)
		{
			Assert.That(IskratelWanStatusParser.ParseUptime(output), Is.Null);
		}

		[Test]
		[TestCase("ppp0.1", "/var/run/ppp-1.status")]
		[TestCase("ppp0.2", "/var/run/ppp-2.status")]
		[TestCase("ppp3.10", "/var/run/ppp-10.status")]
		[TestCase("wan0", null)]
		[TestCase("ppp0.1.2", null)]
		[TestCase("ppp0.", null)]
		public void GetPppStatusFilePath_UsesOnlyTheConfiguredInterfaceUnit(string wanInterface, string? expected)
		{
			Assert.That(IskratelWanStatusParser.GetPppStatusFilePath(wanInterface), Is.EqualTo(expected));
		}
	}
}
