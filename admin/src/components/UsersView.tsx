import { useCallback, useEffect, useState } from 'react';
import { api, Role, SiteView, UserView } from '../api';
import { Confirm, Modal, useAction, useApp } from '../ui';

const ROLES: Role[] = ['Author', 'Approver', 'Admin'];
const ROLE_TEXT: Record<Role, string> = {
  Author: 'Creates and edits content, adds versions and submits work for approval.',
  Approver: 'Approves or rejects submitted versions and publishes to the web database.',
  Admin: 'Everything, plus users, roles, security, templates and placeholder settings.',
};

export function UsersView() {
  const { me, modal } = useApp();
  const [users, setUsers] = useState<UserView[]>([]);
  const [form, setForm] = useState({ userName: '', fullName: '', email: '', role: 'Author' as Role, password: '' });
  const { run, busy } = useAction();
  const load = useCallback(async () => setUsers(await api.users()), []);
  useEffect(() => { load().catch(() => setUsers([])); }, [load]);
  const [sites, setSites] = useState<SiteView[]>([]);
  useEffect(() => { api.sites().then(setSites, () => setSites([])); }, []);
  const multi = sites.length > 1;
  const siteNames = (ids: string[]) => ids.map(i => sites.find(s => s.siteId === i)?.name ?? i).join(', ');

  const update = async (u: UserView, patch: Parameters<typeof api.updateUser>[1], ok: string) => {
    if (await run(() => api.updateUser(u.id, patch), ok)) load(); else load();
  };

  return (
    <>
      <div className="crumb">Control Panel · Security</div>
      <div className="title"><h1>User Manager</h1></div>
      <div className="panel">
        <div className="roles">{ROLES.map(r => <div key={r}><b>{r}</b><p>{ROLE_TEXT[r]}</p><small className="muted">{users.filter(u => u.role === r && u.enabled).length} active</small></div>)}</div>
        <h3>Users</h3>
        <div className="scroll"><table><thead><tr><th>User name</th><th>Full name</th><th>Email</th><th>Role</th>{multi && <th>Sites</th>}<th>Status</th><th /></tr></thead><tbody>
          {users.map(u => (
            <tr key={u.id}>
              <td><b>{u.userName}</b>{u.id === me.id && <span className="chip" style={{ marginLeft: 6 }}>you</span>}</td>
              <td>{u.fullName}</td><td>{u.email}</td>
              <td><select aria-label={`Role for ${u.fullName}`} value={u.role} onChange={e => update(u, { role: e.target.value as Role }, `${u.fullName} is now ${e.target.value}.`)}>
                {ROLES.map(r => <option key={r}>{r}</option>)}</select></td>
              {multi && <td>{u.role === 'Admin' ? <span className="muted">All (Admin)</span> :
                <button className="mini" title="Which sites this user can see and edit" onClick={() => modal(<SitesDialog user={u} sites={sites} onClose={() => modal(null)}
                  onSave={async ids => { modal(null); await update(u, { sites: ids }, `${u.fullName} can now work on ${ids.length ? siteNames(ids) : 'every site'}.`); }} />)}>
                  {u.sites.length ? siteNames(u.sites) : 'All sites'}</button>}</td>}
              <td>{u.enabled ? <span className="ok">Enabled</span> : <span className="skip">Disabled</span>}</td>
              <td className="uacts">
                <button className="mini" onClick={() => update(u, { enabled: !u.enabled }, `${u.fullName} ${u.enabled ? 'disabled' : 'enabled'}.`)}>{u.enabled ? 'Disable' : 'Enable'}</button>
                <button className="mini" onClick={() => modal(<PasswordDialog user={u} onClose={() => modal(null)} />)}>Set password</button>
                <button className="mini" onClick={() => modal(<Confirm title={`Delete ${u.fullName}?`} text={`${u.userName} will lose access. Their name stays on the versions they edited.`} action="Delete user"
                  onClose={() => modal(null)} onConfirm={async () => { modal(null); if (await run(() => api.deleteUser(u.id), 'User deleted.')) load(); }} />)}>Delete</button>
              </td>
            </tr>
          ))}
        </tbody></table></div>
        <h3>Create user</h3>
        <form className="uform" onSubmit={async e => {
          e.preventDefault();
          if (await run(() => api.createUser(form), `${form.fullName} created as ${form.role}.`)) {
            setForm({ userName: '', fullName: '', email: '', role: 'Author', password: '' }); load();
          }
        }}>
          <label>User name<input id="new-user" required autoComplete="off" placeholder="jsmith" value={form.userName} onChange={e => setForm(f => ({ ...f, userName: e.target.value }))} /></label>
          <label>Full name<input id="new-full-name" required placeholder="Jordan Smith" value={form.fullName} onChange={e => setForm(f => ({ ...f, fullName: e.target.value }))} /></label>
          <label>Email<input id="new-email" type="email" required placeholder="jordan@example.com" value={form.email} onChange={e => setForm(f => ({ ...f, email: e.target.value }))} /></label>
          <label>Role<select id="new-role" value={form.role} onChange={e => setForm(f => ({ ...f, role: e.target.value as Role }))}>{ROLES.map(r => <option key={r}>{r}</option>)}</select></label>
          <label>Temporary password<input id="new-password" type="password" autoComplete="new-password" required minLength={10} value={form.password} onChange={e => setForm(f => ({ ...f, password: e.target.value }))} /></label>
          <button className="pri" disabled={busy}>Create user</button>
        </form>
        <p className="muted">User names get the keystone\ domain. Passwords need at least 10 characters; share the temporary one with the user privately.</p>
      </div>
    </>
  );
}

function PasswordDialog({ user, onClose }: { user: UserView; onClose: () => void }) {
  const [pw, setPw] = useState('');
  const { run, busy } = useAction();
  return (
    <Modal title={`Set password for ${user.fullName}`} onClose={onClose}>
      <form onSubmit={async e => { e.preventDefault(); if (await run(() => api.updateUser(user.id, { password: pw }), 'Password changed.')) onClose(); }}>
        <label className="muted" htmlFor="set-pw">New password (at least 10 characters)</label>
        <input id="set-pw" type="password" autoComplete="new-password" minLength={10} required value={pw} onChange={e => setPw(e.target.value)} />
        <div className="acts"><button type="button" onClick={onClose}>Cancel</button><button className="pri" disabled={busy}>Save</button></div>
      </form>
    </Modal>
  );
}

/** Multi-site: pick the sites a user may work on. None ticked = every site. */
function SitesDialog({ user, sites, onClose, onSave }: { user: UserView; sites: SiteView[]; onClose: () => void; onSave: (ids: string[]) => void }) {
  const [picked, setPicked] = useState<string[]>(user.sites);
  const toggle = (id: string) => setPicked(p => p.includes(id) ? p.filter(x => x !== id) : [...p, id]);
  return (
    <Modal title={`Sites for ${user.fullName}`} onClose={onClose}>
      <p className="muted">{user.fullName} sees and edits only the ticked sites: their content, media, forms and aliases folders.
        Shared items (templates, layout, other folders) follow item security as usual. Tick none for every site.</p>
      {sites.map(s => <label key={s.siteId} className="row" style={{ gap: 8, justifyContent: 'flex-start' }}>
        <input type="checkbox" checked={picked.includes(s.siteId)} onChange={() => toggle(s.siteId)} /> {s.name}
        <span className="muted">{s.homePath}</span></label>)}
      <div className="row" style={{ marginTop: 14, justifyContent: 'flex-end' }}>
        <button onClick={onClose}>Cancel</button>
        <button className="pri" onClick={() => onSave(picked)}>Save</button>
      </div>
    </Modal>
  );
}
