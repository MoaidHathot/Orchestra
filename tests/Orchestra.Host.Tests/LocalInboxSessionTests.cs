using FluentAssertions;
using Orchestra.Host.Mcp;
using Xunit;

namespace Orchestra.Host.Tests;

public class LocalInboxSessionTests
{
	[Fact]
	public void ALaunchOpensOneSessionForTheExactOriginAndHost()
	{
		const string portal = "http://127.0.0.1:5100", companion = "http://127.0.0.1:5180";
		var clock = new Clock(); var sessions = new LocalInboxSessions(clock);
		var ticket = sessions.Issue(portal);
		sessions.Reviewer(ticket, portal).Should().BeNull();
		sessions.Redeem(ticket, companion).Should().BeNull();
		var session = sessions.Redeem(ticket, portal)!;
		sessions.Redeem(ticket, portal).Should().BeNull("handoffs can only be used once");
		sessions.Reviewer(session, portal).Should().StartWith("local-session:").And.NotContain(session);
		sessions.Reviewer(session, companion).Should().BeNull();
		new LocalInboxSessions(clock).Reviewer(session, portal).Should().BeNull("a restart ends the previous sessions");
		var abandoned = sessions.Issue(portal); clock.Now += LocalInboxSessions.HandoffLifetime;
		sessions.Redeem(abandoned, portal).Should().BeNull();
	}

	[Fact]
	public void TerminalProofIsBoundToOneRequestAndOriginAndExpires()
	{
		const string origin = "http://127.0.0.1:5100", other = "http://127.0.0.1:5180";
		var clock = new Clock(); var sessions = new LocalInboxSessions(clock);
		sessions.BeginPairing(origin).Should().BeNull("no terminal is attached");
		string? code = null;
		sessions.ShowTerminalCode = (address, value) => { address.Should().Be(origin); code = value; };
		var id = sessions.BeginPairing(origin)!;
		code.Should().MatchRegex("^[0-9]{8}$");
		sessions.BeginPairing(origin).Should().BeNull("repeated requests cannot flood the terminal");
		sessions.Reviewer(id, origin).Should().BeNull();
		sessions.CompletePairing(id, code, other).Should().BeNull();
		sessions.CompletePairing(new string('f', 64), code, origin).Should().BeNull();
		var session = sessions.CompletePairing(id, code, origin);
		sessions.Reviewer(session, origin).Should().NotBeNull();
		sessions.Reviewer(session, other).Should().BeNull();
		sessions.CompletePairing(id, code, origin).Should().BeNull("the code was consumed");
		clock.Now += LocalInboxSessions.HandoffLifetime;
		id = sessions.BeginPairing(origin)!;
		var wrong = (code![0] == '0' ? '1' : '0') + code[1..];
		for (int i = 0; i < 5; i++) sessions.CompletePairing(id, wrong, origin).Should().BeNull();
		sessions.CompletePairing(id, code, origin).Should().BeNull("the attempt limit was reached");
		clock.Now += LocalInboxSessions.HandoffLifetime;
		id = sessions.BeginPairing(origin)!;
		clock.Now += LocalInboxSessions.HandoffLifetime;
		sessions.CompletePairing(id, code, origin).Should().BeNull("the code expired");
	}
	private sealed class Clock : TimeProvider
	{
		public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
		public override DateTimeOffset GetUtcNow() => Now;
	}
}
