using System.Collections.Immutable;
using Mofta7;
using Mofta7.Coordination;
using Mofta7.Inbox;
using Mofta7.Policies;
using Orchestra.Engine;

namespace Orchestra.Host.Mcp;

/// <summary>The boundary between trusted workflow metadata, Mofta7 scopes and the Portal contract.</summary>
internal static class InboxMapping
{
	private const string Application = "Orchestra";
	internal static readonly TimeSpan RuleLifetime = TimeSpan.FromDays(30);

	internal static string Connection(RemoteMcp server)
	{
		var auth = server.Auth!;
		return Connection(server.Name, server.Endpoint, auth.TenantId, auth.ClientId, auth.RedirectUri,
			auth.Scopes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
	}

	private static string Connection(string name, string endpoint, Guid tenant, Guid client, string redirect,
		IReadOnlyList<string> normalizedScopes) => Metadata.Fingerprint(name, endpoint, tenant, client, redirect, normalizedScopes);

	private static ImmutableDictionary<string, string> Attributes(McpStepRequester requester, string endpoint, Guid tenant, Guid client)
	{
		var fields = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
		fields["workflow"] = requester.Workflow;
		fields["version"] = requester.Version;
		fields["trigger"] = requester.Trigger;
		if (requester.SourcePath is not null)
			fields["source"] = requester.SourcePath;
		fields["endpoint"] = endpoint;
		fields["tenant"] = tenant.ToString();
		fields["client"] = client.ToString();
		return fields.ToImmutable();
	}

	internal static AccessRequest Access(McpStepRequester requester, RemoteMcp server) =>
		new(Application, requester.RunId, requester.Step, server.AllowedTools!, requester.Purpose, requester.DefinitionHash)
		{
			Attributes = Attributes(requester, server.Endpoint, server.Auth!.TenantId, server.Auth.ClientId)
				.Add("redirect", server.Auth.RedirectUri)
		};

	// Reproduce the 0.19.x scope from the live target and selected account. Neither an account label nor
	// the stored request alone proves this binding. Run and trigger are attribution, not authorization.
	internal static string Scope(AccessContext context)
	{
		var a = context.Attributes;
		var connection = Connection(context.Resource, a["endpoint"], Guid.Parse(a["tenant"]), Guid.Parse(a["client"]),
			a["redirect"], context.Scopes);
		return Metadata.Fingerprint(connection, context.Capabilities, context.Account!.Id, a.GetValueOrDefault("source"),
			a["workflow"], a["version"], context.Revision, context.Action, context.Purpose);
	}

	private static InboxRequest Project(AccessContext context, string state)
	{
		var a = context.Attributes;
		var requester = new McpStepRequester(a["workflow"], a["version"], context.OperationId, context.Action, a["trigger"],
			context.Purpose, a.GetValueOrDefault("source"), context.Revision);
		return new(a.GetValueOrDefault("originalId") ?? context.RequestId.ToString("N"), context.Created, requester,
			context.Resource, a["endpoint"], Guid.Parse(a["tenant"]), Guid.Parse(a["client"]), [.. context.Scopes],
			[.. context.Capabilities], state, a.GetValueOrDefault("display") ?? context.Account?.DisplayName, Tool: context.Capability);
	}

	internal static InboxRequest Pending(PendingRequest item) => Project(item.Context,
		item.Kind == ChallengeKind.Approval ? "AwaitingApproval" : item.SigningInBy is null ? "AwaitingSignIn" : "SigningIn") with
	{
		Group = item.GroupId.ToString("N"),
		ReviewedBy = item.SigningInBy,
		Decision = item.SigningInBy is null ? null : "OperatorStartedSignIn"
	};

	private static string? Decision(ApprovalDecision? decision) => decision switch
	{
		ApprovalDecision.Deny => "OperatorDenied",
		ApprovalDecision.Remember => "OperatorRemembered",
		ApprovalDecision.AllowOnce => "OperatorAllowedOnce",
		ApprovalDecision.SavedGrant => "SavedRule",
		ApprovalDecision.AutoApproved => "AutoApproved",
		_ => null
	};

	internal static InboxRequest Admission(AccessLease lease) => Project(lease.Context, "Discovering") with
	{
		Decision = Decision(lease.Permit!.Decision),
		ReviewedBy = lease.Permit.Reviewer,
		GrantRequestId = lease.Permit.Grant?.Context.RequestId.ToString("N")
	};

	internal static InboxRule Rule(ApprovalGrant grant)
	{
		var id = grant.Context.RequestId.ToString("N");
		var scope = grant.Context.Attributes.ContainsKey("originalState")
			? Original(grant.Context)
			: Project(grant.Context, "Discovering") with { Decision = "OperatorRemembered", ReviewedBy = grant.Reviewer, GrantRequestId = id };
		return new(id, grant.ExpiresAt!.Value, scope);
	}

	// Keep the SDK's live attribution (including parent renewal and grant IDs) for host-specific
	// errors. Only the safe classification and diagnostics are included, never the exception.
	internal static AuditEvent HostFailure(AuditEvent failed, AuthFailure error)
	{
		var context = failed.Context!;
		var fields = context.Attributes.SetItem("failure", error.State);
		if (error.Code is not null)
			fields = fields.SetItem("code", error.Code);
		if (error.Correlation is not null)
			fields = fields.SetItem("correlation", error.Correlation);
		return failed with { Context = context with { Attributes = fields } };
	}

	internal static InboxRequest Audit(AuditEvent entry)
	{
		var context = entry.Context!;
		if (context.Attributes.ContainsKey("originalState") && entry.Stage != AccessStage.GrantRevoked)
		{
			var original = Original(context);
			return entry.Stage == AccessStage.Interrupted ? original with { State = "Interrupted", Group = null } : original;
		}
		var state = entry.Stage switch
		{
			AccessStage.Validating => "Discovering",
			AccessStage.TokenAcquired => "TokenAcquiredSilently",
			AccessStage.GrantRevoked => "RuleRevoked",
			AccessStage.Failed when entry.Error is { } error => AuthFailure.Label(error),
			AccessStage.Failed => context.Attributes.GetValueOrDefault("failure") ?? "ConnectionFailed",
			_ => entry.Stage.ToString()
		};
		return Project(context, state) with
		{
			Decision = entry.Stage switch
			{
				AccessStage.SigningIn => "OperatorStartedSignIn",
				AccessStage.SignedIn => "OperatorSignedIn",
				AccessStage.GrantRevoked => "OperatorRevoked",
				_ when entry.Error == AuthError.Denied => "OperatorDenied",
				_ => Decision(entry.Decision)
			},
			Group = entry.Stage == AccessStage.Interrupted ? null : entry.GroupId?.ToString("N"),
			Code = entry.ProviderCode is { } n ? $"AADSTS{n}" : context.Attributes.GetValueOrDefault("code"),
			CorrelationId = entry.CorrelationId?.ToString() ?? context.Attributes.GetValueOrDefault("correlation"),
			ReviewedBy = entry.Reviewer,
			GrantRequestId = entry.GrantRequestId?.ToString("N")
		};
	}

	// Copy only typed, non-secret fields. Older events have no account ID or redirect. Never invent either.
	internal static AuditEvent Archive(InboxRequest row, DateTimeOffset at)
	{
		var r = row.Requester;
		var fields = Attributes(r, row.Endpoint, row.Tenant, row.Client).ToBuilder();
		fields["originalId"] = row.Id;
		fields["originalState"] = row.State;
		if (row.Account is not null)
			fields["display"] = row.Account;
		if (row.Decision is not null)
			fields["decision"] = row.Decision;
		if (row.Group is not null)
			fields["group"] = row.Group;
		if (row.ReviewedBy is not null)
			fields["reviewer"] = row.ReviewedBy;
		if (row.GrantRequestId is not null)
			fields["grant"] = row.GrantRequestId;
		if (row.Code is not null)
			fields["code"] = row.Code;
		if (row.CorrelationId is not null)
			fields["correlation"] = row.CorrelationId;
		if (!Guid.TryParseExact(row.Id, "N", out var id))
			id = Guid.ParseExact(Metadata.Fingerprint(row.Id)[..32], "N");
		var context = new AccessContext(id, Application, r.RunId, r.Step, r.Purpose, r.DefinitionHash, null,
			[.. row.Tools], "unbound", row.Server, new Uri(row.Endpoint).AbsoluteUri, [.. row.Scopes], null)
		{ Attributes = fields.ToImmutable(), Created = row.Created, Capability = row.Tool };
		var stage = row.State is "Checking" or "AwaitingApproval" or "AwaitingSignIn" or "SigningIn" or "Discovering" or "TokenRequested"
			? Enum.Parse<AccessStage>(row.State) : AccessStage.Imported;
		return new(at, stage, context);
	}

	private static InboxRequest Original(AccessContext context)
	{
		var a = context.Attributes;
		return Project(context, a["originalState"]) with
		{
			Decision = a.GetValueOrDefault("decision"),
			Group = a.GetValueOrDefault("group"),
			ReviewedBy = a.GetValueOrDefault("reviewer"),
			GrantRequestId = a.GetValueOrDefault("grant"),
			Code = a.GetValueOrDefault("code"),
			CorrelationId = a.GetValueOrDefault("correlation")
		};
	}
}
