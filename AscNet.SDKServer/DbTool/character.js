'use strict';
// One character, in depth: skills and awakening, what liberation opens, the gear worn in each slot (level, resonance,
// overrun), outfits and the CUB that goes with them; and the player's CUBs. Phone only: lists, bottom sheets, one bar.
(() => {
  const A = window.App;
  const { t, el, icon, api, row, list, section, empty, skeleton, fmt, sheet, confirm, toast, fail, busy } = A;

  // ---- strings (kept here so this screen stays in one file) ----
  const STRINGS = {
    ja: {
      ch: {
        open: 'くわしく編集', search: '名前か ID で探す', rarity: n => `★${n}`, gearMetaShort: (l, b) => `Lv ${l} · 突破 ${b}`, basics: 'レベル・ランク・階級', basicsMeta: (l, q, g) => `Lv ${l} · ランク ${q} · 階級 ${g}`,
        skills: 'スキル', skillTab: n => `スキル枠 ${n}`, skillName: (tab, n) => `枠 ${tab} の ${n} 番目`, skillId: id => `スキル ID ${id}`,
        options: n => `${n} 種類から選べます`, locked: '未解放', canUnlock: '解放できます', liberationOpens: n => `解放段階 ${n} で開きます`,
        lockedText: 'ランク・解放段階などの条件を満たすと開きます。', unlockableText: '条件を満たしています。「解放できるスキルを解放」で開きます。',
        levelOf: (l, c) => `Lv ${l} / ${c}`, useSkill: '使うスキル',
        effOf: (base, bonus, ceil) => bonus > 0 ? `Lv ${base} +${bonus} / ${ceil}` : `Lv ${base} / ${ceil}`,
        capNote: (cap, ceil, bonus) => bonus > 0
          ? `加算を含めた上限は Lv ${ceil}。加算が +${bonus} あるので、基本レベルは Lv ${cap} まで上げられます。`
          : `加算を含めた上限は Lv ${ceil}。基本レベルは Lv ${cap} まで上げられます。`,
        tableEnds: ceil => `このスキルはゲームの表が Lv ${ceil} までのため、それが上限です。`,
        capZero: '意識・武器・境界の契約の加算だけで上限に届いているため、レベルを上げられません。',
        breakdown: 'バトルでのレベル', baseLevel: '基本レベル', bonusResonance: '意識の共鳴', bonusOverrun: '武器の超越', bonusBorderPact: '境界の契約',
        effective: '合計', limit: ceil => `上限 Lv ${ceil}`,
        maxSkills: '全スキルを最大', maxSkillsMeta: '解放できるものも開いて、加算を含めて上限（Lv 35 か表の最後）まで上げます', unlockSkills: '解放できるスキルを解放',
        unlockSkillsMeta: 'ランク・解放段階・レベルの条件を満たすスキル枠を開きます', noNames: 'サーバーの表にスキル名がないため、スキルは枠の場所と ID で表示します。',
        awaken: '覚醒', awakenName: n => `覚醒スキル ${n}`, maxAwaken: '覚醒を最大', maxAwakenMeta: '開けられる覚醒スキルをすべて上限まで上げます',
        noAwaken: 'このキャラには覚醒スキルがありません。',
        liberation: '解放段階', liberationStep: n => `段階 ${n}`, reached: '到達', notReached: '未到達', opens: list => `スキル枠を開く: ${list}`,
        opensNothing: 'ステータスと見た目が上がります', liberationNote: '解放段階は「最大まで強化」で上げられます。',
        gear: '装備', weapon: '武器', memory: n => `意識 ${n}`, emptySlot: '空き', gearMeta: (l, m, b) => `Lv ${l}/${m} · 突破 ${b}`,
        resonanceShort: (n, m) => `共鳴 ${n}/${m}`, overrunShort: n => `超越 ${n}`,
        looks: '見た目', outfit: 'コーデ', weaponOutfit: '武器コーデ', defaultLook: '標準の見た目', noOutfits: 'このキャラのコーデは解放されていません。',
        noWeaponOutfits: 'この武器種の武器コーデは解放されていません。', outfitHint: 'コーデの解放は「見た目・コレクション」から行えます。', wearing: '着用中',
        cub: 'CUB', noCub: '連れていません', cubList: 'CUB の一覧', cubListMeta: 'レベル・品質・スキルを変える、追加する',
        chooseCub: '連れていく CUB', takeBack: '連れていかない', withChar: n => `${n} と一緒`,
        // gear slot screen
        change: '付け替える', emptySlotText: '「付け替える」から、持っている装備を付けられます。', takeOff: '外す', takeOffWeapon: '武器は外せません。別の武器に付け替えてください。', chooseGear: n => `${n} に付ける`,
        noCandidates: '付けられる装備を持っていません。', wornByOther: n => `${n} が着用中（入れ替えます）`, swapNote: '武器を別のキャラから移すと、そのキャラには今の武器が渡ります。',
        progress: 'レベル・突破', breakthrough: '突破', level: 'レベル', resonance: '共鳴', slot: n => `枠 ${n}`, emptyRes: '空き',
        resonanceKinds: { attrib: '能力値', skill: 'スキル', weaponskill: '武器スキル', other: 'そのほか' },
        chooseResonance: n => `共鳴 枠 ${n}`, clearResonance: 'この枠を空にする', noChoices: 'この枠に入れられるものがありません。',
        resonanceNeedsWearer: '意識のスキル共鳴と武器スキル共鳴は、キャラが着ているときに選べます。',
        overrun: '超越（ハーモニー）', overrunLevel: '超越レベル', suit: '選ぶ意識セット', noSuit: 'まだ選んでいません',
        chooseSuit: '意識セットを選ぶ', overrunFirst: '先に超越レベルを上げてください。', maxGear: 'この装備を最大まで強化',
        // CUBs
        cubs: 'CUB', ownedCubs: n => `所持 ${n} 体`, noCubsTitle: 'CUB を持っていません', noCubsText: '下のボタンから追加できます。',
        addCub: 'CUB を追加', searchCubs: 'CUB を名前か ID で探す', cubMeta: (l, m, b, q) => `Lv ${l}/${m} · オーバークロック ${b} · 品質 ${q}`,
        overclock: 'オーバークロック', quality: '品質', mainSkill: 'メインスキル', passiveSkill: 'サポートスキル', maxCub: 'この CUB を最大',
        carrier: n => n ? `${n} と一緒` : 'だれにも付いていません', sendWith: 'キャラに付ける',
        filterCubs: '名前・ID・装備中のキャラで探す', removeCub: n => `「${n}」を取り除きますか？`, removeCubBody: '素材は戻りません。変更履歴から元に戻せます。',
      },
      errors: { 'bad-partner': 'その CUB はありません。' },
    },
    en: {
      ch: {
        open: 'Edit in depth', search: 'Find by name or ID', rarity: n => `${n}★`, gearMetaShort: (l, b) => `Lv ${l} · Breakthrough ${b}`, basics: 'Level, rank and grade', basicsMeta: (l, q, g) => `Lv ${l} · Rank ${q} · Grade ${g}`,
        skills: 'Skills', skillTab: n => `Skill tab ${n}`, skillName: (tab, n) => `Tab ${tab}, skill ${n}`, skillId: id => `Skill ID ${id}`,
        options: n => `${n} to choose from`, locked: 'Locked', canUnlock: 'Can unlock', liberationOpens: n => `Opens at liberation ${n}`,
        lockedText: 'Opens when the rank, liberation or level condition is met.', unlockableText: 'The condition is met. Use "Unlock available skills" to open it.',
        levelOf: (l, c) => `Lv ${l} / ${c}`, useSkill: 'Skill in use',
        effOf: (base, bonus, ceil) => bonus > 0 ? `Lv ${base} +${bonus} / ${ceil}` : `Lv ${base} / ${ceil}`,
        capNote: (cap, ceil, bonus) => bonus > 0
          ? `The limit with bonuses is Lv ${ceil}. Bonuses add +${bonus}, so the base level goes up to Lv ${cap}.`
          : `The limit with bonuses is Lv ${ceil}. The base level goes up to Lv ${cap}.`,
        tableEnds: ceil => `The game's table for this skill ends at Lv ${ceil}, so that is its limit.`,
        capZero: 'Bonuses from memories, weapon and Border Pact already reach the limit, so the level cannot go up.',
        breakdown: 'Level in battle', baseLevel: 'Base level', bonusResonance: 'Memory resonance', bonusOverrun: 'Weapon overclock', bonusBorderPact: 'Border Pact',
        effective: 'Total', limit: ceil => `Limit Lv ${ceil}`,
        maxSkills: 'Max all skills', maxSkillsMeta: 'Opens what can be opened and raises every skill to its limit with bonuses (Lv 35 or the end of its table)',
        unlockSkills: 'Unlock available skills', unlockSkillsMeta: 'Opens skill slots whose rank, liberation or level condition is met',
        noNames: 'The server\'s tables have no skill names, so skills are shown by their place and ID.',
        awaken: 'Awakening', awakenName: n => `Awakening skill ${n}`, maxAwaken: 'Max awakening', maxAwakenMeta: 'Raises every awakening skill that can open to its cap',
        noAwaken: 'This character has no awakening skills.',
        liberation: 'Liberation', liberationStep: n => `Step ${n}`, reached: 'Reached', notReached: 'Not yet', opens: list => `Opens skill slots: ${list}`,
        opensNothing: 'Raises stats and the look', liberationNote: 'Liberation goes up with "Max out".',
        gear: 'Gear', weapon: 'Weapon', memory: n => `Memory ${n}`, emptySlot: 'Empty', gearMeta: (l, m, b) => `Lv ${l}/${m} · Breakthrough ${b}`,
        resonanceShort: (n, m) => `Resonance ${n}/${m}`, overrunShort: n => `Overrun ${n}`,
        looks: 'Looks', outfit: 'Outfit', weaponOutfit: 'Weapon coating', defaultLook: 'Default look', noOutfits: 'No outfit of this character is unlocked.',
        noWeaponOutfits: 'No coating for this weapon type is unlocked.', outfitHint: 'Unlock outfits under "Looks and collection".', wearing: 'Worn',
        cub: 'CUB', noCub: 'None', cubList: 'CUBs', cubListMeta: 'Change level, quality and skills, add new ones',
        chooseCub: 'CUB to bring', takeBack: 'Bring none', withChar: n => `With ${n}`,
        change: 'Change', emptySlotText: 'Use "Change" to put on equipment you own.', takeOff: 'Take off', takeOffWeapon: 'A weapon cannot be taken off; change it to another weapon.', chooseGear: n => `Put on: ${n}`,
        noCandidates: 'No equipment the character can wear here.', wornByOther: n => `Worn by ${n} (they swap)`, swapNote: 'Moving a weapon from another character gives them the current one.',
        progress: 'Level and breakthrough', breakthrough: 'Breakthrough', level: 'Level', resonance: 'Resonance', slot: n => `Slot ${n}`, emptyRes: 'Empty',
        resonanceKinds: { attrib: 'Stats', skill: 'Skill', weaponskill: 'Weapon skill', other: 'Other' },
        chooseResonance: n => `Resonance slot ${n}`, clearResonance: 'Empty this slot', noChoices: 'Nothing can go in this slot.',
        resonanceNeedsWearer: 'Skill resonance and weapon-skill resonance can be chosen while a character wears it.',
        overrun: 'Overrun (Harmony)', overrunLevel: 'Overrun level', suit: 'Chosen memory set', noSuit: 'None chosen',
        chooseSuit: 'Choose a memory set', overrunFirst: 'Raise the overrun level first.', maxGear: 'Max out this equipment',
        cubs: 'CUBs', ownedCubs: n => `${n} owned`, noCubsTitle: 'No CUBs', noCubsText: 'Add one with the button below.',
        addCub: 'Add a CUB', searchCubs: 'Find a CUB by name or ID', cubMeta: (l, m, b, q) => `Lv ${l}/${m} · Overclock ${b} · Quality ${q}`,
        overclock: 'Overclock', quality: 'Quality', mainSkill: 'Main skill', passiveSkill: 'Support skill', maxCub: 'Max out this CUB',
        carrier: n => n ? `With ${n}` : 'Not with anyone', sendWith: 'Bring with a character',
        filterCubs: 'Find by CUB name, ID or wearer', removeCub: n => `Remove "${n}"?`, removeCubBody: 'No materials are returned. You can undo it from History.',
      },
      errors: { 'bad-partner': 'There is no such CUB.' },
    },
  };
  const own = STRINGS[A.T.lang] || STRINGS.en;
  A.T.ch = own.ch;
  Object.assign(A.T.errors, own.errors);
  const c = (key, ...args) => t('ch.' + key, ...args);

  // ---- data ----
  async function detail(uid, cid) {
    return (await api('GET', '/character?' + new URLSearchParams({ uid, id: cid }))).character;
  }
  /** Posts a change, then redraws the current screen (which reloads its own data). */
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
  const levelTag = (level, cap) => el('span', { class: 'value' }, c('levelOf', level, cap));

  // ---- the character screen ----
  A.route('/p/:uid/c/:cid', async ({ uid, cid }, seq) => {
    A.screen(seq, { title: t('loading'), back: `/p/${uid}/chars`, body: skeleton(8) });
    const [d, p] = await Promise.all([detail(uid, cid), A.player(uid)]);
    const basic = p.characters.find(x => String(x.id) === String(cid));
    const hasAwaken = d.awaken.length > 0;

    const tabs = [...new Set(d.skills.map(s => s.tab))];
    const skillSections = tabs.map(tab => section(c('skillTab', tab), list(d.skills.filter(s => s.tab === tab).map(s => row({
      title: c('skillName', tab, s.order),
      meta: [s.skillId ? c('skillId', s.skillId) : c('skillId', s.options[0] && s.options[0].id), s.options.length > 1 ? c('options', s.options.length) : null,
        !s.unlocked && s.liberationStep ? c('liberationOpens', s.liberationStep) : null].filter(Boolean).join(' · '),
      end: s.unlocked ? el('span', { class: 'value' }, c('effOf', s.level, s.bonus, s.ceiling || Math.max(s.cap, 0))) : el('span', { class: 'tag' + (s.canUnlock ? ' brand' : '') }, s.canUnlock ? c('canUnlock') : c('locked')),
      chevron: true, onclick: () => skillSheet(uid, cid, s),
    })))));

    const awakenSection = hasAwaken ? section(c('awaken'), list(d.awaken.map(g => row({
      title: c('awakenName', g.order), meta: [c('skillId', g.skillId || g.options[0].id), g.options.length > 1 ? c('options', g.options.length) : null].filter(Boolean).join(' · '),
      end: g.unlocked ? levelTag(g.level, g.max) : el('span', { class: 'tag' + (g.canUnlock ? ' brand' : '') }, g.canUnlock ? c('canUnlock') : c('locked')),
      chevron: true, onclick: () => awakenSheet(uid, cid, g),
    })))) : null;

    const groupPlace = id => { const s = d.skills.find(x => x.groupId === id); return s ? c('skillName', s.tab, s.order) : `#${id}`; };
    const liberationSection = d.liberation.length ? section(c('liberation'), list(d.liberation.map(step => row({
      title: c('liberationStep', step.level), meta: step.skillGroups.length ? c('opens', step.skillGroups.map(groupPlace).join(t('listSep'))) : c('opensNothing'),
      end: el('span', { class: 'tag' + (step.reached ? ' good' : '') }, step.reached ? c('reached') : c('notReached')),
    }))), el('p', { class: 'note' }, c('liberationNote'))) : null;

    const gearSection = section(c('gear'), list(d.gear.map(slot => {
      const x = slot.equip;
      const name = slot.site === 0 ? c('weapon') : c('memory', slot.site);
      return row({
        lead: slot.site === 0 ? 'sword' : 'box', title: x ? x.name : c('emptySlot'),
        meta: x ? [name, c('gearMeta', x.level, x.maxLevel, x.breakthrough), x.resonanceSlots ? c('resonanceShort', x.resonances.length, x.resonanceSlots) : null,
          x.overrun && x.overrun.level ? c('overrunShort', x.overrun.level) : null].filter(Boolean).join(' · ') : name,
        cls: x ? '' : 'dim', chevron: true, onclick: () => A.go(`/p/${uid}/c/${cid}/s/${slot.site}`),
      });
    }).concat([row({ lead: 'star', title: t('rc.applyOne'), meta: t('rc.applyOneMeta'), chevron: true, onclick: () => A.go(`/p/${uid}/c/${cid}/recommend`) })])));

    const outfitName = (d.fashions.find(f => f.id === d.fashionId) || {}).name;
    const weaponOutfitName = (d.weaponFashions.find(f => f.id === d.weaponFashionId) || {}).name;
    const looksSection = section(c('looks'), list([
      row({ lead: 'sparkle', title: c('outfit'), meta: outfitName || c('defaultLook'), chevron: true, onclick: () => outfitSheet(uid, cid, d) }),
      row({ lead: 'sword', title: c('weaponOutfit'), meta: weaponOutfitName || c('defaultLook'), chevron: true, onclick: () => weaponOutfitSheet(uid, cid, d) }),
    ]));

    const cubSection = section(c('cub'), list([
      row({ lead: 'cub', title: d.partner ? d.partner.name : c('noCub'), meta: d.partner ? c('cubMeta', d.partner.level, d.partner.levelLimit, d.partner.breakthrough, d.partner.quality) : null,
        cls: d.partner ? '' : 'dim', chevron: true, onclick: () => carrySheet(uid, cid, d) }),
      row({ lead: 'list', title: c('cubList'), meta: c('cubListMeta'), chevron: true, onclick: () => A.go(`/p/${uid}/cubs`) }),
    ]));

    A.screen(seq, {
      title: d.name, subtitle: d.detail || `ID ${d.id}`, back: `/p/${uid}/chars`,
      menu: [
        { icon: 'bolt', label: c('maxSkills'), meta: c('maxSkillsMeta'), run: () => change(uid, '/character/skill/max', { id: d.id }, null, A.outcome) },
        { icon: 'plus', label: c('unlockSkills'), meta: c('unlockSkillsMeta'), run: () => change(uid, '/character/skill/unlock', { id: d.id }, null, A.outcome) },
        hasAwaken ? { icon: 'sparkle', label: c('maxAwaken'), meta: c('maxAwakenMeta'), run: () => change(uid, '/character/awaken/max', { id: d.id }, null, A.outcome) } : null,
      ].filter(Boolean),
      body: [
        el('div', { class: 'hero' },
          el('div', { class: 'facts' },
            el('span', {}, t('level'), ' ', el('b', {}, fmt(d.level))),
            el('span', {}, t('quality'), ' ', el('b', {}, fmt(d.quality))),
            el('span', {}, t('grade'), ' ', el('b', {}, fmt(d.grade))),
            d.liberation.length ? el('span', {}, c('liberation'), ' ', el('b', {}, fmt(d.liberateLv))) : null)),
        section(null, list([row({ lead: 'person', title: c('basics'), meta: c('basicsMeta', d.level, d.quality, d.grade), chevron: true,
          onclick: () => basic && A.charSheet(uid, basic) })])),
        skillSections.length ? skillSections : section(c('skills'), empty(c('skills'), null)),
        skillSections.length ? el('p', { class: 'note' }, c('noNames')) : null,
        awakenSection, liberationSection, gearSection, looksSection, cubSection,
      ],
      bar: el('button', { class: 'btn primary', type: 'button', onclick: e => change(uid, '/player/character/max', { id: d.id }, e.currentTarget, A.outcome) },
        icon('bolt'), t('maxOne')),
    });
  });

  function skillSheet(uid, cid, s) {
    if (!s.unlocked) {
      const unlock = el('button', { class: 'btn primary', type: 'button' }, icon('plus'), c('unlockSkills'));
      const sh = sheet({ title: c('skillName', s.tab, s.order), sub: c('skillId', s.options[0] && s.options[0].id),
        body: el('p', {}, s.canUnlock ? c('unlockableText') : (s.liberationStep ? c('liberationOpens', s.liberationStep) + '。' : '') + c('lockedText')),
        footer: s.canUnlock ? [unlock] : null });
      unlock.addEventListener('click', async () => { if (await change(uid, '/character/skill/unlock', { id: Number(cid) }, unlock, A.outcome) !== undefined) sh.close(); });
      return;
    }
    const cap = Math.max(s.cap, 1);
    const ceil = s.ceiling || s.effectMax || cap;
    const st = A.stepper(s.level, { min: 1, max: cap, label: t('level') });
    const pick = s.options.length > 1 ? A.chips(s.options.map(o => ({ value: o.id, label: String(o.id) })), s.skillId, () => {}, c('useSkill')) : null;
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const toMax = el('button', { class: 'btn', type: 'button', disabled: s.level >= cap }, icon('bolt'), t('toLimit'));
    // What the battle uses: the base level plus every bonus, against the skill's limit; follows the stepper.
    const baseOut = el('b', {}, String(s.level));
    const totalOut = el('b', {}, String(s.level + s.bonus));
    const fill = el('span', { class: 'fill' });
    const sources = [['bonusResonance', s.bonusResonance], ['bonusOverrun', s.bonusOverrun], ['bonusBorderPact', s.bonusBorderPact]];
    const bline = (label, value) => el('div', { class: 'bk-row' }, el('span', {}, label), value);
    const breakdown = el('div', { class: 'bk', role: 'group', 'aria-label': c('breakdown') },
      el('div', { class: 'bk-head' }, el('span', {}, c('breakdown')), el('span', {}, c('limit', ceil))),
      bline(c('baseLevel'), baseOut),
      ...sources.filter(([, n]) => n > 0).map(([key, n]) => bline(c(key), el('b', {}, `+${n}`))),
      el('div', { class: 'bk-row total' }, el('span', {}, c('effective')), el('span', {}, totalOut, ` / ${ceil}`)),
      el('span', { class: 'meter', 'aria-hidden': 'true' }, fill));
    const update = () => {
      const base = st.read();
      baseOut.textContent = String(base);
      totalOut.textContent = String(base + s.bonus);
      fill.style.width = `${Math.min(100, Math.round(((base + s.bonus) / ceil) * 100))}%`;
      toMax.disabled = base >= cap;
    };
    st.input.addEventListener('input', update);
    update();
    const sh = sheet({
      title: c('skillName', s.tab, s.order), sub: c('skillId', s.skillId),
      body: el('div', { class: 'form' },
        pick ? el('div', { class: 'field' }, el('span', {}, c('useSkill')), pick.node) : null,
        el('label', { class: 'field' }, el('span', {}, t('level')), st.node,
          el('small', {}, s.cap < 1 ? c('capZero') : c('capNote', cap, ceil, s.bonus)),
          ceil < 35 ? el('small', {}, c('tableEnds', ceil)) : null),
        breakdown),
      footer: [toMax, save],
    });
    toMax.addEventListener('click', () => st.set(cap));
    save.addEventListener('click', () => busy(save, async () => {
      let ok = true;
      if (pick && pick.get() !== s.skillId) ok = await change(uid, '/character/skill/switch', { id: Number(cid), skillId: pick.get() }) !== undefined;
      const skillId = pick ? pick.get() : s.skillId;
      if (ok && st.read() !== s.level) ok = await change(uid, '/character/skill', { id: Number(cid), skillId, level: st.read() }) !== undefined;
      if (ok) sh.close();
    }));
  }

  function awakenSheet(uid, cid, g) {
    if (!g.unlocked && !g.canUnlock) {
      sheet({ title: c('awakenName', g.order), sub: c('skillId', g.options[0].id), body: el('p', {}, c('lockedText')) });
      return;
    }
    const st = A.stepper(Math.max(g.level, 1), { min: 1, max: Math.max(g.max, 1), label: t('level') });
    const pick = g.unlocked && g.options.length > 1 ? A.chips(g.options.map(o => ({ value: o.id, label: String(o.id) })), g.skillId, () => {}, c('useSkill')) : null;
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const toMax = el('button', { class: 'btn', type: 'button' }, icon('bolt'), t('toLimit'));
    const sh = sheet({
      title: c('awakenName', g.order), sub: c('skillId', g.skillId || g.options[0].id),
      body: el('div', { class: 'form' },
        !g.unlocked ? el('p', { class: 'meta' }, c('unlockableText')) : null,
        pick ? el('div', { class: 'field' }, el('span', {}, c('useSkill')), pick.node) : null,
        el('label', { class: 'field' }, el('span', {}, t('level')), st.node, el('small', {}, t('limitIs', g.max)))),
      footer: [toMax, save],
    });
    toMax.addEventListener('click', () => st.set(g.max));
    save.addEventListener('click', () => busy(save, async () => {
      let ok = true;
      if (!g.unlocked || st.read() !== g.level) ok = await change(uid, '/character/awaken', { id: Number(cid), groupId: g.groupId, level: st.read() }) !== undefined;
      if (ok && pick && pick.get() !== g.skillId) ok = await change(uid, '/character/awaken/switch', { id: Number(cid), skillId: pick.get() }) !== undefined;
      if (ok) sh.close();
    }));
  }

  /** A full-screen list of choices; tapping one runs `choose(item)` and closes the list when it succeeds. */
  function choiceSheet({ title, sub, items, current, emptyText, footer, search }) {
    let sh;
    let choosing = false;
    const holder = el('div');
    const field = search ? A.searchField(search, q => draw(q), { autofocus: true }) : null;
    function draw(q = '') {
      const shown = items.filter(x => !q || String(x.id) === q || x.title.toLowerCase().includes(q.toLowerCase()) || (x.meta || '').toLowerCase().includes(q.toLowerCase()));
      holder.fill(shown.length ? list(shown.map(x => row({
        lead: x.lead, title: x.title, meta: x.meta, cls: x.id === current ? 'selected' : '',
        end: x.id === current ? el('span', { class: 'tag brand' }, c('wearing')) : x.end || null,
        // one choice at a time: a double tap must not add (or apply) it twice
        onclick: async ev => {
          if (choosing) return;
          choosing = true;
          const button = ev.currentTarget;
          button.classList.add('busy');
          try { if (await x.choose() !== undefined) await sh.close(); } finally { choosing = false; button.classList.remove('busy'); }
        },
      }))) : empty(emptyText || t('noMatch'), null));
    }
    draw();
    sh = sheet({ title, sub, full: true, body: [field ? el('div', { class: 'searchbar' }, field.node) : null, holder], footer });
    return sh;
  }

  A.choiceSheet = choiceSheet;

  function outfitSheet(uid, cid, d) {
    choiceSheet({
      title: c('outfit'), sub: d.name, current: d.fashionId, emptyText: c('noOutfits'),
      footer: [el('p', { class: 'meta' }, c('outfitHint'))],
      items: d.fashions.map(f => ({ id: f.id, title: f.name, meta: `ID ${f.id}`,
        choose: () => change(uid, '/character/fashion', { id: Number(cid), fashionId: f.id }) })),
    });
  }

  function weaponOutfitSheet(uid, cid, d) {
    choiceSheet({
      title: c('weaponOutfit'), sub: d.name, current: d.weaponFashionId, emptyText: c('noWeaponOutfits'),
      items: [{ id: 0, title: c('defaultLook'), choose: () => change(uid, '/character/weaponfashion', { id: Number(cid), weaponFashionId: 0 }) }]
        .concat(d.weaponFashions.map(f => ({ id: f.id, title: f.name, meta: `ID ${f.id}`,
          choose: () => change(uid, '/character/weaponfashion', { id: Number(cid), weaponFashionId: f.id }) }))),
    });
  }

  async function carrySheet(uid, cid, d) {
    const partners = (await api('GET', '/partners?' + new URLSearchParams({ uid })).catch(e => { fail(e); return null; }));
    if (!partners) return;
    const current = d.partner ? d.partner.id : 0;
    choiceSheet({
      title: c('chooseCub'), sub: d.name, current, emptyText: c('noCubsTitle'),
      items: [{ id: 0, title: c('takeBack'), choose: () => current ? change(uid, '/partner/carry', { partnerId: current, id: 0 }) : true }]
        .concat(partners.items.map(x => ({ id: x.id, title: x.name, meta: [c('cubMeta', x.level, x.levelLimit, x.breakthrough, x.quality), x.carrier && x.characterId !== Number(cid) ? c('withChar', x.carrier) : null].filter(Boolean).join(' · '),
          choose: () => change(uid, '/partner/carry', { partnerId: x.id, id: Number(cid) }) }))),
    });
  }

  // ---- one gear slot ----
  A.route('/p/:uid/c/:cid/s/:site', async ({ uid, cid, site }, seq) => {
    const back = `/p/${uid}/c/${cid}`;
    A.screen(seq, { title: t('loading'), back, body: skeleton(6) });
    const d = await detail(uid, cid);
    const n = Number(site);
    const slotName = n === 0 ? c('weapon') : c('memory', n);
    const x = (d.gear.find(g => g.site === n) || {}).equip;
    const changeBtn = el('button', { class: 'btn primary', type: 'button', onclick: () => gearPicker(uid, cid, n, slotName, d.name) }, icon('sword'), c('change'));
    if (!x) {
      A.screen(seq, { title: slotName, subtitle: d.name, back, body: empty(c('emptySlot'), c('emptySlotText')), bar: changeBtn });
      return;
    }
    // The same piece view as the equipment list, with this slot's own back, title and "Change" bar.
    const full = await A.gearDetail(uid, x.id);
    await A.gearScreen(seq, uid, full, {
      back, title: slotName, subtitle: d.name, bar: changeBtn,
      menu: n > 0 ? [{ icon: 'close', label: c('takeOff'), run: async () => { if (await change(uid, '/character/gear/off', { equipId: x.id }) !== undefined) A.back(back); } }] : [],
    });
    if (n === 0) document.querySelector('#screen').append(el('p', { class: 'note' }, c('takeOffWeapon')));
  });

  async function gearPicker(uid, cid, site, slotName, charName) {
    let items;
    try { items = (await api('GET', '/character/gear/candidates?' + new URLSearchParams({ uid, id: cid, site }))).items; } catch (e) { fail(e); return; }
    choiceSheet({
      title: c('chooseGear', slotName), sub: charName, emptyText: c('noCandidates'), search: site === 0 ? null : t('filterEquips'),
      footer: site === 0 ? [el('p', { class: 'meta' }, c('swapNote'))] : null,
      items: items.map(g => ({ id: g.id, title: g.name, meta: [g.quality ? c('rarity', g.quality) : null, c('gearMetaShort', g.level, g.breakthrough), g.wearer ? c('wornByOther', g.wearer) : null].filter(Boolean).join(' · '),
        choose: () => change(uid, '/character/gear', { id: Number(cid), equipId: g.id }) })),
    });
  }

  // ---- the player's CUBs ----
  const cubSort = new Map();
  const cubRanks = ['—', 'B', 'A', 'S', 'SS', 'SSS', 'SSS+'];
  const cubRankTones = ['', 'green', 'blue', 'purple', 'gold', 'orange', 'red'];
  const cubEnhancementTones = ['', 'green', 'blue', 'purple', 'orange'];
  A.searchAdd([['cubs', c('cubs'), 'cub']]);
  A.route('/p/:uid/cubs', async ({ uid }, seq) => {
    A.screen(seq, { title: c('cubs'), back: `/p/${uid}`, body: skeleton(6) });
    const [r, p] = await Promise.all([api('GET', '/partners?' + new URLSearchParams({ uid })), A.player(uid)]);
    const items = r.items;
    const holder = el('div');
    const search = A.searchField(c('filterCubs'), draw);
    const openCub = x => cubSheet(uid, x, p);
    const columns = [
      { label: 'Id', value: x => x.id, sortable: true, render: (_, id) => el('span', { class: 'num' }, id) },
      { label: t('name'), value: x => x.name, sortable: true, render: x =>
        el('button', { type: 'button', class: 'cub-table-name', onclick: () => openCub(x) }, icon('cub'), x.name) },
      { label: t('evolution'), value: x => `${x.quality} ${x.star}`, sortable: true, render: x =>
        el('span', { class: 'progression-tone', 'data-tone': cubRankTones[x.quality] }, (cubRanks[x.quality] || '—') + (x.star || '')) },
      { label: t('gr.enhancement'), value: x => x.enhancementLevel, sortable: true, render: (x, level) =>
        el('span', { class: 'progression-tone num', 'data-tone': cubEnhancementTones[Math.min(4, Math.max(0, x.breakthrough))] }, fmt(level)) },
      { label: t('gr.wornLabel'), value: x => x.carrier || null, sortable: true, render: (_, carrier) =>
        carrier ? el('span', { class: 'gear-table-wearer' }, icon('person'), carrier) : '—' },
    ];
    const remove = A.once(async x => {
      if (await A.confirm({ title: c('removeCub', x.name), body: c('removeCubBody'), ok: t('remove'), danger: true }))
        await change(uid, '/partner/remove', { partnerId: x.id }, null, A.outcome);
    });
    function draw(query = '') {
      const q = query.toLowerCase();
      const matches = items.filter(x => !q || String(x.id).includes(q) || x.name.toLowerCase().includes(q) || x.carrier?.toLowerCase().includes(q));
      if (!matches.length) {
        holder.fill(items.length ? empty(t('noMatch'), t('noMatchText')) : empty(c('noCubsTitle'), c('noCubsText')));
        return;
      }
      const table = A.dataTable(columns, matches, {
        onClick: openCub, sort: cubSort.get(uid), onSort: sort => cubSort.set(uid, sort),
        contextActions: x => x.characterId ? [] : [[{ label: t('remove'), icon: 'trash', danger: true, disabled: x.locked || x.inTeam, run: () => remove(x) }]],
      });
      table.classList.add('cub-table');
      holder.fill(el('h2', { class: 'label' }, c('ownedCubs', fmt(matches.length))), table);
    }
    draw();
    A.screen(seq, {
      title: c('cubs'), subtitle: p.profile.name, back: `/p/${uid}`,
      menu: [
        { icon: 'plus', label: t('bk.act')['cubs.add'][0], meta: t('bk.act')['cubs.add'][1], run: () => A.openBulk(uid, 'cubs.add', `/p/${uid}/cubs`) },
        { icon: 'bolt', label: t('bk.act')['cubs.max'][0], meta: t('bk.act')['cubs.max'][1], run: () => A.openBulk(uid, 'cubs.max', `/p/${uid}/cubs`) },
      ],
      body: [el('div', { class: 'searchbar' }, search.node), holder],
      bar: el('button', { class: 'btn primary', type: 'button', onclick: () => addCub(uid) }, icon('plus'), c('addCub')),
    });
  });

  function cubSheet(uid, x, p) {
    const st = A.stepper(x.level, { min: 1, max: Math.max(x.levelLimit, 1), label: t('level') });
    const limitText = el('small', {}, t('limitIs', x.levelLimit));
    const link = A.linkLevelCap(x.breakthroughs, x.levelCaps, st, limitText, x.level);
    const bt = A.chips(x.breakthroughs.map(v => ({ value: v, label: String(v) })), x.breakthrough, link.onBreakthrough, c('overclock'));
    const q = A.chips(x.qualities.map(v => ({ value: v, label: String(v) })), x.quality, () => {}, c('quality'));
    const skillSteppers = x.skills.map(s => ({ s, st: A.stepper(s.level, { min: 1, max: Math.max(s.max, 1), label: s.name || `ID ${s.id}` }) }));
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const max = el('button', { class: 'btn', type: 'button' }, icon('bolt'), c('maxCub'));
    const send = el('button', { class: 'btn text', type: 'button' }, icon('person'), c('sendWith'));
    const wear = el('button', { class: 'btn text', type: 'button' }, icon('sparkle'), t('gr.cubSkills'));
    const sh = sheet({
      title: x.name, sub: `ID ${x.templateId} · #${x.id}`,
      body: el('div', { class: 'form' },
        el('div', { class: 'field' }, el('span', {}, c('overclock')), bt.node),
        el('label', { class: 'field' }, el('span', {}, t('level')), st.node, limitText),
        x.qualities.length ? el('div', { class: 'field' }, el('span', {}, c('quality')), q.node) : null,
        skillSteppers.map(({ s, st: ss }) => el('label', { class: 'field' },
          el('span', {}, `${s.type === 1 ? c('mainSkill') : c('passiveSkill')} · ${s.name || 'ID ' + s.id}`), ss.node, el('small', {}, t('limitIs', s.max)))),
        el('div', { class: 'inline-actions' }, wear, send)),
      footer: [max, save],
    });
    save.addEventListener('click', () => busy(save, async () => {
      const body = { partnerId: x.id };
      if (q.get() !== x.quality) body.quality = q.get();
      // the level goes only when it was changed (or capped down by a lower overclock), so lowering never sends a stale level
      if (bt.get() !== x.breakthrough) body.breakthrough = bt.get();
      const level = link.levelToSend();
      if (level !== undefined) body.level = level;
      let ok = true;
      if (Object.keys(body).length > 1) ok = await change(uid, '/partner/set', body) !== undefined;
      for (const { s, st: ss } of skillSteppers) {
        if (!ok) break;
        if (ss.read() !== s.level) ok = await change(uid, '/partner/skill', { partnerId: x.id, skillId: s.id, level: ss.read() }) !== undefined;
      }
      if (ok) sh.close();
    }));
    max.addEventListener('click', async () => { if (await change(uid, '/partner/max', { partnerId: x.id }, max, A.outcome) !== undefined) sh.close(); });
    wear.addEventListener('click', async () => { await sh.close(); A.cubSkillsSheet(uid, x); });
    send.addEventListener('click', async () => {
      await sh.close();
      choiceSheet({
        title: c('sendWith'), sub: x.name, current: x.characterId || null,
        search: t('filterOwned'),
        items: [{ id: 0, title: c('takeBack'), choose: () => change(uid, '/partner/carry', { partnerId: x.id, id: 0 }) }]
          .concat(p.characters.map(ch => ({ id: ch.id, title: A.nameOf(ch), meta: `ID ${ch.id}`, choose: () => change(uid, '/partner/carry', { partnerId: x.id, id: ch.id }) }))),
      });
    });
  }

  async function addCub(uid) {
    let items;
    try { items = (await api('GET', '/partners/catalog')).items; } catch (e) { fail(e); return; }
    choiceSheet({
      title: c('addCub'), search: c('searchCubs'),
      items: items.map(x => ({ id: x.id, title: x.name, meta: [x.detail, `ID ${x.id}`].filter(Boolean).join(' · '), lead: 'plus',
        choose: () => change(uid, '/partner', { templateId: x.id }) })),
    });
  }
})();
