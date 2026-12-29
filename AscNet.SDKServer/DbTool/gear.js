'use strict';
// Equipment: every weapon and memory the player owns (filters, select several, bulk steps), one piece in depth (level,
// resonance, hypertune, overrun / OC, set bonus, lock, who wears it) and a CUB's worn skills. Phone only: one column,
// bottom sheets, one bar. The character screen's gear slots open the same piece view.
(() => {
  const A = window.App;
  const { t, el, icon, api, row, list, section, empty, skeleton, fmt, sheet, confirm, toast, fail, busy } = A;

  const STRINGS = {
    ja: {
      gr: {
        title: '装備', all: 'すべて', weapons: '武器', memories: '意識', filter: '絞り込み', filters: '絞り込み',
        rarityAll: 'すべて', rarityLabel: 'レア度', wornLabel: '着用', rarity: n => `★${n}`, rarityLow: '★4 以下', wornAll: 'すべて', worn: '着用中', unworn: '未着用',
        byCharacter: 'キャラで絞る', anyone: 'だれでも', lockedOnly: 'ロック中だけ', hypertunable: '覚醒できる意識だけ', notMax: '最大でないものだけ',
        clearFilters: '絞り込みを外す', apply: 'この条件で表示', count: n => `${n} 個`,
        type: '武器種', position: '位置', typeOrPosition: '武器種／意識の位置', star: '星', enhancement: '強化', weapon: '武器',
        lockedTag: 'ロック', teamTag: 'チーム', maxTag: '最大',
        select: '選ぶ', selectDone: '選ぶのをやめる', selected: n => `${n} 個を選択中`, selectHint: 'タップして選びます', selectShown: '表示中をすべて選ぶ', clearSelection: '選択を解除',
        actions: '選んだ装備に', actMax: '最大まで強化', actMaxMeta: '突破・レベル・超越・覚醒を上限まで', actLock: 'ロックする', actUnlock: 'ロックを外す',
        actDismantle: '分解する', actDismantleMeta: 'ゲームの分解と同じく、素材が戻ります', actRemove: '削除する', actRemoveMeta: '何も戻りません',
        confirmMax: n => `${n} 個を最大まで強化しますか？`, confirmDismantle: n => `${n} 個を分解しますか？`, confirmRemove: n => `${n} 個を削除しますか？`,
        confirmBulkBody: '着ている装備・ロック中・チームに入っている装備は分解・削除できません。変更履歴から元に戻せます。',
        tooMany: n => `一度に選べるのは ${n} 個までです。`, noneSelected: '先に装備を選んでください。',
        wearer: '着ているキャラ', nobody: 'だれも着ていません', putOn: 'キャラに付ける', putOnTo: n => `${n} に付ける`, chooseWearer: '付けるキャラ', noWearers: 'この装備を付けられるキャラがいません。',
        swapNote: '武器を別のキャラから移すと、そのキャラには今の武器が渡ります。',
        lock: 'ロック', lockMeta: 'ロック中の装備は分解・削除できません', hypertune: '覚醒（ハイパーチューン）', hypertuneSlot: n => `覚醒 枠 ${n}`,
        on: 'オン', off: 'オフ', turnOn: '覚醒させる', turnOff: '覚醒を外す', needResonance: '先にこの枠に共鳴を入れてください。',
        needMax: '覚醒するには、意識を最大の突破・レベルにしてください（「最大まで強化」で上げられます）。', noEffect: '効果の説明が表にありません。',
        hypertuneNote: 'ゲームと同じく、共鳴の入った枠を覚醒できます。素材は使いません。',
        suitTitle: n => `セット効果：${n}`, suitWorn: (n, w) => w ? `${w} が ${n} 個着用` : '着ていないので発動しません', pieces: n => `${n} 個セット`,
        active: '発動中', remaining: n => `あと ${n} 個`, members: list => `セットの意識：${list}`, noSuitNames: 'セット効果の文章はサーバーの表にありません。',
        oc: '超越（OC）', ocLevel: '超越レベル', ocSuits: '解放済みの意識セット', ocSuitsNote: '超越で選べるセットです。使っていないものは外せます。', chosen: '選択中',
        removeSuit: 'このセットを外す', removeSuitTitle: n => `${n} を外しますか？`,
        cubSkills: 'スキルの装備', cubSkillsMeta: 'メインスキルと、付けるサポートスキル', mainSkill: 'メインスキル', support: n => `サポートスキル（${n} 個まで）`,
        supportOver: n => `この品質では ${n} 個までです。`, cubLock: 'ロック', noSupport: 'サポートスキルがありません。',
      },
      errors: {},
    },
    en: {
      gr: {
        title: 'Equipment', all: 'All', weapons: 'Weapons', memories: 'Memories', filter: 'Filter', filters: 'Filters',
        rarityAll: 'All', rarityLabel: 'Rarity', wornLabel: 'Worn', rarity: n => `${n}★`, rarityLow: '4★ or less', wornAll: 'All', worn: 'Worn', unworn: 'Not worn',
        byCharacter: 'By character', anyone: 'Anyone', lockedOnly: 'Locked only', hypertunable: 'Memories that can hypertune', notMax: 'Not at max only',
        clearFilters: 'Clear filters', apply: 'Show these', count: n => `${n} pieces`,
        type: 'Type', position: 'Position', typeOrPosition: 'Weapon Type/Memory Position', star: 'Star', enhancement: 'Enhancement', weapon: 'Weapon',
        lockedTag: 'Locked', teamTag: 'Team', maxTag: 'Max',
        select: 'Select', selectDone: 'Stop selecting', selected: n => `${n} selected`, selectHint: 'Tap to select', selectShown: 'Select all shown', clearSelection: 'Clear selection',
        actions: 'With the selected', actMax: 'Max out', actMaxMeta: 'Breakthrough, level, overrun and hypertune to the limit', actLock: 'Lock', actUnlock: 'Unlock',
        actDismantle: 'Dismantle', actDismantleMeta: 'Gives the materials back, as in the game', actRemove: 'Remove', actRemoveMeta: 'Gives nothing back',
        confirmMax: n => `Max out ${n} pieces?`, confirmDismantle: n => `Dismantle ${n} pieces?`, confirmRemove: n => `Remove ${n} pieces?`,
        confirmBulkBody: 'Worn, locked and team pieces cannot be dismantled or removed. You can undo it from History.',
        tooMany: n => `At most ${n} at once.`, noneSelected: 'Select some equipment first.',
        wearer: 'Worn by', nobody: 'Nobody wears it', putOn: 'Put on a character', putOnTo: n => `Put on ${n}`, chooseWearer: 'Character to wear it', noWearers: 'No character can wear this.',
        swapNote: 'Moving a weapon from another character gives them the current one.',
        lock: 'Lock', lockMeta: 'Locked pieces cannot be dismantled or removed', hypertune: 'Hypertune', hypertuneSlot: n => `Hypertune slot ${n}`,
        on: 'On', off: 'Off', turnOn: 'Hypertune', turnOff: 'Undo hypertune', needResonance: 'Put a resonance in this slot first.',
        needMax: 'Hypertuning needs the memory at its highest breakthrough and level ("Max out" raises it).', noEffect: 'The tables have no description.',
        hypertuneNote: 'As in the game, a slot with a resonance can be hypertuned. No materials are used.',
        suitTitle: n => `Set bonus: ${n}`, suitWorn: (n, w) => w ? `${w} wears ${n}` : 'Not worn, so not active', pieces: n => `${n}-piece set`,
        active: 'Active', remaining: n => `${n} more`, members: list => `Set memories: ${list}`, noSuitNames: 'The server tables have no set bonus text.',
        oc: 'Overrun (OC)', ocLevel: 'Overrun level', ocSuits: 'Activated memory sets', ocSuitsNote: 'Sets the overrun can choose. Unused ones can be removed.', chosen: 'Chosen',
        removeSuit: 'Remove this set', removeSuitTitle: n => `Remove ${n}?`,
        cubSkills: 'Worn skills', cubSkillsMeta: 'Main skill and support skills worn', mainSkill: 'Main skill', support: n => `Support skills (up to ${n})`,
        supportOver: n => `At most ${n} at this quality.`, cubLock: 'Lock', noSupport: 'No support skills.',
      },
      errors: {},
    },
  };
  const own = STRINGS[A.T.lang] || STRINGS.en;
  A.T.gr = own.gr;
  const g = (key, ...args) => t('gr.' + key, ...args);
  const c = (key, ...args) => t('ch.' + key, ...args);
  const MAX_BATCH = 500;
  const SHOW = 120;

  /** Posts a change and redraws the current screen. */
  async function change(uid, path, body, button, message) {
    return busy(button, async () => {
      try {
        const data = await api('POST', path, Object.assign({ uid: Number(uid) }, body));
        A.forgetPlayer(uid);
        toast(typeof message === 'function' ? message(data.result) : message || t('saved'));
        A.render();
        return data.result === undefined ? true : data.result;
      } catch (e) {
        fail(e);
        return undefined;
      }
    });
  }
  const gearList = uid => api('GET', '/gear?' + new URLSearchParams({ uid })).then(r => r.gear);
  const gearDetail = (uid, id) => api('GET', '/gear/detail?' + new URLSearchParams({ uid, equipId: id })).then(r => r.gear);
  async function removeGear(uid, x) {
    if (await confirm({ title: t('removeEquipTitle', x.name), body: g('confirmBulkBody'), ok: g('actRemove'), danger: true })) {
      return change(uid, '/gear/remove', { ids: [x.id] }, null, A.outcome);
    }
  }

  // ---- every piece the player owns ----
  // Filters and selection live in the page so the phone's back (which redraws) keeps them.
  const views = new Map();
  const viewOf = uid => {
    if (!views.has(uid)) views.set(uid, { kind: 'all', rarity: 'all', worn: 'all', character: 0, locked: false, hypertunable: false, notMax: false, query: '', selecting: false, picked: new Set(), shown: SHOW });
    return views.get(uid);
  };

  function matches(v, x) {
    if (v.kind !== 'all' && x.kind !== v.kind) return false;
    if (v.rarity === 'low' ? x.quality > 4 : v.rarity !== 'all' && x.quality !== v.rarity) return false;
    if (v.worn === 'worn' && !x.characterId) return false;
    if (v.worn === 'unworn' && x.characterId) return false;
    if (v.character && x.characterId !== v.character) return false;
    if (v.locked && !x.locked) return false;
    if (v.hypertunable && !(x.canHypertune && x.hypertuned < 2)) return false;
    if (v.notMax && x.atMax && (x.overrun == null || x.overrun >= x.overrunMax)) return false;
    const q = v.query.toLowerCase();
    return !q || String(x.id) === q || String(x.templateId) === q || x.name.toLowerCase().includes(q)
      || (x.wearer || '').toLowerCase().includes(q) || (x.suitName || '').toLowerCase().includes(q);
  }

  function filterSummary(v, wearers) {
    const parts = [];
    if (v.rarity !== 'all') parts.push(v.rarity === 'low' ? g('rarityLow') : g('rarity', v.rarity));
    if (v.worn !== 'all') parts.push(g(v.worn));
    if (v.character) parts.push((wearers.find(w => w.id === v.character) || {}).name || `#${v.character}`);
    if (v.locked) parts.push(g('lockedOnly'));
    if (v.hypertunable) parts.push(g('hypertunable'));
    if (v.notMax) parts.push(g('notMax'));
    return parts;
  }

  const starTones = ['', '', 'green', 'blue', 'purple', 'orange', 'red'];
  const enhancementTones = ['', 'green', 'blue', 'purple', 'orange'];

  A.route('/p/:uid/equips', async ({ uid }, seq) => {
    A.screen(seq, { title: g('title'), back: `/p/${uid}`, body: skeleton(8) });
    const [p, data] = await Promise.all([A.player(uid), gearList(uid)]);
    const v = viewOf(uid);
    const ids = new Set(data.items.map(x => x.id));
    for (const id of [...v.picked]) if (!ids.has(id)) v.picked.delete(id);
    const holder = el('div');
    const filterRow = el('div');
    const search = A.searchField(t('filterEquips'), q => { v.query = q; v.shown = SHOW; draw(); });
    search.input.value = v.query;
    const filterBtn = el('button', { class: 'iconbtn filterbtn', type: 'button', 'aria-label': g('filters'), onclick: () => filterSheet(uid, v, data.wearers, draw) }, icon('filter'));
    const kinds = A.segmented([{ value: 'all', label: g('all') }, { value: 'weapon', label: g('weapons') }, { value: 'memory', label: g('memories') }],
      v.kind, value => {
        v.kind = value;
        v.shown = SHOW;
        draw();
      }, g('filter'));

    function activate(x) {
      if (!v.selecting) { A.go(`/p/${uid}/e/${x.id}`); return; }
      if (v.picked.has(x.id)) v.picked.delete(x.id);
      else if (v.picked.size >= MAX_BATCH) { toast(g('tooMany', MAX_BATCH), { bad: true }); return; }
      else v.picked.add(x.id);
      draw();
    }
    function gearTable(items) {
      const typeOrPosition = x => x.kind === 'weapon' ? x.weaponType || g('weapon') : x.site > 0 ? x.site : null;
      const typeLabel = g(v.kind === 'all' ? 'typeOrPosition' : v.kind === 'memory' ? 'position' : 'type');
      const columns = [
        { label: 'Id', value: x => x.id, sortable: true, render: (_, id) => el('span', { class: 'num' }, id) },
        { label: t('name'), value: x => x.name, sortable: true, render: x => {
          const picked = v.picked.has(x.id);
          return el('div', { class: 'gear-name-cell' },
            el('button', { type: 'button', class: 'gear-table-name', 'aria-pressed': v.selecting ? String(picked) : null,
              onclick: () => activate(x) }, icon(v.selecting ? (picked ? 'checked' : 'circle') : (x.kind === 'weapon' ? 'sword' : 'box')), x.name),
            x.locked ? el('span', { class: 'tag icon-only', role: 'img', 'aria-label': g('lockedTag') }, icon('lock')) : null,
            x.inTeam ? el('span', { class: 'tag' }, g('teamTag')) : null);
        } },
        { label: typeLabel, value: typeOrPosition, sortable: true, textFirst: true, render: (_, value) => value ?? '—' },
        { label: g('star'), value: x => x.star, sortable: true, render: (_, star) =>
          el('span', { class: 'progression-tone gear-stars', 'data-tone': starTones[star], 'aria-label': star > 0 ? g('rarity', star) : null },
            star > 0 ? '★'.repeat(star) : '—') },
        { label: g('wornLabel'), value: x => x.wearer || null, sortable: true, render: (_, wearer) =>
          wearer ? el('span', { class: 'gear-table-wearer' }, icon('person'), wearer) : '—' },
        { label: g('enhancement'), value: x => x.enhancementLevel, sortable: true, render: (x, level) =>
          el('span', { class: 'progression-tone num', 'data-tone': enhancementTones[Math.min(4, Math.max(0, x.breakthrough))] }, fmt(level)) },
      ];
      const table = A.dataTable(columns, items, {
        onClick: activate, sort: v.sort, limit: v.shown, onSort: sort => { v.sort = sort; },
        contextActions: x => x.characterId ? [] : [[{
          label: g('actRemove'), icon: 'trash', danger: true, disabled: x.locked || x.inTeam, run: () => removeGear(uid, x),
        }]],
      });
      table.classList.add('gear-table');
      return table;
    }

    function shownItems() { return data.items.filter(x => matches(v, x)); }

    function draw() {
      if (!p.hasCharacters) { holder.fill(empty(t('noGameDataTitle'), t('noGameData'))); return; }
      const summary = filterSummary(v, data.wearers);
      filterBtn.classList.toggle('on', summary.length > 0);
      filterBtn.setAttribute('aria-label', summary.length ? `${g('filters')}: ${summary.join(', ')}` : g('filters'));
      filterRow.fill(summary.length ? el('div', { class: 'filterline' }, el('span', {}, summary.join(' · ')),
        el('button', { class: 'btn text', type: 'button', onclick: () => {
          Object.assign(v, { rarity: 'all', worn: 'all', character: 0, locked: false, hypertunable: false, notMax: false, shown: SHOW }); draw();
        } }, g('clearFilters'))) : null);
      const items = shownItems();
      if (!items.length) {
        holder.fill(v.query || summary.length || v.kind !== 'all' ? empty(t('noMatch'), t('noOwnedMatch')) : empty(t('noEquipsTitle'), t('noEquipsText')));
      } else {
        holder.fill(el('h2', { class: 'label' }, g('count', fmt(items.length))), gearTable(items),
          items.length > v.shown ? el('button', { class: 'more', type: 'button', onclick: () => { v.shown += 200; draw(); } }, t('showMore', fmt(items.length - v.shown))) : null);
      }
      A.setBar(bar());
    }

    function bar() {
      if (!p.hasCharacters) return null;
      if (!v.selecting) return el('button', { class: 'btn primary', type: 'button', onclick: () => A.addFromCatalog(uid, 'equip') }, icon('plus'), t('addEquip'));
      const n = v.picked.size;
      return [
        el('div', { class: 'info' }, el('strong', {}, g('selected', fmt(n))), n ? null : g('selectHint')),
        el('button', { class: 'btn primary fit', type: 'button', disabled: !n, onclick: () => actionSheet(uid, v, data, draw) }, icon('bolt'), g('actions')),
      ];
    }

    const toggleSelect = () => { v.selecting = !v.selecting; if (!v.selecting) v.picked.clear(); render(); };
    function render() {
      A.screen(seq, {
        title: g('title'), subtitle: p.profile.name, back: `/p/${uid}`, keepScroll: true,
        actions: p.hasCharacters ? [{ icon: v.selecting ? 'close' : 'select', label: v.selecting ? g('selectDone') : g('select'), run: toggleSelect }] : null,
        menu: p.hasCharacters ? [
          v.selecting ? { icon: 'checked', label: g('selectShown'), run: () => {
            const items = shownItems();
            if (items.length > MAX_BATCH) toast(g('tooMany', MAX_BATCH), { bad: true });
            items.slice(0, MAX_BATCH).forEach(x => v.picked.add(x.id)); draw();
          } } : { icon: 'select', label: g('select'), run: toggleSelect },
          v.selecting && v.picked.size ? { icon: 'close', label: g('clearSelection'), run: () => { v.picked.clear(); draw(); } } : null,
          { icon: 'plus', label: t('equipsAdd'), meta: t('equipsAddMeta'), run: () => A.openBulk(uid, 'equipment.add', `/p/${uid}/equips`) },
          { icon: 'bolt', label: t('equipsMax'), meta: t('equipsMaxMeta'), run: () => A.openBulk(uid, 'equipment.max', `/p/${uid}/equips`) },
        ].filter(Boolean) : null,
        body: [el('div', { class: 'searchbar' }, search.node), p.hasCharacters ? [el('div', { class: 'filterbar' }, kinds, filterBtn), filterRow] : null, holder],
      });
      draw();
    }
    render();
  });

  function filterSheet(uid, v, wearers, redraw) {
    const rarity = A.chips([{ value: 'all', label: g('rarityAll') }, { value: 6, label: g('rarity', 6) }, { value: 5, label: g('rarity', 5) }, { value: 'low', label: g('rarityLow') }],
      v.rarity, () => {}, g('rarityAll'));
    const worn = A.chips([{ value: 'all', label: g('wornAll') }, { value: 'worn', label: g('worn') }, { value: 'unworn', label: g('unworn') }], v.worn, () => {}, g('wornAll'));
    let character = v.character;
    const who = row({ lead: 'person', title: g('byCharacter'), meta: character ? (wearers.find(w => w.id === character) || {}).name : g('anyone'), chevron: true,
      onclick: () => A.choiceSheet({
        title: g('byCharacter'), current: character, search: wearers.length > 12 ? t('filterOwned') : null,
        items: [{ id: 0, title: g('anyone'), choose: () => { character = 0; who.querySelector('.meta').textContent = g('anyone'); return true; } }]
          .concat(wearers.map(w => ({ id: w.id, title: w.name, choose: () => { character = w.id; who.querySelector('.meta').textContent = w.name; return true; } }))),
      }) });
    const toggle = (label, value) => {
      const input = el('input', { type: 'checkbox', class: 'switch', checked: value });
      return { node: el('label', { class: 'switchrow' }, el('span', { class: 'main' }, label), input), get: () => input.checked };
    };
    const locked = toggle(g('lockedOnly'), v.locked), hyper = toggle(g('hypertunable'), v.hypertunable), notMax = toggle(g('notMax'), v.notMax);
    const apply = el('button', { class: 'btn primary', type: 'button' }, g('apply'));
    const clear = el('button', { class: 'btn', type: 'button' }, g('clearFilters'));
    const sh = sheet({ title: g('filters'), body: el('div', { class: 'form' },
      el('div', { class: 'field' }, el('span', {}, g('rarityLabel')), rarity.node), el('div', { class: 'field' }, el('span', {}, g('wornLabel')), worn.node),
      list([who]), el('div', { class: 'switches' }, locked.node, hyper.node, notMax.node)), footer: [clear, apply] });
    apply.addEventListener('click', async () => {
      Object.assign(v, { rarity: rarity.get(), worn: worn.get(), character, locked: locked.get(), hypertunable: hyper.get(), notMax: notMax.get(), shown: SHOW });
      await sh.close(); redraw();
    });
    clear.addEventListener('click', async () => {
      Object.assign(v, { rarity: 'all', worn: 'all', character: 0, locked: false, hypertunable: false, notMax: false, shown: SHOW });
      await sh.close(); redraw();
    });
  }

  function actionSheet(uid, v, data, redraw) {
    const ids = [...v.picked];
    if (!ids.length) { toast(g('noneSelected'), { bad: true }); return; }
    const n = fmt(ids.length);
    const done = r => { v.picked.clear(); v.selecting = false; return A.outcome(r); };
    const run = async (path, body, question, danger) => {
      if (question && !await confirm({ title: question, body: danger !== undefined ? g('confirmBulkBody') : t('undoable'), ok: question.replace(/[？?]$/, ''), danger: !!danger })) return;
      await change(uid, path, Object.assign({ ids }, body), null, done);
    };
    A.menuSheet(g('selected', n), [
      { icon: 'bolt', label: g('actMax'), meta: g('actMaxMeta'), run: () => run('/gear/max', {}, g('confirmMax', n)) },
      { icon: 'lock', label: g('actLock'), run: () => run('/gear/lock', { locked: true }) },
      { icon: 'unlock', label: g('actUnlock'), run: () => run('/gear/lock', { locked: false }) },
      { icon: 'archive', label: g('actDismantle'), meta: g('actDismantleMeta'), run: () => run('/gear/dismantle', {}, g('confirmDismantle', n), false) },
      { icon: 'trash', label: g('actRemove'), meta: g('actRemoveMeta'), danger: true, run: () => run('/gear/remove', {}, g('confirmRemove', n), true) },
    ]);
  }

  // ---- one piece ----
  A.route('/p/:uid/e/:eid', async ({ uid, eid }, seq) => {
    A.screen(seq, { title: t('loading'), back: `/p/${uid}/equips`, body: skeleton(8) });
    const d = await gearDetail(uid, eid);
    gearScreen(seq, uid, d, { back: `/p/${uid}/equips` });
  });

  /** The piece view; the character screen's gear slot passes its own back, title, bar and menu items. */
  async function gearScreen(seq, uid, d, { back, title, subtitle, bar, menu = [] }) {
    const x = d.gear;
    const isWeapon = x.site === 0;
    const resRows = Array.from({ length: x.resonanceSlots }, (_, i) => {
      const r = x.resonances.find(v => v.slot === i + 1);
      return row({ title: c('slot', i + 1), meta: r ? resonanceTitle(r) : c('emptyRes'), cls: r ? '' : 'dim', chevron: true, onclick: () => resonanceSheet(uid, x, i + 1, r) });
    });
    const wearerRow = row({ lead: 'person', title: g('wearer'), meta: x.wearer || g('nobody'), chevron: true, onclick: () => wearerSheet(uid, d) });
    const lockInput = el('input', { type: 'checkbox', class: 'switch', checked: d.locked, 'aria-label': g('lock') });
    lockInput.addEventListener('change', async () => {
      lockInput.disabled = true; // one change at a time
      try {
        const ok = await change(uid, '/gear/lock', { ids: [x.id], locked: lockInput.checked });
        if (ok === undefined) lockInput.checked = !lockInput.checked;
      } finally { lockInput.disabled = false; }
    });
    const sections = [
      el('div', { class: 'hero' }, el('h2', {}, x.name),
        el('div', { class: 'facts' }, x.quality ? el('span', {}, c('rarity', x.quality)) : null, el('span', {}, isWeapon ? c('weapon') : c('memory', x.site)),
          el('span', {}, `ID ${x.templateId} · #${x.id}`), d.inTeam ? el('span', { class: 'tag' }, g('teamTag')) : null)),
      section(null, list([wearerRow]), el('label', { class: 'switchrow pad' }, el('span', { class: 'main' }, el('span', { class: 'title' }, g('lock')), el('small', { class: 'meta' }, g('lockMeta'))), lockInput)),
      section(c('progress'), list([
        row({ title: c('level'), end: el('span', { class: 'value' }, `${x.level} / ${x.maxLevel}`), chevron: true, onclick: () => progressSheet(uid, x) }),
        row({ title: c('breakthrough'), end: el('span', { class: 'value' }, `${x.breakthrough} / ${x.maxBreakthrough}`), chevron: true, onclick: () => progressSheet(uid, x) }),
      ])),
      x.resonanceSlots ? section(c('resonance'), list(resRows), x.characterId ? null : el('p', { class: 'note' }, c('resonanceNeedsWearer'))) : null,
      d.canHypertune ? section(g('hypertune'), list(d.hypertune.map(h => row({
        lead: 'sparkle', title: g('hypertuneSlot', h.slot), meta: h.effect || g('noEffect'),
        end: el('span', { class: 'tag' + (h.on ? ' good' : '') }, h.on ? g('on') : g('off')), chevron: true, onclick: () => hypertuneSheet(uid, x, d, h),
      }))), el('p', { class: 'note' }, g('hypertuneNote'))) : null,
      x.overrun && (x.overrun.max > 0 || x.overrun.level > 0) ? section(g('oc'), list([
        row({ lead: 'bolt', title: g('ocLevel'), end: el('span', { class: 'value' }, `${x.overrun.level} / ${x.overrun.max}`), chevron: true, onclick: () => overrunSheet(uid, x) }),
        row({ title: c('suit'), meta: (d.activeSuits.find(s => s.chosen) || {}).name || c('noSuit'), chevron: true, onclick: () => suitSheet(uid, x) }),
      ]), d.activeSuits.length ? [el('h3', { class: 'label' }, g('ocSuits')), list(d.activeSuits.map(s => row({
        title: s.name, meta: `ID ${s.id}`, end: s.chosen ? el('span', { class: 'tag brand' }, g('chosen')) : null, chevron: !s.chosen,
        onclick: s.chosen ? null : async () => {
          if (await confirm({ title: g('removeSuitTitle', s.name), body: t('undoable'), ok: g('removeSuit') })) change(uid, '/gear/suit/remove', { equipId: x.id, suitId: s.id });
        },
      }))), el('p', { class: 'note' }, g('ocSuitsNote'))] : null) : null,
      d.suit ? section(g('suitTitle', d.suit.name), el('p', { class: 'meta pad' }, g('suitWorn', d.suit.worn, x.wearer)),
        list(d.suit.bonuses.map(b => row({ title: g('pieces', b.pieces),
          end: el('span', { class: 'tag' + (b.active ? ' good' : '') }, b.active ? g('active') : g('remaining', b.pieces - d.suit.worn)) }))),
        el('p', { class: 'note' }, g('members', d.suit.members.join(t('listSep'))), ' ', g('noSuitNames'))) : null,
    ];
    A.screen(seq, {
      title: title || x.name, subtitle: subtitle || (x.wearer ? t('wornBy', x.wearer) : null), back,
      menu: [
        { icon: 'bolt', label: c('maxGear'), run: () => change(uid, '/player/equip/max', { equipId: x.id }, null, A.outcome) },
        ...menu,
        !x.characterId && !d.locked ? { icon: 'archive', label: g('actDismantle'), meta: g('actDismantleMeta'), run: async () => {
          if (await confirm({ title: g('confirmDismantle', 1), body: g('confirmBulkBody'), ok: g('actDismantle') })
            && await change(uid, '/gear/dismantle', { ids: [x.id] }, null, A.outcome) !== undefined) A.back(back);
        } } : null,
        !x.characterId && !d.locked ? { icon: 'trash', label: g('actRemove'), meta: g('actRemoveMeta'), danger: true, run: async () => {
          if (await confirm({ title: g('confirmRemove', 1), body: g('confirmBulkBody'), ok: g('actRemove'), danger: true })
            && await change(uid, '/gear/remove', { ids: [x.id] }, null, A.outcome) !== undefined) A.back(back);
        } } : null,
      ].filter(Boolean),
      body: sections,
      bar: bar !== undefined ? bar : (d.atMax && (!x.overrun || x.overrun.level >= x.overrun.max) ? null
        : el('button', { class: 'btn primary', type: 'button', onclick: e => change(uid, '/player/equip/max', { equipId: x.id }, e.currentTarget, A.outcome) }, icon('bolt'), c('maxGear'))),
    });
  }

  const resonanceTitle = r => {
    const kind = c('resonanceKinds')[r.kind] || r.kind;
    return r.kind === 'attrib' ? `${kind} · ${r.label}` : `${kind} ${r.id}`;
  };

  function wearerSheet(uid, d) {
    const x = d.gear;
    A.choiceSheet({
      title: g('chooseWearer'), sub: x.name, current: x.characterId || null, emptyText: g('noWearers'), search: d.wearers.length > 12 ? t('filterOwned') : null,
      footer: x.site === 0 ? [el('p', { class: 'meta' }, g('swapNote'))] : null,
      items: d.wearers.map(w => ({ id: w.id, title: w.name, meta: `ID ${w.id}`, choose: () => change(uid, '/character/gear', { id: w.id, equipId: x.id }) })),
    });
  }

  function hypertuneSheet(uid, x, d, h) {
    const reason = !h.hasResonance ? g('needResonance') : !d.atMax && !h.on ? g('needMax') : null;
    const go = el('button', { class: 'btn ' + (h.on ? '' : 'primary'), type: 'button', disabled: !h.on && !!reason }, icon(h.on ? 'close' : 'sparkle'), h.on ? g('turnOff') : g('turnOn'));
    const toMax = !h.on && h.hasResonance && !d.atMax ? el('button', { class: 'btn', type: 'button' }, icon('bolt'), c('maxGear')) : null;
    const sh = sheet({ title: g('hypertuneSlot', h.slot), sub: x.name,
      body: el('div', { class: 'form' }, el('p', {}, h.effect || g('noEffect')), reason ? el('p', { class: 'meta' }, reason) : null),
      footer: [toMax, go].filter(Boolean) });
    go.addEventListener('click', async () => { if (await change(uid, '/gear/hypertune', { equipId: x.id, slot: h.slot, on: !h.on }, go) !== undefined) sh.close(); });
    if (toMax) toMax.addEventListener('click', async () => { if (await change(uid, '/player/equip/max', { equipId: x.id }, toMax, A.outcome) !== undefined) sh.close(); });
  }

  function progressSheet(uid, x) {
    const steps = x.breakthroughs.length ? x.breakthroughs : [x.breakthrough];
    const st = A.stepper(x.level, { min: 1, max: x.maxLevel, label: c('level') });
    const limitText = el('small', {}, t('limitIs', x.maxLevel));
    const link = A.linkLevelCap(steps, x.levelCaps, st, limitText, x.level);
    const bt = A.chips(steps.map(v => ({ value: v, label: String(v) })), x.breakthrough, link.onBreakthrough, c('breakthrough'));
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const sh = sheet({ title: c('progress'), sub: x.name, body: el('div', { class: 'form' },
      el('div', { class: 'field' }, el('span', {}, c('breakthrough')), bt.node),
      el('label', { class: 'field' }, el('span', {}, c('level')), st.node, limitText)), footer: [save] });
    save.addEventListener('click', async () => {
      const body = { equipId: x.id };
      if (bt.get() !== x.breakthrough) body.breakthrough = bt.get();
      const level = link.levelToSend();
      if (level !== undefined) body.level = level;
      if (Object.keys(body).length === 1) { sh.close(); return; }
      if (await change(uid, '/equip/progress', body, save) !== undefined) sh.close();
    });
  }

  async function resonanceSheet(uid, x, slot, current) {
    let items;
    try { items = (await api('GET', '/equip/resonance?' + new URLSearchParams({ uid, equipId: x.id, slot }))).items; } catch (e) { fail(e); return; }
    const kinds = c('resonanceKinds');
    const curId = current ? `${current.kind}:${current.id}` : null;
    const clear = current ? el('button', { class: 'btn danger', type: 'button' }, icon('trash'), c('clearResonance')) : null;
    const sh = A.choiceSheet({
      title: c('chooseResonance', slot), sub: x.name, current: curId, emptyText: c('noChoices'), search: items.length > 12 ? c('search') : null,
      footer: clear ? [clear] : null,
      items: items.map(r => ({ id: `${r.kind}:${r.id}`, title: resonanceTitle(r), meta: r.kind === 'attrib' ? `${kinds.attrib} · ID ${r.id}` : null,
        choose: () => change(uid, '/equip/resonance', { equipId: x.id, slot, kind: r.kind, resonanceId: r.id }) })),
    });
    if (clear) clear.addEventListener('click', async () => { if (await change(uid, '/equip/resonance', { equipId: x.id, slot, kind: 'clear' }, clear) !== undefined) sh.close(); });
  }

  function overrunSheet(uid, x) {
    const st = A.stepper(x.overrun.level, { min: 0, max: x.overrun.max, label: g('ocLevel') });
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const toMax = el('button', { class: 'btn', type: 'button' }, icon('bolt'), t('toLimit'));
    const sh = sheet({ title: g('oc'), sub: x.name, body: el('div', { class: 'form' },
      el('label', { class: 'field' }, el('span', {}, g('ocLevel')), st.node, el('small', {}, t('limitIs', x.overrun.max)))), footer: [toMax, save] });
    toMax.addEventListener('click', () => st.set(x.overrun.max));
    save.addEventListener('click', async () => {
      if (st.read() === x.overrun.level) { sh.close(); return; }
      if (await change(uid, '/equip/overrun', { equipId: x.id, level: st.read() }, save) !== undefined) sh.close();
    });
  }

  async function suitSheet(uid, x) {
    if (!x.overrun.level) { toast(c('overrunFirst'), { bad: true }); return; }
    let suits;
    try { suits = (await api('GET', '/equip/suits')).items; } catch (e) { fail(e); return; }
    A.choiceSheet({
      title: c('chooseSuit'), sub: x.name, current: x.overrun.choseSuit, search: t('filterEquips'),
      items: suits.map(s => ({ id: s.id, title: s.name, meta: `ID ${s.id}`, choose: () => change(uid, '/equip/overrun/suit', { equipId: x.id, suitId: s.id }) })),
    });
  }

  // ---- a CUB's worn skills and lock ----
  async function cubSkillsSheet(uid, cub) {
    let s;
    try { s = (await api('GET', '/partner/skills?' + new URLSearchParams({ uid, partnerId: cub.id }))).skills; } catch (e) { fail(e); return; }
    const mainCurrent = (s.mainOptions.find(o => o.worn) || {}).id;
    const main = s.mainOptions.length > 1 ? A.chips(s.mainOptions.map(o => ({ value: o.id, label: o.name || `ID ${o.id}` })), mainCurrent, () => {}, g('mainSkill')) : null;
    const boxes = s.support.map(o => {
      const input = el('input', { type: 'checkbox', class: 'switch', checked: o.worn });
      input.addEventListener('change', () => {
        if (input.checked && boxes.filter(b => b.input.checked).length > s.supportSlots) { input.checked = false; toast(g('supportOver', s.supportSlots), { bad: true }); }
      });
      return { o, input, node: el('label', { class: 'switchrow' }, el('span', { class: 'main' }, el('span', { class: 'title' }, o.name || `ID ${o.id}`), el('small', { class: 'meta' }, `Lv ${o.level} · ID ${o.id}`)), input) };
    });
    const lock = el('input', { type: 'checkbox', class: 'switch', checked: s.locked });
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const sh = sheet({ title: g('cubSkills'), sub: cub.name, body: el('div', { class: 'form' },
      main ? el('div', { class: 'field' }, el('span', {}, g('mainSkill')), main.node)
        : el('div', { class: 'field' }, el('span', {}, g('mainSkill')), el('div', {}, (s.mainOptions[0] || {}).name || `ID ${s.mainSkillId}`)),
      el('div', { class: 'field' }, el('span', {}, g('support', s.supportSlots)), boxes.length ? boxes.map(b => b.node) : el('p', { class: 'meta' }, g('noSupport'))),
      el('label', { class: 'switchrow' }, el('span', { class: 'main' }, g('cubLock')), lock)), footer: [save] });
    save.addEventListener('click', () => busy(save, async () => {
      let ok = true;
      if (main && main.get() !== mainCurrent) ok = await change(uid, '/partner/main', { partnerId: cub.id, skillId: main.get() }) !== undefined;
      const worn = boxes.filter(b => b.input.checked).map(b => b.o.id);
      const before = s.support.filter(o => o.worn).map(o => o.id);
      if (ok && (worn.length !== before.length || worn.some(id => !before.includes(id))))
        ok = await change(uid, '/partner/support', { partnerId: cub.id, skills: worn }) !== undefined;
      if (ok && lock.checked !== s.locked) ok = await change(uid, '/partner/lock', { partnerId: cub.id, locked: lock.checked }) !== undefined;
      if (ok) sh.close();
    }));
  }

  /** A list of actions in a sheet (like the app bar's menu, with a title of its own). */
  A.menuSheet = (title, items) => {
    const s = sheet({ title, body: list(items.filter(Boolean).map(i => row({ lead: i.icon, title: i.label, meta: i.meta, cls: i.danger ? 'danger' : '',
      onclick: async () => { await s.close(); i.run(); } }))) });
  };
  A.gearScreen = gearScreen;
  A.gearDetail = gearDetail;
  A.cubSkillsSheet = cubSkillsSheet;
})();
