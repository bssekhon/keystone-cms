'use client';

import { useEffect, useRef, useState, type FormEvent } from 'react';
import type { FormData as KeystoneForm, FormFieldDef, FormSubmitResponse } from '@/lib/types';

/**
 * A Keystone form. Keystone validates again on submit (against the published form) and runs its actions (save, email,
 * webhook, redirect); this component only collects the values and shows the answer. Submits go to this app's
 * /api/forms/[id], which passes them on to the CD with the visitor's address (for its rate limit and goals).
 */
export function FormClient({ form, lang, routePath, sendingText }: { form: KeystoneForm; lang: string; routePath: string; sendingText: string }) {
  const [state, setState] = useState<{ busy: boolean; done?: string; error?: string; errors: Record<string, string> }>({ busy: false, errors: {} });
  const ref = useRef<HTMLFormElement>(null);
  // After a failed submit, take keyboard and screen reader users to the first field to fix.
  useEffect(() => {
    if (!state.busy && Object.keys(state.errors).length > 0)
      ref.current?.querySelector<HTMLElement>('[aria-invalid="true"], fieldset.invalid input')?.focus();
  }, [state]);
  async function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const data = new FormData(e.currentTarget);
    const values: Record<string, string | string[]> = {};
    for (const f of form.fields) {
      if (f.type === 'paragraph') continue;
      values[f.name] = f.type === 'checkboxes' ? data.getAll(f.name).map(String) : String(data.get(f.name) ?? '');
    }
    values[form.honeypot] = String(data.get(form.honeypot) ?? '');
    setState({ busy: true, errors: {} });
    try {
      const res = await fetch(`/api/forms/${form.formId}`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ values, lang, page: routePath }),
      });
      const r: FormSubmitResponse = await res.json().catch(() => ({ ok: false, message: 'Something went wrong. Please try again.' }));
      if (r.ok && r.redirectUrl) return window.location.assign(r.redirectUrl);
      if (r.ok) return setState({ busy: false, done: r.message || form.successMessage, errors: {} });
      setState({ busy: false, error: r.message || 'Please check the form.', errors: r.errors ?? {} });
    } catch {
      setState({ busy: false, error: 'The form could not be sent. Check your connection and try again.', errors: {} });
    }
  }

  if (state.done)
    return (
      <section className="kform" aria-live="polite">
        <p className="ok">{state.done}</p>
      </section>
    );

  return (
    <section className="kform">
      <h2>{form.name}</h2>
      <form ref={ref} onSubmit={submit} noValidate>
        {state.error && (
          <p className="err" role="alert">
            {state.error}
          </p>
        )}
        <div className="fields">
          {form.fields.map(f => (
            <Field key={f.name} f={f} error={state.errors[f.name]} id={`${form.formId}-${f.name}`} />
          ))}
        </div>
        {/* Honeypot: people never see or fill it; bots that do are dropped quietly. */}
        <div className="hp" aria-hidden="true">
          <label>
            Leave this empty <input name={form.honeypot} tabIndex={-1} autoComplete="off" />
          </label>
        </div>
        <button type="submit" disabled={state.busy}>
          {state.busy ? sendingText : form.submitText}
        </button>
      </form>
    </section>
  );
}

function Field({ f, error, id }: { f: FormFieldDef; error?: string; id: string }) {
  if (f.type === 'paragraph') return <p className="fpara">{f.label}</p>;
  const cls = `field ${f.width === 'half' ? 'half' : ''} ${error ? 'invalid' : ''}`;
  const help = f.help ? <small id={`${id}-help`}>{f.help}</small> : null;
  const err = error ? (
    <small className="ferr" id={`${id}-err`}>
      {error}
    </small>
  ) : null;
  const describedBy = [f.help && `${id}-help`, error && `${id}-err`].filter(Boolean).join(' ') || undefined;
  const label = (
    <>
      {f.label}
      {f.required && <span aria-hidden="true"> *</span>}
    </>
  );
  const common = { id, name: f.name, required: f.required, 'aria-invalid': !!error, 'aria-describedby': describedBy };

  if (f.type === 'checkbox')
    return (
      <div className={cls}>
        <label className="check">
          <input type="checkbox" value="true" defaultChecked={f.defaultValue === 'true'} {...common} /> {label}
        </label>
        {help}
        {err}
      </div>
    );
  if (f.type === 'radio' || f.type === 'checkboxes')
    return (
      <fieldset className={cls} aria-describedby={describedBy}>
        <legend>{label}</legend>
        {(f.options ?? []).map(o => (
          <label key={o.value} className="check">
            <input type={f.type === 'radio' ? 'radio' : 'checkbox'} name={f.name} value={o.value} defaultChecked={f.defaultValue === o.value} /> {o.label}
          </label>
        ))}
        {help}
        {err}
      </fieldset>
    );

  let control;
  if (f.type === 'textarea')
    control = <textarea rows={5} placeholder={f.placeholder} minLength={f.minLength} maxLength={f.maxLength} defaultValue={f.defaultValue} {...common} />;
  else if (f.type === 'select')
    control = (
      <select defaultValue={f.defaultValue ?? ''} {...common}>
        <option value="">Choose…</option>
        {(f.options ?? []).map(o => (
          <option key={o.value} value={o.value}>
            {o.label}
          </option>
        ))}
      </select>
    );
  else
    control = (
      <input
        type={f.type}
        placeholder={f.placeholder}
        minLength={f.minLength}
        maxLength={f.maxLength}
        min={f.min}
        max={f.max}
        pattern={f.pattern}
        title={f.patternMessage}
        defaultValue={f.defaultValue}
        autoComplete={f.type === 'email' ? 'email' : f.type === 'tel' ? 'tel' : undefined}
        {...common}
      />
    );
  return (
    <div className={cls}>
      <label htmlFor={id}>{label}</label>
      {control}
      {help}
      {err}
    </div>
  );
}
