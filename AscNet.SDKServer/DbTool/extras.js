'use strict';
// One player's mail, looks and collections, stage records and account deletion.
(() => {
  const A = window.App;
  const { t, el, icon, api, row, list, section, empty, skeleton, fmt, unixTime, busy, sheet, confirm, toast, fail } = A;
  const write = (...args) => A.writePlayer(...args);

  // ---- mail ----
  const kindOfReward = { 1: 'item', 2: 'character', 3: 'equip', 4: 'fashion' };
  async function goodsText(g) {
    const kind = kindOfReward[g.type];
    let name = `#${g.templateId}`;
    if (kind) { try { name = ((await A.catalog(kind)).byId.get(g.templateId) || {}).name || name; } catch (e) { /* the id is enough */ } }
    return g.count > 1 ? `${name} ×${fmt(g.count)}` : name;
  }

  A.route('/p/:uid/mail', async ({ uid }, seq) => {
    A.screen(seq, { title: t('mail'), back: `/p/${uid}`, body: skeleton(5) });
    const [p, mails] = await Promise.all([A.player(uid), api('GET', '/player/mails?' + new URLSearchParams({ uid })).then(r => r.mails)]);
    const rows = [];
    for (const m of mails) {
      const goods = (await Promise.all(m.goods.map(goodsText))).join(t('listSep'));
      rows.push(row({
        lead: 'mail', title: m.title,
        meta: [m.sender, unixTime(m.sendTime), goods ? t('attachedShort', goods) : null].filter(Boolean).join(' · '),
        end: el('span', { class: 'tag' + (m.status === 0 ? ' brand' : m.status === 3 ? ' good' : '') }, m.protected ? t('notice') : t('mailStatus.' + (m.status in { 0: 1, 1: 1, 3: 1 } ? m.status : 1))),
        onclick: () => mailSheet(uid, m, goods),
      }));
    }
    A.screen(seq, {
      title: t('mail'), subtitle: p.profile.name, back: `/p/${uid}`,
      body: mails.length ? [el('p', { class: 'note' }, t('mailHelp')), section(t('mailbox', mails.length), list(rows))]
        : empty(t('noMailTitle'), t('noMailText')),
      bar: el('button', { class: 'btn primary', type: 'button', onclick: () => A.go(`/p/${uid}/mail/new`) }, icon('plus'), t('writeMail')),
    });
  });

  function mailSheet(uid, m, goods) {
    const remove = el('button', { class: 'btn danger', type: 'button', disabled: m.protected }, icon('trash'), t('deleteMail'));
    const s = sheet({
      title: m.title, sub: `${m.sender} · ${unixTime(m.sendTime)}`,
      body: el('div', { class: 'form' },
        m.content ? el('div', { class: 'mailtext' }, m.content) : null,
        goods ? el('div', { class: 'field' }, el('span', {}, t('attachments')), el('div', {}, goods)) : null,
        el('div', { class: 'meta' }, m.expireTime ? t('keptUntil', unixTime(m.expireTime)) : t('keptForever')),
        m.protected ? el('div', { class: 'meta' }, t('protectedMail')) : null),
      footer: [remove],
    });
    remove.addEventListener('click', async () => {
      if (!await confirm({ title: t('deleteMailTitle', m.title), body: t('undoable'), ok: t('deleteMail'), danger: true })) return;
      if (await write(uid, '/player/mail/delete', { id: m.id }, remove, t('mailDeleted')) !== undefined) s.close();
    });
  }

  // Compose: a screen of its own, so a half-written mail survives opening the attachment picker.
  const drafts = new Map(); // uid -> { sender, title, content, days, goods: Map }
  A.route('/p/:uid/mail/new', async ({ uid }, seq) => {
    const p = await A.player(uid);
    if (!drafts.has(uid)) drafts.set(uid, { sender: '', title: '', content: '', days: 30, goods: new Map() });
    const d = drafts.get(uid);
    const sender = el('input', { type: 'text', maxlength: 32, autocomplete: 'off', placeholder: 'Cradle', value: d.sender });
    const subject = el('input', { type: 'text', maxlength: 64, autocomplete: 'off', value: d.title });
    const body = el('textarea', { maxlength: 2000, rows: 5 });
    body.value = d.content;
    const days = A.stepper(d.days, { min: 0, max: 365, label: t('keepDays') });
    sender.addEventListener('input', () => { d.sender = sender.value; });
    subject.addEventListener('input', () => { d.title = subject.value; subject.classList.remove('bad'); });
    body.addEventListener('input', () => { d.content = body.value; });
    days.input.addEventListener('input', () => { d.days = days.read(); });
    const attached = el('div');
    const drawAttached = () => attached.fill(d.goods.size
      ? list([...d.goods.values()].map(g => row({ title: A.nameOf(g.entry), meta: `${t('kind.' + g.kind)} · ID ${g.entry.id}`,
        end: el('span', { class: 'value' }, '×' + fmt(g.count)), onclick: () => attachSheet(g) })))
      : el('p', { class: 'note' }, t('noAttachments')));
    function attachSheet(g) {
      const single = g.kind !== 'item' || g.entry.coating;
      const st = A.stepper(g.count, { min: 1, max: Math.max(1, g.entry.max || 1), label: t('count') });
      const ok = el('button', { class: 'btn primary', type: 'button' }, t('done'));
      const drop = el('button', { class: 'btn danger', type: 'button' }, t('removeAttachment'));
      const s = sheet({ title: A.nameOf(g.entry), sub: t('kind.' + g.kind),
        body: single ? el('p', {}, t('singleAttachment')) : el('div', { class: 'form' }, el('label', { class: 'field' }, el('span', {}, t('count')), st.node,
          el('small', {}, t('limitIs', fmt(g.entry.max))))), footer: [drop, ok] });
      ok.addEventListener('click', () => { if (!single) g.count = st.read(); drawAttached(); s.close(); });
      drop.addEventListener('click', () => { d.goods.delete(g.kind + ':' + g.entry.id); drawAttached(); s.close(); });
    }
    function pick() {
      let kind = 'item';
      const holder = el('div');
      const search = A.searchField(t('searchAttach'), () => draw(), { autofocus: true });
      const seg = A.segmented(['item', 'character', 'equip', 'fashion'].map(k => ({ value: k, label: t('kind.' + k) })), kind, k => { kind = k; draw(); }, t('attachKind'));
      async function draw() {
        const q = search.input.value.trim();
        let cat;
        try { cat = await A.catalog(kind); } catch (e) { holder.fill(empty(t('errorTitle'), e.message)); return; }
        const found = q ? cat.items.filter(x => A.matches(q, x)) : [];
        holder.fill(q ? list(found.slice(0, 60).map(x => {
          const key = kind + ':' + x.id;
          return row({ title: A.nameOf(x), meta: `ID ${x.id}`, end: d.goods.has(key) ? el('span', { class: 'tag brand' }, t('attached')) : el('span', { class: 'chev' }, icon('plus')),
            onclick: () => { if (!d.goods.has(key)) d.goods.set(key, { kind, entry: x, count: 1 }); drawAttached(); draw(); toast(t('attachedOne', x.name)); } });
        })) : el('p', { class: 'note' }, t('attachHelp')));
      }
      draw();
      sheet({ title: t('addAttachment'), full: true, body: [el('div', { class: 'searchbar' }, el('div', { class: 'form' }, seg, search.node)), holder] });
    }
    drawAttached();
    const send = el('button', { class: 'btn primary', type: 'button' }, icon('mail'), t('send'));
    send.addEventListener('click', async () => {
      if (!subject.value.trim()) { subject.classList.add('bad'); subject.focus(); toast(t('mailNeedsTitle'), { bad: true }); return; }
      const goods = [...d.goods.values()].map(g => ({ id: g.entry.id, count: g.kind === 'item' && !g.entry.coating ? g.count : 1 }));
      const ok = await busy(send, async () => {
        try {
          await api('POST', '/player/mail', { uid: Number(uid), sender: sender.value, title: subject.value, content: body.value, days: days.read(), goods });
          return true;
        } catch (e) { fail(e); return false; }
      });
      if (!ok) return;
      drafts.delete(uid);
      A.forgetPlayer(uid);
      toast(t('mailSent'));
      A.back(`/p/${uid}/mail`);
    });
    A.screen(seq, {
      title: t('writeMail'), subtitle: t('toPlayer', p.profile.name), back: `/p/${uid}/mail`,
      body: [
        el('div', { class: 'form' },
          el('label', { class: 'field' }, el('span', {}, t('subject')), subject),
          el('label', { class: 'field' }, el('span', {}, t('mailBody')), body),
          el('label', { class: 'field' }, el('span', {}, t('sender')), sender),
          el('label', { class: 'field' }, el('span', {}, t('keepDays')), days.node, el('small', {}, t('keepDaysHelp')))),
        section(t('attachments'), attached,
          el('div', { class: 'form' }, el('button', { class: 'btn', type: 'button', onclick: pick }, icon('plus'), t('addAttachment')))),
        el('p', { class: 'note' }, t('mailHelp')),
      ],
      bar: send,
    });
  });

  // ---- looks and collections ----
  const KINDS = ['medal', 'nameplate', 'emoji', 'title', 'chatboard', 'portrait', 'furniture', 'fashion'];
  const ownedCache = new Map();
  const owned = (uid, fresh) => {
    if (fresh || !ownedCache.has(uid)) {
      const p = api('GET', '/player/cosmetics?' + new URLSearchParams({ uid })).then(r => r.owned);
      ownedCache.set(uid, p);
      p.catch(() => { if (ownedCache.get(uid) === p) ownedCache.delete(uid); }); // a failed load is tried again next time
    }
    return ownedCache.get(uid);
  };
  A.onForget(uid => { if (uid == null) ownedCache.clear(); else ownedCache.delete(uid); });
  async function cosWrite(uid, path, body, button, message) {
    ownedCache.delete(uid);
    const r = await write(uid, path, body, button, message);
    ownedCache.delete(uid);
    return r;
  }
  const unlocked = r => r.granted ? t('unlockedN', fmt(r.granted), fmt(r.already), r.skipped) : t('nothingNew', fmt(r.already));

  A.route('/p/:uid/looks', async ({ uid }, seq) => {
    A.screen(seq, { title: t('looks'), back: `/p/${uid}`, body: skeleton(8) });
    const p = await A.player(uid);
    if (!p.hasInventory || !p.hasCharacters) {
      A.screen(seq, { title: t('looks'), back: `/p/${uid}`, body: empty(t('noGameDataTitle'), t('noGameData')) });
      return;
    }
    const mine = await owned(uid);
    A.screen(seq, {
      title: t('looks'), subtitle: p.profile.name, back: `/p/${uid}`,
      menu: [{ icon: 'bolt', label: t('bk.act')['looks.all'][0], meta: t('bk.act')['looks.all'][1], run: () => A.openBulk(uid, 'looks.all', `/p/${uid}/looks`) }],
      body: [el('p', { class: 'note' }, t('looksHelp')), section(null, list(KINDS.map(k => row({
        title: t('kinds.' + k), end: el('span', { class: 'value' }, fmt((mine[k] || []).length)), chevron: true,
        onclick: () => A.go(`/p/${uid}/looks/${k}`),
      }))))],
    });
  });

  A.route('/p/:uid/looks/:kind', async ({ uid, kind }, seq) => {
    A.screen(seq, { title: t('kinds.' + kind), back: `/p/${uid}/looks`, body: skeleton(8) });
    const [p, mine] = await Promise.all([A.player(uid), owned(uid)]);
    let names = new Map();
    let cat = null;
    try { cat = await A.catalog(kind); names = cat.byId; } catch (e) { /* ids only */ }
    const have = mine[kind] || [];
    const named = id => names.has(id) && names.get(id).name && !/^#?\d+$/.test(names.get(id).name);
    const label = id => named(id) ? A.nameOf(names.get(id)) : `#${id}`;
    const notes = o => {
      const x = names.get(o.id);
      const out = [named(o.id) ? `ID ${o.id}` : null];
      if (kind === 'portrait' && x) out.push(t('portraitKinds.' + (x.type === 2 ? 2 : 1)));
      if (kind === 'furniture') out.push(t('heldIs', fmt(o.count)), o.placed ? t('placed', fmt(o.placed)) : null);
      if (kind === 'title') out.push(t('titleScore', o.count, o.placed));
      if (o.endTime) out.push(t('expires', unixTime(o.endTime)));
      return out.filter(Boolean).join(' · ');
    };
    const holder = el('div');
    let query = '';
    const search = A.searchField(t('filterOwned'), q => { query = q; draw(); });
    function draw() {
      const shown = have.filter(o => !query || String(o.id) === query || label(o.id).toLowerCase().includes(query.toLowerCase()));
      holder.fill(have.length ? (shown.length ? [el('h2', { class: 'label' }, t('ownedCount', fmt(shown.length))), list(shown.slice(0, 300).map(o => row({
        title: label(o.id), meta: notes(o), end: o.inUse ? el('span', { class: 'tag brand' }, t('inUse')) : null,
        onclick: () => ownedSheet(o),
      })))] : empty(t('noMatch'), t('noOwnedMatch'))) : empty(t('noneOwnedTitle'), t('noneOwnedText')));
    }
    function ownedSheet(o) {
      const blocked = o.inUse || (kind === 'furniture' && o.count === o.placed);
      const remove = el('button', { class: 'btn danger', type: 'button', disabled: blocked }, icon('trash'), kind === 'furniture' ? t('removeOneFurniture') : t('removeLook'));
      const s = sheet({ title: label(o.id), sub: notes(o), body: blocked ? el('p', {}, o.inUse ? t('inUseHelp') : t('allPlaced')) : el('p', {}, t('removeLookHelp')), footer: [remove] });
      remove.addEventListener('click', async () => {
        if (!await confirm({ title: t('removeLookTitle', label(o.id)), body: t('undoable'), ok: t('removeLook'), danger: true })) return;
        if (await cosWrite(uid, '/player/cosmetic/remove', { kind, id: o.id }, remove) !== undefined) s.close();
      });
    }
    function unlockPicker() {
      if (!cat) { fail(new Error(t('noCatalog'))); return; }
      const list2 = el('div');
      const s2 = A.searchField(t('searchLooks'), () => draw2(), { autofocus: true });
      const owns = new Map(have.map(o => [o.id, o]));
      const refused = new Set(); // ids the server said it cannot award
      function draw2() {
        const q = s2.input.value.trim();
        const found = cat.items.filter(x => A.matches(q, x));
        list2.fill(list(found.slice(0, 80).map(x => {
          const o = owns.get(x.id);
          const has = o && kind !== 'furniture';
          if (refused.has(x.id)) return row({ title: named(x.id) ? A.nameOf(x) : `#${x.id}`, meta: named(x.id) ? `ID ${x.id}` : null, cls: 'dim', end: el('span', { class: 'tag' }, t('cannotUnlock')) });
          return row({ title: named(x.id) ? A.nameOf(x) : `#${x.id}`, meta: [named(x.id) ? `ID ${x.id}` : null, kind === 'portrait' ? t('portraitKinds.' + (x.type === 2 ? 2 : 1)) : null, o && kind === 'furniture' ? t('heldIs', fmt(o.count)) : null].filter(Boolean).join(' · '),
            cls: has ? 'dim' : '', end: has ? el('span', { class: 'tag' }, t('owned')) : el('span', { class: 'chev' }, icon('plus')),
            onclick: has ? null : () => unlockOne(x) });
        })), found.length > 80 ? el('p', { class: 'note' }, t('narrowDown')) : null);
      }
      async function unlockOne(x) {
        let count = 1;
        if (kind === 'furniture') {
          const st = A.stepper(1, { min: 1, max: 99, label: t('count') });
          const ok = el('button', { class: 'btn primary', type: 'button' }, t('add'));
          const go = await new Promise(resolve => {
            let yes = false;
            const s = sheet({ title: A.nameOf(x), body: el('div', { class: 'form' }, el('label', { class: 'field' }, el('span', {}, t('count')), st.node)), footer: [ok],
              onClose: () => resolve(yes) });
            ok.addEventListener('click', () => { yes = true; count = st.read(); s.close(); });
          });
          if (!go) return;
        }
        const r = await cosWrite(uid, '/player/cosmetic', { kind, id: x.id, count }, null, unlocked);
        if (r !== undefined) { owns.set(x.id, { id: x.id, count }); draw2(); }
        else if (A.writePlayer.lastError && A.writePlayer.lastError.code === 'not-allowed') { refused.add(x.id); draw2(); }
      }
      draw2();
      sheet({ title: t('unlockKind', t('kinds.' + kind)), full: true, body: [el('div', { class: 'searchbar' }, s2.node), list2] });
    }
    draw();
    A.screen(seq, {
      title: t('kinds.' + kind), subtitle: p.profile.name, back: `/p/${uid}/looks`,
      menu: kind === 'furniture' ? null : [{ icon: 'bolt', label: t('unlockAll'), meta: t('unlockAllMeta'), run: () => A.openBulk(uid, 'looks.' + kind, `/p/${uid}/looks/${kind}`) }],
      body: [el('div', { class: 'searchbar' }, search.node), holder],
      bar: el('button', { class: 'btn primary', type: 'button', onclick: unlockPicker }, icon('plus'), t('unlockKind', t('kinds.' + kind))),
    });
  });

  // ---- stages ----
  const chapterName = c => (c.kind === 'main' ? t('mainChapter', c.number) : t('sideStory', c.number)) + ' · ' + t('difficulty.' + (c.difficulty in { 1: 1, 2: 1, 3: 1 } ? c.difficulty : 1));
  const stagesOf = uid => api('GET', '/player/stages?' + new URLSearchParams({ uid })).then(r => r.stages);

  A.route('/p/:uid/stages', async ({ uid }, seq) => {
    A.screen(seq, { title: t('stages'), back: `/p/${uid}`, body: skeleton(8) });
    const [p, st] = await Promise.all([A.player(uid), stagesOf(uid)]);
    if (!st.hasStages) { A.screen(seq, { title: t('stages'), back: `/p/${uid}`, body: empty(t('noGameDataTitle'), t('noStages')) }); return; }
    const chapters = st.chapters.filter(c => c.total > 0);
    const done = c => c.cleared === c.total;
    A.screen(seq, {
      title: t('stages'), subtitle: p.profile.name, back: `/p/${uid}`,
      menu: [
        { icon: 'search', label: t('addStage'), run: () => stageSearch(uid) },
        { icon: 'bolt', label: t('clearAll'), meta: t('clearAllMeta'), run: () => A.openBulk(uid, 'stages.all', `/p/${uid}/stages`) },
      ],
      body: [el('p', { class: 'note' }, t('stagesHelp')),
        section(t('chapters'), list(chapters.map(c => row({
          title: chapterName(c), meta: t('progress', fmt(c.cleared), fmt(c.total)),
          end: done(c) ? el('span', { class: 'tag good' }, t('complete')) : null, chevron: true,
          onclick: () => A.go(`/p/${uid}/stages/${encodeURIComponent(c.key)}`),
        })))),
        st.others.length ? section(t('others'), list([row({ title: t('othersRow'), end: el('span', { class: 'value' }, fmt(st.others.length)), chevron: true,
          onclick: () => A.go(`/p/${uid}/stages/_others`) })])) : null],
    });
  });

  A.route('/p/:uid/stages/:key', async ({ uid, key }, seq) => {
    A.screen(seq, { title: t('stages'), back: `/p/${uid}/stages`, body: skeleton(10) });
    const st = await stagesOf(uid);
    const c = key === '_others' ? { key, total: st.others.length, cleared: st.others.length, stages: st.others, others: true } : st.chapters.find(x => x.key === key);
    if (!c) { A.go(`/p/${uid}/stages`, true); return; }
    const title = c.others ? t('others') : chapterName(c);
    A.screen(seq, {
      title, subtitle: c.others ? null : t('progress', fmt(c.cleared), fmt(c.total)), back: `/p/${uid}/stages`,
      body: list(c.stages.map(s => row({
        title: s.name, meta: `ID ${s.id}`,
        end: s.cleared ? A.stars(s.stars, t('starsN', s.stars)) : el('span', { class: 'tag' }, t('notCleared')),
        onclick: () => stageSheet(uid, s),
      }))),
      bar: !c.others && c.cleared < c.total ? el('button', { class: 'btn primary', type: 'button', onclick: async e => {
        const b = e.currentTarget;
        if (await confirm({ title: t('clearChapter'), body: t('confirmChapter', title), ok: t('clearChapterOk') })) write(uid, '/player/stages/chapter', { chapter: c.key }, b, r => t('outcome', r.changed));
      } }, icon('check'), t('clearChapter')) : null,
    });
  });

  function stageSheet(uid, s) {
    let stars = s.cleared ? s.stars : 3;
    const seg = A.segmented([0, 1, 2, 3].map(n => ({ value: n, label: n ? A.stars(n, t('starsN', n)) : '0' })), stars, v => { stars = v; }, t('stars'));
    const save = el('button', { class: 'btn primary', type: 'button' }, s.cleared ? t('saveStars') : t('markCleared'));
    const remove = s.cleared ? el('button', { class: 'btn danger', type: 'button' }, t('removeRecord')) : null;
    const sh = sheet({ title: s.name, sub: `ID ${s.id}`, body: el('div', { class: 'form' }, el('div', { class: 'field' }, el('span', {}, t('stars')), seg),
      el('div', { class: 'meta' }, t('stageRecordOnly'))), footer: [remove, save] });
    save.addEventListener('click', async () => {
      if (await write(uid, '/player/stage', { id: s.id, cleared: true, stars }, save) !== undefined) sh.close();
    });
    if (remove) remove.addEventListener('click', async () => {
      if (!await confirm({ title: t('removeRecordTitle', s.name), body: t('undoable'), ok: t('removeRecord'), danger: true })) return;
      if (await write(uid, '/player/stage', { id: s.id, cleared: false }, remove) !== undefined) sh.close();
    });
  }

  function stageSearch(uid) {
    const holder = el('div');
    let seq = 0;
    const search = A.searchField(t('searchStages'), async q => {
      const mine = ++seq;
      if (!q) { holder.fill(el('p', { class: 'note' }, t('stageSearchHelp'))); return; }
      try {
        const found = (await api('GET', '/stages/search?' + new URLSearchParams({ q }))).items;
        if (mine !== seq) return;
        holder.fill(found.length ? list(found.map(s => row({ title: s.name, meta: `ID ${s.id}`, end: el('span', { class: 'chev' }, icon('plus')),
          onclick: () => stageSheet(uid, { id: s.id, name: s.name, cleared: false, stars: 0 }) }))) : empty(t('noMatch'), t('noStageMatch')));
      } catch (e) { if (mine === seq) holder.fill(empty(t('errorTitle'), e.message)); }
    }, { autofocus: true, delay: 250 });
    holder.fill(el('p', { class: 'note' }, t('stageSearchHelp')));
    sheet({ title: t('addStage'), full: true, body: [el('div', { class: 'searchbar' }, search.node), holder] });
  }

  // ---- account deletion ----
  A.route('/p/:uid/account', async ({ uid }, seq) => {
    A.screen(seq, { title: t('deleteAccount'), back: `/p/${uid}`, body: skeleton(3) });
    const account = (await api('GET', '/players')).items.find(x => String(x.uid) === String(uid));
    if (!account || !account.username) {
      A.screen(seq, { title: t('deleteAccount'), back: `/p/${uid}`, body: empty(t('noAccountTitle'), t('noAccountText')) });
      return;
    }
    const input = el('input', { type: 'text', autocomplete: 'off', spellcheck: 'false', autocapitalize: 'off' });
    const go = el('button', { class: 'btn danger solid', type: 'button', disabled: true }, icon('trash'), t('deleteAccountOk'));
    input.addEventListener('input', () => { go.disabled = input.value !== account.username; });
    go.addEventListener('click', async () => {
      if (!await confirm({ title: t('deleteAccountTitle', account.username), body: t('deleteAccountLast'), ok: t('deleteAccountOk'), danger: true })) return;
      await busy(go, async () => {
        try {
          const r = (await api('POST', '/accounts/delete', { uid: Number(uid), confirm: input.value })).result;
          A.forgetPlayer(uid);
          A.markGone(uid);
          toast(t('accountDeleted', r.backup), { long: true });
          A.go('/players', true);
        } catch (e) { fail(e); }
      });
    });
    A.screen(seq, {
      title: t('deleteAccount'), subtitle: `UID ${uid}`, back: `/p/${uid}`,
      body: el('div', { class: 'form' },
        el('div', { class: 'callout bad' }, icon('alert'), el('div', {}, el('strong', {}, t('deleteAccountWhat', account.name || account.username)), el('p', {}, t('deleteAccountHelp')))),
        el('label', { class: 'field' }, el('span', {}, t('typeName', account.username)), input)),
      bar: go,
    });
  });
})();
