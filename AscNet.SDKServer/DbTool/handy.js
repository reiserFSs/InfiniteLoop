'use strict';
// Conveniences: saved item sets (add the same items to any player in one tap), one player's save as a file (move it
// between this phone and a PC, as a new player or in place of one), and the automatic backup's settings.
// The undo button on a write's toast lives in app.js.
(() => {
  const A = window.App;
  const T = A.T;
  const { el, icon, api, row, list, section, fmt, dateTime, busy, sheet, confirm, toast, fail } = A;
  const host = window.CradleHost;

  const STRINGS = {
    ja: {
      sets: 'アイテムセット', setsHelp: 'よく入れるアイテムをセットにしておくと、ここから一度で入れられます。アイテムを「あとでまとめて」に入れてから「セットとして保存」を押します。',
      setMeta: (n, names) => `${n} 種類 · ${names}`, setGive: 'このプレイヤーに入れる', setToQueue: '候補に移して数を変える', setRename: '名前を変える',
      setDelete: 'セットを削除', setDeleteTitle: n => `セット「${n}」を削除しますか？`, setDeleteBody: 'プレイヤーのデータは変わりません。セットだけが消えます。',
      setDeleted: 'セットを削除しました。', saveAsSet: 'セットとして保存', setName: 'セットの名前', setNameHelp: '32 文字まで。例: 毎日の素材',
      setSaved: n => `セット「${n}」を保存しました。`, setOverwriteTitle: n => `セット「${n}」を置き換えますか？`, setOverwriteBody: '同じ名前のセットがあります。中身をいま選んでいるもので置き換えます。',
      setOverwrite: '置き換える', setMissing: n => `カタログにないアイテム ${n} 種類は入れませんでした。`, setMoved: n => `${n} 種類を候補に移しました。数を変えてから入れられます。`,
      setNeedsName: '名前を入れてください。',
      playerFile: 'プレイヤーを1人だけ移す', playerFileHelp: '1人分のデータ（アカウント・所持品・キャラ・進み具合）だけを、スマホと PC の間で移せます。書き出しは各プレイヤーの画面の「…」からできます。',
      importPlayer: 'ファイルからプレイヤーを取り込む', exportPlayer: 'このプレイヤーをファイルに書き出す', exportPlayerMeta: 'スマホと PC の間で 1 人分だけ移す',
      replacePlayer: 'ファイルの内容で置き換える', replacePlayerMeta: 'この UID のまま、ファイルの進み具合にする',
      importAs: '取り込み方', importNew: '新しく追加', importReplace: '置き換え',
      importNewHelp: '新しい UID とアカウントが作られます。フレンドなどのつながりは持ち込みません。',
      importReplaceHelp: '選んだプレイヤーの UID とアカウント（ログイン情報）はそのままで、中身がファイルの内容になります。ランキングの記録は変わりません。',
      username: 'アカウント名', usernameHelp: '空欄ならファイルのアカウント名を使います。ゲームのログインに使う名前です。',
      pickTarget: '置き換えるプレイヤー', findTarget: '名前か UID で探す', noTarget: '置き換えるプレイヤーを選んでください。',
      pickFile: 'ファイルを選ぶ', confirmNewTitle: 'このファイルを新しいプレイヤーとして取り込みますか？',
      confirmReplaceTitle: n => `${n} をファイルの内容で置き換えますか？`, confirmBody: '先にデータベース全体をバックアップします。取り込みは変更履歴から元に戻せます。',
      importedNew: (uid, name) => `UID ${uid}${name ? `（${name}）` : ''} として取り込みました。`, importedReplace: (uid, name) => `UID ${uid}${name ? `（${name}）` : ''} を置き換えました。`,
      playerExported: n => `「${n}」に書き出しました。`, playerImportFailed: '取り込めませんでした: ',
      autoBackup: '自動バックアップ', autoOff: 'オフ',
      autoEnabled: '自動でバックアップする', autoHours: '間隔（時間）', autoKeep: '残す数', autoLast: d => `前回 ${d}`, autoNext: d => `次回 ${d} ごろ`,
      autoNextSoon: '次回 まもなく', autoHelp: '前回のバックアップから間隔があくと、サーバーが自分で取ります。ゲームが接続中のときは待ち、閉じてから取ります。残す数を超えた古い自動バックアップは消えます（手動や読み込み前のものは消えません）。',
      autoSaved: '自動バックアップの設定を保存しました。', autoRow: (h, next) => `${h} 時間ごと · 次回 ${next}`, autoRowSoon: h => `${h} 時間ごと · 次回 まもなく`, hoursChip: h => `${h} 時間`, targetLabel: (name, uid) => `${name}（UID ${uid}）`, never: 'まだありません',
      reasons: { auto: '自動（定期）', 'before-player-import': 'プレイヤー取り込み前の自動バックアップ' },
      errors: {
        'username-taken': 'そのアカウント名はこのサーバーで使われています。別の名前を入れてください。', 'bad-username': 'アカウント名は 1〜32 文字です。',
        'bad-import-mode': '取り込み方が正しくありません。', 'bad-account': 'このアカウントはまだ一度もログインしていないため、置き換えられません。',
        'import-failed': '取り込みの途中で失敗したため、元に戻しました: ',
      },
    },
    en: {
      sets: 'Item sets', setsHelp: 'Save the items you add often as a set, then add them here in one tap. Pick items with "Add later together", then press "Save as a set".',
      setMeta: (n, names) => `${n} kind(s) · ${names}`, setGive: 'Add to this player', setToQueue: 'Move to picks to adjust', setRename: 'Rename',
      setDelete: 'Delete set', setDeleteTitle: n => `Delete the set "${n}"?`, setDeleteBody: 'Player data does not change; only the set goes.',
      setDeleted: 'Set deleted.', saveAsSet: 'Save as a set', setName: 'Set name', setNameHelp: 'Up to 32 characters, e.g. Daily materials',
      setSaved: n => `Saved the set "${n}".`, setOverwriteTitle: n => `Replace the set "${n}"?`, setOverwriteBody: 'A set with this name exists. Its items become the ones picked now.',
      setOverwrite: 'Replace', setMissing: n => `${n} item(s) not in the catalog were left out.`, setMoved: n => `Moved ${n} kind(s) to your picks. Adjust the counts, then add.`,
      setNeedsName: 'Enter a name.',
      playerFile: 'Move one player', playerFileHelp: 'Move one player\'s data (account, items, characters, progress) between this phone and a PC. Export from a player\'s screen, under "…".',
      importPlayer: 'Load a player from a file', exportPlayer: 'Export this player to a file', exportPlayerMeta: 'Move just this player between phone and PC',
      replacePlayer: 'Replace with a file', replacePlayerMeta: 'Keep this UID, take the file\'s progress',
      importAs: 'How to load', importNew: 'New player', importReplace: 'Replace one',
      importNewHelp: 'A new UID and account are made. Friends and other links are not carried over.',
      importReplaceHelp: 'The chosen player keeps their UID and account (sign-in); everything else becomes the file\'s. Leaderboard records stay as they are.',
      username: 'Account name', usernameHelp: 'Leave empty to use the file\'s account name. It is the name used to sign in to the game.',
      pickTarget: 'Player to replace', findTarget: 'Search by name or UID', noTarget: 'Choose the player to replace.',
      pickFile: 'Choose file', confirmNewTitle: 'Load this file as a new player?',
      confirmReplaceTitle: n => `Replace ${n} with the file?`, confirmBody: 'The whole database is backed up first. You can undo the load from History.',
      importedNew: (uid, name) => `Loaded as UID ${uid}${name ? ` (${name})` : ''}.`, importedReplace: (uid, name) => `Replaced UID ${uid}${name ? ` (${name})` : ''}.`,
      playerExported: n => `Exported to "${n}".`, playerImportFailed: 'Could not load the player: ',
      autoBackup: 'Automatic backup', autoOff: 'Off',
      autoEnabled: 'Back up automatically', autoHours: 'Interval (hours)', autoKeep: 'Backups to keep', autoLast: d => `Last ${d}`, autoNext: d => `Next around ${d}`,
      autoNextSoon: 'Next soon', autoHelp: 'The server backs up by itself once the interval has passed since the last backup. While the game is connected it waits until the game closes. Older automatic backups beyond the number kept are deleted (manual and before-load backups are not).',
      autoSaved: 'Automatic backup settings saved.', autoRow: (h, next) => `Every ${h} h · next ${next}`, autoRowSoon: h => `Every ${h} h · next soon`, hoursChip: h => `${h} h`, targetLabel: (name, uid) => `${name} (UID ${uid})`, never: 'none yet',
      reasons: { auto: 'Automatic (scheduled)', 'before-player-import': 'Automatic, before loading a player' },
      errors: {
        'username-taken': 'That account name is already used on this server. Enter another.', 'bad-username': 'An account name is 1 to 32 characters.',
        'bad-import-mode': 'Choose how to load the player.', 'bad-account': 'This account has never signed in, so it cannot be replaced yet.',
        'import-failed': 'Loading failed part way, so nothing was changed: ',
      },
    },
  };
  const S = STRINGS[T.lang] || STRINGS.en;
  Object.assign(T.errors, S.errors);
  T.reasons = Object.assign(T.reasons || {}, S.reasons);
  const t = (key, ...args) => Object.prototype.hasOwnProperty.call(S, key)
    ? (typeof S[key] === 'function' ? S[key](...args) : S[key]) : A.t(key, ...args);

  // ---- item sets ----
  let setsP = null;
  const loadSets = () => { if (!setsP) setsP = api('GET', '/presets/items').then(r => r.items).catch(e => { setsP = null; throw e; }); return setsP; };
  const forgetSets = () => { setsP = null; };

  /** Asks for a name; resolves with the trimmed name, or null when closed. */
  function askName(title, value) {
    return new Promise(resolve => {
      let answer = null;
      const input = el('input', { type: 'text', maxlength: 32, autocomplete: 'off', enterkeyhint: 'done', value: value || '', 'aria-describedby': 'set-name-help', autofocus: true });
      const error = el('p', { class: 'error-text', role: 'alert', hidden: true });
      const ok = el('button', { class: 'btn primary', type: 'button' }, t('save'));
      const s = sheet({ title, body: el('div', { class: 'form' },
        el('label', { class: 'field' }, el('span', {}, t('setName')), input, el('small', { id: 'set-name-help' }, t('setNameHelp'))), error),
        footer: [ok], onClose: () => resolve(answer) });
      const submit = () => {
        const name = input.value.trim();
        if (!name) { error.textContent = t('setNeedsName'); error.hidden = false; input.classList.add('bad'); input.focus(); return; }
        answer = name; s.close();
      };
      ok.addEventListener('click', submit);
      input.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); submit(); } });
    });
  }

  /** Saves `entries` ({ entry, count }) as a set, asking for its name (and before replacing a set of that name). */
  async function saveAsSet(entries) {
    const name = await askName(t('saveAsSet'));
    if (!name) return false;
    let sets = [];
    try { sets = await loadSets(); } catch (e) { fail(e); return false; }
    const same = sets.find(x => x.name === name);
    if (same && !await confirm({ title: t('setOverwriteTitle', name), body: t('setOverwriteBody'), ok: t('setOverwrite') })) return false;
    try {
      await api('POST', '/presets/items', { id: same ? same.id : undefined, name, items: entries.map(e => ({ id: e.entry.id, count: e.count })) });
      forgetSets();
      toast(t('setSaved', name));
      return true;
    } catch (e) { fail(e); return false; }
  }

  /**
   * The sets section of the add-items screen. `ctx`: { cat, give(entries, button) → Promise<bool>, enqueue(entries),
   * redraw() }. Returns a holder that fills itself once the sets arrive.
   */
  function setsSection(ctx) {
    const holder = el('div');
    const entriesOf = set => {
      const known = set.items.map(i => ({ entry: ctx.cat.byId.get(i.id), count: i.count }));
      return { entries: known.filter(x => x.entry), missing: known.filter(x => !x.entry).length };
    };
    const preview = set => set.items.slice(0, 3).map(i => (ctx.cat.byId.get(i.id) || { name: '#' + i.id }).name).join(T.listSep || ', ')
      + (set.items.length > 3 ? '…' : '');
    function open(set) {
      const { entries, missing } = entriesOf(set);
      const give = el('button', { class: 'btn primary', type: 'button' }, icon('plus'), t('setGive'));
      const del = el('button', { class: 'btn danger', type: 'button' }, icon('trash'), t('delete'));
      const s = sheet({
        title: set.name, sub: t('unitKinds', fmt(set.items.length)),
        body: el('div', { class: 'form' },
          list(set.items.map(i => {
            const x = ctx.cat.byId.get(i.id);
            return row({ title: x ? A.nameOf(x) : '#' + i.id, cls: x ? '' : 'dim', meta: `ID ${i.id}`, end: el('span', { class: 'value' }, '×' + fmt(i.count)) });
          })),
          missing ? el('p', { class: 'note' }, t('setMissing', fmt(missing))) : null,
          el('div', { class: 'chips' },
            el('button', { class: 'chip', type: 'button', onclick: async () => {
              await s.close(); ctx.enqueue(entries); toast(t('setMoved', fmt(entries.length)));
            } }, t('setToQueue')),
            el('button', { class: 'chip', type: 'button', onclick: async () => {
              await s.close();
              const name = await askName(t('setRename'), set.name);
              if (!name || name === set.name) return;
              try { await api('POST', '/presets/items', { id: set.id, name, items: set.items }); forgetSets(); toast(t('setSaved', name)); draw(); } catch (e) { fail(e); }
            } }, t('setRename')))),
        footer: [del, give],
      });
      give.addEventListener('click', async () => { if (await ctx.give(entries, give)) s.close(); });
      del.addEventListener('click', async () => {
        await s.close();
        if (!await confirm({ title: t('setDeleteTitle', set.name), body: t('setDeleteBody'), ok: t('delete'), danger: true })) return;
        try { await api('DELETE', '/presets/items?' + new URLSearchParams({ id: set.id })); forgetSets(); toast(t('setDeleted')); draw(); } catch (e) { fail(e); }
      });
    }
    async function draw() {
      let sets;
      try { sets = await loadSets(); } catch (e) { holder.fill(section(t('sets'), el('p', { class: 'note' }, e.message))); return; }
      holder.fill(section(t('sets'), sets.length
        ? list(sets.map(set => row({ lead: 'list', title: set.name, meta: t('setMeta', fmt(set.items.length), preview(set)), chevron: true, onclick: () => open(set) })))
        : el('p', { class: 'note' }, t('setsHelp'))));
    }
    draw();
    return holder;
  }
  A.itemSets = { section: setsSection, saveAsSet, saveLabel: () => t('saveAsSet') };

  // ---- one player's save as a file ----
  const describe = data => {
    const known = T.errors[data.error];
    const detail = (A.describeError && data.detail ? A.describeError(data.detail) : null) || data.message || '';
    return known ? (/[:：] ?$/.test(known) ? known + detail : known) : (detail || data.error || '');
  };
  function playerLoaded(r) {
    A.forgetAllPlayers();
    toast(r.mode === 'replace' ? t('importedReplace', r.uid, r.name) : t('importedNew', r.uid, r.name), { long: true });
    A.go(`/p/${r.uid}`);
  }
  // The Android launcher picks and sends the file itself, then reports the server's answer (or its own failure) here.
  window.cradlePlayerResult = json => {
    let data;
    try { data = typeof json === 'string' ? JSON.parse(json) : json; } catch (e) { data = null; }
    if (data && data.ok && data.imported) { playerLoaded(data.imported); return; }
    toast(t('playerImportFailed') + (data ? describe(data) : ''), { bad: true });
  };

  async function exportPlayer(uid) {
    if (host && host.exportPlayer) { host.exportPlayer(String(uid)); return; }
    try {
      const response = await api('GET', '/player/export?' + new URLSearchParams({ uid }));
      const blob = await response.blob();
      const name = /filename="([^"]+)"/.exec(response.headers.get('Content-Disposition') || '')?.[1] || `cradle-player-${uid}.ilplayer`;
      const url = URL.createObjectURL(blob);
      el('a', { href: url, download: name }).click();
      setTimeout(() => URL.revokeObjectURL(url), 60000);
      toast(t('playerExported', name));
    } catch (e) { fail(e); }
  }

  function upload(mode, target, username) {
    if (host && host.importPlayer) { host.importPlayer(mode, target ? String(target) : '', username || ''); return; }
    const input = el('input', { type: 'file', accept: '.ilplayer', hidden: true });
    document.body.append(input);
    input.addEventListener('change', async () => {
      const file = input.files[0];
      input.remove();
      if (!file) return;
      const q = new URLSearchParams({ mode });
      if (target) q.set('target', target);
      if (username) q.set('username', username);
      try { playerLoaded((await api('POST', '/player/import?' + q, file, true)).imported); } catch (e) { fail(e); }
    });
    input.click();
  }

  /** The import sheet. `target` preselects "replace" for that player. */
  async function importSheet(target) {
    let mode = target ? 'replace' : 'new';
    let chosen = target ? String(target) : null;
    let players = [];
    try { players = (await api('GET', '/players')).items.filter(p => p.username); } catch (e) { fail(e); return; }
    const label = uid => { const p = players.find(x => String(x.uid) === String(uid)); return p ? t('targetLabel', p.name || p.username, p.uid) : `UID ${uid}`; };
    const username = el('input', { type: 'text', maxlength: 32, autocomplete: 'off', autocapitalize: 'off', spellcheck: 'false', 'aria-describedby': 'pi-user-help' });
    const help = el('p', { class: 'meta' });
    const newPart = el('label', { class: 'field' }, el('span', {}, t('username')), username, el('small', { id: 'pi-user-help' }, t('usernameHelp')));
    const results = el('div', { class: 'bleed' });
    const search = A.searchField(t('findTarget'), q => drawTargets(q), { delay: 80 });
    const replacePart = el('div', { class: 'field' }, el('span', {}, t('pickTarget')), search.node);
    const error = el('p', { class: 'error-text', role: 'alert', hidden: true });
    function drawTargets(q) {
      const shown = players.filter(p => !q || String(p.uid).includes(q) || (p.name || '').toLowerCase().includes(q.toLowerCase())
        || (p.username || '').toLowerCase().includes(q.toLowerCase())).slice(0, 30);
      results.fill(list(shown.map(p => row({
        lead: String(p.uid) === chosen ? 'checked' : 'circle', title: p.name || t('notInGame'), cls: String(p.uid) === chosen ? 'selected' : '',
        meta: `UID ${p.uid} · ${t('accountName', p.username)}`,
        onclick: () => { chosen = String(p.uid); error.hidden = true; drawTargets(search.input.value.trim()); },
      }))));
    }
    const draw = () => {
      help.textContent = mode === 'new' ? t('importNewHelp') : t('importReplaceHelp');
      newPart.hidden = mode !== 'new';
      replacePart.hidden = results.hidden = mode !== 'replace';
      if (mode === 'replace') drawTargets(search.input.value.trim());
    };
    const pick = el('button', { class: 'btn primary', type: 'button' }, icon('upload'), t('pickFile'));
    const s = sheet({
      title: t('importPlayer'),
      body: el('div', { class: 'form' },
        el('div', { class: 'field' }, el('span', {}, t('importAs')),
          A.segmented([{ value: 'new', label: t('importNew') }, { value: 'replace', label: t('importReplace') }], mode, v => { mode = v; error.hidden = true; draw(); }, t('importAs'))),
        help, newPart, replacePart, results, error),
      footer: [pick],
    });
    draw();
    pick.addEventListener('click', async () => {
      if (mode === 'replace' && !chosen) { error.textContent = t('noTarget'); error.hidden = false; return; }
      const name = username.value.trim();
      await s.close();
      const ok = mode === 'replace'
        ? await confirm({ title: t('confirmReplaceTitle', label(chosen)), body: t('confirmBody'), ok: t('pickFile'), danger: true })
        : await confirm({ title: t('confirmNewTitle'), body: t('confirmBody'), ok: t('pickFile') });
      if (ok) upload(mode, mode === 'replace' ? chosen : null, mode === 'new' ? name : '');
    });
  }

  A.hubMenu = uid => [
    { icon: 'download', label: t('exportPlayer'), meta: t('exportPlayerMeta'), run: () => exportPlayer(uid) },
    { icon: 'upload', label: t('replacePlayer'), meta: t('replacePlayerMeta'), run: () => importSheet(uid) },
  ];
  A.playerMoveSection = () => section(t('playerFile'), el('p', { class: 'note' }, t('playerFileHelp')),
    el('div', { class: 'form' }, el('button', { class: 'btn', type: 'button', onclick: () => importSheet(null) }, icon('upload'), t('importPlayer'))));

  // ---- automatic backup ----
  const shortTime = d => new Date(d).toLocaleString(T.locale, { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' });
  function autoTimes(a) {
    const last = t('autoLast', a.last ? dateTime(a.last) : t('never'));
    if (!a.settings.enabled) return last;
    return last + ' · ' + (a.next && new Date(a.next) > new Date() ? t('autoNext', dateTime(a.next)) : t('autoNextSoon'));
  }
  function autoSheet(a, after) {
    const on = el('input', { type: 'checkbox', class: 'switch', checked: a.settings.enabled });
    const hours = A.stepper(a.settings.hours, { min: 1, max: 720, label: t('autoHours') });
    const keep = A.stepper(a.settings.keep, { min: 1, max: 50, label: t('autoKeep') });
    const save = el('button', { class: 'btn primary', type: 'button' }, t('save'));
    const fields = el('div', { class: 'form-stack' },
      el('label', { class: 'field' }, el('span', {}, t('autoHours')), hours.node),
      el('div', { class: 'chips' }, [6, 12, 24].map(h => el('button', { class: 'chip', type: 'button', onclick: () => hours.set(h) }, t('hoursChip', h)))),
      el('label', { class: 'field' }, el('span', {}, t('autoKeep')), keep.node));
    const sync = () => { fields.hidden = !on.checked; };
    on.addEventListener('change', sync);
    const s = sheet({
      title: t('autoBackup'), sub: autoTimes(a),
      body: el('div', { class: 'form' },
        el('label', { class: 'switchrow' }, el('span', { class: 'main' }, t('autoEnabled')), on),
        fields, el('p', { class: 'meta' }, t('autoHelp'))),
      footer: [save],
    });
    sync();
    save.addEventListener('click', () => busy(save, async () => {
      try {
        await api('POST', '/backups/auto', { enabled: on.checked, hours: hours.read(), keep: keep.read() });
        await s.close();
        toast(t('autoSaved'));
        if (after) after();
      } catch (e) { fail(e); }
    }));
  }
  /** A row with the automatic backup's state; tapping it opens its settings. */
  A.autoBackupRow = () => {
    const holder = el('div', {}, row({ lead: 'history', title: t('autoBackup'), meta: '…' }));
    const draw = async () => {
      let a;
      try { a = await api('GET', '/backups/auto'); } catch (e) { holder.fill(row({ lead: 'history', title: t('autoBackup'), meta: e.message })); return; }
      const soon = !a.next || new Date(a.next) <= new Date();
      const meta = !a.settings.enabled ? t('autoOff') : soon ? t('autoRowSoon', fmt(a.settings.hours))
        : t('autoRow', fmt(a.settings.hours), shortTime(a.next));
      holder.fill(row({ lead: 'history', title: t('autoBackup'), meta, chevron: true, onclick: () => autoSheet(a, () => A.render()) }));
    };
    draw();
    return holder;
  };
})();
