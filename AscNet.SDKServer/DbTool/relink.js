'use strict';
// DLC Relink (Hyperlink Array): characters (level, form, talents, gear slots), Relink items, gear and its traits, stage
// records and the final ranking, opened from the game modes list (content.js). Form switches, the battle character, wearing
// gear and talent resets run the game's own requests on the server; coins are not spent and drops, rankings and rewards are
// never replayed from here.
(() => {
  const A = window.App;
  const T = A.T;
  const { el, icon, api, row, list, section, empty, skeleton, fmt, sheet, confirm } = A;

  const STRINGS = {
    ja: {
      relink: 'Relink（Hyperlink Array）', find: '名前で絞り込む', typeFilter: '装備のタイプ', changed: '変更しました。変更履歴から元に戻せます。', nothingChanged: '変更はありませんでした。',
      note: 'レベル、天賦、装備の特性はゲームの表の範囲で変えます。天賦はポイントの範囲内で、前提の天賦や排他の天賦もゲームと同じ扱いです。コインは使いません。初回クリアの報酬やランキングはやり直されません。',
      notStored: 'まだ遊んでいません', notStoredText: '変更すると、ゲームで初めて Relink を開いたときと同じ状態から始まります。',
      fighting: n => `出撃キャラ ${n}`, rankOf: n => `ランク ${n}`,
      characters: 'キャラ', characterMeta: c => `Lv ${c.level} / ${c.maxLevel} · ${c.styleName} · 天賦 ${c.usedPoints} / ${c.talentPoints}`,
      fightingTag: '出撃中', items: 'Relink の素材', itemsMeta: (n, all) => `${n} / ${all} 種類が上限`,
      gear: '装備', gearMeta: (n, max) => `${n} / ${max} 個`, stages: 'ステージ', stagesMeta: (n, all) => `${n} / ${all} クリア`,
      ranking: '終盤ランク', rankingMeta: r => `ランク ${r.rankId} · ${r.score} 点 · 保護 ${r.protect}`,
      others: 'そのほか', tutorial: 'チュートリアルを終えた', weekly: '今週のドロップアップ', weeklyMeta: w => `通常 ${w.casual} / ${w.casualMax} · ランク ${w.rank} / ${w.rankMax} 回使用`,
      weeklyReset: '今週の回数を戻す',
      maxAll: 'すべて最大にする', maxAllBody: '素材をすべて上限まで、全キャラを最終レベルに、全装備の特性を最大にし、全フォームの天賦をポイントの範囲で上げます。1 回の変更なので、まとめて元に戻せます。', maxAllOk: '最大にする',
      maxLevels: '全キャラを最終レベルに', maxTalents: '全キャラの天賦を上げる', fillItems: '素材をすべて上限まで', maxGear: '全装備の特性を最大に',
      // character
      level: 'レベル', levelHelp: (max) => `1〜${max}。天賦ポイントはそのレベルまでに増える分になります。`, exp: n => `経験値 ${n}`,
      form: 'フォーム', formHelp: '解放されていないフォームにはゲームと同じく切り替えられません。', current: '選択中',
      setFight: '出撃キャラにする', isFight: 'このキャラで出撃します',
      slots: '装備スロット', slotN: n => `スロット ${n}`, emptySlot: '空き', takeOff: '外す', pickGear: '装備を選ぶ',
      noGearForSlot: 'このスロットに合う装備がありません。「装備」で追加できます。', wornBy: n => `${n} が装備中`,
      talents: '天賦', talentMeta: (tl) => `Lv ${tl.level} / ${tl.max}` + (tl.state === 2 ? ' · 停止中' : ''),
      points: (used, total) => `天賦ポイント ${used} / ${total}`, preNeeded: n => `前提: ${n}`,
      talentHelp: (free) => `0 で外します。残りポイント ${free}。前提の天賦が有効でないと上げられません。`,
      maxLevel: 'レベルを最大に', maxForm: 'このフォームの天賦を上げる', resetForm: 'このフォームの天賦をリセット',
      resetFormBody: 'このフォームの天賦をすべて外して、ポイントを戻します（ゲームのリセットと同じ）。', resetOk: 'リセット',
      // items
      itemHelp: max => `0〜${fmt(max)}`,
      // gear
      addGear: '装備を追加', findGear: '名前や ID で探す', all: 'すべて', typeN: n => `タイプ ${n}`,
      gearRowMeta: g => `タイプ ${g.type} · ★${g.quality} · 特性 Lv ${g.mainLevel} / ${g.mainMax} · 戦力 ${fmt(g.ability)}` + (g.traits ? ` · 副特性 ${g.traits} / ${g.traitSlots}` : ''),
      locked: 'ロック', discarded: '処分', worn: '装備中', traitLevel: '特性レベル', traitHelp: '表にあるレベルから選べます。',
      lock: 'ロックする', unlock: 'ロックを外す', mark: '処分マークを付ける', unmark: '処分マークを外す', maxTraits: '特性を最大に',
      removeGear: '削除', removeGearBody: 'この装備を削除します。プリセットからも外れます。',
      removeMarked: '処分マークの装備を削除', removeMarkedBody: n => `処分マークが付いた ${n} 個を削除します（装備中とロック中は除きます）。`, noneMarked: '削除できる処分マークの装備はありません。',
      count: '個数', countHelp: max => `1〜${max} 個（バッグの空き）`, addOk: '追加', addHelp: '特性レベルを選びます。指定しないと最大になります。',
      bagFull: 'バッグがいっぱいです。',
      // stages
      clearAll: 'すべてクリア済みにする', clearAllBody: 'すべてのステージをクリア済みにします。初回クリアの報酬は出ません。', clearOk: 'クリア済みにする',
      stageMeta: s => s.cleared ? `クリア ${s.passCount} 回` + (s.score ? ` · スコア ${fmt(s.score)}` : '') : '未クリア', tutorialChapter: 'チュートリアル',
      markCleared: 'クリア済みにする', removeRecord: '記録を消す',
      // ranking
      rank: 'ランク', rankHelp: 'ランクを選ぶと、点数はそのランクの下限になります（すでにそのランクの範囲なら変わりません）。',
      score: '点数', scoreHelp: max => `0〜${fmt(max)}。ランクは点数に合わせて決まります。`, history: n => `最高ランク ${n}`,
      rankRow: r => `ランク ${r.id}`, rankRowMeta: r => `${fmt(r.score)} 点から · 保護 ${r.protect}`,
      errors: {
        'talents-over': 'このレベルでは今の天賦のポイントが足りません。先にそのフォームの天賦をリセットしてください。',
        'bad-talent': 'このフォームの天賦ではありません。', 'talent-pre': '先に前提の天賦を有効にしてください。',
        'talent-exclusive': '排他の天賦が有効です。先にそちらを外してください。', 'talent-points': '天賦ポイントが足りません。先にレベルを上げてください。',
        'bad-style': 'そのフォームはありません。', 'bag-full': '装備のバッグがいっぱいです。', 'bad-rank': 'そのランクはありません。',
        locked: 'ロック中の装備は削除できません。先にロックを外してください。', unchanged: '変更はありませんでした。',
      },
    },
    en: {
      relink: 'Relink (Hyperlink Array)', find: 'Filter by name', typeFilter: 'Gear type', changed: 'Changed. You can undo it from History.', nothingChanged: 'Nothing changed.',
      note: "Levels, talents and gear traits stay within the game's tables. Talents stay within the points, and prerequisite and exclusive talents work as in the game. No coins are spent. First-clear rewards and rankings are not replayed.",
      notStored: 'Not played yet', notStoredText: 'A change starts from the state the game makes the first time Relink is opened.',
      fighting: n => `Fights as ${n}`, rankOf: n => `Rank ${n}`,
      characters: 'Characters', characterMeta: c => `Lv ${c.level} / ${c.maxLevel} · ${c.styleName} · talents ${c.usedPoints} / ${c.talentPoints}`,
      fightingTag: 'Fighting', items: 'Relink items', itemsMeta: (n, all) => `${n} of ${all} at the limit`,
      gear: 'Gear', gearMeta: (n, max) => `${n} / ${max}`, stages: 'Stages', stagesMeta: (n, all) => `${n} / ${all} cleared`,
      ranking: 'Final ranking', rankingMeta: r => `Rank ${r.rankId} · ${r.score} points · ${r.protect} protections`,
      others: 'Other', tutorial: 'Tutorial finished', weekly: "This week's drop boosts", weeklyMeta: w => `Normal ${w.casual} / ${w.casualMax} · ranked ${w.rank} / ${w.rankMax} used`,
      weeklyReset: "Reset this week's count",
      maxAll: 'Max everything', maxAllBody: "Fills every item to its limit, puts every character at the last level, maxes every gear trait and raises every form's talents as far as the points go. It is one change, so it undoes at once.", maxAllOk: 'Max everything',
      maxLevels: 'Every character to the last level', maxTalents: "Raise every character's talents", fillItems: 'Every item to its limit', maxGear: 'Max every gear trait',
      level: 'Level', levelHelp: (max) => `1–${max}. Talent points become what the levels up to it give.`, exp: n => `${n} EXP`,
      form: 'Form', formHelp: 'A locked form cannot be chosen, as in the game.', current: 'Chosen',
      setFight: 'Fight as this character', isFight: 'The player fights as this character',
      slots: 'Gear slots', slotN: n => `Slot ${n}`, emptySlot: 'Empty', takeOff: 'Take off', pickGear: 'Pick gear',
      noGearForSlot: 'No gear fits this slot. Add some on the Gear screen.', wornBy: n => `Worn by ${n}`,
      talents: 'Talents', talentMeta: (tl) => `Lv ${tl.level} / ${tl.max}` + (tl.state === 2 ? ' · suspended' : ''),
      points: (used, total) => `Talent points ${used} / ${total}`, preNeeded: n => `Needs ${n}`,
      talentHelp: (free) => `0 turns it off. ${free} points free. It cannot rise while its prerequisite is off.`,
      maxLevel: 'Level to the maximum', maxForm: "Raise this form's talents", resetForm: "Reset this form's talents",
      resetFormBody: "Turns every talent of this form off and gives the points back (as the game's reset does).", resetOk: 'Reset',
      itemHelp: max => `0–${fmt(max)}`,
      addGear: 'Add gear', findGear: 'Search by name or id', all: 'All', typeN: n => `Type ${n}`,
      gearRowMeta: g => `Type ${g.type} · ★${g.quality} · trait Lv ${g.mainLevel} / ${g.mainMax} · power ${fmt(g.ability)}` + (g.traits ? ` · ${g.traits} / ${g.traitSlots} extra traits` : ''),
      locked: 'Locked', discarded: 'Disposal', worn: 'Worn', traitLevel: 'Trait level', traitHelp: "Pick one of the table's levels.",
      lock: 'Lock', unlock: 'Unlock', mark: 'Mark for disposal', unmark: 'Clear the disposal mark', maxTraits: 'Max the traits',
      removeGear: 'Delete', removeGearBody: 'Deletes this gear. Presets forget it too.',
      removeMarked: 'Delete gear marked for disposal', removeMarkedBody: n => `Deletes the ${n} pieces marked for disposal (worn and locked ones stay).`, noneMarked: 'No gear marked for disposal can be deleted.',
      count: 'Count', countHelp: max => `1–${max} (free bag space)`, addOk: 'Add', addHelp: 'Pick the trait level; without one it is the highest.',
      bagFull: 'The bag is full.',
      clearAll: 'Mark every stage cleared', clearAllBody: 'Marks every stage cleared. First-clear rewards are not given.', clearOk: 'Mark cleared',
      stageMeta: s => s.cleared ? `Cleared ${s.passCount}×` + (s.score ? ` · score ${fmt(s.score)}` : '') : 'Not cleared', tutorialChapter: 'Tutorial',
      markCleared: 'Mark cleared', removeRecord: 'Remove the record',
      rank: 'Rank', rankHelp: "Picking a rank sets the score to that rank's threshold (unless the score is already in that rank).",
      score: 'Score', scoreHelp: max => `0–${fmt(max)}. The rank follows the score.`, history: n => `Best rank ${n}`,
      rankRow: r => `Rank ${r.id}`, rankRowMeta: r => `From ${fmt(r.score)} points · ${r.protect} protections`,
      errors: {
        'talents-over': "The talents use more points than this level gives. Reset that form's talents first.",
        'bad-talent': 'That talent is not in this form.', 'talent-pre': 'Turn on the prerequisite talent first.',
        'talent-exclusive': 'An exclusive talent is on. Turn it off first.', 'talent-points': 'Not enough talent points. Raise the level first.',
        'bad-style': 'There is no such form.', 'bag-full': 'The gear bag is full.', 'bad-rank': 'There is no such rank.',
        locked: 'Locked gear cannot be deleted. Unlock it first.', unchanged: 'Nothing changed.',
      },
    },
  };
  const S = STRINGS[T.lang] || STRINGS.en;
  for (const [code, text] of Object.entries(S.errors)) if (!(code in T.errors)) T.errors[code] = text;
  const t = (key, ...args) => Object.prototype.hasOwnProperty.call(S, key)
    ? (typeof S[key] === 'function' ? S[key](...args) : S[key]) : A.t(key, ...args);

  // ---- data ----
  const cache = new Map(); // uid -> Promise<{relink}>
  const details = new Map(); // `${uid}:${id}` -> Promise<{character}>
  let catalog = null;
  function load(uid, fresh) {
    if (fresh || !cache.has(uid)) {
      const p = api('GET', '/player/relink?' + new URLSearchParams({ uid }));
      cache.set(uid, p);
      p.catch(() => cache.delete(uid));
    }
    return cache.get(uid);
  }
  function loadCharacter(uid, id) {
    const key = `${uid}:${id}`;
    if (!details.has(key)) {
      const p = api('GET', '/player/relink/character?' + new URLSearchParams({ uid, id }));
      details.set(key, p);
      p.catch(() => details.delete(key));
    }
    return details.get(key);
  }
  function loadCatalog() {
    if (!catalog) { catalog = api('GET', '/relink/equips/catalog'); catalog.catch(() => { catalog = null; }); }
    return catalog;
  }
  const forget = uid => { cache.delete(uid); for (const k of [...details.keys()]) if (k.startsWith(uid + ':')) details.delete(k); };
  A.onForget(uid => { if (uid == null) { cache.clear(); details.clear(); } else forget(String(uid)); });
  const result = r => (r && r.documents === 0 ? t('nothingChanged') : t('changed'));
  function save(uid, path, body, button) {
    forget(String(uid));
    return A.writePlayer(uid, path, body, button, result);
  }
  async function act(s, uid, path, body, button) {
    if (await save(uid, path, body, button) !== undefined) s.close();
  }
  const value = text => el('span', { class: 'value' }, text);
  const tag = (text, cls) => el('span', { class: 'tag' + (cls ? ' ' + cls : '') }, text);
  const hero = (title, ...facts) => el('div', { class: 'hero' }, el('h2', {}, title),
    facts.length ? el('div', { class: 'facts' }, facts.filter(Boolean).map(f => el('span', {}, f))) : null);

  function numberSheet({ title, sub, current, min = 0, max, help, onSave }) {
    const st = A.stepper(current, { min, max, label: title });
    const ok = el('button', { class: 'btn primary', type: 'button' }, A.t('save'));
    const s = sheet({ title, sub, body: el('div', { class: 'form' }, el('label', { class: 'field' }, el('span', {}, title), st.node, help ? el('small', {}, help) : null)),
      footer: [ok] });
    ok.addEventListener('click', async () => {
      if (st.read() === current) { await s.close(); return; }
      if (await onSave(st.read(), ok) !== undefined) s.close();
    });
  }

  function pickSheet({ title, sub, options, current, help, onPick }) {
    const holder = el('div');
    let query = '';
    let s;
    const draw = () => {
      const q = query.toLowerCase();
      const shown = options.filter(o => !q || o.label.toLowerCase().includes(q) || String(o.value) === query);
      holder.fill(shown.length ? list(shown.map(o => row({
        title: o.label, meta: o.meta, cls: o.value === current ? 'selected' : '',
        end: o.value === current ? tag(t('current'), 'brand') : null,
        onclick: async () => { if (o.value === current) { await s.close(); return; } if (await onPick(o.value) !== undefined) s.close(); },
      }))) : empty(A.t('noMatch')));
    };
    const search = options.length > 8 ? A.searchField(t('find'), v => { query = v; draw(); }) : null;
    s = sheet({ title, sub, full: options.length > 8,
      body: [search ? el('div', { class: 'searchbar' }, search.node) : null, help ? el('p', { class: 'note' }, help) : null, holder] });
    draw();
    return s;
  }

  async function confirmRun(uid, title, body, ok, path, payload, danger) {
    if (await confirm({ title, body, ok, danger: !!danger })) await save(uid, path, payload);
  }

  const base = uid => `/p/${uid}/content/relink`;
  async function screenData(uid, seq, title, backTo) {
    A.screen(seq, { title, back: backTo, body: skeleton(6) });
    const [p, data] = await Promise.all([A.player(uid), load(uid)]);
    return { p, r: data.relink };
  }

  // ---- overview ----
  A.route('/p/:uid/content/relink', async ({ uid }, seq) => {
    const { p, r } = await screenData(uid, seq, t('relink'), `/p/${uid}/content`);
    const fight = r.characters.find(c => c.fighting);
    const levels = r.chapters.flatMap(c => c.levels);
    const go = sub => () => A.go(`${base(uid)}/${sub}`);
    A.screen(seq, {
      title: t('relink'), subtitle: p.profile.name, back: `/p/${uid}/content`,
      menu: [
        { icon: 'sparkle', label: t('maxAll'), meta: t('maxAllBody'), run: () => confirmRun(uid, t('maxAll'), t('maxAllBody'), t('maxAllOk'), '/player/relink/max', {}) },
        { icon: 'star', label: t('maxLevels'), run: () => save(uid, '/player/relink/level/max', {}) },
        { icon: 'bolt', label: t('maxTalents'), run: () => save(uid, '/player/relink/talent/max', {}) },
        { icon: 'box', label: t('fillItems'), run: () => save(uid, '/player/relink/items/fill', {}) },
        { icon: 'sword', label: t('maxGear'), run: () => save(uid, '/player/relink/equip/max', { all: true }) },
      ],
      body: [
        hero(fight ? t('fighting', fight.name) : t('relink'), t('rankOf', r.ranking.rankId), t('gearMeta', fmt(r.equips.length), fmt(r.bagMax))),
        el('p', { class: 'note' }, t('note')),
        !r.stored ? el('p', { class: 'note' }, `${t('notStored')}: ${t('notStoredText')}`) : null,
        section(t('characters'), list(r.characters.map(c => row({
          lead: 'person', title: c.name, meta: t('characterMeta', c), chevron: true,
          end: c.fighting ? tag(t('fightingTag'), 'brand') : null, onclick: go(`c/${c.id}`),
        })))),
        section(null, list([
          row({ lead: 'box', title: t('items'), meta: t('itemsMeta', r.items.filter(i => i.count >= i.max).length, r.items.length), chevron: true, onclick: go('items') }),
          row({ lead: 'sword', title: t('gear'), meta: t('gearMeta', fmt(r.equips.length), fmt(r.bagMax)), chevron: true, onclick: go('gear') }),
          row({ lead: 'flag', title: t('stages'), meta: t('stagesMeta', levels.filter(l => l.cleared).length, levels.length), chevron: true, onclick: go('stages') }),
          row({ lead: 'star', title: t('ranking'), meta: t('rankingMeta', r.ranking), chevron: true, onclick: () => rankingSheet(uid, r.ranking) }),
        ])),
        section(t('others'), list([
          row({ lead: r.finishedTutorial ? 'checked' : 'circle', title: t('tutorial'), onclick: () => save(uid, '/player/relink/tutorial', { finished: !r.finishedTutorial }) }),
          row({ lead: 'undo', title: t('weekly'), meta: t('weeklyMeta', r.weekly), chevron: true, onclick: () => {
            let s;
            const reset = el('button', { class: 'btn', type: 'button' }, icon('undo'), t('weeklyReset'));
            reset.addEventListener('click', () => act(s, uid, '/player/relink/weekly/reset', {}, reset));
            s = sheet({ title: t('weekly'), sub: t('weeklyMeta', r.weekly), body: null, footer: [reset] });
          } }),
        ])),
      ],
    });
  });

  function rankingSheet(uid, rk) {
    let s;
    const scoreRow = row({ lead: 'coin', title: t('score'), end: value(fmt(rk.score)), chevron: true, onclick: () => numberSheet({
      title: t('score'), current: rk.score, max: rk.scoreMax, help: t('scoreHelp', rk.scoreMax),
      onSave: async (v, b) => { const res = await save(uid, '/player/relink/ranking', { score: v }, b); if (res !== undefined) s.close(); return res; } }) });
    s = sheet({ title: t('ranking'), sub: t('history', rk.historyMaxRankId), body: [
      list([scoreRow]),
      section(t('rank'), list(rk.ranks.map(x => row({
        lead: x.id === rk.rankId ? 'checked' : 'circle', title: t('rankRow', x), meta: t('rankRowMeta', x),
        end: x.id === rk.rankId ? tag(t('current'), 'brand') : null,
        onclick: () => x.id === rk.rankId ? null : act(s, uid, '/player/relink/ranking', { rank: x.id }),
      })))),
      el('p', { class: 'note' }, t('rankHelp')),
    ] });
  }

  // ---- a character ----
  A.route('/p/:uid/content/relink/c/:id', async ({ uid, id }, seq) => {
    const back = base(uid);
    A.screen(seq, { title: t('characters'), back, body: skeleton(8) });
    const [p, data, detail] = await Promise.all([A.player(uid), load(uid), loadCharacter(uid, id)]);
    const r = data.relink;
    const c = r.characters.find(x => String(x.id) === String(id));
    const d = detail.character;
    if (!c) { A.screen(seq, { title: t('characters'), back, body: empty(A.t('noMatch')) }); return; }
    const formKey = `relinkForm:${uid}:${id}`;
    let form = Number(sessionStorage.getItem(formKey)) || c.style;
    if (!d.trees.some(tr => tr.style === form)) form = d.trees.length ? d.trees[0].style : c.style;
    const holder = el('div');
    const drawTree = () => {
      const tree = d.trees.find(tr => tr.style === form);
      if (!tree) { holder.fill(empty(A.t('noMatch'))); return; }
      const free = tree.total - tree.used;
      holder.fill(
        el('p', { class: 'note' }, t('points', fmt(tree.used), fmt(tree.total))),
        list(tree.talents.map(tl => row({
          lead: tl.level > 0 && tl.state === 1 ? 'checked' : 'circle', title: tl.name,
          meta: [t('talentMeta', tl), tl.preName ? t('preNeeded', tl.preName) : null].filter(Boolean).join(' · '), chevron: true,
          onclick: () => numberSheet({ title: tl.name, sub: t('talentMeta', tl), current: tl.level, max: tl.max, help: t('talentHelp', free),
            onSave: (v, b) => save(uid, '/player/relink/talent', { id: c.id, style: tree.style, talent: tl.id, level: v }, b) }),
        }))));
    };
    const forms = A.segmented(d.trees.map(tr => ({ value: tr.style, label: tr.styleName })), form, v => {
      form = v; sessionStorage.setItem(formKey, String(v)); drawTree();
    }, t('form'));
    drawTree();
    const byUid = new Map(r.equips.map(e => [e.uid, e]));
    A.screen(seq, {
      title: c.name, subtitle: p.profile.name, back,
      menu: [
        { icon: 'star', label: t('maxLevel'), run: () => save(uid, '/player/relink/level/max', { id: c.id }) },
        { icon: 'bolt', label: t('maxForm'), run: () => save(uid, '/player/relink/talent/max', { id: c.id, style: form }) },
        { icon: 'undo', label: t('resetForm'), meta: t('resetFormBody'), run: () =>
          confirmRun(uid, t('resetForm'), t('resetFormBody'), t('resetOk'), '/player/relink/talent/reset', { id: c.id, style: form }, true) },
      ],
      body: [
        hero(`Lv ${c.level} / ${c.maxLevel}`, c.styleName, t('points', fmt(c.usedPoints), fmt(c.talentPoints))),
        section(null, list([
          row({ lead: 'star', title: t('level'), meta: c.level < c.maxLevel ? t('exp', fmt(c.exp) + ' / ' + fmt(c.expToNext)) : null,
            end: value(`${c.level} / ${c.maxLevel}`), chevron: true, onclick: () => numberSheet({
              title: t('level'), current: c.level, min: 1, max: c.maxLevel, help: t('levelHelp', c.maxLevel),
              onSave: (v, b) => save(uid, '/player/relink/level', { id: c.id, level: v }, b) }) }),
          row({ lead: 'sparkle', title: t('form'), meta: c.styleName, chevron: true, onclick: () => pickSheet({
            title: t('form'), sub: c.name, current: c.style, help: t('formHelp'),
            options: c.styles.map(s => ({ value: s.type, label: s.name, meta: t('points', fmt(s.used), fmt(c.talentPoints)) })),
            onPick: v => save(uid, '/player/relink/style', { id: c.id, style: v }) }) }),
          c.fighting ? row({ lead: 'checked', title: t('isFight') })
            : row({ lead: 'flag', title: t('setFight'), onclick: () => save(uid, '/player/relink/fight', { id: c.id }) }),
        ])),
        section(t('slots'), list(c.slots.map(sl => row({
          lead: sl.uid ? 'sword' : 'circle', title: t('slotN', sl.index), meta: sl.name || t('emptySlot'), chevron: true,
          onclick: () => slotSheet(uid, c, sl, r.equips, byUid),
        })))),
        section(t('talents'), [d.trees.length > 1 ? forms : null, holder]),
      ],
    });
  });

  function slotSheet(uid, c, sl, equips, byUid) {
    const fits = equips.filter(e => e.type === sl.index);
    let s;
    const off = sl.uid ? el('button', { class: 'btn', type: 'button' }, icon('undo'), t('takeOff')) : null;
    if (off) off.addEventListener('click', () => act(s, uid, '/player/relink/unwear', { id: c.id, slot: sl.index }, off));
    s = sheet({ title: t('slotN', sl.index), sub: sl.uid ? (byUid.get(sl.uid) || {}).name : t('emptySlot'), full: fits.length > 6,
      body: fits.length ? list(fits.map(e => row({
        lead: e.uid === sl.uid ? 'checked' : 'sword', title: e.name, meta: [t('gearRowMeta', e), e.wornBy && e.wornBy !== c.id ? t('wornBy', e.wornByName) : null].filter(Boolean).join(' · '),
        end: e.uid === sl.uid ? tag(t('current'), 'brand') : null,
        onclick: () => e.uid === sl.uid ? s.close() : act(s, uid, '/player/relink/wear', { id: c.id, slot: sl.index, equipUid: e.uid }),
      }))) : el('p', { class: 'note' }, t('noGearForSlot')),
      footer: off ? [off] : null });
  }

  // ---- items ----
  A.route('/p/:uid/content/relink/items', async ({ uid }, seq) => {
    const { p, r } = await screenData(uid, seq, t('items'), base(uid));
    A.screen(seq, {
      title: t('items'), subtitle: p.profile.name, back: base(uid),
      menu: [{ icon: 'box', label: t('fillItems'), run: () => save(uid, '/player/relink/items/fill', {}) }],
      body: list(r.items.map(i => row({
        lead: 'box', title: i.name, meta: `ID ${i.id} · ${A.t('limitIs', fmt(i.max))}`, end: value(fmt(i.count)), chevron: true,
        onclick: () => numberSheet({ title: i.name, current: i.count, max: i.max, help: t('itemHelp', i.max),
          onSave: (v, b) => save(uid, '/player/relink/item', { id: i.id, count: v }, b) }),
      }))),
    });
  });

  // ---- gear ----
  A.route('/p/:uid/content/relink/gear', async ({ uid }, seq) => {
    const { p, r } = await screenData(uid, seq, t('gear'), base(uid));
    const holder = el('div');
    const typeKey = `relinkGearType:${uid}`;
    let type = Number(sessionStorage.getItem(typeKey)) || 0;
    let query = '';
    const types = [...new Set(r.equips.map(e => e.type))].sort((a, b) => a - b);
    const draw = () => {
      const q = query.toLowerCase();
      const shown = r.equips.filter(e => (!type || e.type === type)
        && (!q || e.name.toLowerCase().includes(q) || String(e.templateId) === query || String(e.uid) === query || (e.wornByName || '').toLowerCase().includes(q)));
      holder.fill(shown.length ? list(shown.map(e => row({
        lead: e.locked ? 'lock' : 'sword', title: e.name, meta: [t('gearRowMeta', e), e.wornByName ? t('wornBy', e.wornByName) : null].filter(Boolean).join(' · '),
        end: e.discarded ? tag(t('discarded'), 'warn') : e.atMax ? tag('MAX', 'good') : null, chevron: true,
        onclick: () => gearSheet(uid, e),
      }))) : empty(A.t('noMatch')));
    };
    const search = A.searchField(t('findGear'), v => { query = v; draw(); });
    const filter = types.length > 1 ? A.segmented([{ value: 0, label: t('all') }].concat(types.map(x => ({ value: x, label: t('typeN', x) }))), type, v => {
      type = v; sessionStorage.setItem(typeKey, String(v)); draw();
    }, t('typeFilter')) : null;
    draw();
    const marked = r.equips.filter(e => e.discarded && !e.locked && !e.wornBy);
    A.screen(seq, {
      title: t('gear'), subtitle: `${p.profile.name} · ${t('gearMeta', fmt(r.equips.length), fmt(r.bagMax))}`, back: base(uid),
      actions: [{ icon: 'plus', label: t('addGear'), run: () => A.go(`${base(uid)}/gear/add`) }],
      menu: [
        { icon: 'sparkle', label: t('maxGear'), run: () => save(uid, '/player/relink/equip/max', { all: true }) },
        { icon: 'trash', label: t('removeMarked'), meta: marked.length ? t('removeMarkedBody', marked.length) : t('noneMarked'), run: () => marked.length
          ? confirmRun(uid, t('removeMarked'), t('removeMarkedBody', marked.length), t('removeGear'), '/player/relink/equip/remove', { uids: marked.map(e => e.uid) }, true)
          : A.toast(t('noneMarked')) },
      ],
      body: [el('div', { class: 'searchbar' }, search.node), filter, holder],
    });
  });

  async function gearSheet(uid, e) {
    let s;
    const items = (await loadCatalog()).items;
    const tpl = items.find(x => x.id === e.templateId);
    const levels = tpl ? tpl.levels : [];
    const rows = [];
    if (levels.length > 1 && e.mainMax) {
      rows.push(section(t('traitLevel'), [A.chips(levels.map(l => ({ value: l, label: `Lv ${l}` })), e.mainLevel, v => {
        if (v !== e.mainLevel) act(s, uid, '/player/relink/equip/level', { equipUid: e.uid, level: v });
      }, t('traitLevel')).node, el('p', { class: 'note' }, t('traitHelp'))]));
    }
    const btn = (ic, label, path, body, cls) => {
      const b = el('button', { class: 'btn' + (cls ? ' ' + cls : ''), type: 'button' }, icon(ic), label);
      b.addEventListener('click', () => act(s, uid, path, body, b));
      return b;
    };
    rows.push(el('div', { class: 'form' },
      !e.atMax ? btn('sparkle', t('maxTraits'), '/player/relink/equip/max', { uids: [e.uid] }) : null,
      btn(e.locked ? 'unlock' : 'lock', e.locked ? t('unlock') : t('lock'), '/player/relink/equip/lock', { uids: [e.uid], locked: !e.locked }),
      btn('flag', e.discarded ? t('unmark') : t('mark'), '/player/relink/equip/discard', { uids: [e.uid], on: !e.discarded })));
    const del = el('button', { class: 'btn danger', type: 'button' }, icon('trash'), t('removeGear'));
    del.addEventListener('click', async () => {
      if (await confirm({ title: e.name, body: t('removeGearBody'), ok: t('removeGear'), danger: true }))
        act(s, uid, '/player/relink/equip/remove', { uids: [e.uid] }, del);
    });
    s = sheet({ title: e.name, sub: [`#${e.uid}`, t('gearRowMeta', e), e.wornByName ? t('wornBy', e.wornByName) : null].filter(Boolean).join(' · '),
      body: rows, footer: e.wornBy || e.locked ? null : [del] });
  }

  A.route('/p/:uid/content/relink/gear/add', async ({ uid }, seq) => {
    const back = `${base(uid)}/gear`;
    A.screen(seq, { title: t('addGear'), back, body: skeleton(8) });
    const [p, data, cat] = await Promise.all([A.player(uid), load(uid), loadCatalog()]);
    const r = data.relink;
    const free = Math.max(0, r.bagMax - r.equips.length);
    const holder = el('div');
    let query = '';
    const draw = () => {
      const q = query.toLowerCase();
      const shown = cat.items.filter(x => !q || x.name.toLowerCase().includes(q) || String(x.id) === query).slice(0, 200);
      holder.fill(shown.length ? list(shown.map(x => row({
        lead: 'sword', title: x.name, meta: `ID ${x.id} · ${t('typeN', x.type)} · ★${x.quality}` + (x.levels.length ? ` · Lv ${x.levels.join('/')}` : ''), chevron: true,
        onclick: () => free ? addSheet(uid, x, free) : A.toast(t('bagFull'), { bad: true }),
      }))) : empty(A.t('noMatch')));
    };
    const search = A.searchField(t('findGear'), v => { query = v; draw(); });
    draw();
    A.screen(seq, { title: t('addGear'), subtitle: `${p.profile.name} · ${t('gearMeta', fmt(r.equips.length), fmt(r.bagMax))}`, back,
      body: [el('div', { class: 'searchbar' }, search.node), holder] });
  });

  function addSheet(uid, x, free) {
    const max = Math.min(free, 100);
    const count = A.stepper(1, { min: 1, max, label: t('count') });
    const top = x.levels.length ? x.levels[x.levels.length - 1] : null;
    const level = x.levels.length > 1 ? A.chips(x.levels.map(l => ({ value: l, label: `Lv ${l}` })), top, () => {}, t('traitLevel')) : null;
    const ok = el('button', { class: 'btn primary', type: 'button' }, icon('plus'), t('addOk'));
    const s = sheet({ title: x.name, sub: `ID ${x.id} · ${t('typeN', x.type)} · ★${x.quality}`, body: el('div', { class: 'form' },
      el('label', { class: 'field' }, el('span', {}, t('count')), count.node, el('small', {}, t('countHelp', max))),
      level ? el('div', { class: 'field' }, el('span', {}, t('traitLevel')), level.node, el('small', {}, t('addHelp'))) : null), footer: [ok] });
    ok.addEventListener('click', async () => {
      const body = { templateId: x.id, count: count.read() };
      if (level) body.level = level.get();
      if (await save(uid, '/player/relink/equip/add', body, ok) !== undefined) s.close();
    });
  }

  // ---- stages ----
  A.route('/p/:uid/content/relink/stages', async ({ uid }, seq) => {
    const { p, r } = await screenData(uid, seq, t('stages'), base(uid));
    A.screen(seq, {
      title: t('stages'), subtitle: p.profile.name, back: base(uid),
      menu: [{ icon: 'flag', label: t('clearAll'), meta: t('clearAllBody'), run: () =>
        confirmRun(uid, t('clearAll'), t('clearAllBody'), t('clearOk'), '/player/relink/stages/all', {}) }],
      body: r.chapters.map(ch => section(ch.tutorial ? `${ch.name}（${t('tutorialChapter')}）` : ch.name, list(ch.levels.map(l => row({
        lead: l.cleared ? 'checked' : 'circle', title: l.name, meta: `${t('stageMeta', l)} · ID ${l.id}`,
        end: el('button', { class: 'btn text', type: 'button', 'aria-label': `${l.cleared ? t('removeRecord') : t('markCleared')} (${l.name})`,
          onclick: ev => save(uid, '/player/relink/stage', { level: l.id, cleared: !l.cleared }, ev.currentTarget) }, l.cleared ? t('removeRecord') : t('markCleared')),
      }))))),
    });
  });

  A.modeScreens = Object.assign(A.modeScreens || {}, { dlc_relink: 'relink' });
  A.searchAdd([['content/relink', t('relink'), 'flag']]);
})();
