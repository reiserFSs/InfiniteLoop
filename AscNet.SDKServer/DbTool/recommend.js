'use strict';
// The master tables' recommended loadouts: one character (from its screen) or every owned character (from the characters
// list). A preview first, worked out on the server by the same code that applies it, then one change that undoes in one step.
(() => {
  const A = window.App;
  const { t, el, icon, api, row, list, section, empty, skeleton, fmt, sheet, confirm, toast, fail, busy } = A;

  const STRINGS = {
    ja: {
      rc: {
        title: '推奨装備', applyOne: '推奨装備を適用', applyOneMeta: 'マスターのおすすめの武器・意識・共鳴・超越・CUB を付けます',
        applyAll: '全キャラに推奨装備を適用', applyAllMeta: '持っている全キャラにおすすめの装備を付けます。先に変わる内容を確認できます',
        target: 'おすすめ', targetMeta: n => `${n} 種類から選べます`, chooseTarget: 'どのおすすめを使うか',
        how: '適用のしかた', missing: '持っていない装備', missingAdd: '追加する', missingSkip: 'その枠は飛ばす',
        worn: 'ほかのキャラが着ている装備', wornSkip: '飛ばす', wornMove: '移す', wornCopy: '別に追加',
        level: '強化', levelMax: '最大まで', levelKeep: 'そのまま', cubOpt: 'CUB', cubYes: '連れていく', cubNo: '変えない',
        cap: 'スキルの上限を超える共鳴', capFit: '基本レベルを下げる', capKeep: '共鳴を付けない',
        capOptNote: '「基本レベルを下げる」は、共鳴で増える分だけ基本レベルを下げます。バトルでのレベルは上限（Lv 35 か表の最後）のままです。',
        howMeta: o => [o.add ? '足りない装備は追加' : '足りない装備は飛ばす', { skip: '着用中は飛ばす', move: '着用中は移す', copy: '着用中は別に追加' }[o.worn],
          o.max ? '最大まで強化' : '強化しない', o.cub ? 'CUB も' : 'CUB は変えない', o.skills === 'keep' ? '上限を超える共鳴は付けない' : '上限は基本レベルで調整'].join(' · '),
        wornNote: 'ほかのキャラが着ている装備を黙って外すことはしません。「移す」を選ぶと、そのキャラからは外れます（武器はゲームと同じく入れ替え）。',
        see: 'この設定で見る',
        gear: '装備', resonance: '共鳴', overrun: '超越（ハーモニー）', cub: 'CUB', skills: 'スキルレベルの調整',
        weapon: '武器', memory: n => `意識 ${n}`, slot: n => `枠 ${n}`,
        act: { keep: 'そのまま', bag: 'バッグから', add: '追加', move: '移す', copy: '別に追加', 'skip-worn': '飛ばす', 'skip-missing': '飛ばす', cannot: '付けられない' },
        actMeta: {
          keep: () => '着用中', bag: () => '持っている装備から', add: () => '持っていないので追加', move: n => `${n} から移す`,
          copy: n => `${n} が着用中のため別に追加`, 'skip-worn': n => `${n} が着用中`, 'skip-missing': () => '持っていない',
          cannot: r => r === 'not-wearable' ? 'この枠には付けられない' : r === 'not-addable' ? '追加できない' : `ゲームの規則で付けられない（${r}）`,
        },
        lv: (a, b) => a === b ? `Lv ${a}` : `Lv ${a}→${b}`, bt: (a, b) => a === b ? `突破 ${a}` : `突破 ${a}→${b}`, newLv: (l, b) => `Lv ${l} · 突破 ${b}`,
        replaces: n => `外す: ${n}`,
        resSet: '付ける', resSame: '付いている', resSkip: '付けない',
        resReason: { 'skill-cap': 'スキルの上限を超えるため付けない', 'not-in-pool': 'この枠には付けられない', lowered: '基本レベルを下げて付ける' },
        ovMeta: '武器の超越で選ぶ意識セット',
        ovReason: { 'no-overrun': 'この武器は超越できない', 'overrun-zero': '超越レベルが 0（「強化」を最大にすると上がります）', 'not-allowed': 'このセットは選べない', 'no-weapon': '武器を付けないため' },
        cubMeta: { keep: () => '連れている', bag: () => '持っている CUB から', add: () => '持っていないので追加', move: n => `${n} から移す`, copy: n => `${n} が連れているため別に追加`,
          'skip-worn': n => `${n} が連れている`, 'skip-missing': () => '持っていない', cannot: () => '追加できない CUB' },
        cubMaxed: '最大まで強化', clampRow: id => `スキル #${id}`, clampMeta: (a, b) => `基本レベル Lv ${a} → ${b}（バトルでは上限のまま）`,
        capNote: '加算を含めたスキルの上限（Lv 35 か表の最後）を超えないようにします。共鳴や武器の超越で超える分は、基本レベルを下げて合わせます（「適用のしかた」で共鳴を付けない方にも変えられます）。',
        tableNote: 'マスターの TeamRecommend（キャラ別の「おすすめ編成」）の装備を使います。',
        none: 'おすすめがないキャラ', noneMeta: n => `${n} 人（飛ばします）`, noneTitle: 'このキャラにはおすすめがありません', noneText: 'マスターの表に推奨装備がないため、変更しません。',
        people: n => `${n} 人`, changes: '変更', added: '追加', moved: '移す', skipped: '飛ばす',
        nChanges: n => `${n} 件`, noChange: '変更なし', nothing: '変更はありません',
        applyBtn: n => `${n} 件を適用`, confirmTitle: '推奨装備を適用しますか', confirmOne: (name, n) => `${name} の装備を ${n} 件変えます。あとから元に戻せます。`,
        confirmAll: (p, n) => `${p} 人の装備を合わせて ${n} 件変えます。まとめて 1 回で元に戻せます。`, ok: '適用する',
        done: n => `推奨装備を適用しました（${n} 件）`, charsTitle: 'キャラごとの変更', loadingPreview: '変わる内容を確認しています',
        kindSkill: id => `スキル ${id}`, kindWeapon: id => `武器スキル ${id}`,
        wornHint: n => `${n} 枠は、ほかのキャラが着ている装備なので飛ばします。「別に追加」にすると、外さずに全員に付けられます。`, wornHintBtn: '別に追加にする',
      },
    },
    en: {
      rc: {
        title: 'Recommended gear', applyOne: 'Apply recommended gear', applyOneMeta: 'Puts the master tables\' recommended weapon, memories, resonance, overrun and CUB on',
        applyAll: 'Recommended gear for everyone', applyAllMeta: 'Puts recommended gear on every owned character, after showing what changes',
        target: 'Recommendation', targetMeta: n => `${n} to choose from`, chooseTarget: 'Which recommendation to use',
        how: 'How to apply', missing: 'Gear not owned', missingAdd: 'Add it', missingSkip: 'Skip the slot',
        worn: 'Gear worn by someone else', wornSkip: 'Skip', wornMove: 'Move', wornCopy: 'Add another',
        level: 'Upgrade', levelMax: 'To max', levelKeep: 'As is', cubOpt: 'CUB', cubYes: 'Bring', cubNo: 'Leave',
        cap: 'Resonance past a skill limit', capFit: 'Lower base level', capKeep: 'Leave it out',
        capOptNote: '"Lower base level" lowers the base level by what the resonance adds. The level in battle stays at the limit (Lv 35 or the end of the table).',
        howMeta: o => [o.add ? 'add missing gear' : 'skip missing gear', { skip: 'skip worn gear', move: 'move worn gear', copy: 'add another for worn gear' }[o.worn],
          o.max ? 'max out' : 'no upgrade', o.cub ? 'with CUB' : 'CUB unchanged', o.skills === 'keep' ? 'resonance past a limit left out' : 'limits kept with base levels'].join(' · '),
        wornNote: 'Gear another character wears is never taken off quietly. "Move" takes it from them (a weapon swaps, as in the game).',
        see: 'Show with these',
        gear: 'Gear', resonance: 'Resonance', overrun: 'Overrun (Harmony)', cub: 'CUB', skills: 'Skill level changes',
        weapon: 'Weapon', memory: n => `Memory ${n}`, slot: n => `Slot ${n}`,
        act: { keep: 'As is', bag: 'From bag', add: 'Add', move: 'Move', copy: 'Add another', 'skip-worn': 'Skip', 'skip-missing': 'Skip', cannot: 'Cannot' },
        actMeta: {
          keep: () => 'Already worn', bag: () => 'From owned gear', add: () => 'Not owned, added', move: n => `Taken from ${n}`,
          copy: n => `${n} wears theirs, another is added`, 'skip-worn': n => `Worn by ${n}`, 'skip-missing': () => 'Not owned',
          cannot: r => r === 'not-wearable' ? 'Cannot go in this slot' : r === 'not-addable' ? 'Cannot be added' : `The game's rules refuse it (${r})`,
        },
        lv: (a, b) => a === b ? `Lv ${a}` : `Lv ${a}→${b}`, bt: (a, b) => a === b ? `Breakthrough ${a}` : `Breakthrough ${a}→${b}`, newLv: (l, b) => `Lv ${l} · Breakthrough ${b}`,
        replaces: n => `Off: ${n}`,
        resSet: 'Set', resSame: 'Already set', resSkip: 'Left out',
        resReason: { 'skill-cap': 'left out: it would pass the skill limit', 'not-in-pool': 'cannot go in this slot', lowered: 'set, base level lowered' },
        ovMeta: 'Memory set chosen by the weapon overrun',
        ovReason: { 'no-overrun': 'This weapon has no overrun', 'overrun-zero': 'Overrun level is 0 (Upgrade "To max" raises it)', 'not-allowed': 'This set cannot be chosen', 'no-weapon': 'No weapon is put on' },
        cubMeta: { keep: () => 'Already brought', bag: () => 'From owned CUBs', add: () => 'Not owned, added', move: n => `Taken from ${n}`, copy: n => `${n} brings theirs, another is added`,
          'skip-worn': n => `Brought by ${n}`, 'skip-missing': () => 'Not owned', cannot: () => 'This CUB cannot be added' },
        cubMaxed: 'maxed out', clampRow: id => `Skill #${id}`, clampMeta: (a, b) => `Base level Lv ${a} → ${b} (battle level stays at the limit)`,
        capNote: 'Skill limits with bonuses (Lv 35 or the end of the table) are kept: what resonance or the weapon overrun would add past a limit comes off the base level ("How to apply" can leave such resonance out instead).',
        tableNote: 'Uses the master tables\' TeamRecommend (per-character recommended teams).',
        none: 'No recommendation', noneMeta: n => `${n} (skipped)`, noneTitle: 'No recommendation for this character', noneText: 'The master tables have no recommended gear for it, so nothing changes.',
        people: n => `${n} characters`, changes: 'Changes', added: 'Added', moved: 'Moved', skipped: 'Skipped',
        nChanges: n => `${n}`, noChange: 'No change', nothing: 'Nothing to change',
        applyBtn: n => `Apply ${n} changes`, confirmTitle: 'Apply recommended gear?', confirmOne: (name, n) => `${n} changes to ${name}'s gear. You can undo it.`,
        confirmAll: (p, n) => `${n} changes across ${p} characters. One undo puts all of them back.`, ok: 'Apply',
        done: n => `Recommended gear applied (${n} changes)`, charsTitle: 'Changes by character', loadingPreview: 'Working out what changes',
        kindSkill: id => `Skill ${id}`, kindWeapon: id => `Weapon skill ${id}`,
        wornHint: n => `${n} slots are skipped because another character wears that piece. "Add another" gears everyone without taking anything off.`, wornHintBtn: 'Use "Add another"',
      },
    },
  };
  const own = STRINGS[A.T.lang] || STRINGS.en;
  A.T.rc = own.rc;
  const r = (key, ...args) => t('rc.' + key, ...args);

  // ---- choices, kept while the page is open ----
  const opts = { add: true, worn: 'skip', max: true, cub: true, skills: 'fit' };
  const picks = new Map(); // `${uid}:${characterId}` -> recommendation id
  const pickParam = uid => [...picks].filter(([k]) => k.startsWith(uid + ':')).map(([k, v]) => `${k.split(':')[1]}:${v}`).join(',');
  const choices = () => ({ add: opts.add ? 1 : 0, worn: opts.worn, max: opts.max ? 1 : 0, cub: opts.cub ? 1 : 0, skills: opts.skills });
  const params = (uid, cid) => Object.assign({ uid, targets: pickParam(uid) }, choices(), cid ? { id: cid } : {});
  const preview = async (uid, cid) => (await api('GET', '/character/recommend?' + new URLSearchParams(params(uid, cid)))).plan;

  // ---- one character's changes ----
  const siteName = site => site === 0 ? r('weapon') : r('memory', site);
  const actTag = action => {
    const cls = action === 'keep' ? '' : action === 'add' || action === 'copy' || action === 'bag' ? ' brand' : action === 'move' ? ' warn' : ' warn';
    return el('span', { class: 'tag' + cls }, t('rc.act.' + action));
  };
  function pieceRow(p) {
    const how = t('rc.actMeta.' + p.action, p.action === 'cannot' ? p.reason : p.fromName);
    const levels = p.equipId == null ? null
      : p.levelBefore !== p.levelAfter || p.breakthroughBefore !== p.breakthroughAfter
        ? `${r('lv', p.levelBefore, p.levelAfter)} · ${r('bt', p.breakthroughBefore, p.breakthroughAfter)}`
        : r('newLv', p.levelAfter, p.breakthroughAfter);
    return row({ lead: p.site === 0 ? 'sword' : 'box', title: p.name, cls: p.action.startsWith('skip') || p.action === 'cannot' ? 'dim' : '',
      meta: [siteName(p.site), how, levels, p.replacedName ? r('replaces', p.replacedName) : null].filter(Boolean).join(' · '), end: actTag(p.action) });
  }
  function resonanceRows(c) {
    const bySite = new Map();
    for (const x of c.resonances) { if (!bySite.has(x.site)) bySite.set(x.site, []); bySite.get(x.site).push(x); }
    return [...bySite].sort((a, b) => a[0] - b[0]).map(([site, xs]) => {
      const set = xs.filter(x => x.status === 'set').length, skip = xs.filter(x => x.status === 'skip').length;
      const label = x => x.kind === 'skill' ? r('kindSkill', x.label) : x.kind === 'weaponskill' ? r('kindWeapon', x.label) : x.label;
      const detail = xs.map(x => `${r('slot', x.slot)}: ${label(x)}${x.reason ? `（${t('rc.resReason.' + x.reason)}）` : ''}`).join(' · ');
      return row({ lead: site === 0 ? 'sword' : 'box', title: `${siteName(site)} · ${xs[0].equipName}`, meta: detail,
        end: el('span', { class: 'tag' + (skip ? ' warn' : set ? ' brand' : '') }, skip ? r('resSkip') : set ? r('resSet') : r('resSame')) });
    });
  }
  function detailBody(c, uid, onPick) {
    if (c.skipped === 'no-recommendation') return [empty(r('noneTitle'), r('noneText'))];
    const out = [];
    if (c.targets.length > 1) {
      out.push(section(null, list([row({ lead: 'star', title: `${r('target')}: ${c.target.name}`, meta: r('targetMeta', c.targets.length), chevron: true,
        onclick: () => targetSheet(uid, c, onPick) })])));
    } else {
      out.push(section(null, list([row({ lead: 'star', title: `${r('target')}: ${c.target.name}` })])));
    }
    out.push(section(r('gear'), list(c.pieces.map(pieceRow))));
    if (c.resonances.length) out.push(section(r('resonance'), list(resonanceRows(c))));
    if (c.overrun) {
      const o = c.overrun;
      out.push(section(r('overrun'), list([row({ lead: 'sword', title: o.name, meta: o.status === 'skip' ? t('rc.ovReason.' + o.reason) : r('ovMeta'),
        cls: o.status === 'skip' ? 'dim' : '', end: el('span', { class: 'tag' + (o.status === 'set' ? ' brand' : o.status === 'skip' ? ' warn' : '') },
          o.status === 'set' ? r('resSet') : o.status === 'same' ? r('resSame') : r('resSkip')) })])));
    }
    if (c.partner) {
      const p = c.partner;
      out.push(section(r('cub'), list([row({ lead: 'cub', title: p.name, cls: p.action.startsWith('skip') || p.action === 'cannot' ? 'dim' : '',
        meta: [t('rc.cubMeta.' + p.action, p.fromName), p.replacedName ? r('replaces', p.replacedName) : null, p.maxed ? r('cubMaxed') : null].filter(Boolean).join(' · '),
        end: actTag(p.action) })])));
    }
    if (c.clamped.length) out.push(section(r('skills'), list(c.clamped.map(x => row({ lead: 'bolt', title: r('clampRow', x.skillId), meta: r('clampMeta', x.from, x.to),
      end: el('span', { class: 'tag warn' }, `Lv ${x.to}`) })))));
    return out;
  }
  function targetSheet(uid, c, onPick) {
    const s = sheet({ title: r('chooseTarget'), sub: c.name, body: list(c.targets.map(x => row({
      lead: x.id === c.target.id ? 'checked' : 'circle', title: x.name, cls: x.id === c.target.id ? 'selected' : '',
      onclick: async () => { picks.set(`${uid}:${c.id}`, x.id); await s.close(); onPick(); },
    }))) });
  }

  // ---- how to apply ----
  function howSheet(onDone) {
    const next = Object.assign({}, opts);
    const group = (label, node) => el('div', { class: 'form-stack' }, el('h3', { class: 'label' }, label), node);
    const see = el('button', { class: 'btn primary', type: 'button' }, r('see'));
    const s = sheet({ title: r('how'), body: [
      group(r('missing'), A.segmented([{ value: true, label: r('missingAdd') }, { value: false, label: r('missingSkip') }], next.add, v => { next.add = v; }, r('missing'))),
      group(r('worn'), A.segmented([{ value: 'skip', label: r('wornSkip') }, { value: 'move', label: r('wornMove') }, { value: 'copy', label: r('wornCopy') }], next.worn, v => { next.worn = v; }, r('worn'))),
      el('p', { class: 'note' }, r('wornNote')),
      group(r('level'), A.segmented([{ value: true, label: r('levelMax') }, { value: false, label: r('levelKeep') }], next.max, v => { next.max = v; }, r('level'))),
      group(r('cap'), A.segmented([{ value: 'fit', label: r('capFit') }, { value: 'keep', label: r('capKeep') }], next.skills, v => { next.skills = v; }, r('cap'))),
      el('p', { class: 'note' }, r('capOptNote')),
      group(r('cubOpt'), A.segmented([{ value: true, label: r('cubYes') }, { value: false, label: r('cubNo') }], next.cub, v => { next.cub = v; }, r('cubOpt'))),
    ], footer: [see] });
    see.addEventListener('click', async () => { Object.assign(opts, next); await s.close(); onDone(); });
  }
  const howRow = redraw => row({ lead: 'settings', title: r('how'), meta: r('howMeta', opts), chevron: true, onclick: () => howSheet(redraw) });

  async function applyNow(uid, cid, plan, button) {
    const people = plan.characters.filter(c => c.changes > 0).length;
    const name = cid ? plan.characters[0].name : null;
    if (!await confirm({ title: r('confirmTitle'), body: cid ? r('confirmOne', name, plan.changes) : r('confirmAll', people, plan.changes), ok: r('ok') })) return;
    await busy(button, async () => {
      try {
        const body = Object.assign({ uid: Number(uid), targets: pickParam(uid) }, choices());
        if (cid) body.id = Number(cid);
        const data = await api('POST', '/character/recommend', body);
        A.forgetPlayer(uid);
        toast(r('done', fmt(data.result.plan.changes)));
        A.render();
      } catch (e) { fail(e); }
    });
  }
  const applyBar = (uid, cid, plan) => plan.changes > 0
    ? el('button', { class: 'btn primary', type: 'button', onclick: e => applyNow(uid, cid, plan, e.currentTarget) }, icon('check'), r('applyBtn', fmt(plan.changes)))
    : el('button', { class: 'btn', type: 'button', disabled: true }, r('nothing'));

  // ---- one character ----
  A.route('/p/:uid/c/:cid/recommend', async ({ uid, cid }, seq) => {
    A.screen(seq, { title: r('title'), back: `/p/${uid}/c/${cid}`, body: skeleton(8) });
    const plan = await preview(uid, cid);
    const c = plan.characters[0];
    A.screen(seq, {
      title: r('title'), subtitle: c.name, back: `/p/${uid}/c/${cid}`,
      body: [section(null, list([howRow(() => A.render())])), detailBody(c, uid, () => A.render()),
        el('p', { class: 'note' }, r('capNote')), el('p', { class: 'note' }, r('tableNote'))],
      bar: c.skipped ? null : applyBar(uid, cid, plan),
    });
  });

  // ---- every owned character ----
  A.route('/p/:uid/recommend', async ({ uid }, seq) => {
    A.screen(seq, { title: r('title'), back: `/p/${uid}/chars`, body: skeleton(8) });
    const [plan, p] = await Promise.all([preview(uid, null), A.player(uid)]);
    const withRec = plan.characters.filter(c => !c.skipped);
    const without = plan.characters.filter(c => c.skipped);
    // Picking another recommendation inside a character's sheet closes it and works out the preview again.
    const openOne = c => {
      let s = null;
      const onPick = async () => { if (s) await s.close(); A.render(); };
      s = sheet({ title: c.name, full: true, body: [detailBody(c, uid, onPick), el('p', { class: 'note' }, r('capNote'))] });
    };
    A.screen(seq, {
      title: r('title'), subtitle: p.profile.name, back: `/p/${uid}/chars`,
      body: [
        el('div', { class: 'hero' }, el('div', { class: 'facts' },
          el('span', {}, r('people', fmt(withRec.length))),
          el('span', {}, r('changes'), ' ', el('b', {}, fmt(plan.changes))),
          el('span', {}, r('added'), ' ', el('b', {}, fmt(plan.added))),
          el('span', {}, r('moved'), ' ', el('b', {}, fmt(plan.moved))),
          el('span', {}, r('skipped'), ' ', el('b', {}, fmt(plan.skipped))))),
        section(null, list([howRow(() => A.render())])),
        (() => { const worn = withRec.reduce((n, c) => n + c.pieces.filter(x => x.action === 'skip-worn').length, 0);
          return worn && opts.worn === 'skip' ? el('div', { class: 'note' }, r('wornHint', fmt(worn)), ' ',
            el('button', { class: 'btn text', type: 'button', onclick: () => { opts.worn = 'copy'; A.render(); } }, r('wornHintBtn'))) : null; })(),
        withRec.length ? section(r('charsTitle'), list(withRec.map(c => row({
          title: c.name,
          meta: [c.target.name, c.targets.length > 1 ? r('targetMeta', c.targets.length) : null,
            c.pieces.some(x => x.action.startsWith('skip')) ? `${r('skipped')} ${c.pieces.filter(x => x.action.startsWith('skip')).length}` : null].filter(Boolean).join(' · '),
          end: el('span', { class: 'tag' + (c.changes ? ' brand' : ' good') }, c.changes ? r('nChanges', fmt(c.changes)) : r('noChange')),
          chevron: true, onclick: () => openOne(c),
        })))) : null,
        without.length ? section(r('none'), list([row({ lead: 'info', title: r('noneMeta', fmt(without.length)), meta: without.map(c => c.name).join(t('listSep')), cls: 'dim' })])) : null,
        el('p', { class: 'note' }, r('tableNote')),
      ],
      bar: applyBar(uid, null, plan),
    });
  });
})();
