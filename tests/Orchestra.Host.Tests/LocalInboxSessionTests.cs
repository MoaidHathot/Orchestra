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
	private sealed class Clock : TimeProvider
	{
		public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
		public override DateTimeOffset GetUtcNow() => Now;
	}
}
