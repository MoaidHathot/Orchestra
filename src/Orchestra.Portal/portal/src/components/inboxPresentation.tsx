import { Icons } from '../icons';

export interface InboxRequest {
	id: string;
	created: string;
	server: string;
	endpoint: string;
	tenant: string;
	client: string;
	scopes: string[];
	tools: string[];
	state: string;
	group?: string;
	decision?: string;
	account?: string;
	code?: string;
	correlationId?: string;
	reviewedBy?: string;
	grantRequestId?: string;
	tool?: string;
	requester: {
		workflow: string;
		version: string;
		runId: string;
		step: string;
		trigger: string;
		purpose: string;
		definitionHash?: string;
		sourcePath?: string;
	};
}
export interface Audit {
	sequence: number;
	at: string;
	request: InboxRequest;
}
export interface Snapshot {
	pending: InboxRequest[];
	history: Audit[];
	rules: { id: string; expires: string; scope: InboxRequest }[];
	// Only the full, operator-authenticated inbox snapshot includes workspace settings.
	autoApprove?: boolean;
	connectionsOutsideInbox?: string[];
}
/** Protected /attention projection. No decision handles or account data are needed on cards. */
export interface InboxRunWait {
	runId: string;
	step: string;
	server: string;
	state: string;
}
export type Pane = 'pending' | 'rules' | 'activity';

const labels: Record<string, string> = {
	AwaitingApproval: 'Approval needed',
	AwaitingSignIn: 'Sign-in needed',
	SigningIn: 'Signing in',
	Ready: 'Access ready',
	Checking: 'Checking access',
	Discovering: 'Checking tools',
	TokenRequested: 'Token requested',
	TokenAcquiredSilently: 'Token acquired silently',
	PolicyBlocked: 'Blocked by policy',
	RuleRevoked: 'Rule revoked',
	SavedRule: 'Saved rule',
	AutoApproved: 'Auto-approved',
	OperatorAllowedOnce: 'Allowed once',
	OperatorRemembered: 'Rule saved',
	OperatorDenied: 'Denied',
	OperatorRevoked: 'Revoked',
	OperatorSignedIn: 'Signed in',
	OperatorStartedSignIn: 'Sign-in started',
	SignInRequired: 'Sign-in required',
	SignInCancelled: 'Sign-in cancelled',
	OperatorNotConfigured: 'Operator access unavailable',
};
export function label(value: string) {
	return (
		labels[value] ??
		value
			.replace(/([a-z])([A-Z])/g, '$1 $2')
			.replace(/([a-z]) ([A-Z])/g, (_, a: string, b: string) => a + ' ' + b.toLowerCase())
	);
}
export function actionable(state: string) {
	return state === 'AwaitingApproval' || state === 'AwaitingSignIn' || state === 'SigningIn';
}
function routine(state: string) {
	return state === 'TokenRequested' || state === 'TokenAcquiredSilently';
}
function tone(state: string) {
	return actionable(state)
		? 'attention'
		: state === 'Ready' || state === 'TokenAcquiredSilently'
			? 'success'
			: /Blocked|Failed|Denied|Expired|Changed|Required|Unavailable/.test(state)
				? 'issue'
				: 'neutral';
}
export function service(server: string) {
	return (
		({ workiq: 'Work IQ', calendar: 'Calendar', mail: 'Mail', me: 'Me' } as Record<string, string>)[server] ??
		server
	);
}
export function time(iso: string, exact = false) {
	const date = new Date(iso);
	return Number.isNaN(+date)
		? 'Unknown time'
		: date.toLocaleString(undefined, {
				dateStyle: exact ? 'medium' : 'short',
				timeStyle: exact ? 'medium' : 'short',
			});
}
function badge(state: string) {
	return <span className={'inbox-badge ' + tone(state)}>{label(state)}</span>;
}
function toolsText(r: InboxRequest) {
	return `${r.tools.length} ${r.tools.length === 1 ? 'tool' : 'tools'}`;
}
function origin(endpoint: string) {
	try {
		return new URL(endpoint).host;
	} catch {
		return endpoint;
	}
}
function RunTitle({ r }: { r: InboxRequest }) {
	return (
		<div className="inbox-run-title">
			<strong>{r.requester.workflow}</strong>
			<span>
				<Icons.Steps />
				{r.requester.step}
			</span>
		</div>
	);
}
function Facts({ fields }: { fields: [string, string | undefined][] }) {
	return (
		<dl className="inbox-facts">
			{fields
				.filter(([, v]) => v)
				.map(([k, v]) => (
					<div key={k}>
						<dt>{k}</dt>
						<dd>{v}</dd>
					</div>
				))}
		</dl>
	);
}
function Details({ r, ruleId, showPurpose = true }: { r: InboxRequest; ruleId?: string; showPurpose?: boolean }) {
	return (
		<details className="inbox-detail">
			<summary>Request details</summary>
			<Facts
				fields={[
					...(showPurpose ? [['Purpose', r.requester.purpose] as [string, string]] : []),
					['Allowed tools', r.tools.join(', ')],
					['Requesting tool', r.tool],
					['Account', r.account ?? 'Not selected'],
					['Endpoint', r.endpoint],
					['Tenant', r.tenant],
					['Client', r.client],
					['Delegated scopes', r.scopes.join(', ')],
					['Workflow version', r.requester.version],
					['Run ID', r.requester.runId],
					['Trigger', r.requester.trigger],
					['Definition', r.requester.sourcePath],
					['Definition hash', r.requester.definitionHash],
					['Request ID', r.id],
					['Created', time(r.created, true)],
					['Decision', r.decision ? label(r.decision) : undefined],
					[
						'Reviewed by',
						r.reviewedBy?.startsWith('local-session:') ? 'Local Orchestra session' : r.reviewedBy,
					],
					['Saved rule from request', ruleId ?? r.grantRequestId],
					['Diagnostic code', r.code],
					['Correlation ID', r.correlationId],
				]}
			/>
		</details>
	);
}

export function PendingRequests({
	requests,
	busy,
	decide,
}: {
	requests: InboxRequest[];
	busy: boolean;
	decide: (r: InboxRequest, decision: string) => void;
}) {
	const signs = new Set<string>();
	return (
		<div className="inbox-stack">
			{requests.map((r) => {
				const sign = r.state === 'AwaitingSignIn' || r.state === 'SigningIn';
				const first = !!r.group && !signs.has(r.group);
				if (sign && r.group) signs.add(r.group);
				return (
					<article className="inbox-card inbox-request" key={r.id}>
						<div className="inbox-row">
							<span className="inbox-service">
								<Icons.Lock />
								{service(r.server)}
							</span>
							{badge(r.state)}
						</div>
						<RunTitle r={r} />
						<p className="inbox-run-context">
							Run <code>{r.requester.runId}</code> · {r.requester.trigger} · v{r.requester.version}
						</p>
						<p>{r.requester.purpose}</p>
						<div className="inbox-access">
							<div>
								<b>Account</b> {r.account ?? 'Not yet selected'}
							</div>
							<div>
								<b>Service</b> {origin(r.endpoint)}
							</div>
							<div>
								<b>Tools requested</b>{' '}
								{r.tools.map((t) => (
									<code key={t}>{t}</code>
								))}
							</div>
							<div>
								<b>Scopes</b> {r.scopes.join(', ')}
							</div>
						</div>
						<Details r={r} showPurpose={false} />
						{sign ? (
							<p className="inbox-action-hint">
								Sign in opens Microsoft’s sign-in page. Tool access is decided separately.
							</p>
						) : (
							requests.some((other) => other.id !== r.id && !!r.group && other.group === r.group) && (
								<p className="inbox-action-hint">
									Allow once applies to this run. Remembering also covers matching requests.
								</p>
							)
						)}
						<div className="inbox-decisions">
							{sign ? (
								first ? (
									<button
										className="btn btn-primary"
										disabled={busy || r.state === 'SigningIn'}
										onClick={() => decide(r, 'sign-in')}
									>
										Sign in to {r.server}
									</button>
								) : (
									<span>Uses the shared sign-in above.</span>
								)
							) : (
								<>
									<button
										className="btn btn-primary"
										disabled={busy}
										onClick={() => decide(r, 'allow-once')}
									>
										Allow once
									</button>
									<button
										className="btn"
										disabled={busy || !r.requester.definitionHash}
										onClick={() => decide(r, 'remember')}
									>
										Remember for this step (30 days)
									</button>
								</>
							)}
							<button
								className="btn inbox-deny"
								disabled={busy || r.state === 'SigningIn'}
								onClick={() => decide(r, 'deny')}
							>
								Deny
							</button>
						</div>
					</article>
				);
			})}
		</div>
	);
}

export function SavedRules({
	rules,
	busy,
	revoke,
}: {
	rules: Snapshot['rules'];
	busy: boolean;
	revoke: (id: string) => void;
}) {
	return (
		<div className="inbox-stack">
			{rules.map(({ id, scope: r, expires }) => (
				<article key={id} className="inbox-card">
					<div className="inbox-row">
						<span className="inbox-service">
							<Icons.Shield />
							{service(r.server)}
						</span>
						<span className="inbox-meta">
							Expires{' '}
							<time dateTime={expires} title={time(expires, true)}>
								{new Date(expires).toLocaleDateString(undefined, {
									month: 'short',
									day: 'numeric',
									year: 'numeric',
								})}
							</time>
						</span>
					</div>
					<RunTitle r={r} />
					<p className="inbox-meta">
						{r.account ?? 'Account not recorded'} <span aria-hidden="true">·</span> {toolsText(r)}
					</p>
					<div className="inbox-rule-foot">
						<Details r={r} ruleId={id} />
						<button
							type="button"
							className="btn inbox-deny"
							disabled={busy}
							aria-label={`Revoke rule for ${r.requester.workflow}, ${r.requester.step}`}
							onClick={() => revoke(id)}
						>
							Revoke
						</button>
					</div>
				</article>
			))}
		</div>
	);
}

function AuditGroup({ events }: { events: Audit[] }) {
	const { request: r, at } = events[0];
	return (
		<details className="inbox-audit">
			<summary>
				<span className="inbox-audit-name">
					<b>{service(r.server)}</b>{' '}
					<span>
						{r.requester.workflow} · {r.requester.step}
					</span>
				</span>
				{badge(r.state)}
				<time dateTime={at} title={time(at, true)}>
					{time(at)}
				</time>
			</summary>
			<div className="inbox-audit-body">
				{r.state === 'PolicyBlocked' && (
					<p>
						The identity provider blocked this request. Review its policy using the diagnostic details
						below.
					</p>
				)}
				{r.code && (
					<p>
						Diagnostic code: <code>{r.code}</code>
					</p>
				)}
				<ol aria-label="Request timeline">
					{events.map((e) => (
						<li key={e.sequence}>
							<time dateTime={e.at}>{time(e.at, true)}</time>
							<span>
								{label(e.request.state)}
								{e.request.decision ? ` · ${label(e.request.decision)}` : ''}
							</span>
						</li>
					))}
				</ol>
				<Details r={r} />
			</div>
		</details>
	);
}

export function Activity({ history }: { history: Audit[] }) {
	const groups = new Map<string, Audit[]>();
	for (const e of history) {
		const list = groups.get(e.request.id);
		if (list) list.push(e);
		else groups.set(e.request.id, [e]);
	}
	const all = [...groups.values()],
		regular = all.filter((es) => !es.every((e) => routine(e.request.state))),
		quiet = all.filter((es) => es.every((e) => routine(e.request.state)));
	return (
		<>
			<div className="inbox-stack">
				{regular.map((es) => (
					<AuditGroup events={es} key={es[0].request.id} />
				))}
			</div>
			{quiet.length > 0 && (
				<details className="inbox-routine">
					<summary>
						Routine token activity <span>{quiet.length}</span>
					</summary>
					<div className="inbox-stack">
						{quiet.map((es) => (
							<AuditGroup events={es} key={es[0].request.id} />
						))}
					</div>
				</details>
			)}
		</>
	);
}
