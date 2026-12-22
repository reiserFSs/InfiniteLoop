'use strict';
// Bulk actions (まとめて操作): every "unlock all" and "max everything" step in one list with what each would change now,
// then a preview worked out on the server by the same code that applies it, and one change that one undo takes back.
// Each screen's own menu opens the same preview (A.openBulk), so there is one way to do a bulk step everywhere.
(() => {
  const A = window.App;
  const { t, el, icon, api, row, list, section, empty, skeleton, fmt, confirm, toast, fail, busy } = A;

  const STRINGS = {
    ja: {
      bk: {
        title: 'まとめて操作', hubMeta: '全キャラ追加・最大育成・見た目の全開放など',
        intro: '押すと、先に変わる内容と件数を確認できます。適用は 1 回の「元に戻す」で全部戻せます。',
        groups: { build: '育成をまとめて', characters: 'キャラ', equipment: '装備', cubs: 'CUB', items: 'アイテム', looks: '見た目', progress: '進み具合' },
        act: {
          'build.all': ['全部まとめて最大まで育てる', '持っているキャラ・装備・CUB を最大に。スキルは上限まで'],
          'characters.add': ['全キャラを追加', 'まだいないキャラを全員追加'],
          'characters.max': ['所持キャラを全員最大に', 'レベル・ランク・階級・スキル（上限まで）'],
          'equipment.add': ['全装備を追加', 'まだない武器・意識を 1 つずつ'],
          'equipment.max': ['所持装備を全部最大に', '突破・レベル・共鳴・超越'],
          'cubs.add': ['全 CUB を追加', 'まだいない CUB を 1 体ずつ'],
          'cubs.max': ['所持 CUB を全部最大に', 'レベル・突破・品質・スキル'],
          'items.fill': ['全アイテムを上限まで', '上限より多いものはそのまま'],
          'looks.all': ['見た目を全部開放', 'コーデ・アイコン・メダル・プレート・称号・チャット枠・スタンプ・武器コーデ'],
          'looks.coating': ['武器コーデを全部開放', '期限つきは無期限に'],
          'stages.all': ['全ステージを星 3 クリアに', 'メイン・サイドの通常ステージ。今の記録は消しません'],
          'awareness.clear': ['国境協定の全章をクリア済みに', 'まだクリアしていない章だけ'],
        },
        lookAct: k => [`${t('kinds.' + k)}を全部開放`, '持っていないものだけ'],
        line: {
          'character.added': '追加するキャラ', 'character.maxed': '最大にするキャラ', 'equip.added': '追加する装備', 'equip.maxed': '最大にする装備',
          'skill.capped': 'スキルを上限に合わせるキャラ', 'cub.added': '追加する CUB', 'cub.maxed': '最大にする CUB',
          'item.filled': '上限まで増やすアイテム', 'coating.unlocked': '開放する武器コーデ', 'look.coating': '武器コーデ',
          'stage.added': '新しくクリアにするステージ', 'stage.raised': '星 3 クリアに上げるステージ', 'stage.hidden': '開く隠しステージ',
          'chapter.cleared': 'クリア済みにする章',
        },
        lineLook: k => t('kinds.' + k),
        more: n => `ほか ${n} 件`, count: n => `${n} 件`, done0: '済み', blocked: 'できない',
        blockedWhy: { 'no-game-data': 'ゲームのデータがまだありません', 'not-allowed': 'ゲームの規則でできません' },
        note: {
          'cub.incomplete': n => `表がそろっていない CUB ${n} 体はそのままにします。`,
          unsupported: (k, n) => `${t('kinds.' + k)}のうち、サーバーが付与できない ${n} 件は除きます。`,
        },
        capNote: 'スキルは加算を含めた上限（Lv 35 か表の最後）までです。装備の共鳴で超える分は基本レベルを下げて合わせます。',
        againNote: 'もう一度実行しても重複はしません（足りない分だけ足します）。',
        changes: '変更', nothing: '変更はありません', allDone: 'すべて済んでいます', allDoneText: 'この操作で変わるものはありません。',
        applyBtn: n => `${n} 件を適用`, confirmTitle: name => `${name}`, confirmBody: n => `${n} 件変えます。1 回の「元に戻す」で全部戻せます。`,
        ok: '適用する', done: (name, n) => `${name}：${n} 件変えました`, loading: '変わる内容を確認しています',
      },
    },
    en: {
      bk: {
        title: 'Bulk actions', hubMeta: 'Add every character, max everything, unlock all looks…',
        intro: 'Each one shows what changes and how many before anything is saved. One undo takes an applied action back.',
        groups: { build: 'Build everything', characters: 'Characters', equipment: 'Equipment', cubs: 'CUBs', items: 'Items', looks: 'Looks', progress: 'Progress' },
        act: {
          'build.all': ['Max out everything owned', 'Characters, equipment and CUBs to the top; skills to their limit'],
          'characters.add': ['Add every character', 'Everyone not owned yet'],
          'characters.max': ['Max every owned character', 'Level, rank, grade, skills (to the limit)'],
          'equipment.add': ['Add every piece of equipment', 'One of each weapon and memory not owned'],
          'equipment.max': ['Max every owned piece', 'Breakthrough, level, resonance, overrun'],
          'cubs.add': ['Add every CUB', 'One of each CUB not owned'],
          'cubs.max': ['Max every owned CUB', 'Level, overclock, quality, skills'],
          'items.fill': ['Fill every item to its limit', 'Anything above the limit stays'],
          'looks.all': ['Unlock every look', 'Outfits, portraits, medals, nameplates, titles, chat boards, emojis, weapon outfits'],
          'looks.coating': ['Unlock every weapon outfit', 'Timed ones become permanent'],
          'stages.all': ['Three-star every stage', 'Main and side stages; existing records stay'],
          'awareness.clear': ['Mark every Border Pact chapter cleared', 'Only chapters not cleared yet'],
        },
        lookAct: k => [`Unlock all ${t('kinds.' + k).toLowerCase()}`, 'Only what is not owned yet'],
        line: {
          'character.added': 'Characters added', 'character.maxed': 'Characters maxed', 'equip.added': 'Equipment added', 'equip.maxed': 'Equipment maxed',
          'skill.capped': 'Skills fitted to the limit', 'cub.added': 'CUBs added', 'cub.maxed': 'CUBs maxed',
          'item.filled': 'Items filled to the limit', 'coating.unlocked': 'Weapon outfits unlocked', 'look.coating': 'Weapon outfits',
          'stage.added': 'Stages newly cleared', 'stage.raised': 'Stages raised to three stars', 'stage.hidden': 'Hidden stages opened',
          'chapter.cleared': 'Chapters marked cleared',
        },
        lineLook: k => t('kinds.' + k),
        more: n => `and ${n} more`, count: n => `${n}`, done0: 'Done', blocked: 'Not possible',
        blockedWhy: { 'no-game-data': 'No game data yet', 'not-allowed': "The game's rules refuse it" },
        note: {
          'cub.incomplete': n => `${n} CUBs with incomplete tables stay as they are.`,
          unsupported: (k, n) => `${n} ${t('kinds.' + k).toLowerCase()} the server cannot award are left out.`,
        },
        capNote: 'Skills go to their limit with bonuses counted (Lv 35 or the end of the table); what resonance adds past it comes off the base level.',
        againNote: 'Running it again adds nothing twice (only what is missing).',
        changes: 'Changes', nothing: 'Nothing to change', allDone: 'All done', allDoneText: 'This action has nothing left to change.',
        applyBtn: n => `Apply ${n} changes`, confirmTitle: name => `${name}?`, confirmBody: n => `${n} changes. One undo takes all of them back.`,
        ok: 'Apply', done: (name, n) => `${name}: ${n} changes`, loading: 'Working out what changes',
      },
    },
  };
  const own = STRINGS[A.T.lang] || STRINGS.en;
  A.T.bk = own.bk;
  const b = (key, ...args) => t('bk.' + key, ...args);

  const GROUPS = ['build', 'characters', 'equipment', 'cubs', 'items', 'looks', 'progress'];
  const LEAD = { build: 'bolt', characters: 'person', equipment: 'sword', cubs: 'cub', items: 'box', looks: 'sparkle', progress: 'flag' };
  const SKILL_ACTIONS = new Set(['build.all', 'characters.max', 'equipment.max']);
  const label = key => key.startsWith('looks.') && !own.bk.act[key] ? own.bk.lookAct(key.slice(6)) : own.bk.act[key] || [key, ''];
  const lineLabel = kind => kind.startsWith('look.') && !own.bk.line[kind] ? own.bk.lineLook(kind.slice(5)) : own.bk.line[kind] || kind;
  const noteText = n => n.kind.startsWith('look.unsupported.') ? own.bk.note.unsupported(n.kind.slice(17), fmt(n.count))
    : own.bk.note[n.kind] ? own.bk.note[n.kind](fmt(n.count)) : null;

  /** The action's name in the page language, for history notes. */
  A.bulkLabel = key => label(key)[0];

  // Where each action's screen goes back to: the screen it was opened from, or the bulk list.
  const backs = new Map();
  /** Opens one bulk action's preview; `back` is the path to return to (defaults to the bulk list). */
  A.openBulk = (uid, action, back) => { backs.set(`${uid}:${action}`, back || null); A.go(`/p/${uid}/bulk/${action}`); };

  const status = a => a.blocked ? el('span', { class: 'tag warn' }, b('blocked'))
    : a.changes > 0 ? el('span', { class: 'tag brand' }, b('count', fmt(a.changes))) : el('span', { class: 'tag good' }, icon('check'), b('done0'));

  // ---- the list ----
  A.route('/p/:uid/bulk', async ({ uid }, seq) => {
    A.screen(seq, { title: b('title'), back: `/p/${uid}`, body: skeleton(10) });
    const [p, data] = await Promise.all([A.player(uid), api('GET', '/bulk?' + new URLSearchParams({ uid }))]);
    const actions = data.actions;
    A.screen(seq, {
      title: b('title'), subtitle: p.profile.name, back: `/p/${uid}`,
      body: [
        el('p', { class: 'note' }, b('intro')),
        GROUPS.map(group => {
          const rows = actions.filter(a => a.group === group).map(a => {
            const [title, meta] = label(a.action);
            return row({
              lead: LEAD[group], title, cls: a.blocked ? 'dim' : '',
              meta: a.blocked ? (own.bk.blockedWhy[a.blocked] || a.blocked) : meta,
              end: status(a), chevron: true, onclick: () => A.openBulk(uid, a.action, `/p/${uid}/bulk`),
            });
          });
          return rows.length ? section(t('bk.groups.' + group), list(rows)) : null;
        }),
      ],
    });
  });

  // ---- one action: what changes, then apply ----
  async function applyNow(uid, action, report, button) {
    const [title] = label(action);
    if (!await confirm({ title: b('confirmTitle', title), body: b('confirmBody', fmt(report.changes)), ok: b('ok') })) return;
    await busy(button, async () => {
      try {
        const data = await api('POST', '/bulk', { uid: Number(uid), action });
        A.forgetPlayer(uid);
        toast(b('done', title, fmt(data.result.changed)));
        A.render();
      } catch (e) { fail(e); }
    });
  }

  const lineRow = (line, group) => row({
    lead: LEAD[group] || 'check', title: lineLabel(line.kind),
    meta: line.samples.length ? line.samples.join(t('listSep')) + (line.count > line.samples.length ? t('listSep') + b('more', fmt(line.count - line.samples.length)) : '') : null,
    end: el('span', { class: 'value' }, fmt(line.count)),
  });

  A.route('/p/:uid/bulk/:action', async ({ uid, action }, seq) => {
    const back = backs.get(`${uid}:${action}`) || `/p/${uid}/bulk`;
    const [title, meta] = label(action);
    A.screen(seq, { title, back, body: [el('p', { class: 'note' }, b('loading')), skeleton(6)] });
    const [p, data] = await Promise.all([A.player(uid), api('GET', '/bulk/preview?' + new URLSearchParams({ uid, action }))]);
    const report = data.report;
    const group = action.split('.')[0] === 'looks' ? 'looks' : { build: 'build', characters: 'characters', equipment: 'equipment', cubs: 'cubs', items: 'items' }[action.split('.')[0]] || 'progress';
    const notes = report.notes.map(noteText).filter(Boolean);
    A.screen(seq, {
      title, subtitle: p.profile.name, back,
      body: [
        el('div', { class: 'hero' }, el('div', { class: 'facts' },
          el('span', {}, meta),
          el('span', {}, b('changes'), ' ', el('b', {}, b('count', fmt(report.changes)))))),
        report.changes > 0 ? section(null, list(report.lines.map(line => lineRow(line, group)))) : empty(b('allDone'), b('allDoneText')),
        notes.map(n => el('p', { class: 'note' }, n)),
        SKILL_ACTIONS.has(action) ? el('p', { class: 'note' }, b('capNote')) : null,
        el('p', { class: 'note' }, b('againNote')),
      ],
      bar: report.changes > 0
        ? el('button', { class: 'btn primary', type: 'button', onclick: e => applyNow(uid, action, report, e.currentTarget) }, icon('check'), b('applyBtn', fmt(report.changes)))
        : el('button', { class: 'btn', type: 'button', disabled: true }, b('nothing')),
    });
  });

  // ---- the hub entry: first row of 編集する, and the search ----
  A.hubAdd({ slot: 'edit', order: -10, rows: (uid, p) => (!p.hasInventory || !p.hasCharacters) ? null
    : [row({ lead: 'bolt', title: b('title'), meta: b('hubMeta'), chevron: true, onclick: () => A.go(`/p/${uid}/bulk`) })] });
  A.searchAdd([['bulk', b('title'), 'bolt']]);
})();
