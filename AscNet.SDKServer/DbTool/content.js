'use strict';
// Game modes and events. War Zone, Phantom Pain Cage and Arena Forge have their own screens; every other mode the
// player has data for opens the "All data" editor at that mode's part of the player document.
(() => {
  const A = window.App;
  const T = A.T;
  const { el, icon, api, row, list, section, empty, skeleton, fmt, dateTime, unixTime, sheet, confirm } = A;

  const STRINGS = {
    ja: {
      content: 'コンテンツ・イベント', contentMeta: '戦区、幻痛の囚籠、そのほかのモード',
      contentNote: '専用の画面があるモードはここで変えられます。ほかのモードは「すべてのデータ」のそのモードの場所を開きます。報酬や精算はやり直されません。',
      ownScreens: '専用の画面', otherModes: 'ほかのモード（すべてのデータで編集）', otherDocs: 'モードの記録（別の保存場所）',
      findMode: 'モードの名前で探す', findOption: '名前で絞り込む', current: '使用中', stored: '記録あり', notStored: 'まだ記録がありません', openData: 'すべてのデータで開く', notStoredText: 'このモードの記録はまだありません。ゲームで遊ぶと作られます。「すべてのデータ」の一番下にある未保存の項目から作ることもできます。',
      warzone: '戦区', warzoneMeta: (tier, f) => `段位 ${tier}` + (f ? ` · 変動 ${f}` : ''),
      ppc: '幻痛の囚籠', ppcMeta: (tier, used, limit) => tier ? `段位 ${tier} · 今日の挑戦 ${used} / ${limit}` : '段位が未選択',
      forge: 'Arena Forge の自己ベスト', forgeMeta: n => n ? `${n} 件` : '記録なし',
      tier: '段位', zone: 'ゾーン', fluctuation: '敵レベルの変動', point: 'ポイント', contribute: '貢献スコア', auto: '自動（週ごとの配置）',
      zoneActive: '出現中', zoneRegular: '通常', zoneSpecial: 'エントロピー枠', fluctuationOff: 'オフ', fluctuationBase: (n) => `${n}（段位の基準）`,
      fluctuationHelp: (max, base) => `0 でオフ。1〜${max}、${base} で段位どおりの敵レベル。`, fluctuationValue: n => n ? `${n}` : 'オフ',
      wzNote: '段位やゾーンを変えると、今週のポイントと進行はリセットされます（ゲームの /warzone と同じです）。変更はゲームに入り直すと反映されます。',
      wzReset: '最初の段位に戻す', wzResetBody: '段位を最初の段位に戻し、ポイントと進行を消し、ゾーンを自動、変動をオフにします。', wzResetOk: '戻す',
      noTier: '段位が選ばれていません', tierUnavailable: 'この段位は今の指揮官レベルでは選べません。段位を選び直してください。',
      ppcTier: (n) => `段位 ${n}`, ppcTierMeta: (min, max, week) => `指揮官 Lv ${min}–${max} · 週 ${week} 回`,
      attempts: '今日使った挑戦回数', attemptsValue: (used, limit) => `${used} / ${limit}`, attemptsHelp: week => `0 で全部使える状態。最大 ${week}。`,
      totalScore: '今週の合計', maxScore: '最高スコア', allAvailable: '全部使える（0）',
      intensive: '高難度（Intensive Battle）', intensiveBoss: 'ボス', intensiveWeakness: '弱点', weeklyDefault: '週の既定',
      intensiveReset: '週の既定に戻す', intensiveResetBody: 'ボスと弱点を週ごとの既定に戻します。',
      lock: { 'no-tier': '段位を選ぶと使えます。', 'low-tier': (g) => `段位のグレード ${g} 以上で開きます。`, 'low-score': (s) => `今週の合計が ${s} になると開きます。選んだ内容は保存されます。`, open: '開いています。', 'no-grade': '高難度のデータがありません。' },
      codexReset: 'コーデックスのスコアを消す', codexResetBody: 'Current Threats と Ultimate Zone の最高スコアを消して、ステージのスコアを元に戻します。', codexOk: '消す',
      codexMeta: n => `${n} 件の記録`,
      ppcNote: '回数や段位の変更はゲームの /ppc と同じ手順で保存します。スコアの報酬はやり直されません。',
      forgeNote: 'Arena Forge のコードごとの自己ベストです。消すとそのコードの記録がなくなります。',
      forgeTime: (time, clears) => `${time} · ${clears} 回クリア`, forgeStage: id => id ? `ステージ ${id}` : 'ステージ不明',
      forgeDelete: 'この記録を消す', forgeClearAll: '自己ベストをすべて消す', forgeClearBody: 'すべてのコードの自己ベストを消します。変更履歴から元に戻せます。',
      lastClear: '最後のクリア', bestPoint: 'ポイント', shareCode: 'コード', clears: 'クリア回数',
      noForge: '自己ベストはありません', noForgeText: 'ゲーム内で Arena Forge をクリアするとここに並びます。',
      changed: '変更しました。変更履歴から元に戻せます。', nothingChanged: '変更はありませんでした。',
      modes: {
        dlc_relink: ['Relink（Hyperlink Array）', 'キャラ・天賦・装備・素材・ステージ・ランク'],
        awareness: ['境界の契約', '章のクリアと駐屯'], stronghold: ['ノーマン復興計画', '体力・電力・ステージグループ'],
        transfinite: ['Clash Reflection', '進行中の挑戦と最短記録'], transfinite_tower: ['Overclock Simulation', '章ごとの進行と巻き戻し'],
        boss_inshot: ['Boss Inshot', 'チュートリアルと解放したボス'], character_tower: ['Character Tower', 'キャラ別の塔'],
        trpg: ['第13章 探索', '目標・調査員・バフ'], trpg_maze: ['第13章 迷宮', '迷宮カードの進行'], trpg_shop_boss: ['第13章 商店とボス', '購入とボスの進行'],
        theatre: ['Theatre', 'ローグライクの進行'], theatre3: ['Theatre 3', 'ローグライクの進行'], theatre4: ['Theatre 4', 'ローグライクの進行'],
        theatre5: ['Theatre 5', 'ローグライクの進行'], theatre6: ['Theatre 6', 'ローグライクと対戦の進行'], bianca_theatre: ['Bianca Theatre', 'ローグライクの進行'],
        cerberus_game: ['Cerberus Game', 'ストーリーポイントとステージ'], maintainer_action: ['Operation Guardians', '盤面と行動回数'],
        sky_tower: ['Dreamhouse Tycoon', '階層・ゴールド・生産'], reform: ['Dreamscape Disequilibrium', '進行と報酬'],
        pacman2: ['Munchy Pixels', '進行と報酬'], anniversary_preheating: ['Time Trace', '読んだ内容と報酬'],
        course: ['教育課程', 'コースの進行'], trial: ['試練', '進行'], explore: ['探索', '章ごとの進行'], assign: ['Assign', '配属の進行'],
        bfrt: ['Bfrt', '進行'], punishaar: ['Punishaar', '進行'], fang_kuai: ['ブロックパズル', '進行'], hit_mouse: ['もぐらたたき', '進行'],
        mine_sweeping: ['マインスイーパー', '盤面と報酬'], same_color_game: ['同色消し', '進行'], lotto: ['くじ', '引いた記録'],
        dye_merge: ['Dye Merge', 'クリアしたステージ'], version47_envelope: ['4.7 イベント（封筒）', '開いたキャラ'],
        version47_pbr: ['4.7 イベント（PBR）', 'ステージとショップ'], version47_concert_preheating: ['4.7 コンサート予熱', 'クリアしたステージ'], bounty_challenge: ['Rapid Pursuit', 'モンスターごとの難易度と最速タイム'],
        guild_war: ['ギルド戦（個人）', '個人の行動記録'], simulated_battlefield: ['戦区・幻痛の囚籠（生データ）', '専用画面にない項目'],
        arena_forge_pbs: ['Arena Forge（生データ）', '自己ベストの記録'],
      },
      errors: {
        'bad-mode-tier': 'その段位は今の指揮官レベルでは選べません。', 'no-mode-tier': '先に段位を選んでください。',
        'bad-wz-zone': 'そのゾーンは今の段位では選べません。', 'bad-ppc-boss': 'そのボスは今週の高難度にいません。',
        'bad-ppc-weakness': 'その弱点は選べません。', 'forge-missing': 'その記録は見つかりません。',
        'p2p-restricted': 'オンライン（P2P）モード中は、戦区・幻痛の囚籠のオーバーライドは使えません。',
      },
    },
    en: {
      content: 'Modes and events', contentMeta: 'War Zone, Phantom Pain Cage and other modes',
      contentNote: 'Modes with their own screen are changed here. Other modes open "All data" at that mode\'s part of the player. Rewards and settlements are not replayed.',
      ownScreens: 'With their own screen', otherModes: 'Other modes (edit in All data)', otherDocs: 'Mode records stored separately',
      findMode: 'Find a mode by name', findOption: 'Filter by name', current: 'In use', stored: 'Has data', notStored: 'No data yet', openData: 'Open in All data', notStoredText: 'There is no data for this mode yet. Playing it in the game creates it. You can also create it from the fields not stored yet, at the bottom of All data.',
      warzone: 'War Zone', warzoneMeta: (tier, f) => `Tier ${tier}` + (f ? ` · fluctuation ${f}` : ''),
      ppc: 'Phantom Pain Cage', ppcMeta: (tier, used, limit) => tier ? `Tier ${tier} · today ${used} / ${limit}` : 'No tier chosen',
      forge: 'Arena Forge personal bests', forgeMeta: n => n ? `${n}` : 'None',
      tier: 'Tier', zone: 'Zone', fluctuation: 'Enemy level fluctuation', point: 'Points', contribute: 'Contribution', auto: 'Auto (weekly layout)',
      zoneActive: 'Active', zoneRegular: 'Regular', zoneSpecial: 'Entropic slot', fluctuationOff: 'Off', fluctuationBase: n => `${n} (tier base)`,
      fluctuationHelp: (max, base) => `0 is off. 1-${max}; ${base} keeps the tier's enemy level.`, fluctuationValue: n => n ? `${n}` : 'Off',
      wzNote: 'Changing the tier or zone clears this week\'s points and progress (as /warzone does in the game). The player sees it after entering again.',
      wzReset: 'Back to the first tier', wzResetBody: 'Sets the first tier again, clears points and progress, zone to auto and fluctuation off.', wzResetOk: 'Reset',
      noTier: 'No tier chosen', tierUnavailable: 'This tier is not available at the current Commandant level. Choose a tier again.',
      ppcTier: n => `Tier ${n}`, ppcTierMeta: (min, max, week) => `Commandant Lv ${min}-${max} · ${week} a week`,
      attempts: 'Attempts used today', attemptsValue: (used, limit) => `${used} / ${limit}`, attemptsHelp: week => `0 means all available. Up to ${week}.`,
      totalScore: 'This week', maxScore: 'Best score', allAvailable: 'All available (0)',
      intensive: 'Intensive Battle', intensiveBoss: 'Boss', intensiveWeakness: 'Weakness', weeklyDefault: 'Weekly default',
      intensiveReset: 'Back to the weekly default', intensiveResetBody: 'The boss and weakness go back to the weekly default.',
      lock: { 'no-tier': 'Opens once a tier is chosen.', 'low-tier': g => `Opens at grade ${g} or higher.`, 'low-score': s => `Opens when this week's total reaches ${s}. The choice is saved.`, open: 'Open.', 'no-grade': 'No Intensive Battle data.' },
      codexReset: 'Clear codex scores', codexResetBody: 'Clears the Current Threats and Ultimate Zone bests and restores the stage scores.', codexOk: 'Clear',
      codexMeta: n => `${n} records`,
      ppcNote: 'Tier and attempts are saved with the same steps as /ppc in the game. Score rewards are not replayed.',
      forgeNote: 'Personal bests per Arena Forge code. Removing one deletes that code\'s record.',
      forgeTime: (time, clears) => `${time} · ${clears} clears`, forgeStage: id => id ? `Stage ${id}` : 'Unknown stage',
      forgeDelete: 'Remove this record', forgeClearAll: 'Remove all personal bests', forgeClearBody: 'Removes the personal best of every code. You can undo it from History.',
      lastClear: 'Last clear', bestPoint: 'Points', shareCode: 'Code', clears: 'Clears',
      noForge: 'No personal bests', noForgeText: 'They appear here after clearing Arena Forge in the game.',
      changed: 'Changed. You can undo it from History.', nothingChanged: 'Nothing changed.',
      modes: {
        dlc_relink: ['Relink (Hyperlink Array)', 'Characters, talents, gear, items, stages and rank'],
        awareness: ['Border Pact', 'Chapter clears and garrisons'], stronghold: ['Norman Revival Plan', 'Stamina, power and stage groups'],
        transfinite: ['Clash Reflection', 'Run in progress and best times'], transfinite_tower: ['Overclock Simulation', 'Chapter progress and rollback'],
        boss_inshot: ['Boss Inshot', 'Tutorial and unlocked bosses'], character_tower: ['Character Tower', 'Per-character tower'],
        trpg: ['Chapter 13 exploration', 'Targets, investigators, buffs'], trpg_maze: ['Chapter 13 maze', 'Maze cards'], trpg_shop_boss: ['Chapter 13 shop and boss', 'Purchases and boss'],
        theatre: ['Theatre', 'Roguelike progress'], theatre3: ['Theatre 3', 'Roguelike progress'], theatre4: ['Theatre 4', 'Roguelike progress'],
        theatre5: ['Theatre 5', 'Roguelike progress'], theatre6: ['Theatre 6', 'Roguelike and PvP progress'], bianca_theatre: ['Bianca Theatre', 'Roguelike progress'],
        cerberus_game: ['Cerberus Game', 'Story points and stages'], maintainer_action: ['Operation Guardians', 'Board and action counts'],
        sky_tower: ['Dreamhouse Tycoon', 'Floors, gold, production'], reform: ['Dreamscape Disequilibrium', 'Progress and rewards'],
        pacman2: ['Munchy Pixels', 'Progress and rewards'], anniversary_preheating: ['Time Trace', 'Read content and rewards'],
        course: ['Course', 'Course progress'], trial: ['Trial', 'Progress'], explore: ['Explore', 'Per-chapter progress'], assign: ['Assign', 'Assignment progress'],
        bfrt: ['Bfrt', 'Progress'], punishaar: ['Punishaar', 'Progress'], fang_kuai: ['Block puzzle', 'Progress'], hit_mouse: ['Whack-a-mole', 'Progress'],
        mine_sweeping: ['Minesweeper', 'Board and rewards'], same_color_game: ['Same color', 'Progress'], lotto: ['Lotto', 'Draws'],
        dye_merge: ['Dye Merge', 'Cleared stages'], version47_envelope: ['4.7 event (envelope)', 'Opened characters'],
        version47_pbr: ['4.7 event (PBR)', 'Stages and shop'], version47_concert_preheating: ['4.7 concert pre-heating', 'Cleared stages'], bounty_challenge: ['Rapid Pursuit', 'Difficulties and best times per monster'],
        guild_war: ['Guild War (personal)', 'Personal action records'], simulated_battlefield: ['War Zone and Pain Cage (raw)', 'Fields without a screen'],
        arena_forge_pbs: ['Arena Forge (raw)', 'Personal best records'],
      },
      errors: {
        'bad-mode-tier': 'That tier is not available at the current Commandant level.', 'no-mode-tier': 'Choose a tier first.',
        'bad-wz-zone': 'That zone is not available for the current tier.', 'bad-ppc-boss': 'That boss is not in this week\'s Intensive Battle.',
        'bad-ppc-weakness': 'That weakness cannot be chosen.', 'forge-missing': 'That record was not found.',
        'p2p-restricted': 'War Zone and Pain Cage overrides are disabled while Online (P2P) mode is active.',
      },
    },
  };
  const S = STRINGS[T.lang] || STRINGS.en;
  Object.assign(T.errors, S.errors);
  const t = (key, ...args) => Object.prototype.hasOwnProperty.call(S, key)
    ? (typeof S[key] === 'function' ? S[key](...args) : S[key]) : A.t(key, ...args);

  // ---- data ----
  const cache = new Map(); // uid -> Promise<{content, modes}>
  function load(uid, fresh) {
    if (fresh || !cache.has(uid)) {
      const p = api('GET', '/player/content?' + new URLSearchParams({ uid }));
      cache.set(uid, p);
      p.catch(() => cache.delete(uid));
    }
    return cache.get(uid);
  }
  A.onForget(uid => { if (uid == null) cache.clear(); else cache.delete(uid); });
  const result = r => (r && r.documents === 0 ? t('nothingChanged') : t('changed'));
  function save(uid, path, body, button) {
    cache.delete(uid);
    return A.writePlayer(uid, path, body, button, result);
  }
  const modeName = key => (S.modes[key] || [key])[0];
  const modeMeta = key => (S.modes[key] || [null, null])[1];
  A.contentModeName = modeName; // the mode screens (events.js) title themselves with these names
  const duration = ms => {
    const s = Math.floor(ms / 1000), m = Math.floor(s / 60);
    return `${m}:${String(s % 60).padStart(2, '0')}.${String(ms % 1000).padStart(3, '0')}`;
  };

  /** A list to pick one option from; picking saves at once. */
  function pickSheet({ title, sub, options, current, onPick }) {
    const holder = el('div');
    let query = '';
    const draw = () => {
      const shown = options.filter(o => !query || String(o.value) === query || o.label.toLowerCase().includes(query.toLowerCase())
        || (o.meta || '').toLowerCase().includes(query.toLowerCase()));
      holder.fill(shown.length ? list(shown.map(o => row({
        title: o.label, meta: o.meta, cls: o.value === current ? 'selected' : '',
        end: o.value === current ? el('span', { class: 'tag brand' }, t('current')) : o.tag ? el('span', { class: 'tag' }, o.tag) : null,
        label: o.value === current ? `${o.label} (${t('current')})` : null,
        onclick: async () => { if (o.value === current) { await s.close(); return; } if (await onPick(o.value) !== undefined) s.close(); },
      }))) : empty(t('noMatch')));
    };
    const search = options.length > 8 ? A.searchField(t('findOption'), q => { query = q; draw(); }) : null;
    const s = sheet({ title, sub, full: options.length > 8, body: [search ? el('div', { class: 'searchbar' }, search.node) : null, holder] });
    draw();
    return s;
  }

  function numberSheet({ title, value, min, max, help, presets, onSave }) {
    const st = A.stepper(value, { min, max, label: title });
    const ok = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const s = sheet({ title, body: el('div', { class: 'form' },
      el('label', { class: 'field' }, el('span', {}, title), st.node, help ? el('small', {}, help) : null),
      presets && presets.length ? el('div', { class: 'chips' }, presets.map(p =>
        el('button', { class: 'chip', type: 'button', onclick: () => st.set(p.value) }, p.label))) : null),
      footer: [ok] });
    ok.addEventListener('click', async () => {
      if (st.read() === value) { await s.close(); return; }
      if (await onSave(st.read(), ok) !== undefined) s.close();
    });
  }

  // ---- the modes screen ----
  A.route('/p/:uid/content', async ({ uid }, seq) => {
    A.screen(seq, { title: t('content'), back: `/p/${uid}`, body: skeleton(8) });
    const [p, data] = await Promise.all([A.player(uid), load(uid, true)]);
    const c = data.content;
    const go = sub => () => A.go(`/p/${uid}/content/${sub}`);
    const ppcTier = c.ppc.levelType ? String(c.ppc.levelType) : null;
    const own = [
      { key: 'warzone', node: row({ lead: 'flag', title: t('warzone'), meta: t('warzoneMeta', c.warzone.tierName || '—', c.warzone.fluctuation), chevron: true, onclick: go('warzone') }) },
      { key: 'ppc', node: row({ lead: 'bolt', title: t('ppc'), meta: t('ppcMeta', ppcTier, fmt(c.ppc.attemptsUsed), fmt(c.ppc.attemptsLimit)), chevron: true, onclick: go('ppc') }) },
      { key: 'forge', node: row({ lead: 'star', title: t('forge'), meta: t('forgeMeta', c.forge.length), chevron: true, onclick: go('forge') }) },
    ];
    const link = m => () => A.go(`/p/${uid}/data/${encodeURIComponent(JSON.stringify([m.collection, m.docId]))}/${encodeURIComponent(JSON.stringify(m.stored && m.field ? [m.field] : []))}`);
    // Modes another file gives a screen of its own (A.modeScreens: mode key -> sub path) open that screen, not All data.
    const screenOf = m => (A.modeScreens || {})[m.key];
    data.modes.filter(m => m.field && screenOf(m)).forEach(m => own.push({ key: m.key, name: modeName(m.key), node: row({
      lead: 'flag', title: modeName(m.key), meta: modeMeta(m.key), chevron: true, onclick: go(screenOf(m)) }) }));
    const fieldModes = data.modes.filter(m => m.field && !screenOf(m));
    const docModes = data.modes.filter(m => !m.field);
    const docName = m => (T.tree && T.tree.collections && T.tree.collections[m.collection]) || m.collection;
    const holder = el('div');
    function draw(q) {
      const ql = (q || '').toLowerCase();
      const hit = (...texts) => !ql || texts.some(x => (x || '').toLowerCase().includes(ql));
      // Modes with a screen of their own (events.js) join War Zone and the others; played modes come first.
      const played = (a, b) => Number(b.stored) - Number(a.stored);
      const screens = fieldModes.filter(m => m.screen && hit(modeName(m.key), modeMeta(m.key), m.key)).sort(played);
      const ownShown = own.filter(o => hit(o.name || t(o.key), o.key)).map(o => o.node).concat(screens.map(m => row({
        lead: 'flag', title: modeName(m.key), meta: modeMeta(m.key), chevron: true,
        end: el('span', { class: 'tag' + (m.stored ? ' good' : '') }, m.stored ? t('stored') : t('notStored')),
        onclick: () => A.go(`/p/${uid}/content/m/${m.key}`) })));
      // Played modes first; those without data stay findable but quiet.
      const sorted = fieldModes.filter(m => !m.screen && hit(modeName(m.key), modeMeta(m.key), m.key)).sort(played);
      const docsShown = docModes.filter(m => hit(docName(m), m.collection));
      holder.fill(
        ownShown.length ? section(t('ownScreens'), list(ownShown)) : null,
        sorted.length ? section(t('otherModes'), list(sorted.map(m => row({
          lead: 'braces', title: modeName(m.key), meta: modeMeta(m.key), chevron: true,
          end: el('span', { class: 'tag' + (m.stored ? ' good' : '') }, m.stored ? t('stored') : t('notStored')),
          label: `${modeName(m.key)} · ${t('openData')}`, onclick: m.stored ? link(m) : () => notStoredSheet(m, link(m)),
        })))) : null,
        docsShown.length ? section(t('otherDocs'), list(docsShown.map(m => row({ lead: 'database', title: docName(m), meta: t('openData'), chevron: true, onclick: link(m) })))) : null,
        !ownShown.length && !sorted.length && !docsShown.length ? empty(t('noMatch')) : null);
    }
    const search = A.searchField(t('findMode'), draw);
    draw('');
    A.screen(seq, { title: t('content'), subtitle: p.profile.name, back: `/p/${uid}`,
      body: [el('div', { class: 'searchbar' }, search.node), el('p', { class: 'note' }, t('contentNote')), holder] });
  });

  /** A mode the player has no data for yet: say so before opening the whole document. */
  function notStoredSheet(m, open) {
    const go = el('button', { class: 'btn', type: 'button' }, icon('braces'), t('openData'));
    const s = sheet({ title: modeName(m.key), sub: modeMeta(m.key), body: el('div', { class: 'form' }, el('p', {}, t('notStoredText'))), footer: [go] });
    go.addEventListener('click', async () => { await s.close(); open(); });
  }

  // ---- War Zone ----
  A.route('/p/:uid/content/warzone', async ({ uid }, seq) => {
    const back = `/p/${uid}/content`;
    A.screen(seq, { title: t('warzone'), back, body: skeleton(5) });
    const [p, data] = await Promise.all([A.player(uid), load(uid)]);
    const w = data.content.warzone;
    const zone = w.zones.find(z => z.areaId === w.zoneOverride);
    const zoneMeta = z => [z.elements.join(' + '), z.type, z.regular ? t('zoneRegular') : t('zoneSpecial')].filter(Boolean).join(' · ');
    A.screen(seq, {
      title: t('warzone'), subtitle: p.profile.name, back,
      menu: [{ icon: 'undo', label: t('wzReset'), meta: t('wzResetBody'), danger: true, run: async () => {
        if (await confirm({ title: t('wzReset'), body: t('wzResetBody'), ok: t('wzResetOk'), danger: true })) save(uid, '/player/warzone/reset', {});
      } }],
      body: [
        el('div', { class: 'hero' }, el('h2', {}, w.tierName || t('noTier')),
          el('div', { class: 'facts' },
            el('span', {}, t('point'), ' ', el('b', {}, fmt(w.point))),
            el('span', {}, t('contribute'), ' ', el('b', {}, fmt(w.contributeScore))))),
        !w.tierAvailable ? el('p', { class: 'note' }, t('tierUnavailable')) : null,
        el('p', { class: 'note' }, t('wzNote')),
        section(null, list([
          row({ lead: 'flag', title: t('tier'), meta: w.tierName || t('noTier'), chevron: true, onclick: () => pickSheet({
            title: t('tier'), current: w.tierId, options: w.tiers.map(x => ({ value: x.id, label: x.name, meta: `ID ${x.id}` })),
            onPick: id => save(uid, '/player/warzone/tier', { id }) }) }),
          row({ lead: 'sparkle', title: t('zone'), meta: zone ? `${zone.name} · ${zoneMeta(zone)}` : t('auto'), chevron: true,
            onclick: !w.tierAvailable ? () => A.toast(t('tierUnavailable'), { bad: true }) : () => pickSheet({
              title: t('zone'), sub: w.tierName, current: w.zoneOverride,
              options: [{ value: 0, label: t('auto'), meta: w.zones.filter(z => z.active).map(z => z.name).join(T.listSep || ', ') || null }]
                .concat(w.zones.map(z => ({ value: z.areaId, label: z.name, meta: zoneMeta(z) + ` · ID ${z.areaId}`, tag: z.active ? t('zoneActive') : null }))),
              onPick: id => save(uid, '/player/warzone/zone', { id }) }) }),
          row({ lead: 'bolt', title: t('fluctuation'), meta: t('fluctuationValue', w.fluctuation), chevron: true, onclick: () => numberSheet({
            title: t('fluctuation'), value: w.fluctuation, min: 0, max: w.maxFluctuation, help: t('fluctuationHelp', fmt(w.maxFluctuation), fmt(w.baselineFluctuation)),
            presets: [{ value: 0, label: t('fluctuationOff') }, { value: w.baselineFluctuation, label: t('fluctuationBase', fmt(w.baselineFluctuation)) },
              { value: w.baselineFluctuation * 2, label: '×2' }, { value: w.maxFluctuation, label: '×10' }],
            onSave: (level, button) => save(uid, '/player/warzone/fluctuation', { level }, button) }) }),
        ])),
      ],
    });
  });

  // ---- Phantom Pain Cage ----
  A.route('/p/:uid/content/ppc', async ({ uid }, seq) => {
    const back = `/p/${uid}/content`;
    A.screen(seq, { title: t('ppc'), back, body: skeleton(7) });
    const [p, data] = await Promise.all([A.player(uid), load(uid)]);
    const c = data.content.ppc;
    const lockText = typeof S.lock[c.intensiveLock] === 'function'
      ? S.lock[c.intensiveLock](c.intensiveLock === 'low-score' ? fmt(c.intensiveNeedScore) : c.intensiveNeedGrade)
      : S.lock[c.intensiveLock] || '';
    const boss = c.bosses.find(b => b.id === c.selectedBoss);
    const weak = c.weaknesses.find(w => w.id === c.selectedWeakness);
    const hasTier = c.levelType > 0;
    const needTier = () => A.toast(t('noTier'), { bad: true });
    A.screen(seq, {
      title: t('ppc'), subtitle: p.profile.name, back,
      menu: [
        { icon: 'trash', label: t('codexReset'), meta: t('codexMeta', fmt(c.codexRecords)), danger: true, run: async () => {
          if (await confirm({ title: t('codexReset'), body: t('codexResetBody'), ok: t('codexOk'), danger: true })) save(uid, '/player/ppc/codex/reset', {});
        } },
        { icon: 'undo', label: t('intensiveReset'), meta: t('intensiveResetBody'), run: () => save(uid, '/player/ppc/intensive/reset', {}) },
      ],
      body: [
        el('div', { class: 'hero' }, el('h2', {}, hasTier ? t('ppcTier', c.levelType) : t('noTier')),
          el('div', { class: 'facts' },
            el('span', {}, t('totalScore'), ' ', el('b', {}, fmt(c.totalScore))),
            el('span', {}, t('maxScore'), ' ', el('b', {}, fmt(c.maxScore))))),
        el('p', { class: 'note' }, t('ppcNote')),
        section(null, list([
          row({ lead: 'flag', title: t('tier'), meta: (() => { const x = c.tiers.find(y => y.levelType === c.levelType); return x ? `${t('ppcTier', x.levelType)} · ${t('ppcTierMeta', x.minLevel, x.maxLevel, x.weekChallengeCount)}` : hasTier ? t('ppcTier', c.levelType) : t('noTier'); })(), chevron: true, onclick: () => pickSheet({
            title: t('tier'), current: c.levelType,
            options: c.tiers.map(x => ({ value: x.levelType, label: t('ppcTier', x.levelType), meta: t('ppcTierMeta', x.minLevel, x.maxLevel, x.weekChallengeCount) })),
            onPick: id => save(uid, '/player/ppc/tier', { id }) }) }),
          row({ lead: 'history', title: t('attempts'), meta: hasTier ? t('attemptsValue', fmt(c.attemptsUsed), fmt(c.attemptsLimit)) : t('noTier'), chevron: true,
            onclick: !hasTier ? needTier : () => numberSheet({
              title: t('attempts'), value: c.attemptsUsed, min: 0, max: c.weekChallengeCount, help: t('attemptsHelp', fmt(c.weekChallengeCount)),
              presets: [{ value: 0, label: t('allAvailable') }],
              onSave: (count, button) => save(uid, '/player/ppc/attempts', { count }, button) }) }),
        ])),
        section(t('intensive'), el('p', { class: 'note' }, lockText), list([
          row({ lead: 'person', title: t('intensiveBoss'), meta: boss ? boss.name : t('weeklyDefault'), chevron: true,
            onclick: !c.bosses.length ? null : () => pickSheet({ title: t('intensiveBoss'), current: c.selectedBoss,
              options: c.bosses.map(b => ({ value: b.id, label: b.name, meta: `ID ${b.id}` })),
              onPick: id => save(uid, '/player/ppc/intensive/boss', { id }) }) }),
          row({ lead: 'alert', title: t('intensiveWeakness'), meta: weak ? weak.name : t('weeklyDefault'), chevron: true,
            onclick: !c.weaknesses.length ? null : () => pickSheet({ title: t('intensiveWeakness'), current: c.selectedWeakness,
              options: c.weaknesses.map(w => ({ value: w.id, label: w.name, meta: `ID ${w.id}` })),
              onPick: id => save(uid, '/player/ppc/intensive/weakness', { id }) }) }),
        ])),
      ],
    });
  });

  // ---- Arena Forge personal bests ----
  A.route('/p/:uid/content/forge', async ({ uid }, seq) => {
    const back = `/p/${uid}/content`;
    A.screen(seq, { title: t('forge'), back, body: skeleton(4) });
    const [p, data] = await Promise.all([A.player(uid), load(uid)]);
    const records = data.content.forge;
    A.screen(seq, {
      title: t('forge'), subtitle: p.profile.name, back,
      menu: records.length ? [{ icon: 'trash', label: t('forgeClearAll'), danger: true, run: async () => {
        if (await confirm({ title: t('forgeClearAll'), body: t('forgeClearBody'), ok: t('delete'), danger: true })) save(uid, '/player/forge/remove', { all: true });
      } }] : null,
      body: records.length ? [el('p', { class: 'note' }, t('forgeNote')), list(records.map(r => row({
        lead: 'star', title: t('forgeStage', r.stageId), meta: t('forgeTime', duration(r.bestTimeMs), fmt(r.clears)), chevron: true,
        onclick: () => forgeSheet(uid, r),
      })))] : empty(t('noForge'), t('noForgeText')),
    });
  });

  function forgeSheet(uid, r) {
    const del = el('button', { class: 'btn danger', type: 'button' }, icon('trash'), t('forgeDelete'));
    const s = sheet({ title: t('forgeStage', r.stageId), sub: t('forgeTime', duration(r.bestTimeMs), fmt(r.clears)), body: el('div', { class: 'form' },
      list([
        row({ title: t('bestPoint'), end: el('span', { class: 'value' }, fmt(r.bestPoint)) }),
        row({ title: t('clears'), end: el('span', { class: 'value' }, fmt(r.clears)) }),
        row({ title: t('lastClear'), end: el('span', { class: 'value' }, r.lastClearUnix ? unixTime(r.lastClearUnix) : '—') }),
        row({ title: t('shareCode'), meta: el('span', { class: 'mono' }, r.code) }),
      ])),
      footer: [del] });
    del.addEventListener('click', async () => {
      if (await save(uid, '/player/forge/remove', { code: r.code }, del) !== undefined) s.close();
    });
  }

  // ---- the hub entry: the last row of 進み具合・見た目 ----
  A.hubAdd({ slot: 'progress', order: 10, rows: (uid, p) => (!p.hasInventory || !p.hasCharacters) ? null
    : [row({ lead: 'flag', title: t('content'), meta: t('contentMeta'), chevron: true, onclick: () => A.go(`/p/${uid}/content`) })] });
  A.searchAdd([['content', t('content'), 'flag']]);
})();
