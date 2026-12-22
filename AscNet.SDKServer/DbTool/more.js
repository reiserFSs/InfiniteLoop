'use strict';
// More of a player's game data, each with its own screen: the look (portrait, frame, medal, chat board, support
// character, birthday, gender, main scene, interface coating), sign-ins, research pity and the battle pass. Also the
// hub's search inside one player and its "recent changes" list.
(() => {
  const A = window.App;
  const T = A.T;
  const { el, icon, api, row, list, section, empty, skeleton, fmt, unixTime, dateTime, sheet, confirm, toast, fail } = A;

  // ---- strings (kept with the screens that use them) ----
  const STRINGS = {
    ja: {
      hubMore: 'そのほかの設定',
      look: 'プロフィールの表示', lookMeta: 'アイコン、フレーム、メダル、誕生日、背景',
      signIns: 'サインイン', signInsMeta: '今日の受け取りをやり直す',
      pity: '研究の天井', pityMeta: '最高ランクが出るまでの回数',
      passport: 'バトルパス', passportMeta: 'レベル、上位パス、報酬の受け取り',
      recent: '最近の変更', recentNone: 'このプレイヤーへの変更はまだありません。', allHistory: '変更履歴をすべて見る',
      searchInPlayer: 'このプレイヤーの中を探す', searchPlaceholder: 'アイテム・キャラ・装備・画面の名前', searchHint: '名前か ID を入力すると、持っている物と画面から探します。',
      groupScreens: '画面', groupItems: '所持品', groupChars: 'キャラ', groupEquips: '装備',
      none: 'なし', choose: '選ぶ', current: '使用中', notOwnedAny: '持っているものがありません。',
      lookNote: 'ゲーム内で選べるものだけを表示しています。選ぶとすぐ保存されます。',
      portrait: 'アイコン', frame: 'フレーム', medal: '表示するメダル', chatBoard: 'チャットの吹き出し', assist: 'サポートキャラ',
      birthday: '誕生日', gender: '性別', background: 'メイン画面の背景', skin: 'インターフェースのコーデ',
      notSet: '未設定', month: '月', day: '日', birthdayValue: (m, d) => `${m}月${d}日`,
      genders: { 1: '男性', 2: '女性', 3: '非公開' }, genderNote: 'ゲーム内で最初に性別を決めたときの報酬は付きません。',
      lookSaved: '変更しました。変更履歴から元に戻せます。', findOption: '名前で絞り込む',
      signInMeta: (n, total, last) => `${n} / ${total} 日 · 最後の受け取り ${last}`,
      signInDaily: (n, last) => `通算 ${n} 日 · 最後の受け取り ${last}`, homeScreen: 'メイン画面',
      claimedToday: '今日は受け取り済み', notClaimedToday: '今日はまだ', complete: '完了', eventSign: 'イベント',
      reopenTitle: '今日の分をもう一度受け取れるようにしますか？', reopenBody: '次にゲームで受け取ると、次の日の報酬が入ります。受け取った日数と報酬はそのままです。',
      reopenOk: '受け取れるようにする', reopenDone: '今日の分をもう一度受け取れます。', notYetToday: '今日の分はまだ受け取っていないので、そのまま受け取れます。',
      noSignIns: 'サインインの記録がありません', noSignInsText: 'ゲームで一度受け取るとここに並びます。',
      pityNote: '一度でも引いたことのある研究だけが並びます。上限の回数はゲームが決めたままです。',
      pityLeft: (left, misses, limit) => `最高ランクまで あと ${left} 回（${misses} / ${limit}）`,
      guaranteedTag: '次は目標確定', misses: '最後に最高ランクが出てから引いた回数', lowerMisses: '最後に一つ下のランク以上が出てから引いた回数',
      guaranteed: '次の最高ランクは目標が確定', yes: 'はい', no: 'いいえ', nearCap: '天井の手前（あと1回）', resetZero: '0 に戻す',
      noPity: 'まだ研究を引いていません', noPityText: 'ゲームで一度引くとここで回数を変えられます。',
      season: 'シーズン', passLevel: 'パスのレベル', exp: '経験値', tiers: 'パスの種類', free: '無料', owned: '有効', notBought: '未購入',
      tierMeta: (claimed, total) => `報酬 ${claimed} / ${total} 受け取り済み`,
      passportClosed: 'いま開いているシーズンがありません', passportClosedText: 'シーズン中にこのプレイヤーがゲームに入ると、ここで変えられます。',
      unlockTier: 'このパスを有効にする（費用なし）', unlockTierBody: '購入したときと同じ報酬が入ります。変更履歴から元に戻せます。', unlockTierOk: '有効にする',
      resetClaims: '報酬をもう一度受け取れるようにする', resetClaimsBody: 'このパスで受け取ったレベル報酬を、ゲームでもう一度受け取れる状態に戻します。',
      resetClaimsOk: '受け取れるようにする', setLevel: 'レベルを保存', levelMax: '最大', changeLevel: 'レベルを変える',
      tierUnlocked: 'パスを有効にしました。', claimsReset: 'もう一度受け取れるようにしました。', nothingChanged: '変更はありませんでした。',
      errors: {
        'not-started': 'まだゲームで使われていません。', 'not-claimed-today': '今日の分はまだ受け取っていないので、そのまま受け取れます。',
        'bad-date': 'その日付はありません。', 'bad-gender': '性別が正しくありません。', 'bad-sign-in': 'そのサインインはありません。',
        'no-season': 'いま開いているシーズンがないか、このプレイヤーが今のシーズンでまだゲームに入っていません。',
        'bad-tier': 'そのパスはありません。', already: 'すでに有効です。', 'bad-flag': 'はいかいいえで選んでください。',
      },
    },
    en: {
      hubMore: 'More settings',
      look: 'Profile display', lookMeta: 'Portrait, frame, medal, birthday, scene',
      signIns: 'Sign-ins', signInsMeta: 'Claim today\'s reward again',
      pity: 'Research pity', pityMeta: 'Pulls until the top rank',
      passport: 'Battle pass', passportMeta: 'Level, paid tiers, rewards',
      recent: 'Recent changes', recentNone: 'No changes to this player yet.', allHistory: 'See all history',
      searchInPlayer: 'Search this player', searchPlaceholder: 'Item, character, equipment or screen', searchHint: 'Type a name or ID to search what the player owns and the screens.',
      groupScreens: 'Screens', groupItems: 'Items', groupChars: 'Characters', groupEquips: 'Equipment',
      none: 'None', choose: 'Choose', current: 'In use', notOwnedAny: 'The player owns none.',
      lookNote: 'Only what the game lets the player pick is shown. Picking saves at once.',
      portrait: 'Portrait', frame: 'Frame', medal: 'Medal on show', chatBoard: 'Chat bubble', assist: 'Support character',
      birthday: 'Birthday', gender: 'Gender', background: 'Main scene', skin: 'Interface coating',
      notSet: 'Not set', month: 'Month', day: 'Day', birthdayValue: (m, d) => `${m}/${d}`,
      genders: { 1: 'Male', 2: 'Female', 3: 'Undisclosed' }, genderNote: 'The reward for first choosing a gender in the game is not given.',
      lookSaved: 'Changed. You can undo it from History.', findOption: 'Filter by name',
      signInMeta: (n, total, last) => `${n} / ${total} days · last claim ${last}`,
      signInDaily: (n, last) => `${n} days in all · last claim ${last}`, homeScreen: 'Home screen',
      claimedToday: 'Claimed today', notClaimedToday: 'Not yet today', complete: 'Done', eventSign: 'Event',
      reopenTitle: 'Let the player claim today again?', reopenBody: 'Their next claim in the game gives the next day\'s reward. Days claimed and rewards stay as they are.',
      reopenOk: 'Allow again', reopenDone: 'Today can be claimed again.', notYetToday: 'Today has not been claimed yet, so it can already be claimed.',
      noSignIns: 'No sign-ins yet', noSignInsText: 'They appear here after the first claim in the game.',
      pityNote: 'Only research the player has drawn from is listed. The limit stays as the game rolled it.',
      pityLeft: (left, misses, limit) => `${left} pulls to the top rank (${misses} / ${limit})`,
      guaranteedTag: 'Next is the target', misses: 'Pulls since the last top-rank result', lowerMisses: 'Pulls since the last second-rank-or-better result',
      guaranteed: 'The next top rank is the target', yes: 'Yes', no: 'No', nearCap: 'One pull from the limit', resetZero: 'Back to 0',
      noPity: 'No research drawn yet', noPityText: 'After a pull in the game, the counts can be changed here.',
      season: 'Season', passLevel: 'Pass level', exp: 'Experience', tiers: 'Pass tiers', free: 'Free', owned: 'Active', notBought: 'Not bought',
      tierMeta: (claimed, total) => `${claimed} / ${total} rewards claimed`,
      passportClosed: 'No season is open', passportClosedText: 'When the player enters the game during a season, it can be changed here.',
      unlockTier: 'Activate this pass (no cost)', unlockTierBody: 'The player gets what buying it gives. You can undo it from History.', unlockTierOk: 'Activate',
      resetClaims: 'Make the rewards claimable again', resetClaimsBody: 'The level rewards claimed on this pass become claimable again in the game.',
      resetClaimsOk: 'Make claimable', setLevel: 'Save level', levelMax: 'Max', changeLevel: 'Change level',
      tierUnlocked: 'Pass activated.', claimsReset: 'The rewards can be claimed again.', nothingChanged: 'Nothing changed.',
      errors: {
        'not-started': 'Not used in the game yet.', 'not-claimed-today': 'Today has not been claimed yet, so it can already be claimed.',
        'bad-date': 'That date does not exist.', 'bad-gender': 'That gender is not valid.', 'bad-sign-in': 'There is no such sign-in.',
        'no-season': 'No season is open, or the player has not entered the game this season.',
        'bad-tier': 'There is no such pass.', already: 'Already active.', 'bad-flag': 'Choose yes or no.',
      },
    },
  };
  const S = STRINGS[T.lang] || STRINGS.en;
  Object.assign(T.errors, S.errors);
  // This file's own strings first, then the shared ones.
  const t = (key, ...args) => Object.prototype.hasOwnProperty.call(S, key)
    ? (typeof S[key] === 'function' ? S[key](...args) : S[key]) : A.t(key, ...args);

  // ---- data ----
  const moreCache = new Map(); // uid -> Promise<more>
  function more(uid, fresh) {
    if (fresh || !moreCache.has(uid)) {
      const p = api('GET', '/player/more?' + new URLSearchParams({ uid })).then(r => r.more);
      moreCache.set(uid, p);
      p.catch(() => moreCache.delete(uid));
    }
    return moreCache.get(uid);
  }
  A.onForget(uid => { if (uid == null) moreCache.clear(); else moreCache.delete(uid); });
  /** Saves through the player page's writer, so the player's data and this screen reload together. */
  function save(uid, path, body, button, message) {
    moreCache.delete(uid);
    return A.writePlayer(uid, path, body, button, message);
  }
  const done = msg => r => (r && r.documents === 0 ? t('nothingChanged') : msg);

  // ---- a list to pick one option from; picking saves at once ----
  function pickSheet({ title, options, current, onPick, searchable }) {
    const holder = el('div');
    let query = '';
    const draw = () => {
      const shown = options.filter(o => !query || String(o.value) === query || o.label.toLowerCase().includes(query.toLowerCase()));
      holder.fill(shown.length ? list(shown.map(o => row({
        title: o.label, meta: o.meta || (o.value ? `ID ${o.value}` : null), cls: o.value === current ? 'selected' : '',
        end: o.value === current ? el('span', { class: 'tag brand' }, t('current')) : null,
        label: o.value === current ? `${o.label} (${t('current')})` : null,
        onclick: async () => { if (o.value === current) { await s.close(); return; } if (await onPick(o.value) !== undefined) s.close(); },
      }))) : empty(options.length ? t('noMatch') : t('notOwnedAny')));
    };
    const search = searchable ? A.searchField(t('findOption'), q => { query = q; draw(); }) : null;
    const s = sheet({ title, full: options.length > 8, body: [search ? el('div', { class: 'searchbar' }, search.node) : null, holder] });
    draw();
    return s;
  }

  // ---- the look ----
  A.route('/p/:uid/look', async ({ uid }, seq) => {
    A.screen(seq, { title: t('look'), back: `/p/${uid}`, body: skeleton(9) });
    const [p, m, owned, medals] = await Promise.all([A.player(uid), more(uid),
      api('GET', '/player/cosmetics?' + new URLSearchParams({ uid })).then(r => r.owned), A.catalog('medal').catch(() => null)]);
    const look = m.look;
    if (!look) { A.screen(seq, { title: t('look'), back: `/p/${uid}`, body: empty(t('noGameDataTitle'), t('noGameData')) }); return; }
    const named = (opts, id) => (opts.find(o => o.value === id) || {}).label;
    const portraits = look.portraits.map(o => ({ value: o.id, label: o.name }));
    const frames = look.frames.map(o => ({ value: o.id, label: o.name }));
    const medalOpts = [{ value: 0, label: t('none') }].concat((owned.medal || []).map(x => ({ value: x.id, label: medals && medals.byId.get(x.id) ? medals.byId.get(x.id).name : '#' + x.id })));
    const boardOpts = [{ value: 0, label: t('none') }].concat((owned.chatboard || []).map(x => ({ value: x.id, label: '#' + x.id })));
    const charOpts = p.characters.map(c => ({ value: c.id, label: A.nameOf(c), meta: `Lv ${c.level} · ID ${c.id}` }));
    const scenes = look.backgrounds.map(o => ({ value: o.id, label: o.name }));
    const skins = look.skins.map(o => ({ value: o.id, label: o.name }));
    // no support character set: nothing is marked as in use, so every character can be picked
    const assistId = look.assistCharacterId || 0;
    const set = (field, title) => value => save(uid, '/player/look', { [field]: value }, null, done(t('lookSaved')));
    const pickRow = (lead, label, opts, current, field, searchable) => row({
      lead, title: label, meta: named(opts, current) || (current ? '#' + current : t('notSet')), chevron: true,
      onclick: () => pickSheet({ title: label, options: opts, current, onPick: set(field), searchable }),
    });
    A.screen(seq, {
      title: t('look'), subtitle: p.profile.name, back: `/p/${uid}`,
      body: [
        el('p', { class: 'note' }, t('lookNote')),
        section(t('profile'), list([
          pickRow('person', t('portrait'), portraits, look.headPortraitId, 'headPortraitId', true),
          pickRow('sparkle', t('frame'), frames, look.headFrameId, 'headFrameId', true),
          pickRow('star', t('medal'), medalOpts, look.medalId, 'medalId', true),
          pickRow('mail', t('chatBoard'), boardOpts, look.chatBoardId, 'chatBoardId', false),
          pickRow('players', t('assist'), charOpts, assistId, 'assistCharacterId', true),
          row({ lead: 'flag', title: t('birthday'), meta: look.birthdayMonth ? t('birthdayValue', look.birthdayMonth, look.birthdayDay) : t('notSet'),
            chevron: true, onclick: () => birthdaySheet(uid, look) }),
          row({ lead: 'id', title: t('gender'), meta: S.genders[look.gender] || t('notSet'), chevron: true, onclick: () => genderSheet(uid, look) }),
        ])),
        section(t('homeScreen'), list([
          pickRow('archive', t('background'), scenes, look.backgroundId, 'backgroundId', true),
          pickRow('box', t('skin'), skins, look.mainUiSkinId, 'mainUiSkinId', true),
        ])),
      ],
    });
  });

  function birthdaySheet(uid, look) {
    let month = look.birthdayMonth || 1;
    const days = m => new Date(2024, m, 0).getDate();
    const day = A.stepper(look.birthdayDay || 1, { min: 1, max: 31, label: t('day') });
    const months = A.chips(Array.from({ length: 12 }, (_, i) => ({ value: i + 1, label: String(i + 1) })), month, v => {
      month = v; if (day.read() > days(month)) day.set(days(month));
    }, t('month'));
    const ok = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const s = sheet({ title: t('birthday'), body: el('div', { class: 'form' },
      el('div', { class: 'field' }, el('span', {}, t('month')), months.node),
      el('label', { class: 'field' }, el('span', {}, t('day')), day.node)), footer: [ok] });
    ok.addEventListener('click', async () => {
      const d = Math.min(day.read(), days(month));
      if (await save(uid, '/player/look', { birthdayMonth: month, birthdayDay: d }, ok, t('lookSaved')) !== undefined) s.close();
    });
  }

  function genderSheet(uid, look) {
    const s = sheet({ title: t('gender'), body: [el('p', { class: 'note' }, t('genderNote')), list([1, 2, 3].map(g => row({
      title: S.genders[g], end: g === look.gender ? el('span', { class: 'tag brand' }, t('current')) : null,
      onclick: async () => { if (g === look.gender) { await s.close(); return; } if (await save(uid, '/player/look', { gender: g }, null, t('lookSaved')) !== undefined) s.close(); },
    })))] });
  }

  // ---- sign-ins ----
  A.route('/p/:uid/signin', async ({ uid }, seq) => {
    A.screen(seq, { title: t('signIns'), back: `/p/${uid}`, body: skeleton(4) });
    const [p, m] = await Promise.all([A.player(uid), more(uid)]);
    const rows = m.signIns.map(s => {
      const complete = s.event && s.claimCount >= s.totalDays;
      return row({
        lead: 'flag', title: s.name, meta: s.event ? t('signInMeta', fmt(Math.min(s.claimCount, s.totalDays)), fmt(s.totalDays), unixTime(s.lastSignInTime))
          : t('signInDaily', fmt(s.claimCount), unixTime(s.lastSignInTime)),
        end: complete ? el('span', { class: 'tag' }, t('complete'))
          : el('span', { class: 'tag ' + (s.signedToday ? 'good' : '') }, s.signedToday ? t('claimedToday') : t('notClaimedToday')),
        onclick: async () => {
          if (!s.signedToday) { toast(t('notYetToday')); return; }
          if (await confirm({ title: t('reopenTitle'), body: t('reopenBody'), ok: t('reopenOk') }))
            save(uid, '/player/signin/reopen', { id: s.id }, null, t('reopenDone'));
        },
      });
    });
    A.screen(seq, { title: t('signIns'), subtitle: p.profile.name, back: `/p/${uid}`,
      body: rows.length ? list(rows) : empty(t('noSignIns'), t('noSignInsText')) });
  });

  // ---- research pity ----
  /** A thin bar for how far a count has run toward its limit (set through the CSSOM, which the page's CSP allows). */
  function meter(value, max) {
    const fill = el('span', { class: 'fill' });
    fill.style.width = `${Math.round(100 * Math.min(value / Math.max(max, 1), 1))}%`;
    return el('span', { class: 'meter', role: 'img', 'aria-label': `${value} / ${max}` }, fill);
  }
  A.route('/p/:uid/pity', async ({ uid }, seq) => {
    A.screen(seq, { title: t('pity'), back: `/p/${uid}`, body: skeleton(5) });
    const [p, m] = await Promise.all([A.player(uid), more(uid)]);
    const rows = m.pity.map(x => row({
      lead: 'star', title: x.name, chevron: true,
      meta: el('span', {}, t('pityLeft', fmt(Math.max(x.limit - x.misses, 0)), fmt(x.misses), fmt(x.limit)),
        meter(x.misses, x.limit)),
      end: x.guaranteed ? el('span', { class: 'tag brand' }, t('guaranteedTag')) : null,
      onclick: () => pitySheet(uid, x),
    }));
    A.screen(seq, { title: t('pity'), subtitle: p.profile.name, back: `/p/${uid}`,
      body: rows.length ? [el('p', { class: 'note' }, t('pityNote')), list(rows)] : empty(t('noPity'), t('noPityText')) });
  });

  function pitySheet(uid, x) {
    const misses = A.stepper(x.misses, { min: 0, max: Math.max(x.limit - 1, 0), label: t('misses') });
    const lower = x.lowerPity > 0 ? A.stepper(x.lowerMisses, { min: 0, max: x.lowerPity - 1, label: t('lowerMisses') }) : null;
    let guaranteed = x.guaranteed;
    const ok = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const s = sheet({ title: x.name, sub: t('pityLeft', fmt(Math.max(x.limit - x.misses, 0)), fmt(x.misses), fmt(x.limit)), body: el('div', { class: 'form' },
      el('label', { class: 'field' }, el('span', {}, t('misses')), misses.node, el('small', {}, t('limitIs', fmt(x.limit)))),
      el('div', { class: 'chips' },
        el('button', { class: 'chip', type: 'button', onclick: () => misses.set(x.limit - 1) }, t('nearCap')),
        el('button', { class: 'chip', type: 'button', onclick: () => misses.set(0) }, t('resetZero'))),
      lower ? el('label', { class: 'field' }, el('span', {}, t('lowerMisses')), lower.node, el('small', {}, t('limitIs', fmt(x.lowerPity)))) : null,
      x.hasTarget ? el('div', { class: 'field' }, el('span', {}, t('guaranteed')),
        A.segmented([{ value: true, label: t('yes') }, { value: false, label: t('no') }], guaranteed, v => { guaranteed = v; }, t('guaranteed'))) : null),
      footer: [ok] });
    ok.addEventListener('click', async () => {
      const body = {};
      if (misses.read() !== x.misses) body.misses = misses.read();
      if (lower && lower.read() !== x.lowerMisses) body.lowerMisses = lower.read();
      if (x.hasTarget && guaranteed !== x.guaranteed) body.guaranteed = guaranteed;
      if (!Object.keys(body).length) { await s.close(); return; }
      if (await save(uid, '/player/pity', Object.assign({ id: x.pityGroupId }, body), ok) !== undefined) s.close();
    });
  }

  // ---- battle pass ----
  A.route('/p/:uid/passport', async ({ uid }, seq) => {
    A.screen(seq, { title: t('passport'), back: `/p/${uid}`, body: skeleton(5) });
    const [p, m] = await Promise.all([A.player(uid), more(uid)]);
    const pass = m.passport;
    if (!pass || !pass.open) {
      A.screen(seq, { title: t('passport'), subtitle: p.profile.name, back: `/p/${uid}`, body: empty(t('passportClosed'), t('passportClosedText')) });
      return;
    }
    const tierRows = pass.tiers.map(tier => row({
      lead: 'star', title: tier.name, meta: t('tierMeta', fmt(tier.claimed), fmt(tier.total)), chevron: true,
      end: el('span', { class: 'tag ' + (tier.owned ? 'good' : '') }, tier.free ? t('free') : tier.owned ? t('owned') : t('notBought')),
      onclick: () => tierSheet(uid, tier),
    }));
    A.screen(seq, {
      title: t('passport'), subtitle: p.profile.name, back: `/p/${uid}`,
      body: [
        el('div', { class: 'hero' }, el('h2', {}, pass.name || `#${pass.activityId}`),
          el('div', { class: 'facts' },
            el('span', {}, t('passLevel'), ' ', el('b', {}, `${fmt(pass.level)} / ${fmt(pass.maxLevel)}`)),
            el('span', {}, t('exp'), ' ', el('b', {}, fmt(pass.exp))))),
        section(t('tiers'), list(tierRows)),
      ],
      bar: el('button', { class: 'btn primary', type: 'button', onclick: () => levelSheet(uid, pass) }, t('changeLevel')),
    });
  });

  function levelSheet(uid, pass) {
    const st = A.stepper(Math.max(pass.level, 1), { min: 1, max: pass.maxLevel, label: t('passLevel') });
    const ok = el('button', { class: 'btn primary', type: 'button' }, t('setLevel'));
    const s = sheet({ title: t('passLevel'), body: el('div', { class: 'form' },
      el('label', { class: 'field' }, el('span', {}, t('passLevel')), st.node, el('small', {}, t('limitIs', fmt(pass.maxLevel)))),
      el('div', { class: 'chips' }, el('button', { class: 'chip', type: 'button', onclick: () => st.set(pass.maxLevel) }, t('levelMax')))),
      footer: [ok] });
    ok.addEventListener('click', async () => {
      if (st.read() === pass.level) { await s.close(); return; }
      if (await save(uid, '/player/passport/level', { level: st.read() }, ok) !== undefined) s.close();
    });
  }

  function tierSheet(uid, tier) {
    const unlock = !tier.owned && !tier.free ? el('button', { class: 'btn primary', type: 'button' }, t('unlockTier')) : null;
    const reset = tier.owned ? el('button', { class: 'btn', type: 'button' }, icon('undo'), t('resetClaims')) : null;
    const s = sheet({ title: tier.name, sub: t('tierMeta', fmt(tier.claimed), fmt(tier.total)),
      body: el('div', { class: 'form' }, el('p', {}, unlock ? t('unlockTierBody') : t('resetClaimsBody'))), footer: [reset, unlock] });
    if (unlock) unlock.addEventListener('click', async () => {
      if (await save(uid, '/player/passport/tier', { id: tier.id }, unlock, done(t('tierUnlocked'))) !== undefined) s.close();
    });
    if (reset) reset.addEventListener('click', async () => {
      await s.close();
      if (await confirm({ title: t('resetClaims'), body: t('resetClaimsBody'), ok: t('resetClaimsOk') }))
        save(uid, '/player/passport/reset', { id: tier.id }, null, done(t('claimsReset')));
    });
  }

  // ---- the hub: more rows, recent changes for this player, and search ----
  A.hubAdd({ slot: 'more', title: () => t('hubMore'), rows: (uid, p) => {
    if (!p.hasInventory || !p.hasCharacters) return null;
    const go = sub => () => A.go(`/p/${uid}/${sub}`);
    return [
      row({ lead: 'person', title: t('look'), meta: t('lookMeta'), chevron: true, onclick: go('look') }),
      row({ lead: 'flag', title: t('signIns'), meta: t('signInsMeta'), chevron: true, onclick: go('signin') }),
      row({ lead: 'star', title: t('pity'), meta: t('pityMeta'), chevron: true, onclick: go('pity') }),
      row({ lead: 'bolt', title: t('passport'), meta: t('passportMeta'), chevron: true, onclick: go('passport') }),
    ];
  } });
  // The player's last three changes, at the end of the hub. Entries that changed nothing are never journaled.
  A.hubAdd({ slot: 'recent', title: () => t('recent'), rows: (uid, p) => {
    if (!p.hasInventory || !p.hasCharacters) return null;
    const recent = el('div', {}, skeleton(2));
    Promise.all([api('GET', '/history'), api('GET', '/tree/documents?' + new URLSearchParams({ uid })).then(d => d.items).catch(() => [])]).then(([r, docs]) => {
      // Edits from "All data" and the raw view carry no "player N:" note; they count when they touched one of the
      // player's own documents. One write can journal several documents (the player, their stages, a friend's record)
      // under the same note; the hub shows it once.
      const own = new Set(docs.map(d => `${d.collection}\n${d.id}`));
      const mine = r.items.filter(h => (h.note && h.note.startsWith(`player ${uid}:`)) || own.has(`${h.collection}\n${h.docId}`))
        .filter((h, i, all) => i === 0 || all[i - 1].note !== h.note || all[i - 1].action !== h.action).slice(0, 3);
      recent.fill(mine.length
        ? list(mine.map(h => row({ lead: 'history', title: A.noteText(h), meta: dateTime(h.at), chevron: true,
          onclick: () => A.go('/history') })))
        : el('p', { class: 'note' }, t('recentNone')));
    }).catch(() => recent.fill(null));
    return recent;
  } });
  A.hubActions = uid => [{ icon: 'search', label: t('searchInPlayer'), run: () => A.go(`/p/${uid}/search`) }];

  A.searchAdd([
    ['items', 'items', 'box'], ['items/add', 'addItems', 'plus'], ['chars', 'characters', 'person'], ['equips', 'equips', 'sword'],
    ['mail', 'mail', 'mail'], ['looks', 'looks', 'sparkle'], ['stages', 'stages', 'flag'], ['profile', 'profileAndMoney', 'id'],
    ['look', 'look', 'person'], ['signin', 'signIns', 'flag'], ['pity', 'pity', 'star'], ['passport', 'passport', 'bolt'], ['data', 'allData', 'braces'],
  ].map(([path, key, ic]) => [path, t(key), ic]));
  A.route('/p/:uid/search', async ({ uid }, seq) => {
    A.screen(seq, { title: t('searchInPlayer'), back: `/p/${uid}`, body: skeleton(4) });
    const p = await A.player(uid);
    const holder = el('div');
    const search = A.searchField(t('searchPlaceholder'), q => draw(q), { autofocus: true });
    const sheets = A.playerSheets;
    function draw(q) {
      if (!q) { holder.fill(el('p', { class: 'note' }, t('searchHint'))); return; }
      const ql = q.toLowerCase();
      const screens = A.searchScreens().filter(([, label]) => label.toLowerCase().includes(ql))
        .map(([path, label, ic]) => row({ lead: ic, title: label, chevron: true, onclick: () => A.go(`/p/${uid}/${path}`, true) }));
      const items = p.items.filter(x => A.matches(q, x)).slice(0, 20)
        .map(x => row({ title: x.name, meta: `ID ${x.id}`, end: el('span', { class: 'value' }, fmt(x.count)), onclick: () => sheets.countSheet(uid, x, { removable: true }) }));
      const chars = p.characters.filter(c => A.matches(q, c)).slice(0, 20)
        .map(c => row({ title: A.nameOf(c), meta: `Lv ${c.level} · ID ${c.id}`, chevron: true, onclick: () => sheets.charSheet(uid, c) }));
      const equips = p.equips.filter(x => A.matches(q, x) || String(x.templateId) === q).slice(0, 20)
        .map(x => row({ title: x.name, meta: `Lv ${x.level} · ID ${x.id}` + (x.wearer ? ` · ${x.wearer}` : ''), chevron: true, onclick: () => sheets.equipSheet(uid, x) }));
      const groups = [[t('groupScreens'), screens], [t('groupItems'), items], [t('groupChars'), chars], [t('groupEquips'), equips]].filter(([, r]) => r.length);
      holder.fill(groups.length ? groups.map(([label, rows]) => section(label, list(rows))) : empty(t('noMatch'), t('noOwnedMatch')));
    }
    draw('');
    A.screen(seq, { title: t('searchInPlayer'), subtitle: p.profile.name, back: `/p/${uid}`, body: [el('div', { class: 'searchbar' }, search.node), holder] });
  });
})();
