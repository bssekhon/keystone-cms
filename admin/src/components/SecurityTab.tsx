import { useCallback, useEffect, useState } from 'react';
import { api, ItemDetail, RuleDto, SecurityView } from '../api';
import { useAction } from '../ui';

const RIGHTS = [['read', 'View'], ['write', 'Edit'], ['create', 'Create'], ['delete', 'Delete']] as const;
type RightKey = typeof RIGHTS[number][0];

export function SecurityTab({ item, onChange }: { item: ItemDetail; onChange: () => void }) {
  const [view, setView] = useState<SecurityView | null>(null);
  const [addUser, setAddUser] = useState('');
  const [pending, setPending] = useState<string[]>([]);
  const { run } = useAction();
  const load = useCallback(async () => setView(await api.security(item.id)), [item.id]);
  useEffect(() => { load().catch(() => setView(null)); }, [load]);
  if (!view) return <p className="muted">Loading…</p>;
  // A user row with no rights set yet exists only here until a right is chosen.
  const rows = [...view.rows, ...pending.filter(a => !view.rows.some(r => r.account === a)).map(a => {
    const u = view.users.find(x => 'user:' + x.id === a)!;
    const unknown = { allowed: true, from: null, via: null };
    return { account: a, label: u.fullName, role: u.role, rule: null, effective: { read: unknown, write: unknown, create: unknown, delete: unknown }, pending: true };
  })];

  const rules = (): RuleDto[] => rows.map(r => r.rule ?? { account: r.account, read: null, write: null, create: null, delete: null });
  const save = async (next: RuleDto[], ok: string) => {
    if (await run(() => api.saveSecurity(item.id, next.filter(r => r.read !== null || r.write !== null || r.create !== null || r.delete !== null || r.account.startsWith('user:'))), ok)) {
      await load(); setPending([]); onChange();
    }
  };
  const set = (account: string, right: RightKey, value: string) => {
    const next = rules().map(r => r.account === account ? { ...r, [right]: value === '' ? null : value === 'allow' } : r);
    save(next, `Saved: ${RIGHTS.find(x => x[0] === right)![1]} ${value || 'inherited'}.`);
  };
  const addable = view.users.filter(u => !rows.some(r => r.account === 'user:' + u.id));

  return (
    <>
      <p>Rights set here apply to <b>{item.name}</b> and everything under it, unless an item lower in the tree overrides them.
        A rule for a specific user wins over their role's rule. Admins always have full access.</p>
      <div className="scroll"><table><thead><tr><th>Account</th>{RIGHTS.map(([, l]) => <th key={l}>{l}</th>)}</tr></thead><tbody>
        {rows.map(row => (
          <tr key={row.account}>
            <td><b>{row.label}</b> <span className="muted">{row.account.startsWith('role:') ? 'role' : `user · ${row.role}`}</span>
              {row.account.startsWith('user:') && <><br /><button className="mini" onClick={() => 'pending' in row ? setPending(p => p.filter(a => a !== row.account)) : save(rules().filter(r => r.account !== row.account), 'User rule removed.')}>Remove</button></>}</td>
            {RIGHTS.map(([k]) => {
              const cur = row.rule?.[k];
              const eff = row.effective[k];
              return (
                <td key={k}>
                  <select aria-label={`${k} for ${row.label}`} value={cur === null || cur === undefined ? '' : cur ? 'allow' : 'deny'} onChange={e => set(row.account, k, e.target.value)}>
                    <option value="">Inherit</option><option value="allow">Allow</option><option value="deny">Deny</option>
                  </select>
                  {'pending' in row ? <div className="eff muted">Choose a right</div> : <div className={'eff ' + (eff.allowed ? 'ok' : 'no')}>{eff.allowed ? '✓ Allowed' : '✗ Denied'}{(cur === null || cur === undefined) && eff.from ? ` · from ${eff.from}` : ''}</div>}
                </td>
              );
            })}
          </tr>
        ))}
      </tbody></table></div>
      <div className="row" style={{ marginTop: 12 }}>
        {addable.length > 0 ? <>
          <select aria-label="User to add" value={addUser || addable[0].id} onChange={e => setAddUser(e.target.value)}>
            {addable.map(u => <option key={u.id} value={u.id}>{u.fullName} · {u.role}</option>)}
          </select>
          <button onClick={() => { setPending(p => [...p, 'user:' + (addUser || addable[0].id)]); setAddUser(''); }}>Add rule for a user</button>
        </> : <span className="muted">Every non-admin user already has a row here.</span>}
        {view.rows.some(r => r.rule) && <button onClick={() => save([], 'Rules cleared. This item now inherits from its parent.')}>Clear all rules on this item</button>}
      </div>
      <p className="muted">View hides the item and its branch from the tree. Edit covers fields, versions, layout and submitting for approval. Create allows inserting children. Delete allows removing the item.</p>
    </>
  );
}
