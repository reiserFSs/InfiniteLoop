'use strict';
// Border Pact, Norman Revival Plan, Clash Reflection, Overclock Simulation and Boss Inshot: one screen each, opened from
// the game modes list (content.js). Steps the game has a request for run that request on the server, so the game's own
// rules decide; rewards, settlements and rankings are never replayed from here.
(() => {
  const A = window.App;
  const T = A.T;
  const { el, icon, api, row, list, section, empty, skeleton, fmt, sheet, confirm } = A;

  const STRINGS = {
    ja: {
      changed: '変更しました。変更履歴から元に戻せます。', nothingChanged: '変更はありませんでした。',
      // Border Pact
      bp: '境界の契約', bpNote: 'クリアや駐屯の変更は、ゲームでクリアしたときと同じ形で保存します。章の報酬は出ません。編成はゲームの中で組んでください。',
      bpCleared: (n, all) => `クリア済み ${n} / ${all} 章`, bpGarrisoned: n => `駐屯 ${n} 人`,
      bpClearAll: 'すべての章をクリア済みにする', bpClearAllBody: 'まだクリアしていない章をすべてクリア済みにします。進行中の挑戦は消えます。駐屯はそのままです。', bpClearAllOk: 'クリア済みにする',
      chapterNo: (no, name) => `${no}. ${name}`,
      chapterMeta: (c) => c.cleared ? `クリア ${c.clears} 回 · ${c.garrisonName ? '駐屯 ' + c.garrisonName : '駐屯なし'}`
        : `未クリア · ステージ ${c.stages.filter(s => s.done).length} / ${c.stages.length}`,
      notCleared: '未クリア', clearChapter: 'クリア済みにする', clearChapterHelp: 'クリアした章にだけキャラを駐屯できます。',
      garrison: '駐屯するキャラ', garrisonNone: 'なし', garrisonHelp: '章の条件に合うキャラだけ駐屯できます（ゲームの判定のとおり）。1 人は 1 章にしか駐屯できません。',
      stagesInRun: '進行中の挑戦', stageN: n => `ステージ ${n}`, stageDone: 'クリア', stageOpen: '未クリア', resetStage: 'このステージを未クリアに戻す',
      resetChapter: '未クリアに戻す', resetChapterBody: 'この章のクリア回数、進行中の挑戦、編成、駐屯を消して、まだ遊んでいない状態に戻します。',
      resetOk: '戻す', guards: 'このキャラは別の章に駐屯しています',
      // Norman
      norman: 'ノーマン復興計画', normanNote: '体力と電力はこの期間に増える上限までです。グループやステージのリセットは、ゲームのリセットと同じ手順で行います。日ごとの精算や採掘、報酬はやり直されません。',
      normanNotStarted: 'まだ始まっていません', normanNotStartedText: 'ゲームでノーマン復興計画に入ると、ここで変えられるようになります。',
      day: n => `${n} 日目`, endurance: '体力', power: '電力', minerals: '鉱石', mineralsValue: (left, total) => `残り ${left} · 合計 ${total}`,
      limitHelp: max => `0〜${max}。この期間に増える分までです。`,
      groups: 'ステージグループ', groupMeta: (done, all) => `${done} / ${all} クリア`,
      finishedStages: 'クリアしたステージ', noFinished: 'クリアしたステージはありません。',
      resetGroup: 'グループをリセット', resetGroupBody: 'このグループでクリアしたステージをすべて未クリアに戻します。',
      stageId: id => `ステージ ${id}`, resetThis: '未クリアに戻す',
      // Clash Reflection
      clash: 'Clash Reflection', clashNote: '挑戦を終えるとき、ゲームで途中であきらめたときと同じく、そこまでのスコアが入ります。スコア報酬の受け取りや精算はやり直されません。',
      clashNone: '記録がありません', clashNoneText: 'ゲームで遊ぶと、ここで変えられるようになります。',
      clashClosed: '今は開催されていません。挑戦を終えることはできません（ゲームも受け付けません）。',
      region: '地区', circle: n => `第 ${n} 期`, currentRun: '進行中の挑戦', noRun: '進行中の挑戦はありません',
      runMeta: (p, f) => `進行 ${p} / ${f}`, endRun: 'この挑戦を終える', endRunBody: '進行中の挑戦を終えます。そこまでのスコアはゲームと同じく入ります。',
      endRunOk: '終える', bestTimes: '最短クリア時間', noBest: '記録はありません', seconds: s => `${s} 秒`,
      removeBest: 'この記録を消す', maxProgress: '最高到達', rewardsTaken: n => `スコア報酬 ${n} 件受け取り済み`,
      // Overclock Simulation
      oc: 'Overclock Simulation', ocNote: '巻き戻しと記録の消去は、ゲームの操作と同じ手順で行います。ランキングや報酬はやり直されません。',
      ocClosed: '今は開催されていないため、ゲームはこれらの操作を受け付けません。',
      ocChapterMeta: (c) => (c.inRun ? `挑戦中 ${c.runProgress} / ${c.floors} 階` : '挑戦していません')
        + (c.bestOrder ? ` · 最高 ${c.bestOrder} 階` : ''),
      bestOrder: '最高到達', bestTime: '最高記録の時間', run: '挑戦中', notInRun: 'なし', floors: n => `${n} 階`,
      rollback: '巻き戻す', rollbackHelp: n => `巻き戻し地点（${n} 階）まで戻ります。`, rollbackNo: '巻き戻せるのは、巻き戻し地点より先に進んだ挑戦だけです。',
      clearRecord: '前回の記録を消す', clearRecordHelp: n => `前回の挑戦の記録（${n} 階分）を消します。`, clearRecordNo: '消せる前回の記録はありません。',
      noChapters: '章がありません', noChaptersText: '開催中の期間がなく、記録もありません。',
      // Boss Inshot
      inshot: 'Boss Inshot', inshotNote: 'チュートリアルの通過だけを変えられます。スコアやランキングは「すべてのデータ」で見られますが、ランキングは作り直されません。',
      inshotNone: '記録がありません', inshotNoneText: 'ゲームで遊ぶと、ここで変えられるようになります。',
      teach: 'チュートリアルを通過した', teachHelp: '通過すると、キャラと天賦が使えるようになります（ゲームでの初回クリアと同じ）。',
      passed: n => `クリアしたステージ ${n}`, characters: n => `キャラ ${n} 人`, towers: n => `塔 ${n}`,
      bosses: '解放したボス', noBosses: 'まだありません', difficulties: d => d.length ? `難易度 ${d.join('・')}` : '難易度なし',
      current: '選択中', findOption: '名前で絞り込む',
      errors: {
        'bad-chapter': 'その章はありません。', 'not-cleared': '先にこの章をクリア済みにしてください。駐屯できるのはクリアした章だけです。',
        'garrison-taken': 'このキャラは別の章に駐屯しています。先にそちらを外してください。',
        'mode-not-started': 'このモードはまだ始まっていません。', 'mode-closed': '今は開催されていないため、ゲームが受け付けません。',
        'no-run': '進行中の挑戦はありません。', unchanged: '変更はありませんでした。', 'bad-field': '変えられない項目です。',
      },
    },
    en: {
      changed: 'Changed. You can undo it from History.', nothingChanged: 'Nothing changed.',
      bp: 'Border Pact', bpNote: 'Clears and garrisons are saved the way a clear in the game leaves them. Chapter rewards are not given. Build teams in the game.',
      bpCleared: (n, all) => `${n} of ${all} chapters cleared`, bpGarrisoned: n => `${n} garrisoned`,
      bpClearAll: 'Mark every chapter cleared', bpClearAllBody: 'Marks every chapter not yet cleared as cleared. Runs in progress are dropped. Garrisons stay.', bpClearAllOk: 'Mark cleared',
      chapterNo: (no, name) => `${no}. ${name}`,
      chapterMeta: (c) => c.cleared ? `Cleared ${c.clears}× · ${c.garrisonName ? 'Garrison ' + c.garrisonName : 'No garrison'}`
        : `Not cleared · Stages ${c.stages.filter(s => s.done).length} / ${c.stages.length}`,
      notCleared: 'Not cleared', clearChapter: 'Mark cleared', clearChapterHelp: 'Only a cleared chapter takes a garrison.',
      garrison: 'Garrisoned character', garrisonNone: 'None', garrisonHelp: "Only a character that meets the chapter's conditions can guard it (the game decides). A character guards one chapter at most.",
      stagesInRun: 'Run in progress', stageN: n => `Stage ${n}`, stageDone: 'Cleared', stageOpen: 'Not cleared', resetStage: 'Mark this stage not cleared',
      resetChapter: 'Reset to not cleared', resetChapterBody: "Removes this chapter's clears, run in progress, teams and garrison, as if never played.",
      resetOk: 'Reset', guards: 'Guards another chapter',
      norman: 'Norman Revival Plan', normanNote: 'Stamina and power go up to what this cycle can give. Group and stage resets run the same steps as the game. Daily settlement, mining and rewards are not replayed.',
      normanNotStarted: 'Not started yet', normanNotStartedText: 'Once the player enters Norman Revival Plan in the game, it can be changed here.',
      day: n => `Day ${n}`, endurance: 'Stamina', power: 'Power', minerals: 'Ore', mineralsValue: (left, total) => `${left} left · ${total} total`,
      limitHelp: max => `0–${max}: up to what this cycle can give.`,
      groups: 'Stage groups', groupMeta: (done, all) => `${done} / ${all} cleared`,
      finishedStages: 'Cleared stages', noFinished: 'No stage is cleared.',
      resetGroup: 'Reset group', resetGroupBody: 'Marks every cleared stage of this group not cleared.',
      stageId: id => `Stage ${id}`, resetThis: 'Mark not cleared',
      clash: 'Clash Reflection', clashNote: 'Ending a run pays the score reached so far, as giving up in the game does. Score rewards and settlements are not replayed.',
      clashNone: 'No data yet', clashNoneText: 'Once the player plays it, it can be changed here.',
      clashClosed: 'It is not running now, so a run cannot be ended (the game would refuse).',
      region: 'Region', circle: n => `Cycle ${n}`, currentRun: 'Run in progress', noRun: 'No run in progress',
      runMeta: (p, f) => `Progress ${p} / ${f}`, endRun: 'End this run', endRunBody: 'Ends the run in progress. The score reached so far is paid, as in the game.',
      endRunOk: 'End run', bestTimes: 'Best clear times', noBest: 'No records', seconds: s => `${s} s`,
      removeBest: 'Remove this record', maxProgress: 'Furthest reached', rewardsTaken: n => `${n} score rewards claimed`,
      oc: 'Overclock Simulation', ocNote: 'Rolling back and clearing a record run the same steps as the game. Rankings and rewards are not replayed.',
      ocClosed: 'It is not running now, so the game would refuse these steps.',
      ocChapterMeta: (c) => (c.inRun ? `In a run · floor ${c.runProgress} / ${c.floors}` : 'Not in a run') + (c.bestOrder ? ` · best floor ${c.bestOrder}` : ''),
      bestOrder: 'Best floor', bestTime: 'Time of the best run', run: 'Run', notInRun: 'None', floors: n => `${n} floors`,
      rollback: 'Roll back', rollbackHelp: n => `Back to the rollback point (floor ${n}).`, rollbackNo: 'Only a run past its rollback point can be rolled back.',
      clearRecord: 'Clear the last record', clearRecordHelp: n => `Clears the last run's record (${n} floors).`, clearRecordNo: 'There is no last record to clear.',
      noChapters: 'No chapters', noChaptersText: 'No period is running and there is no record.',
      inshot: 'Boss Inshot', inshotNote: 'Only the tutorial pass can be changed here. Scores and rankings show in All data, but rankings are not rebuilt.',
      inshotNone: 'No data yet', inshotNoneText: 'Once the player plays it, it can be changed here.',
      teach: 'Tutorial passed', teachHelp: 'Passing it opens characters and talents (as the first clear in the game does).',
      passed: n => `${n} stages cleared`, characters: n => `${n} characters`, towers: n => `${n} towers`,
      bosses: 'Unlocked bosses', noBosses: 'None yet', difficulties: d => d.length ? `Difficulty ${d.join(', ')}` : 'No difficulty',
      current: 'Chosen', findOption: 'Filter by name',
      errors: {
        'bad-chapter': 'That chapter does not exist.', 'not-cleared': 'Mark this chapter cleared first; only a cleared chapter takes a garrison.',
        'garrison-taken': 'This character guards another chapter. Remove it there first.',
        'mode-not-started': 'This mode has not started yet.', 'mode-closed': 'It is not running now, so the game refuses this.',
        'no-run': 'There is no run in progress.', unchanged: 'Nothing changed.', 'bad-field': 'That cannot be changed.',
      },
    },
  };
  const S = STRINGS[T.lang] || STRINGS.en;
  // Codes the page already words are kept; these only fill in the ones it lacks.
  for (const [code, text] of Object.entries(S.errors)) if (!(code in T.errors)) T.errors[code] = text;
  const t = (key, ...args) => Object.prototype.hasOwnProperty.call(S, key)
    ? (typeof S[key] === 'function' ? S[key](...args) : S[key]) : A.t(key, ...args);

  // ---- data ----
  const cache = new Map(); // uid -> Promise<{modes}>
  function load(uid, fresh) {
    if (fresh || !cache.has(uid)) {
      const p = api('GET', '/player/modes?' + new URLSearchParams({ uid }));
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
  /** Runs a write from a sheet's button and closes the sheet when it went through. */
  async function act(s, uid, path, body, button) {
    if (await save(uid, path, body, button) !== undefined) s.close();
  }
  const value = text => el('span', { class: 'value' }, text);
  const hero = (title, ...facts) => el('div', { class: 'hero' }, el('h2', {}, title),
    facts.length ? el('div', { class: 'facts' }, facts.filter(Boolean).map(f => el('span', {}, f))) : null);

  /** A number sheet: a stepper and one save button. */
  function numberSheet({ title, current, max, help, onSave }) {
    const st = A.stepper(current, { min: 0, max, label: title });
    const ok = el('button', { class: 'btn primary', type: 'button' }, A.t('save'));
    const s = sheet({ title, body: el('div', { class: 'form' }, el('label', { class: 'field' }, el('span', {}, title), st.node, help ? el('small', {}, help) : null)),
      footer: [ok] });
    ok.addEventListener('click', async () => {
      if (st.read() === current) { await s.close(); return; }
      if (await onSave(st.read(), ok) !== undefined) s.close();
    });
  }

  /** A list to pick from; picking saves at once. */
  function pickSheet({ title, sub, options, current, help, onPick }) {
    const holder = el('div');
    let query = '';
    const draw = () => {
      const q = query.toLowerCase();
      const shown = options.filter(o => !q || o.label.toLowerCase().includes(q) || String(o.value) === query);
      holder.fill(shown.length ? list(shown.map(o => row({
        title: o.label, meta: o.meta, cls: o.value === current ? 'selected' : '',
        end: o.value === current ? el('span', { class: 'tag brand' }, t('current')) : null,
        onclick: async () => { if (o.value === current) { await s.close(); return; } if (await onPick(o.value) !== undefined) s.close(); },
      }))) : empty(A.t('noMatch')));
    };
    const search = options.length > 8 ? A.searchField(t('findOption'), v => { query = v; draw(); }) : null;
    const s = sheet({ title, sub, full: options.length > 8,
      body: [search ? el('div', { class: 'searchbar' }, search.node) : null, help ? el('p', { class: 'note' }, help) : null, holder] });
    draw();
    return s;
  }

  const back = uid => `/p/${uid}/content`;
  async function screenData(uid, seq, title) {
    A.screen(seq, { title, back: back(uid), body: skeleton(6) });
    const [p, data] = await Promise.all([A.player(uid), load(uid)]);
    return { p, m: data.modes };
  }

  // ---- Border Pact ----
  A.route('/p/:uid/content/awareness', async ({ uid }, seq) => {
    const { p, m } = await screenData(uid, seq, t('bp'));
    const a = m.awareness;
    const cleared = a.chapters.filter(c => c.cleared).length;
    const garrisoned = a.chapters.filter(c => c.garrison).length;
    A.screen(seq, {
      title: t('bp'), subtitle: p.profile.name, back: back(uid),
      menu: [{ icon: 'flag', label: t('bpClearAll'), meta: t('bpClearAllBody'), run: () => A.openBulk(uid, 'awareness.clear', `/p/${uid}/content/awareness`) }],
      body: [
        hero(t('bpCleared', fmt(cleared), fmt(a.chapters.length)), t('bpGarrisoned', fmt(garrisoned))),
        el('p', { class: 'note' }, t('bpNote')),
        a.chapters.length ? list(a.chapters.map(c => row({
          lead: c.cleared ? 'checked' : 'circle', title: t('chapterNo', c.no, c.name), meta: t('chapterMeta', c), chevron: true,
          onclick: () => chapterSheet(uid, a, c),
        }))) : empty(t('noChapters')),
      ],
    });
  });

  function chapterSheet(uid, a, c) {
    const rows = [];
    let s;
    if (!c.cleared) {
      const clear = el('button', { class: 'btn primary', type: 'button' }, icon('flag'), t('clearChapter'));
      clear.addEventListener('click', () => act(s, uid, '/player/awareness/clear', { chapter: c.id }, clear));
      rows.push(el('div', { class: 'form' }, el('p', { class: 'note' }, t('clearChapterHelp')), clear));
    } else {
      rows.push(list([row({ lead: 'person', title: t('garrison'), meta: c.garrisonName || t('garrisonNone'), chevron: true, onclick: () => {
        const elsewhere = new Map(a.chapters.filter(x => x.garrison && x.id !== c.id).map(x => [x.garrison, x]));
        pickSheet({
          title: t('garrison'), sub: t('chapterNo', c.no, c.name), current: c.garrison || 0, help: t('garrisonHelp'),
          options: [{ value: 0, label: t('garrisonNone') }].concat(a.characters.map(ch => ({ value: ch.id, label: ch.name,
            meta: elsewhere.has(ch.id) ? `${t('guards')}（${t('chapterNo', elsewhere.get(ch.id).no, elsewhere.get(ch.id).name)}）` : `ID ${ch.id}` }))),
          onPick: async id => { const r = await save(uid, '/player/awareness/garrison', { chapter: c.id, character: id }); if (r !== undefined) s.close(); return r; },
        });
      } })]));
    }
    const done = c.stages.filter(st => st.done);
    if (c.stages.length) {
      rows.push(section(t('stagesInRun'), list(c.stages.map((st, i) => row({
        lead: st.done ? 'checked' : 'circle', title: t('stageN', i + 1), meta: `${st.done ? t('stageDone') : t('stageOpen')} · ID ${st.id}`,
        end: st.done ? el('button', { class: 'btn text', type: 'button', 'aria-label': `${t('resetStage')} (${t('stageN', i + 1)})`,
          onclick: ev => act(s, uid, '/player/awareness/stage/reset', { chapter: c.id, stage: st.id }, ev.currentTarget) }, t('resetThis')) : null,
      })))));
    }
    const reset = el('button', { class: 'btn danger', type: 'button' }, icon('undo'), t('resetChapter'));
    reset.addEventListener('click', async () => {
      if (await confirm({ title: t('resetChapter'), body: t('resetChapterBody'), ok: t('resetOk'), danger: true }))
        act(s, uid, '/player/awareness/reset', { chapter: c.id }, reset);
    });
    s = sheet({ title: t('chapterNo', c.no, c.name), sub: t('chapterMeta', c), body: rows,
      footer: c.cleared || done.length ? [reset] : null });
  }

  // ---- Norman Revival Plan ----
  A.route('/p/:uid/content/norman', async ({ uid }, seq) => {
    const { p, m } = await screenData(uid, seq, t('norman'));
    const n = m.stronghold;
    if (!n.started) {
      A.screen(seq, { title: t('norman'), subtitle: p.profile.name, back: back(uid), body: empty(t('normanNotStarted'), t('normanNotStartedText')) });
      return;
    }
    A.screen(seq, {
      title: t('norman'), subtitle: p.profile.name, back: back(uid),
      body: [
        hero(n.levelName || `#${n.levelId}`, t('day', fmt(n.curDay))),
        el('p', { class: 'note' }, t('normanNote')),
        section(null, list([
          row({ lead: 'bolt', title: t('endurance'), end: value(`${fmt(n.endurance)} / ${fmt(n.enduranceMax)}`), chevron: true, onclick: () => numberSheet({
            title: t('endurance'), current: n.endurance, max: n.enduranceMax, help: t('limitHelp', fmt(n.enduranceMax)),
            onSave: (v, b) => save(uid, '/player/stronghold/set', { field: 'endurance', value: v }, b) }) }),
          row({ lead: 'sparkle', title: t('power'), end: value(`${fmt(n.electric)} / ${fmt(n.electricMax)}`), chevron: true, onclick: () => numberSheet({
            title: t('power'), current: n.electric, max: n.electricMax, help: t('limitHelp', fmt(n.electricMax)),
            onSave: (v, b) => save(uid, '/player/stronghold/set', { field: 'power', value: v }, b) }) }),
          row({ lead: 'database', title: t('minerals'), meta: t('mineralsValue', fmt(n.mineralLeft), fmt(n.totalMineral)) }),
        ])),
        section(t('groups'), n.groups.length ? list(n.groups.map(g => row({
          lead: g.finished.length >= g.stages && g.stages ? 'checked' : 'circle', title: [g.order, g.name].filter(Boolean).join(' '),
          meta: t('groupMeta', fmt(g.finished.length), fmt(g.stages)), chevron: true, onclick: () => groupSheet(uid, g),
        }))) : empty(t('noFinished'))),
      ],
    });
  });

  function groupSheet(uid, g) {
    let s;
    const reset = el('button', { class: 'btn danger', type: 'button' }, icon('undo'), t('resetGroup'));
    reset.addEventListener('click', async () => {
      if (await confirm({ title: t('resetGroup'), body: t('resetGroupBody'), ok: t('resetOk'), danger: true }))
        act(s, uid, '/player/stronghold/reset', { group: g.id }, reset);
    });
    s = sheet({ title: [g.order, g.name].filter(Boolean).join(' '), sub: t('groupMeta', fmt(g.finished.length), fmt(g.stages)),
      body: section(t('finishedStages'), g.finished.length ? list(g.finished.map(id => row({
        lead: 'checked', title: t('stageId', id),
        end: el('button', { class: 'btn text', type: 'button', 'aria-label': `${t('resetThis')} (${t('stageId', id)})`,
          onclick: ev => act(s, uid, '/player/stronghold/reset', { group: g.id, stage: id }, ev.currentTarget) }, t('resetThis')),
      }))) : el('p', { class: 'note' }, t('noFinished'))),
      footer: g.finished.length ? [reset] : null });
  }

  // ---- Clash Reflection ----
  A.route('/p/:uid/content/clash', async ({ uid }, seq) => {
    const { p, m } = await screenData(uid, seq, t('clash'));
    const c = m.transfinite;
    if (!c.stored) {
      A.screen(seq, { title: t('clash'), subtitle: p.profile.name, back: back(uid), body: empty(t('clashNone'), t('clashNoneText')) });
      return;
    }
    const endRun = () => {
      if (!c.open) { A.toast(t('clashClosed'), { bad: true }); return; }
      let s;
      const end = el('button', { class: 'btn danger', type: 'button' }, t('endRun'));
      end.addEventListener('click', () => act(s, uid, '/player/transfinite/end', {}, end));
      s = sheet({ title: c.groupName || t('currentRun'), sub: t('runMeta', fmt(c.progress), fmt(c.floors)),
        body: el('div', { class: 'form' }, el('p', {}, t('endRunBody'))), footer: [end] });
    };
    A.screen(seq, {
      title: t('clash'), subtitle: p.profile.name, back: back(uid),
      body: [
        hero(c.regionName || t('region'), c.circleId ? t('circle', fmt(c.circleId)) : null, t('rewardsTaken', fmt(c.claimedRewards))),
        el('p', { class: 'note' }, t('clashNote')),
        !c.open ? el('p', { class: 'note' }, t('clashClosed')) : null,
        section(t('currentRun'), list([c.groupId
          ? row({ lead: 'bolt', title: c.groupName, meta: t('runMeta', fmt(c.progress), fmt(c.floors)), chevron: true, onclick: endRun })
          : row({ lead: 'circle', title: t('noRun') })])),
        section(t('bestTimes'), c.best.length ? list(c.best.map(b => row({
          lead: 'star', title: b.name, meta: `ID ${b.groupId}`, end: value(t('seconds', fmt(b.seconds))), chevron: true, onclick: () => {
            let s;
            const del = el('button', { class: 'btn danger', type: 'button' }, icon('trash'), t('removeBest'));
            del.addEventListener('click', () => act(s, uid, '/player/transfinite/best/remove', { group: b.groupId }, del));
            s = sheet({ title: b.name, sub: t('seconds', fmt(b.seconds)), body: el('p', { class: 'note' }, `ID ${b.groupId}`), footer: [del] });
          },
        }))) : el('p', { class: 'note' }, t('noBest'))),
      ],
    });
  });

  // ---- Overclock Simulation ----
  A.route('/p/:uid/content/overclock', async ({ uid }, seq) => {
    const { p, m } = await screenData(uid, seq, t('oc'));
    const o = m.tower;
    A.screen(seq, {
      title: t('oc'), subtitle: p.profile.name, back: back(uid),
      body: [
        el('p', { class: 'note' }, t('ocNote')),
        !o.open ? el('p', { class: 'note' }, t('ocClosed')) : null,
        o.chapters.length ? list(o.chapters.map(c => row({
          lead: c.inRun ? 'bolt' : 'flag', title: c.name, meta: t('ocChapterMeta', c), chevron: true, onclick: () => towerSheet(uid, o, c),
        }))) : empty(t('noChapters'), t('noChaptersText')),
      ],
    });
  });

  function towerSheet(uid, o, c) {
    let s;
    const rollback = el('button', { class: 'btn', type: 'button', disabled: !o.open || !c.canRollback }, icon('undo'), t('rollback'));
    rollback.addEventListener('click', () => act(s, uid, '/player/tower/step', { chapter: c.id, step: 'rollback' }, rollback));
    const clear = el('button', { class: 'btn danger', type: 'button', disabled: !o.open || !c.lastRecords }, icon('trash'), t('clearRecord'));
    clear.addEventListener('click', () => act(s, uid, '/player/tower/step', { chapter: c.id, step: 'record reset' }, clear));
    s = sheet({ title: c.name, sub: t('floors', fmt(c.floors)), body: el('div', { class: 'form' },
      list([
        row({ title: t('bestOrder'), end: value(c.bestOrder ? t('floors', fmt(c.bestOrder)) : '—') }),
        row({ title: t('bestTime'), end: value(c.bestTime ? t('seconds', fmt(c.bestTime)) : '—') }),
        row({ title: t('run'), end: value(c.inRun ? t('runMeta', fmt(c.runProgress), fmt(c.floors)) : t('notInRun')) }),
      ]),
      el('p', { class: 'note' }, !o.open ? t('ocClosed') : c.canRollback ? t('rollbackHelp', fmt(c.rollbackOrder)) : t('rollbackNo')),
      el('p', { class: 'note' }, c.lastRecords ? t('clearRecordHelp', fmt(c.lastRecords)) : t('clearRecordNo'))),
      footer: [rollback, clear] });
  }

  // ---- Boss Inshot ----
  A.route('/p/:uid/content/inshot', async ({ uid }, seq) => {
    const { p, m } = await screenData(uid, seq, t('inshot'));
    const b = m.inshot;
    if (!b.stored) {
      A.screen(seq, { title: t('inshot'), subtitle: p.profile.name, back: back(uid), body: empty(t('inshotNone'), t('inshotNoneText')) });
      return;
    }
    const input = el('input', { type: 'checkbox', role: 'switch', checked: b.passTeach, 'aria-label': t('teach') });
    input.addEventListener('change', async () => {
      input.disabled = true;
      const r = await save(uid, '/player/inshot/teach', { passed: input.checked });
      if (r === undefined) { input.checked = !input.checked; input.disabled = false; }
    });
    A.screen(seq, {
      title: t('inshot'), subtitle: p.profile.name, back: back(uid),
      body: [
        hero(b.name || `#${b.activityId}`, t('passed', fmt(b.passedStages)), t('characters', fmt(b.characters)), t('towers', fmt(b.towers))),
        el('p', { class: 'note' }, t('inshotNote')),
        section(null, el('label', { class: 'switchrow pad' },
          el('span', { class: 'main' }, el('span', { class: 'title' }, t('teach')), el('small', { class: 'meta' }, t('teachHelp'))), input)),
        section(t('bosses'), b.bosses.length ? list(b.bosses.map(x => row({ lead: 'person', title: x.name, meta: t('difficulties', x.difficulties) })))
          : el('p', { class: 'note' }, t('noBosses'))),
      ],
    });
  });

  // The game modes list opens these screens instead of All data for these modes.
  A.modeScreens = Object.assign(A.modeScreens || {}, {
    awareness: 'awareness', stronghold: 'norman', transfinite: 'clash', transfinite_tower: 'overclock', boss_inshot: 'inshot',
  });
})();
