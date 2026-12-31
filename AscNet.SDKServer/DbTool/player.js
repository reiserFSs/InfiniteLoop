'use strict';
// Players: the list, one player's hub, and the screens used most: items (and adding them), characters, equipment,
// profile and currencies.
(() => {
  const A = window.App;
  const { t, el, icon, api, row, list, section, empty, skeleton, fmt, unixTime, busy, sheet, confirm, toast, fail } = A;

  // ---- one player's data, shared by every screen of that player ----
  // Without the equipment list (most of the answer, and reloaded after every save); the search asks for it on its own.
  const cache = new Map(); // uid -> Promise<player>
  function player(uid, fresh) {
    if (fresh || !cache.has(uid)) {
      const p = api('GET', '/player?' + new URLSearchParams({ uid, equips: 0 })).then(r => r.player);
      cache.set(uid, p);
      p.catch(() => cache.delete(uid));
    }
    return cache.get(uid);
  }
  function bagItems(p) {
    const currencyIds = new Set(p.currencies.map(x => x.id));
    return p.items.filter(x => x.count > 0 && !currencyIds.has(x.id));
  }
  const equipCache = new Map(); // uid -> Promise<equips>
  function playerEquips(uid) {
    if (!equipCache.has(uid)) {
      const p = api('GET', '/player?' + new URLSearchParams({ uid })).then(r => r.player.equips);
      equipCache.set(uid, p);
      p.catch(() => equipCache.delete(uid));
    }
    return equipCache.get(uid);
  }
  const extras = new Map(); // uid -> { mails, stages } promises, loaded for the hub's counts
  // Other screens keep their own copies (more, cosmetics, modes, All data); they drop them with the player's.
  const forgetHooks = [];
  A.onForget = fn => { forgetHooks.push(fn); };
  function forget(uid) { cache.delete(uid); equipCache.delete(uid); extras.delete(uid); forgetHooks.forEach(fn => fn(uid)); }

  /** Posts a change for the player, reloads their data and redraws the screen in place. */
  async function write(uid, path, body, button, message, refresh = A.render) {
    write.lastError = null;
    return busy(button, async () => {
      try {
        const data = await api('POST', path, Object.assign({ uid: Number(uid) }, body));
        forget(uid);
        const updated = await player(uid);
        toast(typeof message === 'function' ? message(data.result) : message || t('saved'));
        refresh(updated);
        return data.result === undefined ? true : data.result;
      } catch (e) {
        write.lastError = e;
        fail(e);
        return undefined;
      }
    });
  }
  const outcome = r => t('outcome', r && r.documents ? r.changed : 0);

  // ---- the player list ----
  let allPlayers = null;
  const PLAYER_PAGE = 100;
  A.route('/players', async (_, seq) => {
    const search = A.searchField(t('findPlayer'), q => draw(q));
    const holder = el('div', {}, skeleton(5));
    A.screen(seq, { title: t('nav.players'), subtitle: A.status() ? A.status().database : null, nav: 'players',
      body: [el('div', { class: 'searchbar' }, search.node), holder] });
    let limit = PLAYER_PAGE;
    let lastQuery = '';
    allPlayers = (await (A.takeEarly('/players') || api('GET', '/players'))).items;
    draw(search.input.value.trim());
    function draw(q) {
      if (!allPlayers) return; // typed before the list arrived; drawn once it does
      if (q !== lastQuery) { lastQuery = q; limit = PLAYER_PAGE; }
      const shown = allPlayers.filter(p => !q || String(p.uid).includes(q) || (p.name || '').toLowerCase().includes(q.toLowerCase())
        || (p.username || '').toLowerCase().includes(q.toLowerCase()));
      if (!allPlayers.length) { holder.fill(empty(t('noPlayersTitle'), t('noPlayersText'))); return; }
      if (!shown.length) { holder.fill(empty(t('noMatch'), t('noMatchText'))); return; }
      // thousands of players would make a page the phone cannot scroll: show a page, then more on request
      const more = shown.length > limit ? el('button', { class: 'more', type: 'button', onclick: () => { limit += PLAYER_PAGE; draw(q); } },
        t('showMore', fmt(shown.length - limit))) : null;
      holder.fill(list(shown.slice(0, limit).map(p => row({
        title: p.name || t('notInGame'), cls: p.name ? '' : 'dim',
        meta: [`UID ${p.uid}`, p.username ? t('accountName', p.username) : null, p.lastLogin ? t('lastLogin', unixTime(p.lastLogin)) : null].filter(Boolean).join(' · '),
        end: p.level != null ? el('span', { class: 'value' }, `Lv ${p.level}`) : null, chevron: true,
        onclick: () => A.go(`/p/${p.uid}`),
      }))), more);
    }
  });

  // ---- one player's hub ----
  // The hub is a fixed sequence of slots; each screen module adds its rows to a slot (A.hubAdd) instead of building
  // sections of its own, so the order stays the same however the files load. A part returns rows, or for a slot that
  // holds one block (recent changes) an element; null hides it (e.g. no game data yet).
  const HUB_SLOTS = ['edit', 'progress', 'life', 'more', 'recent'];
  const hubTitles = { edit: () => t('hubEdit'), progress: () => t('hubProgress') };
  const hubParts = [];
  /** Adds rows to a hub slot. `order` sorts parts inside the slot (built-in rows come first); `title` names the slot. */
  A.hubAdd = ({ slot, order = 0, title, rows }) => {
    if (!HUB_SLOTS.includes(slot)) throw new Error('unknown hub slot ' + slot);
    if (title && !hubTitles[slot]) hubTitles[slot] = title;
    hubParts.push({ slot, order, rows });
  };
  function hubSections(uid, p, builtIn) {
    return HUB_SLOTS.map(slot => {
      const parts = hubParts.filter(x => x.slot === slot).sort((a, b) => a.order - b.order).map(x => x.rows(uid, p)).filter(Boolean);
      const blocks = parts.filter(x => !Array.isArray(x));
      const rows = (builtIn[slot] || []).concat(...parts.filter(Array.isArray));
      const body = rows.length ? [list(rows), ...blocks] : blocks;
      if (!body.length) return null;
      return section(hubTitles[slot] ? hubTitles[slot]() : null, ...body);
    });
  }
  /** Screens the hub's search can jump to: [path under the player, label (already translated), icon]. */
  const searchScreens = [];
  A.searchAdd = entries => { searchScreens.push(...entries); };
  A.searchScreens = () => searchScreens.slice();

  A.route('/p/:uid', async ({ uid }, seq) => {
    A.screen(seq, { title: t('loading'), back: '/players', body: skeleton(7) });
    const go = sub => () => A.go(`/p/${uid}/${sub}`);
    // an account that has never entered the game has no player document yet
    const notYet = () => A.screen(seq, {
      title: t('notInGame'), subtitle: `UID ${uid}`, back: '/players',
      body: [empty(t('noGameDataTitle'), t('noPlayerYet')),
        section(t('hubAdvanced'), list([row({ lead: 'trash', title: t('deleteAccount'), cls: 'danger', chevron: true, onclick: go('account') })]))],
    });
    const known = allPlayers && allPlayers.find(x => String(x.uid) === String(uid));
    if (known && known.name == null && known.level == null) { notYet(); return; }
    let p;
    try { p = await player(uid); } catch (e) { if (e.code !== 'no-player') throw e; notYet(); return; }
    if (!extras.has(uid)) {
      extras.set(uid, {
        mails: api('GET', '/player/mails?' + new URLSearchParams({ uid })).then(r => r.mails).catch(() => null),
        stages: api('GET', '/player/stages?' + new URLSearchParams({ uid, summary: 1 })).then(r => r.stages).catch(() => null),
      });
    }
    const ex = extras.get(uid);
    const [mails, stages] = await Promise.all([ex.mails, ex.stages]);
    const pr = p.profile;
    const game = p.hasInventory && p.hasCharacters;
    const cleared = stages && stages.hasStages ? stages.chapters.reduce((n, c) => n + c.cleared, 0) : null;
    const count = (n, unit) => n == null ? null : el('span', { class: 'value' }, t(unit, fmt(n)));
    A.screen(seq, {
      title: pr.name || t('notInGame'), subtitle: `UID ${pr.uid}`, back: '/players',
      actions: A.hubActions ? A.hubActions(uid, p) : null,
      menu: [...(A.hubMenu ? A.hubMenu(uid, p) : []),
        { icon: 'database', label: t('rawData'), run: () => A.go('/settings/raw/players/' + encodeURIComponent(JSON.stringify({ 'player_data._id': Number(uid) }))) }],
      body: [
        el('div', { class: 'hero' },
          el('div', { class: 'facts' },
            el('span', {}, t('level'), ' ', el('b', {}, fmt(pr.level))),
            el('span', {}, t('honorLevel'), ' ', el('b', {}, fmt(pr.honorLevel))),
            el('span', {}, t('lastLogin', unixTime(pr.lastLoginTime)))),
          pr.sign ? el('div', { class: 'sign' }, `“${pr.sign}”`) : null),
        game ? null : el('p', { class: 'note' }, t('noGameData')),
        ...hubSections(uid, p, {
          edit: [
            row({ lead: 'id', title: t('profileAndMoney'), meta: t('profileMeta'), chevron: true, onclick: go('profile') }),
            row({ lead: 'person', title: t('characters'), end: count(p.characters.length, 'unitPeople'), chevron: true, onclick: go('chars') }),
            row({ lead: 'sword', title: t('hubEquips'), end: count(p.equipCount, 'unitPieces'), chevron: true, onclick: go('equips') }),
            ...(game ? [row({ lead: 'cub', title: t('ch.cubs'), meta: t('ch.cubListMeta'), chevron: true, onclick: go('cubs') })] : []),
            row({ lead: 'sparkle', title: t('looks'), meta: t('looksMeta'), chevron: true, onclick: go('looks') }),
            row({ lead: 'box', title: t('items'), end: count(bagItems(p).length, 'unitKinds'), chevron: true, onclick: go('items') }),
          ],
          progress: [
            row({ lead: 'mail', title: t('mail'), end: count(mails ? mails.length : null, 'unitLetters'), chevron: true, onclick: go('mail') }),
            row({ lead: 'flag', title: t('stages'), end: cleared != null ? count(cleared, 'unitClears') : null, chevron: true, onclick: go('stages') }),
          ],
        }),
        section(t('hubAdvanced'), list([
          row({ lead: 'braces', title: t('allData'), meta: t('allDataMeta'), chevron: true, onclick: go('data') }),
          row({ lead: 'trash', title: t('deleteAccount'), cls: 'danger', chevron: true, onclick: go('account') }),
        ])),
      ],
      bar: p.hasInventory ? el('button', { class: 'btn primary', type: 'button', onclick: go('items/add') }, icon('plus'), t('addItems')) : null,
    });
  });

  // ---- a count editor used by items and currencies ----
  function removeItem(uid, item, button) {
    return confirm({ title: t('removeItemTitle', item.name), body: t('undoable'), ok: t('remove'), danger: true })
      .then(ok => ok ? write(uid, '/player/item/remove', { id: item.id }, button) : undefined);
  }

  function countActions(setCount, item, removable, remove) {
    const max = { label: t('setToMax'), icon: 'plus', run: () => setCount(item, item.max) };
    return removable
      ? [[max], [{ label: t('remove'), icon: 'trash', danger: true, run: () => remove(item) }]]
      : [[max, { label: t('setToZero'), icon: 'minus', run: () => setCount(item, 0) }]];
  }

  function countSheet(uid, item, { removable }) {
    const st = A.stepper(item.count, { min: 0, max: item.max, label: t('count') });
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const remove = removable ? el('button', { class: 'btn danger', type: 'button' }, icon('trash'), t('remove')) : null;
    const s = sheet({
      title: item.name, sub: `ID ${item.id}`,
      body: el('div', { class: 'form' },
        item.description?.trim() ? el('p', { class: 'count-sheet-description' }, item.description) : null,
        el('label', { class: 'field' }, el('span', {}, t('count')), st.node, el('small', {}, t('limitIs', fmt(item.max)))),
        el('div', { class: 'chips' },
          el('button', { class: 'chip', type: 'button', onclick: () => st.set(item.max) }, t('toLimit')),
          el('button', { class: 'chip', type: 'button', onclick: () => st.set(0) }, '0'))),
      footer: [remove, save],
    });
    save.addEventListener('click', async () => {
      const n = st.read();
      if (n === item.count) { await s.close(); return; }
      if (await write(uid, '/player/item', { id: item.id, count: n }, save) !== undefined) s.close();
    });
    if (remove) remove.addEventListener('click', async () => {
      if (await removeItem(uid, item, remove) !== undefined) s.close();
    });
  }

  // ---- items ----
  function inventoryTable(items, edit, options = {}) {
    const columns = [
      { label: t('name'), value: x => x.name, sortable: true,
        render: x => {
          const button = el('button', { class: 'inventory-table-name', type: 'button', onclick: () => edit(x) }, x.name);
          return options.hideSort ? button : A.hoverTooltip(button, x.name, { onlyWhenClipped: true });
        } },
      { label: t('count'), value: x => x.count, sortable: true, render: x => el('span', { class: 'num' }, fmt(x.count),
        el('small', { class: 'inventory-table-limit' }, `(${t('limitIs', fmt(x.max))})`)) },
    ];
    if (!options.hideSort) columns.unshift({ label: 'ID', value: x => x.id, sortable: true, render: x => el('span', { class: 'num' }, x.id) });
    const table = A.dataTable(columns, items, { ...options, onClick: edit });
    table.classList.add('inventory-table', options.hideSort ? 'currency-table' : 'owned-items-table');
    return table;
  }
  const LIMIT = 80;
  const itemsView = new Map(); // uid -> { limit, query, sort }
  A.route('/p/:uid/items', async ({ uid }, seq) => {
    A.screen(seq, { title: t('items'), back: `/p/${uid}`, body: skeleton(8) });
    const p = await player(uid);
    const owned = bagItems(p);
    // how far the list was opened survives redrawing after a save
    if (!itemsView.has(uid)) itemsView.set(uid, { limit: LIMIT, query: '', sort: { index: 0, descending: false } });
    const v = itemsView.get(uid);
    let query = '';
    const search = A.searchField(t('filterOwnedItems'), q => { if (q !== v.query) { v.query = q; v.limit = LIMIT; } query = q; draw(); });
    const holder = el('div');
    const setCount = A.once((item, count) => {
      if (count !== item.count) return write(uid, '/player/item', { id: item.id, count });
    });
    function draw() {
      const items = owned.filter(x => A.matches(query, x));
      if (!p.hasInventory) { holder.fill(empty(t('noGameDataTitle'), t('noGameData'))); return; }
      if (!items.length) { holder.fill(query ? empty(t('noMatch'), t('noOwnedMatch')) : empty(t('noItemsTitle'), t('noItemsText'))); return; }
      holder.fill(
        el('h2', { class: 'label' }, t('ownedCount', fmt(items.length))),
        inventoryTable(items, x => countSheet(uid, x, { removable: true }), {
          sort: v.sort, limit: v.limit, onSort: sort => { v.sort = sort; },
          contextActions: item => countActions(setCount, item, true, x => removeItem(uid, x)),
        }),
        items.length > v.limit ? el('button', { class: 'more', type: 'button', onclick: () => { v.limit += 200; draw(); } }, t('showMore', fmt(items.length - v.limit))) : null);
    }
    draw();
    A.screen(seq, {
      title: t('items'), subtitle: p.profile.name, back: `/p/${uid}`,
      menu: p.hasInventory ? [{ icon: 'bolt', label: t('itemsAll'), meta: t('itemsAllMeta'), run: () => A.openBulk(uid, 'items.fill', `/p/${uid}/items`) }] : null,
      body: [el('div', { class: 'searchbar' }, search.node), holder],
      bar: p.hasInventory ? el('button', { class: 'btn primary', type: 'button', onclick: () => A.go(`/p/${uid}/items/add`) }, icon('plus'), t('addItems')) : null,
    });
  });

  // ---- adding items, one or several ----
  const queues = new Map(); // uid -> Map(id -> { entry, count })
  const TYPE_KEYS = [1, 3, 4, 8, 16, 32, 128, 2052, 4100, 4104, 8196, 16388, 65540, 131076, 262148, 524292, 1048580, 2097156, 4194308, 8388612, 33554436];
  const typeName = type => TYPE_KEYS.includes(type) ? t('itemTypes.' + type) : null;
  A.typeName = typeName;

  A.route('/p/:uid/items/add', async ({ uid }, seq) => {
    A.screen(seq, { title: t('addItems'), back: `/p/${uid}/items`, body: skeleton(6) });
    const [p, cat] = await Promise.all([player(uid), A.catalog('item')]);
    if (!queues.has(uid)) queues.set(uid, new Map());
    const queue = queues.get(uid);
    const owned = id => (p.items.find(x => x.id === id) || p.currencies.find(x => x.id === id) || {}).count || 0;
    let query = '';
    const search = A.searchField(t('searchItems'), q => { query = q; draw(); }, { autofocus: true });
    const holder = el('div');
    const barInfo = el('button', { class: 'btn text', type: 'button', onclick: () => reviewQueue() });
    const barGive = el('button', { class: 'btn primary fit', type: 'button' }, t('giveAll'));
    barGive.addEventListener('click', () => give([...queue.values()], barGive));

    function resultRow(x) {
      const q = queue.get(x.id);
      const meta = [`ID ${x.id}`, typeName(x.type), x.coating ? t('coatingNote') : t('limitIs', fmt(x.max)), t('heldIs', fmt(owned(x.id)))].filter(Boolean).join(' · ');
      return row({ title: A.nameOf(x), meta, label: A.nameOf(x),
        end: q ? el('span', { class: 'tag brand' }, t('queued', fmt(q.count))) : el('span', { class: 'chev' }, icon('plus')),
        onclick: () => pickSheet(x) });
    }
    function draw() {
      if (!query) {
        holder.fill(el('p', { class: 'note' }, t('addHelp')),
          A.itemSets ? A.itemSets.section(setsCtx) : null,
          section(t('quickPicks'), list(p.currencies.map(c => resultRow(cat.byId.get(c.id) || { id: c.id, name: c.name, max: c.max })))));
        return;
      }
      const found = cat.items.filter(x => A.matches(query, x));
      holder.fill(found.length
        ? [el('h2', { class: 'label' }, t('found', fmt(found.length))), list(found.slice(0, 60).map(resultRow)),
          found.length > 60 ? el('p', { class: 'note' }, t('narrowDown')) : null]
        : empty(t('noMatch'), t('noItemMatch')));
    }
    // Saved item sets (handy.js): added at once, or moved to the list to change their counts first.
    const setsCtx = {
      cat, give: (entries, button) => give(entries, button),
      enqueue: entries => {
        for (const e of entries) queue.set(e.entry.id, { entry: e.entry, count: e.entry.coating ? 1 : Math.max(1, Math.min(e.count, e.entry.max || e.count)) });
        draw(); updateBar();
      },
    };
    function updateBar() {
      const n = queue.size;
      barInfo.fill(t('queueCount', n));
      A.setBar(n ? [el('div', { class: 'info' }, barInfo), barGive] : null);
    }
    function frame() {
      return {
        title: t('addItems'), subtitle: p.profile.name, back: `/p/${uid}/items`, keepScroll: true,
        body: [el('div', { class: 'searchbar' }, search.node), holder],
        bar: queue.size ? [el('div', { class: 'info' }, barInfo), barGive] : null,
      };
    }
    function pickSheet(x) {
      const room = Math.max(1, x.max - owned(x.id));
      const q = queue.get(x.id);
      const st = A.stepper(q ? q.count : 1, { min: 1, max: x.coating ? 1 : Math.max(1, x.max), label: t('count') });
      const now = el('button', { class: 'btn primary', type: 'button' }, t('giveNow'));
      const later = el('button', { class: 'btn', type: 'button' }, q ? t('updateQueue') : t('addToQueue'));
      const body = el('div', { class: 'form' },
        el('div', { class: 'meta' }, [typeName(x.type), t('heldIs', fmt(owned(x.id))), x.coating ? t('coatingNote') : t('limitIs', fmt(x.max))].filter(Boolean).join(' · ')),
        x.coating ? null : el('label', { class: 'field' }, el('span', {}, t('countToAdd')), st.node),
        x.coating ? null : el('div', { class: 'chips' },
          [10, 100, 1000].filter(n => n <= x.max).map(n => el('button', { class: 'chip', type: 'button', onclick: () => st.set(n) }, fmt(n))),
          el('button', { class: 'chip', type: 'button', onclick: () => st.set(room) }, t('toLimitRoom', fmt(room)))));
      const s = sheet({ title: A.nameOf(x), sub: `ID ${x.id}`, body, footer: [later, now] });
      now.addEventListener('click', async () => {
        if (await give([{ entry: x, count: x.coating ? 1 : st.read() }], now)) { queue.delete(x.id); s.close(); }
      });
      later.addEventListener('click', () => { queue.set(x.id, { entry: x, count: x.coating ? 1 : st.read() }); s.close(); draw(); updateBar(); });
    }
    function reviewQueue() {
      const body = el('div');
      const give2 = el('button', { class: 'btn primary', type: 'button' }, t('giveAll'));
      const clear = el('button', { class: 'btn', type: 'button' }, t('clearQueue'));
      const fill = () => body.fill(list([...queue.values()].map(q => row({ title: A.nameOf(q.entry), meta: `ID ${q.entry.id}`,
        end: el('span', { class: 'value' }, '×' + fmt(q.count)), onclick: async () => { await s.close(); pickSheet(q.entry); } }))));
      fill();
      const keep = A.itemSets ? el('div', { class: 'form' }, el('div', { class: 'chips' }, el('button', { class: 'chip', type: 'button', onclick: async () => {
        await s.close(); if (await A.itemSets.saveAsSet([...queue.values()])) draw();
      } }, icon('save'), A.itemSets.saveLabel()))) : null;
      const s = sheet({ title: t('queueTitle'), sub: t('queueCount', queue.size), body: [body, keep], footer: [clear, give2] });
      clear.addEventListener('click', async () => { queue.clear(); await s.close(); draw(); updateBar(); });
      give2.addEventListener('click', async () => { if (await give([...queue.values()], give2)) s.close(); });
    }
    async function give(entries, button) {
      if (!entries.length) return false;
      const names = new Map(entries.map(e => [e.entry.id, e.entry.name]));
      const result = await busy(button, async () => {
        try {
          const r = (await api('POST', '/player/items/add', { uid: Number(uid), items: entries.map(e => ({ id: e.entry.id, count: e.count })) })).result;
          return r;
        } catch (e) { fail(e); return null; }
      });
      if (!result) return false;
      entries.forEach(e => queue.delete(e.entry.id));
      forget(uid);
      const fresh = await player(uid);
      p.items = fresh.items; p.currencies = fresh.currencies;
      toast([t('added', entries.length), ...await describe(result.lines, names)].join('\n'), { long: true });
      draw(); updateBar();
      return true;
    }
    draw();
    barInfo.fill(t('queueCount', queue.size));
    A.screen(seq, frame());
  });

  async function describe(lines, names) {
    const out = [];
    for (const line of lines || []) {
      const name = names.get(line.id) || `#${line.id}`;
      if (line.clamped) out.push(t('clampedLine', name, fmt(line.after - line.before), fmt(line.requested), fmt(line.max)));
      if (line.became && line.became.length) {
        const parts = [];
        for (const b of line.became) {
          const kind = { Item: 'item', Character: 'character', Equip: 'equip', Fashion: 'fashion' }[b.type];
          let what = `#${b.id}`;
          if (kind) { try { what = ((await A.catalog(kind)).byId.get(b.id) || {}).name || what; } catch (e) { /* the id is enough */ } }
          parts.push(`${what}${b.count > 1 ? ' ×' + b.count : ''}`);
        }
        out.push(t('becameLine', name, parts.join(t('listSep'))));
      }
    }
    return out;
  }
  A.describeGrant = describe;

  // ---- characters ----
  const characterSort = new Map();
  const evolutionRanks = ['—', 'B', 'A', 'S', 'SS', 'SSS', 'SSS+'];
  const evolutionColors = ['', 'green', 'blue', 'purple', 'gold', 'orange', 'red'];
  const promoteColors = ['', 'green', 'blue', 'purple', 'orange', 'red'];
  const awakenColors = ['', 'muted', 'blue', 'purple', 'orange', 'red'];
  const promoteThresholds = [2, 4, 7, 10, 14];
  const awakenTier = c => Math.min(5, Math.max(0, c.liberateLv));
  const evolutionStar = c => c.quality >= 1 && c.quality < 6 ? Math.max(0, c.star ?? 0) : 0;
  const progression = (text, tone) => el('span', { class: 'progression-tone', 'data-tone': tone }, text);
  A.route('/p/:uid/chars', async ({ uid }, seq) => {
    A.screen(seq, { title: t('characters'), back: `/p/${uid}`, body: skeleton(8) });
    const p = await player(uid);
    const holder = el('div');
    const openCharacter = c => A.go(`/p/${uid}/c/${c.id}`);
    const columns = [
      { label: 'Id', value: c => c.id, sortable: true, render: (_, id) => el('span', { class: 'num' }, id) },
      { label: t('name'), value: A.nameOf, sortable: true, render: (c, name) =>
        el('button', { type: 'button', class: 'character-table-name', onclick: () => openCharacter(c) }, icon('person'), name) },
      { label: t('evolution'), value: c => `${c.quality} ${evolutionStar(c)}`, sortable: true, render: c => {
        const rank = evolutionRanks[c.quality];
        const star = evolutionStar(c);
        return progression(rank ? rank + (star || '') : '—', evolutionColors[c.quality]);
      } },
      { label: t('level'), value: c => c.level, sortable: true, render: (_, level) => el('span', { class: 'num' }, fmt(level)) },
      { label: t('promote'), value: c => c.grade, sortable: true, render: c =>
        progression(c.gradeName || '—', promoteColors[promoteThresholds.filter(min => c.grade >= min).length]) },
      { label: t('awaken'), value: awakenTier, sortable: true, render: c => {
        const tier = awakenTier(c);
        return progression(t('awakenStages')[Math.max(1, tier) - 1], awakenColors[tier]);
      } },
    ];
    let query = '';
    const search = A.searchField(t('filterOwned'), q => { query = q; draw(); });
    function draw() {
      if (!p.hasCharacters) { holder.fill(empty(t('noGameDataTitle'), t('noGameData'))); return; }
      const chars = p.characters.filter(c => A.matches(query, c));
      if (!chars.length) { holder.fill(query ? empty(t('noMatch'), t('noOwnedMatch')) : empty(t('noCharsTitle'), t('noCharsText'))); return; }
      const table = A.dataTable(columns, chars, {
        onClick: openCharacter, sort: characterSort.get(uid), onSort: sort => characterSort.set(uid, sort),
        contextActions: c => [[{ label: t('maxOne'), icon: 'bolt', run: () => write(uid, '/player/character/max', { id: c.id }, null, outcome) }]],
      });
      table.classList.add('character-table');
      holder.fill(el('h2', { class: 'label' }, t('ownedPeople', fmt(chars.length))), table);
    }
    draw();
    A.screen(seq, {
      title: t('characters'), subtitle: p.profile.name, back: `/p/${uid}`,
      menu: p.hasCharacters ? [
        { icon: 'plus', label: t('charsAdd'), meta: t('charsAddMeta'), run: () => A.openBulk(uid, 'characters.add', `/p/${uid}/chars`) },
        { icon: 'bolt', label: t('charsMax'), meta: t('charsMaxMeta'), run: () => A.openBulk(uid, 'characters.max', `/p/${uid}/chars`) },
        { icon: 'bolt', label: t('bk.act')['build.all'][0], meta: t('bk.act')['build.all'][1], run: () => A.openBulk(uid, 'build.all', `/p/${uid}/chars`) },
        { icon: 'star', label: t('rc.applyAll'), meta: t('rc.applyAllMeta'), run: () => A.go(`/p/${uid}/recommend`) },
        { icon: 'cub', label: t('ch.cubList'), meta: t('ch.cubListMeta'), run: () => A.go(`/p/${uid}/cubs`) },
      ] : null,
      body: [el('div', { class: 'searchbar' }, search.node), holder],
      bar: p.hasCharacters ? el('button', { class: 'btn primary', type: 'button', onclick: () => addFromCatalog(uid, 'character') }, icon('plus'), t('addCharacter')) : null,
    });
  });

  function charSheet(uid, c) {
    const st = A.stepper(c.level, { min: 1, max: c.maxLevel, label: t('level') });
    const quality = A.chips(c.qualities.map(v => ({ value: v, label: String(v) })), c.quality, () => {}, t('quality'));
    const grade = A.chips(c.grades.map(v => ({ value: v, label: String(v) })), c.grade, () => {}, t('grade'));
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const max = el('button', { class: 'btn', type: 'button' }, icon('bolt'), t('maxOne'));
    const s = sheet({
      title: c.name, sub: c.detail ? `${c.detail} · ID ${c.id}` : `ID ${c.id}`,
      body: el('div', { class: 'form' },
        el('label', { class: 'field' }, el('span', {}, t('level')), st.node, el('small', {}, t('limitIs', c.maxLevel))),
        el('div', { class: 'field' }, el('span', {}, t('quality')), quality.node),
        el('div', { class: 'field' }, el('span', {}, t('grade')), grade.node)),
      footer: [max, save],
    });
    save.addEventListener('click', async () => {
      const body = { id: c.id };
      if (st.read() !== c.level) body.level = st.read();
      if (quality.get() !== c.quality) body.quality = quality.get();
      if (grade.get() !== c.grade) body.grade = grade.get();
      if (Object.keys(body).length === 1) { await s.close(); return; }
      if (await write(uid, '/player/character/set', body, save) !== undefined) s.close();
    });
    max.addEventListener('click', async () => {
      if (await write(uid, '/player/character/max', { id: c.id }, max, outcome) !== undefined) s.close();
    });
  }

  /** A full-screen search over a game table; tapping a result adds it at once. */
  async function addFromCatalog(uid, kind) {
    const p = await player(uid);
    const cat = await A.catalog(kind);
    const ownedChars = new Set(p.characters.map(c => c.id));
    const adding = new Set();
    const holder = el('div');
    const search = A.searchField(t(kind === 'character' ? 'searchCharacters' : 'searchEquips'), q => draw(q), { autofocus: true });
    function draw(q) {
      const found = cat.items.filter(x => A.matches(q, x));
      holder.fill(list(found.slice(0, 80).map(x => {
        const have = kind === 'character' && ownedChars.has(x.id);
        return row({ title: A.nameOf(x), meta: `ID ${x.id}${x.quality ? ' · ★' + x.quality : ''}`, cls: have ? 'dim' : '',
          end: have ? el('span', { class: 'tag' }, t('owned')) : el('span', { class: 'chev' }, icon('plus')),
          onclick: have ? null : async ev => {
            // a second tap while the first is on its way would add a second copy
            const button = ev.currentTarget;
            if (adding.has(x.id)) return;
            adding.add(x.id);
            try {
              const done = await write(uid, kind === 'character' ? '/player/character' : '/player/equip', { id: x.id }, button,
                t('addedOne', x.name));
              if (done !== undefined && kind === 'character') { ownedChars.add(x.id); draw(search.input.value.trim()); }
            } finally { adding.delete(x.id); }
          } });
      })), found.length > 80 ? el('p', { class: 'note' }, t('narrowDown')) : null);
    }
    draw('');
    sheet({ title: t(kind === 'character' ? 'addCharacter' : 'addEquip'), full: true,
      body: [el('div', { class: 'searchbar sheetbar' }, search.node), holder] });
  }
  A.addFromCatalog = addFromCatalog;

  // ---- equipment ----
  // The equipment list lives in gear.js (filters, selection and bulk steps).

  function equipSheet(uid, x) {
    const st = A.stepper(x.level, { min: 1, max: x.maxLevel, label: t('level') });
    const steps = x.breakthroughs.length ? x.breakthroughs : [x.breakthrough];
    const limitText = el('small', {}, t('limitIs', x.maxLevel));
    const link = A.linkLevelCap(steps, x.levelCaps, st, limitText, x.level);
    const bt = A.chips(steps.map(v => ({ value: v, label: String(v) })), x.breakthrough, link.onBreakthrough, t('breakthrough'));
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const max = el('button', { class: 'btn', type: 'button' }, icon('bolt'), t('maxOne'));
    const remove = x.characterId === 0 ? el('button', { class: 'btn text danger', type: 'button' }, icon('trash'), t('removeEquip')) : null;
    const s = sheet({
      title: x.name, sub: `ID ${x.templateId} · #${x.id}`,
      body: el('div', { class: 'form' },
        x.wearer ? el('div', { class: 'meta' }, t('wornBy', x.wearer)) : null,
        el('label', { class: 'field' }, el('span', {}, t('level')), st.node, limitText),
        el('div', { class: 'field' }, el('span', {}, t('breakthrough')), bt.node),
        remove ? el('div', {}, remove) : el('p', { class: 'meta' }, t('wornCannotRemove'))),
      footer: [max, save],
    });
    save.addEventListener('click', async () => {
      const body = { equipId: x.id };
      const level = link.levelToSend();
      if (level !== undefined) body.level = level;
      if (bt.get() !== x.breakthrough) body.breakthrough = bt.get();
      if (Object.keys(body).length === 1) { await s.close(); return; }
      if (await write(uid, '/player/equip/set', body, save) !== undefined) s.close();
    });
    max.addEventListener('click', async () => { if (await write(uid, '/player/equip/max', { equipId: x.id }, max, outcome) !== undefined) s.close(); });
    if (remove) remove.addEventListener('click', async () => {
      if (!await confirm({ title: t('removeEquipTitle', x.name), body: t('undoable'), ok: t('removeEquip'), danger: true })) return;
      if (await write(uid, '/player/equip/remove', { equipId: x.id }, remove) !== undefined) s.close();
    });
  }

  // ---- profile and currencies ----
  A.route('/p/:uid/profile', async ({ uid }, seq) => {
    A.screen(seq, { title: t('profileAndMoney'), back: `/p/${uid}`, body: skeleton(6) });
    const p = await player(uid);
    const pr = p.profile;
    const name = el('input', { type: 'text', maxlength: 32, autocomplete: 'off', value: pr.name || '' });
    const sign = el('input', { type: 'text', maxlength: 200, autocomplete: 'off', value: pr.sign || '' });
    const level = A.stepper(pr.level, { min: 1, max: pr.maxLevel, label: t('level') });
    const honor = A.stepper(pr.honorLevel, { min: 0, max: pr.maxHonorLevel, label: t('honorLevel') });
    const save = el('button', { class: 'btn primary', type: 'button', disabled: true }, t('saveProfile'));
    const changes = () => {
      const body = {};
      if (name.value.trim() !== (pr.name || '')) body.name = name.value.trim();
      if (sign.value !== (pr.sign || '')) body.sign = sign.value;
      if (level.read() !== pr.level) body.level = level.read();
      if (honor.read() !== pr.honorLevel) body.honorLevel = honor.read();
      return body;
    };
    const refresh = () => { save.disabled = !Object.keys(changes()).length; };
    A.guard(() => Object.keys(changes()).length > 0); // leaving with typed changes asks first
    [name, sign, level.input, honor.input].forEach(i => i.addEventListener('input', refresh));
    save.addEventListener('click', () => { const body = changes(); if (Object.keys(body).length) write(uid, '/player/profile', body, save); });
    const currencies = p.hasInventory ? el('div') : null;
    const setCount = A.once((item, count) => {
      if (count !== item.count) return write(uid, '/player/item', { id: item.id, count }, null, null, updated => {
        if (currencies.isConnected) drawCurrencies(updated.currencies);
      });
    });
    function drawCurrencies(items) {
      currencies.fill(inventoryTable(items, c => countSheet(uid, c, { removable: false }), {
        hideSort: true, contextActions: item => countActions(setCount, item, false),
      }));
    }
    if (currencies) drawCurrencies(p.currencies);
    A.screen(seq, {
      title: t('profileAndMoney'), subtitle: pr.name, back: `/p/${uid}`,
      body: [
        section(t('profile'), el('div', { class: 'form' },
          el('label', { class: 'field' }, el('span', {}, t('name')), name, el('small', {}, t('nameRule'))),
          el('label', { class: 'field' }, el('span', {}, t('sign')), sign),
          el('label', { class: 'field' }, el('span', {}, t('level')), level.node, el('small', {}, t('limitIs', fmt(pr.maxLevel)))),
          el('label', { class: 'field' }, el('span', {}, t('honorLevel')), honor.node, el('small', {}, t('limitIs', fmt(pr.maxHonorLevel)))),
          el('div', { class: 'meta' }, t('created', unixTime(pr.createTime)), ' · ', t('lastLogin', unixTime(pr.lastLoginTime))))),
        currencies ? section(t('currencies'), currencies) : null,
      ],
      bar: save,
    });
  });

  A.playerSheets = { countSheet, charSheet, equipSheet };
  A.player = player;
  A.playerEquips = playerEquips;
  A.forgetPlayer = forget;
  A.forgetAllPlayers = () => { cache.clear(); equipCache.clear(); extras.clear(); allPlayers = null; forgetHooks.forEach(fn => fn(null)); };
  A.writePlayer = write;
  A.charSheet = charSheet;
  A.outcome = outcome;
})();
