'use strict';
// Story, theatre, event and minigame modes: one screen per mode with the parts of its saved state that a player can
// change (scores, meta progress, unlocks, counters, claim marks). Run state is never shown, rewards are not replayed.
(() => {
  const A = window.App;
  const T = A.T;
  const { el, icon, api, row, list, section, empty, skeleton, fmt, sheet, confirm, toast } = A;

  const STRINGS = {
    ja: {
      modeNote: 'ここで変えられるのは記録と進み具合です。挑戦中の状態は変えません。報酬や精算はやり直されません。',
      notStoredYet: 'このモードの記録はまだありません。保存すると、遊んだことのない状態から作られます。',
      reset: '最初からやり直す', resetBody: 'このモードの記録をすべて消して、遊んだことのない状態に戻します。変更履歴から元に戻せます。', resetOk: 'やり直す',
      yes: 'はい', no: 'いいえ', none: 'なし', entries: n => `${n} 件`, picked: (n, all) => `${n} / ${all}`,
      selectAll: 'すべて選ぶ', selectNone: 'すべて外す', findEntry: '名前か ID で探す', add: '追加', addEntry: '追加する', remove: '消す',
      removeBody: 'この記録を消します。変更履歴から元に戻せます。', setValue: '値', limit: (min, max) => `${min}〜${max}`,
      noEntries: 'まだ記録がありません', noEntriesAdd: '下の「追加」から作れます。', noEntriesKeep: 'ゲームで遊ぶと作られます。',
      readOnly: '表示のみ', savedValue: '保存しました', nothingChanged: '変更はありませんでした',
      errors: { 'bad-mode': 'このモードには専用の画面がありません: ', 'bad-field': 'この項目は変えられません: ', 'bad-id': 'この一覧にない ID です: ', 'no-add': 'ここには追加できません。ゲームで遊ぶと作られます。' },
      fields: {
        bestScore: '最高スコア', favorCoin: '好感度コイン', decorationCoin: '装飾コイン', passChapters: 'クリアした章', bpExp: 'パスの経験値',
        unlockDifficulties: '開放した難易度', techPoint: '技術ポイント', maxScore: '最高スコア', techs: '習得した技術',
        pvpWins: '対戦の勝ち', pvpLosses: '対戦の負け', pvpDraws: '対戦の引き分け', pvpStreak: '連勝数',
        passStages: 'ステージのクリア回数', passDifficulties: '難易度のクリア回数', completions: 'クリア回数', recruits: '募集した人数', totalExp: '経験値',
        endurance: '体力', targets: '目標（ステージから決まるため変えません）', memoirs: '開放した回想',
        finishedCards: '終えたカード', bossLoseHp: 'ボスに与えたダメージ', bossChallenges: 'ボスへの挑戦回数', bossPhaseRewards: '受け取った段階報酬', shopBuys: '商店の購入記録',
        storyPoints: '通過したストーリーポイント', stages: 'ステージ', passed: 'クリア', stars: '星',
        usedActions: '使った行動回数', extraActions: '追加の行動回数', fightWins: '戦闘の勝利数', boxes: '宝箱の数', warehouseFinishes: '倉庫の完了数', startBonus: '開始ボーナス受け取り済み',
        level: '階層', gold: 'ゴールド', lvUpItem: '育成アイテム', speedUpItem: '加速アイテム', speedUpToday: '今日使った加速',
        wishQuality: '願いの最高品質', highScore: '最高スコア', groups: 'グループ', rewardReceived: '報酬受け取り済み', readContents: '読んだ内容',
        lessonPoint: '最大の授業ポイント', rewards: '受け取った報酬', finished: 'クリアした試練', claimed: '報酬を受け取った試練', claimedTypes: '受け取った種類別の報酬',
        chapters: '章', rewardStatus: '報酬の状態（0 なし・1 受け取れる・2 受け取った）', finishedNodes: '終えたノード', rewardClaimed: '報酬受け取り済み',
        clears: 'クリア回数', perfect: '完全クリア', courseStars: '星の合計', courseRewards: '受け取った星の報酬',
        passedStages: 'クリアしたステージ', challenges: '挑戦回数', bestRounds: '最高ラウンド', bestNodes: '勝ったノード数',
        finishedStages: 'クリアしたステージ', scores: 'スコア', claimedRewards: '受け取った報酬の番号', status: '状態（0〜3）', failed: '失敗回数',
        totalScore: '合計スコア', bosses: 'ボス', maxPoint: '最高ポイント', maxCombo: '最大コンボ', completedStages: 'クリアしたステージ',
        openedCharacters: '開いたキャラ', watchedCharacters: '見たストーリー', metaNodes: '開放したノード', monsters: 'モンスター',
        passedDifficulties: 'クリアした難易度', bestTime: '最速タイム（ミリ秒）',
      },
      mapValue: { passStages: 'クリア回数', passDifficulties: 'クリア回数', challenges: '挑戦回数', bestRounds: '最高ラウンド', bestNodes: '勝ったノード数', scores: 'スコア' },
      modeNotes: {
        trpg: '探索の目標は、クリアしたステージからログイン時に決まります。ここでは変えません。',
        sky_tower: 'ゴールドやアイテムはこのイベントの中の値で、通常の所持品とは別です。生産の精算はやり直されません。',
        cerberus_game: 'ストーリーポイントはステージの記録とは別に保存されています。',
        theatre: 'コインと章は、挑戦の外で使う記録です。', bounty_challenge: '最速タイムはミリ秒です。',
      },
    },
    en: {
      modeNote: 'Only records and progress can be changed here. A run in progress is left as it is. Rewards and settlements are not replayed.',
      notStoredYet: 'There is no data for this mode yet. Saving creates it as if never played.',
      reset: 'Start over', resetBody: 'Removes all records of this mode, as if never played. You can undo it from the change history.', resetOk: 'Start over',
      yes: 'Yes', no: 'No', none: 'None', entries: n => `${n} entries`, picked: (n, all) => `${n} / ${all}`,
      selectAll: 'Select all', selectNone: 'Clear all', findEntry: 'Find by name or ID', add: 'Add', addEntry: 'Add', remove: 'Remove',
      removeBody: 'Removes this record. You can undo it from the change history.', setValue: 'Value', limit: (min, max) => `${min}–${max}`,
      noEntries: 'No records yet', noEntriesAdd: 'Use Add below to create one.', noEntriesKeep: 'Playing the mode creates them.',
      readOnly: 'View only', savedValue: 'Saved', nothingChanged: 'Nothing changed',
      errors: { 'bad-mode': 'This mode has no screen of its own: ', 'bad-field': 'This part cannot be changed: ', 'bad-id': 'That ID is not in this list: ', 'no-add': 'Entries cannot be added here. Playing the mode creates them.' },
      fields: {
        bestScore: 'Best score', favorCoin: 'Favor coins', decorationCoin: 'Decoration coins', passChapters: 'Cleared chapters', bpExp: 'Pass exp',
        unlockDifficulties: 'Unlocked difficulties', techPoint: 'Tech points', maxScore: 'Best score', techs: 'Learned techs',
        pvpWins: 'PvP wins', pvpLosses: 'PvP losses', pvpDraws: 'PvP draws', pvpStreak: 'Win streak',
        passStages: 'Stage clears', passDifficulties: 'Difficulty clears', completions: 'Completions', recruits: 'Recruited', totalExp: 'Exp',
        endurance: 'Endurance', targets: 'Targets (set by cleared stages, not changed here)', memoirs: 'Unlocked memoirs',
        finishedCards: 'Finished cards', bossLoseHp: 'Damage dealt to the boss', bossChallenges: 'Boss attempts', bossPhaseRewards: 'Claimed phase rewards', shopBuys: 'Shop purchases',
        storyPoints: 'Passed story points', stages: 'Stages', passed: 'Cleared', stars: 'Stars',
        usedActions: 'Actions used', extraActions: 'Extra actions', fightWins: 'Battle wins', boxes: 'Chests', warehouseFinishes: 'Warehouses done', startBonus: 'Start bonus claimed',
        level: 'Floor', gold: 'Gold', lvUpItem: 'Training items', speedUpItem: 'Speed-up items', speedUpToday: 'Speed-ups used today',
        wishQuality: 'Best wish quality', highScore: 'High score', groups: 'Groups', rewardReceived: 'Reward claimed', readContents: 'Read content',
        lessonPoint: 'Best lesson points', rewards: 'Claimed rewards', finished: 'Cleared trials', claimed: 'Trials with reward claimed', claimedTypes: 'Claimed type rewards',
        chapters: 'Chapters', rewardStatus: 'Reward state (0 none, 1 claimable, 2 claimed)', finishedNodes: 'Finished nodes', rewardClaimed: 'Reward claimed',
        clears: 'Clears', perfect: 'Perfect', courseStars: 'Total stars', courseRewards: 'Claimed star rewards',
        passedStages: 'Cleared stages', challenges: 'Attempts', bestRounds: 'Best round', bestNodes: 'Nodes won',
        finishedStages: 'Cleared stages', scores: 'Scores', claimedRewards: 'Claimed reward numbers', status: 'State (0–3)', failed: 'Failures',
        totalScore: 'Total score', bosses: 'Bosses', maxPoint: 'Best points', maxCombo: 'Best combo', completedStages: 'Cleared stages',
        openedCharacters: 'Opened characters', watchedCharacters: 'Watched stories', metaNodes: 'Unlocked nodes', monsters: 'Monsters',
        passedDifficulties: 'Cleared difficulties', bestTime: 'Best time (ms)',
      },
      mapValue: { passStages: 'Clears', passDifficulties: 'Clears', challenges: 'Attempts', bestRounds: 'Best round', bestNodes: 'Nodes won', scores: 'Score' },
      modeNotes: {
        trpg: 'Exploration targets are set at log-in from cleared stages, so they are not changed here.',
        sky_tower: 'Gold and items here belong to this event, not to the bag. Production settlement is not replayed.',
        cerberus_game: 'Story points are saved apart from stage records.',
        theatre: 'Coins and chapters are the records kept between runs.', bounty_challenge: 'Best times are in milliseconds.',
      },
    },
  };
  const S = STRINGS[T.lang] || STRINGS.en;
  Object.assign(T.errors, S.errors);
  const t = (key, ...args) => Object.prototype.hasOwnProperty.call(S, key)
    ? (typeof S[key] === 'function' ? S[key](...args) : S[key]) : A.t(key, ...args);
  const label = key => S.fields[key] || key;
  // A number row's icon says what kind of number it is: a score, an amount to spend, or a count.
  const numIcon = key => /score|point|time|round/i.test(key) ? 'star' : /coin|gold|exp|item|hp/i.test(key) ? 'coin'
    : /level|tech|endurance|stars|quality/i.test(key) ? 'bolt' : 'history';
  const modeName = key => (A.contentModeName ? A.contentModeName(key) : key);
  A.modeFieldLabel = label;

  // ---- data ----
  const cache = new Map(); // `${uid}/${key}` -> Promise<mode>
  function load(uid, key, fresh) {
    const k = `${uid}/${key}`;
    if (fresh || !cache.has(k)) {
      const p = api('GET', '/player/mode?' + new URLSearchParams({ uid, mode: key })).then(r => r.mode);
      cache.set(k, p);
      p.catch(() => cache.delete(k));
    }
    return cache.get(k);
  }
  A.onForget(uid => { if (uid == null) cache.clear(); else for (const k of [...cache.keys()]) if (k.startsWith(uid + '/')) cache.delete(k); });
  const said = r => (r && r.documents === 0 ? t('nothingChanged') : t('savedValue'));
  function save(uid, key, path, body, button) {
    for (const k of [...cache.keys()]) if (k.startsWith(uid + '/')) cache.delete(k);
    return A.writePlayer(uid, path, Object.assign({ mode: key }, body), button, said);
  }
  const nameOf = (choices, id) => { const c = (choices || []).find(x => String(x.id) === String(id)); return c ? c.name : `#${id}`; };
  const idText = (name, id) => (name && name !== `#${id}` ? `${name} · ID ${id}` : `ID ${id}`);

  // ---- sheets ----
  function numberSheet({ title, sub, value, min, max, onSave, onRemove }) {
    const st = A.stepper(value, { min, max, label: title });
    const ok = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const del = onRemove ? el('button', { class: 'btn danger', type: 'button' }, icon('trash'), t('remove')) : null;
    const s = sheet({ title, sub, body: el('div', { class: 'form' },
      el('label', { class: 'field' }, el('span', {}, t('setValue')), st.node, el('small', {}, t('limit', fmt(min), fmt(max)))),
      el('div', { class: 'chips' }, [[min, fmt(min)], [max, fmt(max)]].map(([v, l]) => el('button', { class: 'chip', type: 'button', onclick: () => st.set(v) }, l)))),
      footer: [del, ok].filter(Boolean) });
    ok.addEventListener('click', A.once(async () => {
      if (st.read() === value && !onRemove) { await s.close(); return; }
      if (await onSave(st.read(), ok) !== undefined) s.close();
    }));
    if (del) del.addEventListener('click', A.once(async () => {
      if (!await confirm({ title, body: t('removeBody'), ok: t('remove'), danger: true })) return;
      if (await onRemove(del) !== undefined) s.close();
    }));
  }

  /** Pick several ids from a list (the whole set is saved at once). */
  function idsSheet({ title, sub, value, choices, min, max, onSave }) {
    const opts = choices && choices.length ? choices
      : Array.from({ length: Math.max(0, max - min + 1) }, (_, i) => ({ id: min + i, name: `#${min + i}` }));
    const picked = new Set(value.map(Number));
    const holder = el('div');
    let query = '';
    let limit = 200;
    const count = el('strong', {});
    const draw = () => {
      count.textContent = t('picked', fmt(picked.size), fmt(opts.length));
      const q = query.toLowerCase();
      const shown = opts.filter(o => !q || String(o.id) === q || (o.name || '').toLowerCase().includes(q));
      // Long tables (over a thousand maze cards) draw in pages, so a phone stays quick.
      holder.fill(shown.length ? list(shown.slice(0, limit).map(o => {
        const on = picked.has(o.id);
        const r = row({ lead: on ? 'checked' : 'circle', title: o.name, meta: `ID ${o.id}`, cls: on ? 'selected' : '',
          onclick: () => { if (picked.has(o.id)) picked.delete(o.id); else picked.add(o.id); draw(); } });
        r.setAttribute('aria-pressed', on ? 'true' : 'false');
        return r;
      })) : empty(t('noMatch')),
      shown.length > limit ? el('button', { class: 'more', type: 'button', onclick: () => { limit += 200; draw(); } }, t('showMore', fmt(shown.length - limit))) : null);
    };
    const search = opts.length > 8 ? A.searchField(t('findEntry'), q => { query = q; limit = 200; draw(); }) : null;
    const all = el('button', { class: 'chip', type: 'button', onclick: () => { opts.forEach(o => picked.add(o.id)); draw(); } }, t('selectAll'));
    const nonePick = el('button', { class: 'chip', type: 'button', onclick: () => { picked.clear(); draw(); } }, t('selectNone'));
    const ok = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const s = sheet({ title, sub, full: true, body: [search ? el('div', { class: 'searchbar' }, search.node) : null,
      el('div', { class: 'filterline' }, count, el('div', { class: 'chips' }, all, nonePick)), holder], footer: [ok] });
    ok.addEventListener('click', A.once(async () => {
      const next = [...picked].sort((a, b) => a - b);
      if (next.length === value.length && next.every((x, i) => x === Number([...value].sort((a, b) => a - b)[i]))) { await s.close(); return; }
      if (await onSave(next, ok) !== undefined) s.close();
    }));
    draw();
  }

  /** Pick one id that is not in the list yet. */
  function pickNew({ title, choices, taken, onPick }) {
    const free = choices.filter(c => !taken.has(String(c.id)));
    const holder = el('div');
    let query = '';
    const draw = () => {
      const q = query.toLowerCase();
      const shown = free.filter(o => !q || String(o.id) === q || (o.name || '').toLowerCase().includes(q));
      holder.fill(shown.length ? list(shown.slice(0, 300).map(o => row({ lead: 'plus', title: o.name, meta: `ID ${o.id}`,
        onclick: async () => { await s.close(); onPick(o); } }))) : empty(t('noMatch')),
        shown.length > 300 ? el('p', { class: 'note' }, t('narrowDown')) : null);
    };
    const search = A.searchField(t('findEntry'), q => { query = q; draw(); });
    const s = sheet({ title, full: true, body: [el('div', { class: 'searchbar' }, search.node), holder] });
    draw();
  }

  /** One record: its numbers, yes/no marks and id sets, saved together. */
  function entrySheet(uid, mode, field, entry, isNew) {
    const title = entry.name || `#${entry.id}`;
    const inputs = [];
    const parts = field.sub.map(sf => {
      const current = entry.values ? entry.values[sf.key] : undefined;
      if (sf.kind === 'num') {
        const st = A.stepper(current || 0, { min: sf.min, max: sf.max, label: label(sf.key) });
        inputs.push(() => [sf.key, st.read(), current || 0]);
        return el('label', { class: 'field' }, el('span', {}, label(sf.key)), st.node, el('small', {}, t('limit', fmt(sf.min), fmt(sf.max))));
      }
      if (sf.kind === 'flag') {
        const box = el('input', { type: 'checkbox', class: 'switch', checked: !!current });
        inputs.push(() => [sf.key, box.checked, !!current]);
        return el('label', { class: 'switchrow' }, el('span', { class: 'main' }, label(sf.key)), box);
      }
      if (sf.kind === 'ids') {
        let ids = (current || []).slice();
        const meta = el('span', { class: 'value' }, t('entries', fmt(ids.length)));
        inputs.push(() => [sf.key, ids, current || []]);
        return list([row({ lead: 'select', title: label(sf.key), end: meta, chevron: true, onclick: () => idsSheet({
          title: label(sf.key), sub: title, value: ids, choices: sf.choices, min: sf.min, max: sf.max,
          onSave: next => { ids = next; meta.textContent = t('entries', fmt(ids.length)); return true; } }) })]);
      }
      return null;
    });
    const ok = el('button', { class: 'btn primary', type: 'button' }, isNew ? t('addEntry') : t('save'));
    const del = isNew ? null : el('button', { class: 'btn danger', type: 'button' }, icon('trash'), t('remove'));
    const s = sheet({ title, sub: `ID ${entry.id}`, body: el('div', { class: 'form' }, parts), footer: [del, ok].filter(Boolean) });
    ok.addEventListener('click', A.once(async () => {
      const values = {};
      for (const get of inputs) {
        const [k, v, before] = get();
        if (isNew || JSON.stringify(v) !== JSON.stringify(before)) values[k] = v;
      }
      if (!isNew && !Object.keys(values).length) { await s.close(); return; }
      if (await save(uid, mode.key, '/player/mode/entry', { field: field.key, id: entry.id, values }, ok) !== undefined) s.close();
    }));
    if (del) del.addEventListener('click', A.once(async () => {
      if (!await confirm({ title, body: t('removeBody'), ok: t('remove'), danger: true })) return;
      if (await save(uid, mode.key, '/player/mode/entry', { field: field.key, id: entry.id, remove: true }, del) !== undefined) s.close();
    }));
  }

  // ---- the mode screen ----
  function fieldRow(uid, mode, f) {
    const go = () => A.go(`/p/${uid}/content/m/${mode.key}/${f.key}`);
    switch (f.kind) {
      case 'num':
        return row({ lead: numIcon(f.key), title: label(f.key), end: el('span', { class: 'value' }, fmt(f.value)), chevron: true,
          onclick: () => numberSheet({ title: label(f.key), sub: modeName(mode.key), value: f.value, min: f.min, max: f.max,
            onSave: (value, button) => save(uid, mode.key, '/player/mode/set', { field: f.key, value }, button) }) });
      case 'flag':
        return row({ lead: f.value ? 'checked' : 'circle', title: label(f.key), end: el('span', { class: 'tag' + (f.value ? ' good' : '') }, f.value ? t('yes') : t('no')),
          label: `${label(f.key)}: ${f.value ? t('yes') : t('no')}`,
          onclick: () => save(uid, mode.key, '/player/mode/set', { field: f.key, value: !f.value }) });
      case 'count':
        return row({ lead: 'lock', title: label(f.key), end: el('span', { class: 'value' }, fmt(f.value)) });
      case 'ids':
        return row({ lead: 'select', title: label(f.key),
          meta: f.choices && f.choices.length ? t('picked', fmt(f.value.length), fmt(f.choices.length)) : t('entries', fmt(f.value.length)), chevron: true,
          onclick: () => idsSheet({ title: label(f.key), sub: modeName(mode.key), value: f.value, choices: f.choices, min: f.min, max: f.max,
            onSave: (value, button) => save(uid, mode.key, '/player/mode/set', { field: f.key, value }, button) }) });
      default:
        return row({ lead: 'database', title: label(f.key), meta: t('entries', fmt(f.value.length)), chevron: true, onclick: go });
    }
  }

  A.route('/p/:uid/content/m/:key', async ({ uid, key }, seq) => {
    const back = `/p/${uid}/content`;
    A.screen(seq, { title: modeName(key), back, body: skeleton(6) });
    const [p, mode] = await Promise.all([A.player(uid), load(uid, key, true)]);
    const simple = mode.fields.filter(f => f.kind === 'num' || f.kind === 'flag' || f.kind === 'count');
    const sets = mode.fields.filter(f => f.kind === 'ids' || f.kind === 'map' || f.kind === 'records');
    const note = S.modeNotes[key];
    A.screen(seq, {
      title: modeName(key), subtitle: p.profile.name, back, keepScroll: true,
      menu: mode.resettable ? [{ icon: 'undo', label: t('reset'), meta: t('resetBody'), danger: true, run: async () => {
        if (await confirm({ title: t('reset'), body: t('resetBody'), ok: t('resetOk'), danger: true })) save(uid, key, '/player/mode/reset', {});
      } }] : null,
      body: [
        el('p', { class: 'note' }, t('modeNote')),
        note ? el('p', { class: 'note' }, note) : null,
        !mode.stored ? el('p', { class: 'note' }, t('notStoredYet')) : null,
        simple.length ? section(null, list(simple.map(f => fieldRow(uid, mode, f)))) : null,
        sets.length ? section(null, list(sets.map(f => fieldRow(uid, mode, f)))) : null,
      ],
    });
  });

  // ---- one map or record list ----
  A.route('/p/:uid/content/m/:key/:field', async ({ uid, key, field }, seq) => {
    const back = `/p/${uid}/content/m/${key}`;
    A.screen(seq, { title: label(field), back, body: skeleton(6) });
    const mode = await load(uid, key);
    const f = mode.fields.find(x => x.key === field);
    if (!f) { A.screen(seq, { title: label(field), back, body: empty(t('noMatch')) }); return; }
    let query = '';
    const holder = el('div');
    const entries = f.value;
    const valueLabel = S.mapValue[f.key] || t('setValue');
    const add = f.canAdd ? el('button', { class: 'btn primary', type: 'button', onclick: () => pickNew({
      title: t('addEntry'), choices: f.choices || [], taken: new Set(entries.map(e => String(e.id))),
      onPick: c => f.kind === 'map'
        ? numberSheet({ title: c.name, sub: valueLabel, value: 0, min: 0, max: f.max,
          onSave: (value, button) => save(uid, key, '/player/mode/entry', { field: f.key, id: c.id, values: { value } }, button) })
        : entrySheet(uid, mode, f, { id: String(c.id), name: c.name, values: null }, true),
    }) }, icon('plus'), t('add')) : null;
    const draw = () => {
      const q = query.toLowerCase();
      const shown = entries.filter(e => !q || String(e.id) === q || (e.name || '').toLowerCase().includes(q));
      holder.fill(!entries.length ? empty(t('noEntries'), f.canAdd ? t('noEntriesAdd') : t('noEntriesKeep'))
        : shown.length ? list(shown.map(e => {
          const name = e.name || `#${e.id}`;
          if (f.kind === 'map') {
            return row({ lead: 'flag', title: name, meta: `ID ${e.id}`, end: el('span', { class: 'value' }, fmt(e.values.value)), chevron: true,
              onclick: () => numberSheet({ title: name, sub: valueLabel, value: e.values.value, min: 0, max: f.max,
                onSave: (value, button) => save(uid, key, '/player/mode/entry', { field: f.key, id: e.id, values: { value } }, button),
                onRemove: button => save(uid, key, '/player/mode/entry', { field: f.key, id: e.id, remove: true }, button) }) });
          }
          const summary = f.sub.map(sf => {
            const v = e.values[sf.key];
            return sf.kind === 'flag' ? (v ? label(sf.key) : null) : sf.kind === 'ids' ? `${label(sf.key)} ${fmt(v.length)}` : `${label(sf.key)} ${fmt(v)}`;
          }).filter(Boolean).join(' · ');
          return row({ lead: 'flag', title: name, meta: [`ID ${e.id}`, summary].filter(Boolean).join(' · '), chevron: true,
            onclick: () => entrySheet(uid, mode, f, e, false) });
        })) : empty(t('noMatch')));
    };
    const search = entries.length > 8 ? A.searchField(t('findEntry'), q => { query = q; draw(); }) : null;
    draw();
    A.screen(seq, { title: label(field), subtitle: modeName(key), back, keepScroll: true,
      body: [search ? el('div', { class: 'searchbar' }, search.node) : null, el('p', { class: 'note' }, t('modeNote')), holder],
      bar: add });
  });

  A.modeScreen = key => `/content/m/${key}`;
})();
