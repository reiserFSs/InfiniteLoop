'use strict';
// The other bottom tabs: change history (undo), backups and moving data, and settings (server settings, the raw
// database view and connection details).
(() => {
  const A = window.App;
  const { t, el, icon, api, row, list, section, empty, skeleton, fmt, bytes, dateTime, busy, sheet, confirm, toast, fail } = A;
  const host = window.CradleHost;

  // ---- history ----
  const actionName = a => (A.T.actions || {})[a] || a;
  A.route('/history', async (_, seq) => {
    A.screen(seq, { title: t('nav.history'), nav: 'history', body: skeleton(8) });
    const items = (await api('GET', '/history')).items;
    const undoable = h => !h.undone && h.action !== 'undo' && h.action !== 'delete-account';
    async function undo(h) {
      if (!await confirm({ title: t('undoTitle'), body: A.noteText(h), ok: t('undo') })) return;
      try {
        await api('POST', '/history/undo', { id: h.id });
        A.forgetAllPlayers();
        toast(t('undone'));
        A.render();
      } catch (e) { fail(e); }
    }
    function entrySheet(h) {
      const btn = undoable(h) ? el('button', { class: 'btn primary', type: 'button' }, icon('undo'), t('undo')) : null;
      const s = sheet({ title: actionName(h.action), sub: dateTime(h.at),
        body: el('div', { class: 'form' }, el('div', {}, A.noteText(h)),
          el('div', { class: 'meta mono' }, `${h.collection} · ${h.docId}`),
          h.undone ? el('div', { class: 'meta' }, t('alreadyUndone')) : null,
          h.action === 'delete-account' ? el('div', { class: 'meta' }, t('errors.use-backup')) : null),
        footer: btn ? [btn] : null });
      if (btn) btn.addEventListener('click', async () => { await s.close(); undo(h); });
    }
    // Group by day: the list reads like a phone's notification history.
    const groups = new Map();
    for (const h of items) {
      const day = new Date(h.at).toLocaleDateString(A.T.locale, { year: 'numeric', month: 'long', day: 'numeric', weekday: 'short' });
      if (!groups.has(day)) groups.set(day, []);
      groups.get(day).push(h);
    }
    A.screen(seq, {
      title: t('nav.history'), nav: 'history',
      body: items.length ? [el('p', { class: 'note' }, t('historyHelp')), [...groups].map(([day, hs]) => section(day, list(hs.map(h => row({
        lead: h.undone ? 'check' : h.action === 'delete' || h.action === 'delete-account' ? 'trash' : h.action === 'undo' ? 'undo' : 'save',
        title: A.noteText(h), cls: h.undone ? 'dim' : '',
        meta: `${actionName(h.action)} · ${new Date(h.at).toLocaleTimeString(A.T.locale, { hour: '2-digit', minute: '2-digit' })}`,
        end: h.undone ? el('span', { class: 'tag' }, t('undoneTag')) : null, chevron: !h.undone && undoable(h),
        onclick: () => entrySheet(h),
      })))))] : empty(t('noHistoryTitle'), t('noHistoryText')),
    });
  });

  // ---- backups and moving data ----
  async function exportNow(button) {
    if (host && host.exportDb) { host.exportDb(); return; }
    await busy(button, async () => {
      try {
        const response = await api('GET', '/export');
        const blob = await response.blob();
        const name = /filename="([^"]+)"/.exec(response.headers.get('Content-Disposition') || '')?.[1] || 'cradle.ildb';
        const url = URL.createObjectURL(blob);
        el('a', { href: url, download: name }).click();
        setTimeout(() => URL.revokeObjectURL(url), 60000);
        toast(t('exported', name));
      } catch (e) { fail(e); }
    });
  }
  function importNow() {
    if (host && host.importDb) { host.importDb(); return; }
    const file = A.$('#importFile');
    file.value = '';
    file.click();
  }
  A.$('#importFile').addEventListener('change', async () => {
    const file = A.$('#importFile').files[0];
    if (!file) return;
    if (!await confirm({ title: t('importTitle', file.name), body: t('importText'), ok: t('importOk'), danger: true })) return;
    try {
      const r = await api('POST', '/import', file, true);
      imported(r, true);
    } catch (e) { fail(e); }
  });
  // After an import or a restore every copy the page holds is stale, and nothing can be edited until the server
  // restarts. `ask`: offer the restart here (the launcher's own import already offers it).
  function imported(r, ask) {
    A.forgetAllPlayers();
    toast(t('imported', fmt(r.documents), r.backup || ''), { long: true });
    A.refreshStatus().catch(() => {});
    if (A.current.path === '/backups') A.render();
    if (!ask) return;
    if (host && host.offerRestart) { host.offerRestart(); return; }
    const ok = el('button', { class: 'btn primary', type: 'button' }, t('ok'));
    const s = sheet({ title: t('restartAfterTitle'), body: el('div', { class: 'form' }, el('p', {}, t('restartAfterText'))), footer: [ok] });
    ok.addEventListener('click', () => s.close());
  }
  // The Android launcher streams the file itself and reports back here.
  window.cradleImported = json => { try { imported(JSON.parse(json), false); } catch (e) { /* the launcher shows its own message */ } };
  window.cradleFailed = message => toast(message, { bad: true });

  const reasonName = r => (A.T.reasons || {})[r] || r;
  A.route('/backups', async (_, seq) => {
    A.screen(seq, { title: t('nav.backups'), nav: 'backups', body: skeleton(6) });
    const items = (await api('GET', '/backups')).items;
    const exp = el('button', { class: 'btn primary', type: 'button' }, icon('download'), t('export'));
    exp.addEventListener('click', () => exportNow(exp));
    const now = el('button', { class: 'btn', type: 'button' }, icon('save'), t('backupNow'));
    now.addEventListener('click', () => busy(now, async () => {
      try { await api('POST', '/backups'); toast(t('backedUp')); A.render(); } catch (e) { fail(e); }
    }));
    function backupSheet(b) {
      const restore = el('button', { class: 'btn primary', type: 'button' }, icon('undo'), t('restore'));
      const del = el('button', { class: 'btn danger', type: 'button' }, icon('trash'), t('delete'));
      const s = sheet({ title: dateTime(b.created), sub: `${reasonName(b.reason)} · ${bytes(b.bytes)}`, body: el('p', {}, t('restoreHelp')), footer: [del, restore] });
      restore.addEventListener('click', async () => {
        await s.close();
        if (!await confirm({ title: t('restoreTitle', dateTime(b.created)), body: t('restoreText'), ok: t('restore'), danger: true })) return;
        try { imported(await api('POST', '/backups/restore?' + new URLSearchParams({ name: b.name })), true); } catch (e) { fail(e); }
      });
      del.addEventListener('click', async () => {
        await s.close();
        if (!await confirm({ title: t('deleteBackupTitle', dateTime(b.created)), body: t('deleteBackupText'), ok: t('delete'), danger: true })) return;
        try { await api('DELETE', '/backups?' + new URLSearchParams({ name: b.name })); toast(t('backupDeleted')); A.render(); } catch (e) { fail(e); }
      });
    }
    A.screen(seq, {
      title: t('nav.backups'), nav: 'backups',
      body: [
        section(t('moveData'), el('p', { class: 'note' }, t('moveHelp')), el('div', { class: 'form' }, exp,
          el('button', { class: 'btn', type: 'button', onclick: importNow }, icon('upload'), t('import')))),
        A.playerMoveSection ? A.playerMoveSection() : null,
        section(t('savedHere'), el('div', { class: 'form' }, now), A.autoBackupRow ? list([A.autoBackupRow()]) : null,
          items.length ? list(items.map(b => row({ lead: 'archive', title: dateTime(b.created), meta: `${reasonName(b.reason)} · ${bytes(b.bytes)}`, chevron: true,
            onclick: () => backupSheet(b) }))) : el('p', { class: 'note' }, t('noBackups'))),
      ],
    });
  });

  // ---- settings ----
  A.route('/settings', async (_, seq) => {
    A.screen(seq, { title: t('nav.settings'), nav: 'settings', body: skeleton(5) });
    const [settings, status] = await Promise.all([api('GET', '/settings').then(r => r.settings).catch(e => ({ error: e })), A.refreshStatus()]);
    let form = null;
    if (settings.error) form = el('p', { class: 'note' }, settings.error.message);
    else {
      let verbose = settings.verboseLevel;
      const levels = ['Silent', 'Normal', 'Debug', 'SuperDebug'];
      const pick = A.chips(levels.map(v => ({ value: v, label: t('verbose.' + v) })), verbose, v => { verbose = v; dirty(); }, t('verboseLevel'));
      const guides = el('input', { type: 'checkbox', class: 'switch', checked: settings.skipCommonGuides });
      const logs = el('input', { type: 'checkbox', class: 'switch', checked: settings.saveClientLogs });
      const save = el('button', { class: 'btn primary', type: 'button', disabled: true }, t('saveSettings'));
      const changes = () => {
        const body = {};
        if (verbose !== settings.verboseLevel) body.VerboseLevel = verbose;
        if (guides.checked !== settings.skipCommonGuides) body.SkipCommonGuides = guides.checked;
        if (logs.checked !== settings.saveClientLogs) body.SaveClientLogs = logs.checked;
        return body;
      };
      const dirty = () => { save.disabled = !Object.keys(changes()).length; A.setBar(Object.keys(changes()).length ? save : null); };
      // leaving with a changed setting asks first
      A.guard(() => Object.keys(changes()).length > 0);
      guides.addEventListener('change', dirty); logs.addEventListener('change', dirty);
      save.addEventListener('click', () => busy(save, async () => {
        try { await api('POST', '/settings', changes()); toast(t('settingsSaved'), { long: true }); A.render(); } catch (e) { fail(e); }
      }));
      form = [el('p', { class: 'note' }, t('settingsHelp')), el('div', { class: 'form' },
        el('div', { class: 'field' }, el('span', {}, t('verboseLevel')), pick.node),
        el('label', { class: 'switchrow' }, el('span', { class: 'main' }, t('skipGuides')), guides),
        el('label', { class: 'switchrow' }, el('span', { class: 'main' }, t('clientLogs')), logs),
        el('small', { class: 'meta' }, t('settingsFiles', settings.files.join(t('listSep')))))];
    }
    A.screen(seq, {
      title: t('nav.settings'), nav: 'settings',
      body: [
        section(t('serverSettings'), form),
        A.autoBackupRow ? section(t('nav.backups'), list([A.autoBackupRow()])) : null,
        section(t('advanced'), list([
          row({ lead: 'database', title: t('rawDb'), meta: t('rawDbMeta'), chevron: true, onclick: () => A.go('/settings/raw') }),
        ])),
        section(t('about'), list([
          row({ lead: 'info', title: t('database'), end: el('span', { class: 'value' }, status.database) }),
          row({ lead: 'info', title: t('platform'), end: el('span', { class: 'value' }, status.platform) }),
          row({ lead: 'info', title: t('playing'), end: el('span', { class: 'value' }, fmt(status.sessions)) }),
        ])),
      ],
    });
  });

  // ---- the raw database ----
  A.route('/settings/raw', async (_, seq) => {
    A.screen(seq, { title: t('rawDb'), back: '/settings', body: skeleton(8) });
    const status = await A.refreshStatus();
    A.screen(seq, {
      title: t('rawDb'), subtitle: status.database, back: '/settings',
      body: [el('p', { class: 'note' }, t('rawHelp')), section(null, list(status.collections.map(c => row({
        title: el('span', { class: 'key' }, c.name), end: el('span', { class: 'value' }, fmt(c.count)), chevron: true,
        onclick: () => A.go('/settings/raw/' + encodeURIComponent(c.name) + '/' + encodeURIComponent('{}')),
      }))))],
    });
  });
  A.route('/settings/raw/:c/:filter', async ({ c, filter }, seq) => {
    A.screen(seq, { title: c, back: '/settings/raw', body: skeleton(8) });
    let skip = 0;
    let loading = false;
    const limit = 50;
    const input = el('input', { type: 'text', spellcheck: 'false', autocomplete: 'off', autocapitalize: 'off', class: 'mono', placeholder: '{"uid": 10001}', value: filter === '{}' ? '' : filter,
      enterkeyhint: 'search', 'aria-label': t('rawFilter') });
    const holder = el('div');
    input.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); A.go('/settings/raw/' + encodeURIComponent(c) + '/' + encodeURIComponent(input.value.trim() || '{}'), true); } });
    async function load() {
      if (loading) return; // a second tap on the page buttons waits for the first page to arrive
      loading = true;
      holder.querySelectorAll('.segmented button').forEach(b => { b.disabled = true; });
      try { await loadPage(); } finally { loading = false; }
    }
    async function loadPage() {
      const q = new URLSearchParams({ c, skip, limit });
      if (filter && filter !== '{}') q.set('filter', filter);
      let data;
      try { data = await api('GET', '/docs?' + q); } catch (e) { holder.fill(empty(t('errorTitle'), e.message)); return; }
      holder.fill(
        el('h2', { class: 'label' }, data.total ? t('rawRange', fmt(data.skip + 1), fmt(Math.min(data.total, data.skip + data.limit)), fmt(data.total)) : t('noMatch')),
        data.items.length ? list(data.items.map(d => row({ title: d.summary || el('span', { class: 'mono' }, shortId(d.id)),
          meta: [d.summary ? shortId(d.id) : null, bytes(d.bytes)].filter(Boolean).join(' · '), chevron: true,
          onclick: () => docSheet(c, d.id) }))) : null,
        data.total > limit ? el('div', { class: 'form' }, el('div', { class: 'segmented' },
          el('button', { type: 'button', disabled: skip === 0, onclick: () => { skip = Math.max(0, skip - limit); load(); } }, t('prevPage')),
          el('button', { type: 'button', disabled: skip + limit >= data.total, onclick: () => { skip += limit; load(); } }, t('nextPage')))) : null);
    }
    A.screen(seq, {
      title: c, subtitle: t('rawDb'), back: '/settings/raw',
      body: [el('div', { class: 'form' }, el('label', { class: 'field' }, el('span', {}, t('rawFilter')), input)), holder],
      bar: el('button', { class: 'btn', type: 'button', onclick: () => docSheet(c, null) }, icon('plus'), t('newDoc')),
    });
    await load();
  });

  // {"$oid": "…"} reads as the bare hex; anything else as it is
  const shortId = id => { const m = /^\{\s*"\$oid"\s*:\s*"([0-9a-f]{24})"\s*\}$/.exec(String(id)); return m ? m[1] : String(id); };

  async function docSheet(c, id) {
    let json = '{\n  \n}';
    let version = null; // what was loaded; the server refuses the save if the document changed since (e.g. the game played)
    if (id !== null) {
      try { const r = await api('GET', '/doc?' + new URLSearchParams({ c, id })); json = r.json; version = r.version || null; } catch (e) { fail(e); return; }
    }
    const text = el('textarea', { class: 'code', spellcheck: 'false' });
    text.value = json;
    const error = el('div', { class: 'error-text', role: 'alert' });
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const del = id !== null ? el('button', { class: 'btn danger', type: 'button' }, icon('trash'), t('delete')) : null;
    const s = sheet({ title: id !== null ? shortId(id) : t('newDocIn', c), sub: c, full: true, body: el('div', { class: 'form' }, text, error), footer: [del, save] });
    save.addEventListener('click', () => busy(save, async () => {
      error.textContent = '';
      try {
        const r = await api('POST', '/doc', version ? { c, id, json: text.value, version } : { c, id, json: text.value });
        id = r.id; text.value = r.json; version = r.version || null;
        A.forgetAllPlayers();
        toast(t('saved'));
        await s.close(); A.render();
      } catch (e) {
        if (e.code === 'changed-since') {
          // the document changed after it was opened: saving would overwrite that (e.g. game progress); open it again
          error.fill(t('rawChanged'), ' ', el('button', { class: 'btn text', type: 'button', onclick: async () => { await s.close(); docSheet(c, id); } }, t('tree.reload')));
        } else error.textContent = e.message;
      }
    }));
    if (del) del.addEventListener('click', async () => {
      if (!await confirm({ title: t('deleteDocTitle'), body: t('undoable'), ok: t('delete'), danger: true })) return;
      await busy(del, async () => {
        try { await api('DELETE', '/doc?' + new URLSearchParams({ c, id })); A.forgetAllPlayers(); toast(t('deleted')); await s.close(); A.render(); } catch (e) { error.textContent = e.message; }
      });
    });
  }
})();
