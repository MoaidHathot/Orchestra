using Microsoft.Copilot;
using Orchestra.Engine;

namespace Orchestra.Copilot;

internal sealed partial class CopilotSessionHandler
{
	// Observations, not control signals: a provider retry, auth challenge, or failed model
	// dispatch need not fail the Orchestra step. Let the session's terminal events decide.
	// The system-notification channel carries these to the step timeline and its saved audit.
	private void Notify(SessionEvent evt, string message) => EmitEvent(new AgentEvent
	{
		Type = AgentEventType.SystemNotification,
		NotificationKind = evt.Type,
		NotificationMessage = message,
	});

#pragma warning disable MCPSDK001 // These optional runtime diagnostics are evaluation-only in SDK 2.0.4.
	private void HandleRuntimeTelemetry(SessionEvent evt)
	{
		switch (evt)
		{
			case AssistantTurnRetryEvent retry:
				Notify(evt, $"Retrying inference for turn {retry.Data.TurnId} ({retry.Data.Model ?? "model not reported"}): {retry.Data.Reason ?? "reason not reported"}.");
				break;
			case ModelCallFinalResultEvent final:
				if (final.Data.Result != ModelCallFinalResult.Success)
					Notify(evt, $"Model call to {final.Data.Model} ended with {final.Data.Result.Value}.");
				break;
			case ModelCallFinishedEvent finished:
				// A successful transport result can still be rejected during response processing.
				if (finished.Data.Outcome == ModelCallFinishedOutcome.Rejected)
					Notify(evt, $"The runtime rejected the model response for turn {finished.Data.TurnId}.");
				break;
			case SessionMcpServerToolsLoadedEvent tools:
				Notify(evt, $"MCP server '{tools.Data.ServerName}' listed {tools.Data.ToolCount} tools.");
				break;
			case SessionMcpServerNeedsReconnectEvent reconnect:
				Notify(evt, $"MCP server '{reconnect.Data.ServerName}' needs to reconnect.");
				break;
			case SessionMcpServerRemovedEvent removed:
				Notify(evt, $"MCP server '{removed.Data.ServerName}' was removed from the session.");
				break;
			case McpOauthRequiredEvent auth:
				// The rest of this envelope can contain raw headers, URLs and client configuration.
				Notify(evt, $"MCP server '{auth.Data.ServerName}' requested authentication ({auth.Data.Reason}).");
				break;
			case McpOauthCompletedEvent auth:
				Notify(evt, $"MCP authentication request completed: {auth.Data.Outcome}.");
				break;
			case McpOauthRecoveryCompletedEvent recovery:
				Notify(evt, $"Authentication recovery for '{recovery.Data.ServerName}': {recovery.Data.Outcome}.");
				break;
			case McpHeadersRefreshRequiredEvent refresh:
				Notify(evt, $"MCP server '{refresh.Data.ServerName}' requested refreshed credentials.");
				break;
			case McpHeadersRefreshCompletedEvent refresh:
				Notify(evt, $"MCP credential refresh completed: {refresh.Data.Outcome}.");
				break;
			case SessionAutoModeResolvedEvent routing:
				Notify(evt, $"Auto selected {routing.Data.ChosenModel}.");
				break;
			case SessionAutoTierSwitchFailedEvent tier:
				Notify(evt, $"Could not switch to Auto tier {tier.Data.RequestedAutoTier}: {tier.Data.Reason}.");
				break;
			case AutoModeRecoveryOutcomeEvent recovery:
				Notify(evt, $"Auto recovery for {recovery.Data.OriginalModel}: {recovery.Data.Status}.");
				break;
			case AutoModeRecoveryConsentRequestedEvent consent:
				Notify(evt, $"The provider requested consent for Auto recovery after {consent.Data.OriginalModel} failed.");
				break;
			case AutoModeRecoveryConsentCompletedEvent consent:
				Notify(evt, $"Auto recovery consent request resolved: {consent.Data.Response}.");
				break;
			case SessionLimitsExhaustedRequestedEvent limit:
				Notify(evt, $"Session credit limit reached ({limit.Data.UsedAiCredits} of {limit.Data.MaxAiCredits} AI credits).");
				break;
			case SessionLimitsExhaustedCompletedEvent limit:
				Notify(evt, $"Session credit limit request resolved: {limit.Data.Response.Action}.");
				break;
			case SessionQuotaObservationEvent quota:
				var state = quota.Data.Observation;
				Notify(evt, $"Provider quota: access {state.AccessState}, capacity {state.CapacityState}.");
				break;
			case SessionFusionRouteFailedEvent route:
				Notify(evt, $"Fusion routing failed ({route.Data.Reason}); fallback model: {route.Data.FallbackModel}.");
				break;
			case AssistantFusionPhaseFailedEvent phase:
				Notify(evt, $"Fusion phase {phase.Data.PhaseId} on {phase.Data.Model}: {phase.Data.Status} ({phase.Data.Reason}).");
				break;
			case PermissionMessageAuthorizationDegradedEvent:
				Notify(evt, "Permission message authorization was degraded.");
				break;
			case SessionPermissionRecoveryEvent permission:
				Notify(evt, $"Permission recovery: {permission.Data.Status} ({permission.Data.Reason}).");
				break;
			case SessionManagedSettingsResolvedEvent settings:
				if (settings.Data.FailClosed) Notify(evt, "Managed settings resolution applied fail-closed restrictions.");
				break;

			// Fragment / instrumentation events: complete tool arguments come with execution
			// start, timing and billing with usage. Do not copy deltas or accounting snapshots.
			case AssistantToolCallDeltaEvent or AssistantServerToolProgressEvent:
			case ModelCallStartEvent or PromptCacheBreakEvent:
			case SessionUsageCheckpointEvent or SessionIndexedSearchEvent or InstructionUpdateEvent:
			// Host/IDE presentation, configuration, cached context and internal reference records.
			case IdeAddFileReferenceEvent or IdeConnectionChangedEvent or IdeElicitationCompleteEvent or IdeSelectionChangedEvent:
			case SessionCanvasClosedEvent or SessionCanvasRecordedEvent or SessionCanvasRemovedEvent or SessionCanvasUnavailableEvent:
			case SessionBinaryAssetEvent or SessionJournalLinkEvent or UiEphemeralQueryEvent:
			case SessionManagedPluginProgressEvent or SessionManagedSettingsEnforcedEvent:
			case SessionSensitivityLabelObservationEvent or SessionScheduleRearmedEvent or SessionModeNoticeDeliveredEvent:
			case SessionContextClearedEvent or SessionCompactionSummarizedEvent or SessionModelDeselectedEvent:
			case SkillContextDeliveredEvent or SkillContextDeliveredRefEvent or SkillInvokedRefEvent or ToolSearchActivatedEvent:
			case McpPromptsListChangedEvent or McpResourcesListChangedEvent or McpToolsListChangedEvent:
			// Runtime policy bookkeeping. PermissionRequested/Completed already record actions.
			case PermissionAssentDetectedEvent or PermissionCarriedForwardEvent or PermissionContextualAuthorizationEvent:
			case PermissionMessageAuthorizationEvent or PermissionMessageAuthorizationReadEvent or SandboxDecisionEvent or SessionSandboxStateChangedEvent:
			case SessionAutoTierRecommendationEvent or SessionSessionLimitsChangedEvent:
			// Nested workflow/phase markers are not session completion (nor a second step).
			case AssistantFusionPhaseActivityEvent or AssistantFusionPhaseCompletedEvent or AssistantFusionPhaseStartedEvent:
			case SessionFusionCompletedEvent or SessionFusionResolvedEvent or SessionFusionRouteStartedEvent:
			case WorkflowRunStartedEvent or WorkflowRunUpdatedEvent or WorkflowRunSettledEvent:
			case AgentInterruptedEvent or HumanResponseRecordedEvent or SubagentConfiguredEvent or SessionCompletionReceiptEvent:
			case SessionAutopilotStoppedEvent: // Non-autopilot; correlated stops handled in the primary switch.
				break;
			default:
				HandleUnknownEvent(evt);
				break;
		}
	}
#pragma warning restore MCPSDK001
}
