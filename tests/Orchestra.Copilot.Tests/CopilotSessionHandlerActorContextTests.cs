using System.Threading.Channels;
using FluentAssertions;
using Microsoft.Copilot;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orchestra.Engine;

namespace Orchestra.Copilot.Tests;

/// <summary>
/// Tests covering the actor-attribution behaviour added to <see cref="CopilotSessionHandler"/>:
/// every emitted <see cref="AgentEvent"/> must carry an <see cref="ActorContext"/> identifying
/// whether the main agent or a specific sub-agent invocation produced it. Attribution is
/// driven by the SDK event envelope's agent ID, correlated with the spawning tool call.
/// </summary>
public class CopilotSessionHandlerActorContextTests
{
	private readonly Channel<AgentEvent> _channel = Channel.CreateUnbounded<AgentEvent>();
	private readonly IOrchestrationReporter _reporter = Substitute.For<IOrchestrationReporter>();
	private readonly TaskCompletionSource _done = new();
	private readonly TestCaptureLogger _logger = new();
	private readonly CopilotSessionHandler _handler;

	public CopilotSessionHandlerActorContextTests()
	{
		_handler = new CopilotSessionHandler(
			_channel.Writer,
			_reporter,
			requestedModel: "claude-opus-4.6",
			done: _done,
			logger: _logger);
	}

	// ── Helpers ────────────────────────────────────────────────────────────────

	private List<AgentEvent> DrainChannel()
	{
		var events = new List<AgentEvent>();
		while (_channel.Reader.TryRead(out var evt))
			events.Add(evt);
		return events;
	}

	private static AssistantMessageDeltaEvent MessageDelta(string content, string? agentId = null) => new()
	{
		AgentId = agentId,
		Data = new AssistantMessageDeltaData
		{
			MessageId = "msg-id",
			DeltaContent = content,
		},
	};

	private static AssistantMessageEvent Message(string content, string? agentId = null) => new()
	{
		AgentId = agentId,
		Data = new AssistantMessageData
		{
			MessageId = "msg-id",
			Content = content,
		},
	};

	private static AssistantReasoningDeltaEvent ReasoningDelta(string content, string? agentId = null) => new()
	{
		AgentId = agentId,
		Data = new AssistantReasoningDeltaData
		{
			ReasoningId = "r-id",
			DeltaContent = content,
		},
	};

	private static AssistantReasoningEvent Reasoning(string content, string? agentId = null) => new()
	{
		AgentId = agentId,
		Data = new AssistantReasoningData
		{
			ReasoningId = "r-id",
			Content = content,
		},
	};

	private static ToolExecutionStartEvent ToolStart(string toolCallId, string toolName, string? agentId = null) => new()
	{
		AgentId = agentId,
		Data = new ToolExecutionStartData
		{
			ToolCallId = toolCallId,
			ToolName = toolName,
		},
	};

	private static ToolExecutionCompleteEvent ToolComplete(string toolCallId, string? agentId = null) => new()
	{
		AgentId = agentId,
		Data = new ToolExecutionCompleteData
		{
			ToolCallId = toolCallId,
			Success = true,
		},
	};

	private static SubagentStartedEvent SubagentStarted(string toolCallId, string agentName, string? displayName = null, string? parentId = null) => new()
	{
		AgentId = "agent-" + toolCallId,
		Data = new SubagentStartedData
		{
			ParentId = parentId,
			ToolCallId = toolCallId,
			AgentName = agentName,
			AgentDisplayName = displayName!,
			AgentDescription = null!,
		},
	};

	private static SubagentCompletedEvent SubagentCompleted(string toolCallId, string agentName) => new()
	{
		Data = new SubagentCompletedData
		{
			ToolCallId = toolCallId,
			AgentName = agentName,
			AgentDisplayName = null!,
		},
	};

	private static SubagentFailedEvent SubagentFailed(string toolCallId, string agentName, string error = "boom") => new()
	{
		Data = new SubagentFailedData
		{
			ToolCallId = toolCallId,
			AgentName = agentName,
			AgentDisplayName = null!,
			Error = error,
		},
	};

	private static SubagentDeselectedEvent SubagentDeselected() => new()
	{
		Data = new SubagentDeselectedData(),
	};

	// ── Main-only attribution ──────────────────────────────────────────────────

	[Fact]
	public void EventsBeforeAnySubagent_AreAttributedToMain()
	{
		_handler.HandleEvent(MessageDelta("hello "));
		_handler.HandleEvent(ReasoningDelta("thinking"));
		_handler.HandleEvent(ToolStart("call-1", "read_file"));
		_handler.HandleEvent(ToolComplete("call-1"));

		var events = DrainChannel();
		events.Should().HaveCount(4);
		events.Should().AllSatisfy(e =>
		{
			e.Actor.IsMain.Should().BeTrue();
			e.ActorAgentName.Should().BeNull();
			e.ActorToolCallId.Should().BeNull();
			e.ActorDepth.Should().Be(0);
		});
	}

	// ── Single-sub-agent attribution ─────────────────────────────────────────

	[Fact]
	public void EventsBetweenStartAndComplete_AreAttributedToSubagent()
	{
		_handler.HandleEvent(SubagentStarted("sub-1", "researcher", "Researcher"));
		_handler.HandleEvent(MessageDelta("partial answer", "agent-sub-1"));
		_handler.HandleEvent(ReasoningDelta("inner thought", "agent-sub-1"));
		_handler.HandleEvent(ToolStart("inner-call", "search", "agent-sub-1"));
		_handler.HandleEvent(ToolComplete("inner-call", "agent-sub-1"));
		_handler.HandleEvent(SubagentCompleted("sub-1", "researcher"));

		var events = DrainChannel();

		// SubagentStarted is stamped with the *parent* actor (main) so the parent
		// timeline shows the delegation point.
		var started = events.Single(e => e.Type == AgentEventType.SubagentStarted);
		started.Actor.IsMain.Should().BeTrue();

		// All inner events between start and complete are attributed to the sub-agent.
		var inner = events
			.Where(e => e.Type is AgentEventType.MessageDelta
				or AgentEventType.ReasoningDelta
				or AgentEventType.ToolExecutionStart
				or AgentEventType.ToolExecutionComplete)
			.ToList();
		inner.Should().HaveCount(4);
		inner.Should().AllSatisfy(e =>
		{
			e.ActorAgentName.Should().Be("researcher");
			e.ActorAgentDisplayName.Should().Be("Researcher");
			e.ActorToolCallId.Should().Be("sub-1");
			e.ActorDepth.Should().Be(1);
		});

		// SubagentCompleted is emitted *after* the pop, so it carries the parent (main).
		var completed = events.Single(e => e.Type == AgentEventType.SubagentCompleted);
		completed.Actor.IsMain.Should().BeTrue();
	}

	[Fact]
	public void EventsAfterSubagentCompletes_RevertToMain()
	{
		_handler.HandleEvent(SubagentStarted("sub-1", "researcher"));
		_handler.HandleEvent(SubagentCompleted("sub-1", "researcher"));
		_handler.HandleEvent(MessageDelta("back to main"));

		var events = DrainChannel();
		events.Last().Type.Should().Be(AgentEventType.MessageDelta);
		events.Last().Actor.IsMain.Should().BeTrue();
	}

	// ── SDK envelope attribution ──────────────────────────────────────────────

	[Fact]
	public void AgentId_OnDelta_PinsToMatchingSibling()
	{
		_handler.HandleEvent(SubagentStarted("outer", "outer-agent"));
		_handler.HandleEvent(SubagentStarted("inner", "inner-agent"));

		_handler.HandleEvent(MessageDelta("from inner", "agent-inner"));
		_handler.HandleEvent(MessageDelta("from outer", "agent-outer"));
		_handler.HandleEvent(MessageDelta("from root"));

		var deltas = DrainChannel().Where(e => e.Type == AgentEventType.MessageDelta).ToList();
		deltas[0].ActorAgentName.Should().Be("inner-agent");
		deltas[0].ActorDepth.Should().Be(1);

		deltas[1].ActorAgentName.Should().Be("outer-agent");
		deltas[1].ActorDepth.Should().Be(1);

		deltas[2].Actor.IsMain.Should().BeTrue();
		_handler.FinalContent.Should().Be("from root");
	}

	[Fact]
	public void UntrackedChildMessage_DoesNotBorrowAnotherActorsIdentityOrReplaceRootContent()
	{
		_handler.HandleEvent(SubagentStarted("sub-1", "researcher"));
		_handler.HandleEvent(Message("root result"));
		_handler.HandleEvent(Message("late child result", "ghost"));

		var message = DrainChannel().Last();
		message.ActorAgentName.Should().Be("ghost");
		message.ActorToolCallId.Should().BeNull();
		_handler.FinalContent.Should().Be("root result");
	}

	// ── Nested sub-agents ──────────────────────────────────────────────────────

	[Fact]
	public void NestedSubagents_ReportCorrectDepthAndPopOrder()
	{
		_handler.HandleEvent(SubagentStarted("outer", "outer-agent"));
		_handler.HandleEvent(MessageDelta("at depth 1", "agent-outer"));
		_handler.HandleEvent(SubagentStarted("inner", "inner-agent", parentId: "agent-outer"));
		_handler.HandleEvent(MessageDelta("at depth 2", "agent-inner"));
		_handler.HandleEvent(ReasoningDelta("inner thinking", "agent-inner"));
		_handler.HandleEvent(SubagentCompleted("inner", "inner-agent"));
		_handler.HandleEvent(MessageDelta("back at depth 1", "agent-outer"));
		_handler.HandleEvent(SubagentCompleted("outer", "outer-agent"));
		_handler.HandleEvent(MessageDelta("back at main"));

		var deltas = DrainChannel()
			.Where(e => e.Type is AgentEventType.MessageDelta or AgentEventType.ReasoningDelta)
			.ToList();

		deltas[0].ActorAgentName.Should().Be("outer-agent");
		deltas[0].ActorDepth.Should().Be(1);

		deltas[1].ActorAgentName.Should().Be("inner-agent");
		deltas[1].ActorDepth.Should().Be(2);

		deltas[2].ActorAgentName.Should().Be("inner-agent");
		deltas[2].ActorDepth.Should().Be(2);

		deltas[3].ActorAgentName.Should().Be("outer-agent");
		deltas[3].ActorDepth.Should().Be(1);

		deltas[4].Actor.IsMain.Should().BeTrue();
	}

	// ── Out-of-order completion ────────────────────────────────────────────────

	[Fact]
	public void ParallelSiblingCompletion_RemovesCorrectFrame_WithoutWarning()
	{
		_handler.HandleEvent(SubagentStarted("outer", "outer-agent"));
		_handler.HandleEvent(SubagentStarted("inner", "inner-agent"));

		// Complete the earlier sibling first. This is normal for parallel sub-agents,
		// so the handler should remove only its frame.
		_handler.HandleEvent(SubagentCompleted("outer", "outer-agent"));

		_handler.HandleEvent(MessageDelta("sibling still active", "agent-inner"));

		var delta = DrainChannel().Last(e => e.Type == AgentEventType.MessageDelta);
		delta.ActorAgentName.Should().Be("inner-agent");
		delta.ActorDepth.Should().Be(1);

		_logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
	}

	[Fact]
	public void CompletionForUnknownToolCallId_LeavesStackIntact_AndWarns()
	{
		_handler.HandleEvent(SubagentStarted("sub-1", "researcher"));
		_handler.HandleEvent(SubagentCompleted("ghost", "phantom"));
		_handler.HandleEvent(MessageDelta("still inside researcher", "agent-sub-1"));

		var delta = DrainChannel().Last(e => e.Type == AgentEventType.MessageDelta);
		delta.ActorAgentName.Should().Be("researcher");

		_logger.Entries.Should().Contain(e =>
			e.Level == LogLevel.Warning &&
			e.Message.Contains("ghost", StringComparison.Ordinal));
	}

	// ── SubagentDeselected does NOT pop ────────────────────────────────────────

	[Fact]
	public void SubagentDeselected_DoesNotPopStack()
	{
		_handler.HandleEvent(SubagentStarted("sub-1", "researcher"));
		_handler.HandleEvent(SubagentDeselected());
		_handler.HandleEvent(MessageDelta("still inside researcher", "agent-sub-1"));

		var delta = DrainChannel().Last(e => e.Type == AgentEventType.MessageDelta);
		delta.ActorAgentName.Should().Be("researcher");
		delta.ActorDepth.Should().Be(1);
	}

	// ── SubagentFailed pops & emits with parent actor ──────────────────────────

	[Fact]
	public void SubagentFailed_PopsAndEmitsWithParentActor()
	{
		_handler.HandleEvent(SubagentStarted("sub-1", "researcher"));
		_handler.HandleEvent(SubagentFailed("sub-1", "researcher", "kaboom"));
		_handler.HandleEvent(MessageDelta("recovered"));

		var events = DrainChannel();
		var failed = events.Single(e => e.Type == AgentEventType.SubagentFailed);
		failed.Actor.IsMain.Should().BeTrue();
		failed.ErrorMessage.Should().Be("kaboom");

		var delta = events.Last(e => e.Type == AgentEventType.MessageDelta);
		delta.Actor.IsMain.Should().BeTrue();
	}

	// ── Reasoning attribution ─────────────────────────────────────────────────

	[Fact]
	public void ReasoningEvents_AreAttributedViaAgentId()
	{
		_handler.HandleEvent(SubagentStarted("sub-1", "researcher"));
		_handler.HandleEvent(Reasoning("complete reasoning", "agent-sub-1"));
		_handler.HandleEvent(ReasoningDelta("partial", "agent-sub-1"));

		var reasoningEvents = DrainChannel()
			.Where(e => e.Type is AgentEventType.Reasoning or AgentEventType.ReasoningDelta)
			.ToList();
		reasoningEvents.Should().HaveCount(2);
		reasoningEvents.Should().AllSatisfy(e =>
		{
			e.ActorAgentName.Should().Be("researcher");
			e.ActorDepth.Should().Be(1);
		});
	}

	// ── Test logger that captures structured entries ───────────────────────────

	private sealed class TestCaptureLogger : ILogger<CopilotSessionHandler>
	{
		public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = [];

		IDisposable? ILogger.BeginScope<TState>(TState state) => NullScope.Instance;
		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(
			LogLevel logLevel,
			EventId eventId,
			TState state,
			Exception? exception,
			Func<TState, Exception?, string> formatter)
		{
			Entries.Add((logLevel, eventId, formatter(state, exception)));
		}

		private sealed class NullScope : IDisposable
		{
			public static readonly NullScope Instance = new();
			public void Dispose() { }
		}
	}
}
