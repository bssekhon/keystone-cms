import { useCallback, useEffect, useState } from 'react';
import { AiStatus, api, ApiKeyView, fmtDate, SemanticStatus, UserView, WebhookDelivery, WebhookView } from '../api';
import { Confirm, useAction, useApp } from '../ui';

/** Admin: API keys and MCP for AI agents, webhooks, AI writing help, semantic search and the AI-readable site. */
export function IntegrationsView() {
  const { config } = useApp();
  const cd = config.deliveryBaseUrl ? config.deliveryBaseUrl.replace(/\/$/, '') : '';
  return (
    <>
      <div className="crumb">Control Panel · Integrations</div>
      <div className="title"><h1>Integrations</h1></div>
      <p className="muted ig-lead">Connect AI agents and other programs to Keystone. Agents work through an API key that acts as an Author:
        they can read content, write drafts and submit them for approval, but approving and publishing always stay with people.</p>
      <ApiKeys />
      <McpHelp />
      <Webhooks />
      <AiSection />
      <SemanticSection cd={cd} />
      <section className="panel ig">
        <h2>For AI readers of the website</h2>
        <p className="muted">Published pages are also served in forms AI tools read easily. Nothing to set up.</p>
        <ul className="ig-list">
          <li><code>{cd}/llms.txt</code>: a list of every page with a short description and a link to its Markdown.</li>
          <li><code>{cd}/about.md</code>: any page as Markdown (the home page is <code>/index.md</code>). Personalized parts show their default.</li>
          <li>Every HTML page carries schema.org JSON-LD (Article for article templates, WebPage otherwise).</li>
          <li><code>/api/cm/openapi.json</code> on this site describes the authoring API for programs that use an API key.</li>
        </ul>
      </section>
    </>
  );
}

function ApiKeys() {
  const { modal } = useApp();
  const [keys, setKeys] = useState<ApiKeyView[] | null>(null);
  const [users, setUsers] = useState<UserView[]>([]);
  const [form, setForm] = useState({ name: '', userId: '', scope: 'draft', expires: '90' });
  const [secret, setSecret] = useState<{ name: string; value: string } | null>(null);
  const { run, busy } = useAction();
  const load = useCallback(async () => setKeys(await api.apiKeys()), []);
  useEffect(() => { load().catch(() => setKeys([])); api.users().then(setUsers).catch(() => setUsers([])); }, [load]);
  const authors = users.filter(u => u.role === 'Author' && u.enabled);

  return (
    <section className="panel ig">
      <h2>API keys</h2>
      <p className="muted">A key acts as one Author account, so item security and workflow apply as they would to a person. <b>Read</b> keys can only read;
        <b> Draft</b> keys can also create items, edit fields, add language versions and submit drafts for approval. No key can approve, publish, delete,
        change layout, or see users or form submissions. Create a separate Author account for each agent (for example <code>keystone\claude-agent</code>) so
        its edits are easy to spot in version history.</p>
      {secret && <div className="ig-secret" role="status">
        <b>Copy the key for “{secret.name}” now. It won't be shown again.</b>
        <div className="ig-copy"><code>{secret.value}</code><button className="mini" onClick={() => navigator.clipboard?.writeText(secret.value)}>Copy</button>
          <button className="mini" onClick={() => setSecret(null)}>Done</button></div>
      </div>}
      {keys && keys.length > 0 && <div className="scroll"><table className="ig-t"><thead><tr><th>Name</th><th>Acts as</th><th>Scope</th><th>Key starts</th><th>Last used</th><th>Expires</th><th /></tr></thead><tbody>
        {keys.map(k => <tr key={k.id}>
          <td><b>{k.name}</b></td><td>{k.userName}</td>
          <td><span className={'chip ' + (k.scope === 'draft' ? 'warn' : '')}>{k.scope === 'draft' ? 'Draft' : 'Read'}</span></td>
          <td><code>{k.prefix}…</code></td>
          <td>{k.lastUsedUtc ? fmtDate(k.lastUsedUtc) : <span className="muted">Never</span>}</td>
          <td>{k.expired ? <span className="no">Expired</span> : k.expiresUtc ? fmtDate(k.expiresUtc) : 'Never'}</td>
          <td><button className="mini" onClick={() => modal(<Confirm title={`Revoke “${k.name}”?`} text="Programs using this key stop working within about 10 seconds." action="Revoke key"
            onClose={() => modal(null)} onConfirm={async () => { modal(null); if (await run(() => api.revokeApiKey(k.id), 'Key revoked.')) load(); }} />)}>Revoke</button></td>
        </tr>)}
      </tbody></table></div>}
      {keys && keys.length === 0 && <p className="muted">No keys yet.</p>}
      <h3>New key</h3>
      {authors.length === 0 ? <p className="muted">Keys act as an Author account. Create one under <a href="#users">Users</a> first.</p> :
        <form className="ig-form" onSubmit={async e => {
          e.preventDefault();
          let made: { key: ApiKeyView; secret: string } | null = null;
          if (await run(async () => { made = await api.createApiKey({ name: form.name, userId: form.userId || authors[0].id, scope: form.scope, expiresInDays: form.expires ? Number(form.expires) : null }); })) {
            const m = made as { key: ApiKeyView; secret: string } | null;
            if (m) setSecret({ name: m.key.name, value: m.secret });
            setForm(f => ({ ...f, name: '' })); load();
          }
        }}>
          <label>Name<input required maxLength={80} placeholder="Claude authoring agent" value={form.name} onChange={e => setForm(f => ({ ...f, name: e.target.value }))} /></label>
          <label>Acts as<select value={form.userId || authors[0].id} onChange={e => setForm(f => ({ ...f, userId: e.target.value }))}>
            {authors.map(u => <option key={u.id} value={u.id}>{u.fullName} ({u.userName})</option>)}</select></label>
          <label>Scope<select value={form.scope} onChange={e => setForm(f => ({ ...f, scope: e.target.value }))}>
            <option value="read">Read only</option><option value="draft">Read and write drafts</option></select></label>
          <label>Expires<select value={form.expires} onChange={e => setForm(f => ({ ...f, expires: e.target.value }))}>
            <option value="30">In 30 days</option><option value="90">In 90 days</option><option value="365">In a year</option><option value="">Never</option></select></label>
          <button className="pri" disabled={busy}>Create key</button>
        </form>}
    </section>
  );
}

function McpHelp() {
  const url = `${location.origin}/mcp`;
  const cli = `claude mcp add --transport http keystone ${url} --header "Authorization: Bearer <your key>"`;
  const json = JSON.stringify({ mcpServers: { keystone: { type: 'http', url, headers: { Authorization: 'Bearer <your key>' } } } }, null, 2);
  return (
    <section className="panel ig">
      <h2>Connect an AI agent (MCP)</h2>
      <p className="muted">Keystone runs a Model Context Protocol server at <code>{url}</code>. Give the agent an API key. Its tools: list and read items,
        search content, describe templates and, with a Draft key, create items, edit fields, add a language version and submit for approval.</p>
      <h3>Claude Code</h3>
      <pre className="ig-pre">{cli}</pre>
      <h3>Other MCP clients (JSON config)</h3>
      <pre className="ig-pre">{json}</pre>
      <p className="muted">Keep the key out of shared files: most clients can read it from an environment variable. In production, put CM behind HTTPS.</p>
    </section>
  );
}

function Webhooks() {
  const { modal } = useApp();
  const [data, setData] = useState<{ hooks: WebhookView[]; deliveries: WebhookDelivery[] } | null>(null);
  const [form, setForm] = useState({ name: '', url: '' });
  const [secret, setSecret] = useState<{ name: string; value: string } | null>(null);
  const { run, busy } = useAction();
  const load = useCallback(async () => setData(await api.webhooks()), []);
  useEffect(() => { load().catch(() => setData({ hooks: [], deliveries: [] })); }, [load]);
  const name = (id: string) => data?.hooks.find(h => h.id === id)?.name ?? 'Deleted webhook';

  return (
    <section className="panel ig">
      <h2>Webhooks</h2>
      <p className="muted">After each publish that changes something, Keystone POSTs JSON to these addresses: the items published, the routes rebuilt and
        removed items (<code>publish.completed</code>). Use it to refresh a search index, a front end or an AI pipeline. Each request is signed:
        <code> X-Keystone-Signature: sha256=HMAC(secret, timestamp + "." + body)</code> with the timestamp in <code>X-Keystone-Timestamp</code>.
        Failed deliveries are retried twice (after 10 and 60 seconds).</p>
      {secret && <div className="ig-secret" role="status">
        <b>Signing secret for “{secret.name}”. Copy it now; it won't be shown again.</b>
        <div className="ig-copy"><code>{secret.value}</code><button className="mini" onClick={() => navigator.clipboard?.writeText(secret.value)}>Copy</button>
          <button className="mini" onClick={() => setSecret(null)}>Done</button></div>
      </div>}
      {data && data.hooks.length > 0 && <div className="scroll"><table className="ig-t"><thead><tr><th>Name</th><th>Address</th><th>Status</th><th /></tr></thead><tbody>
        {data.hooks.map(h => <tr key={h.id}>
          <td><b>{h.name}</b></td><td className="ig-url"><code>{h.url}</code></td>
          <td>{h.enabled ? <span className="ok">On</span> : <span className="skip">Paused</span>}</td>
          <td className="uacts">
            <button className="mini" onClick={async () => { if (await run(() => api.pingWebhook(h.id), 'Ping sent.')) setTimeout(load, 1500); }}>Send test</button>
            <button className="mini" onClick={async () => { if (await run(() => api.updateWebhook(h.id, { ...h, enabled: !h.enabled }), h.enabled ? 'Paused.' : 'Turned on.')) load(); }}>{h.enabled ? 'Pause' : 'Turn on'}</button>
            <button className="mini" onClick={() => modal(<Confirm title={`Delete “${h.name}”?`} text="Keystone stops sending to this address." action="Delete webhook"
              onClose={() => modal(null)} onConfirm={async () => { modal(null); if (await run(() => api.deleteWebhook(h.id), 'Webhook deleted.')) load(); }} />)}>Delete</button>
          </td>
        </tr>)}
      </tbody></table></div>}
      <form className="ig-form" onSubmit={async e => {
        e.preventDefault();
        let made: { hook: WebhookView; secret: string } | null = null;
        if (await run(async () => { made = await api.createWebhook({ name: form.name, url: form.url, events: ['publish.completed'] }); }, 'Webhook added.')) {
          const m = made as { hook: WebhookView; secret: string } | null;
          if (m) setSecret({ name: m.hook.name, value: m.secret });
          setForm({ name: '', url: '' }); load();
        }
      }}>
        <label>Name<input required maxLength={80} placeholder="Search re-index" value={form.name} onChange={e => setForm(f => ({ ...f, name: e.target.value }))} /></label>
        <label className="wide">Address<input required type="url" placeholder="https://example.com/hooks/keystone" value={form.url} onChange={e => setForm(f => ({ ...f, url: e.target.value }))} /></label>
        <button className="pri" disabled={busy}>Add webhook</button>
      </form>
      {data && data.deliveries.length > 0 && <>
        <h3>Recent deliveries</h3>
        <div className="scroll"><table className="ig-t"><thead><tr><th>When</th><th>Webhook</th><th>Event</th><th>Attempt</th><th>Result</th></tr></thead><tbody>
          {data.deliveries.map(d => <tr key={d.id + d.attempt}>
            <td>{fmtDate(d.utc)}</td><td>{name(d.webhookId)}</td><td><code>{d.event}</code></td><td>{d.attempt}</td>
            <td>{d.ok ? <span className="ok">✓ {d.status}</span> : <span className="no">✗ {d.error}</span>}</td>
          </tr>)}
        </tbody></table></div>
        <button className="mini" onClick={load}>Refresh</button>
      </>}
    </section>
  );
}

function AiSection() {
  const [s, setS] = useState<AiStatus | null>(null);
  useEffect(() => { api.aiStatus().then(setS).catch(() => setS(null)); }, []);
  return (
    <section className="panel ig">
      <h2>AI writing help</h2>
      {s?.enabled
        ? <p><span className="ok">✓ On</span> <span className="muted">using {s.model}. Editors see a “Write with AI” button on text fields: draft, improve, shorten,
          summarize, SEO title or description, translate, and image alt text. Suggestions are only applied when the editor chooses, and the item's history
          notes where AI helped.</span></p>
        : <p className="muted">Off. To turn it on, set an Anthropic API key for CM in <code>Keystone:Ai:ApiKey</code> (or the <code>ANTHROPIC_API_KEY</code> environment
          variable) and restart CM. Content you send for a suggestion goes to Anthropic's API.</p>}
    </section>
  );
}

function SemanticSection({ cd }: { cd: string }) {
  const [s, setS] = useState<SemanticStatus | null>(null);
  const { run, busy } = useAction();
  const [last, setLast] = useState<number | null>(null);
  const load = useCallback(() => api.semanticStatus().then(setS).catch(() => setS(null)), []);
  useEffect(() => { load(); }, [load]);
  return (
    <section className="panel ig">
      <h2>Search by meaning</h2>
      <p className="muted">Finds pages that answer a question even when they don't share its words: the base for a “chat with our site” assistant.
        Keystone stores an embedding for each passage of each published page, updated after every publish. Delivery answers
        <code> {cd}/api/search/semantic?q=your question</code> with the best passage per page.</p>
      {s?.enabled ? <>
        <p><span className="ok">✓ On</span> <span className="muted">using {s.model}.{s.lastRunUtc && ` Last update ${fmtDate(s.lastRunUtc)}.`}</span></p>
        {s.lastError && <p className="no">Last update failed: {s.lastError}</p>}
        <button disabled={busy} onClick={async () => {
          let n = 0;
          if (await run(async () => { n = (await api.semanticRebuild()).passages; })) { setLast(n); load(); }
        }}>{busy ? 'Rebuilding…' : 'Rebuild for all published pages'}</button>
        {last !== null && <span className="muted"> {last} passages indexed.</span>}
      </> : <p className="muted">Off. It needs an embeddings service, which Anthropic doesn't offer: set a Voyage AI key in <code>Keystone:Semantic:ApiKey</code> (or
        <code> VOYAGE_API_KEY</code>) for both CM and CD, restart, then rebuild here. Another service with the same API shape works by changing
        <code> Endpoint</code> and <code>Model</code>.</p>}
    </section>
  );
}

