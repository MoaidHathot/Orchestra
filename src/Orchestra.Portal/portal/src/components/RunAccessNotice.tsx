import { Icons } from '../icons';
import { label, service, type InboxRunWait } from './inboxPresentation';

interface Props {
  waits?: InboxRunWait[];
  checking?: string[];
  onReview: () => void;
  compact?: boolean;
}

/** Ordinary run telemetry exposes only the preflight; exact operator waits come from the connected inbox. */
export default function RunAccessNotice({ waits = [], checking = [], onReview, compact }: Props) {
  if (!waits.length && !checking.length) return null;
  const approval = waits.some(w => w.state === 'AwaitingApproval');
  const signIn = waits.some(w => w.state === 'AwaitingSignIn');
  const title = approval && signIn ? 'Sign-in and approval needed' : approval ? 'Approval needed'
    : signIn ? 'Sign-in needed' : waits.length ? 'Signing in' : 'Checking MCP access';
  const details = waits.length ? [...new Set(waits.map(w => `${w.step} · ${service(w.server)}: ${label(w.state)}`))] : checking;
  return <div className={`run-access-notice${compact ? ' compact' : ''}`}>
    <div role="status">
      <strong><Icons.Lock /> {title}</strong>
      {!compact && <ul>{details.map(detail => <li key={detail}>{detail}</li>)}</ul>}
      {!compact && waits.length > 0 && <small>Time spent waiting counts toward the step timeout.</small>}
    </div>
    <button type="button" className="btn btn-sm" onClick={e => { e.stopPropagation(); onReview(); }}>
      {waits.length ? `Review access (${waits.length})` : 'Open authentication inbox'}
    </button>
  </div>;
}
