'use strict';
// The shell of the data tool: sign-in token, API calls, screens with an app bar and a bottom bar, bottom sheets,
// confirmations and toasts. Screens are registered by player.js, extras.js, tree.js and admin.js.
(() => {
  const T = window.DbToolStrings;
  const t = (key, ...args) => {
    const v = key.split('.').reduce((o, k) => (o == null ? o : o[k]), T);
    if (v == null) { console.error('missing string ' + key); return key; }
    return typeof v === 'function' ? v(...args) : v;
  };
  document.documentElement.lang = T.lang;

  // ---- token and theme (the launcher passes both in the address once) ----
  let token = sessionStorage.getItem('dbtool-token') || '';
  const hash = new URLSearchParams(location.hash.startsWith('#t=') || location.hash.includes('&t=') ? location.hash.slice(1) : '');
  if (hash.get('t')) {
    token = hash.get('t');
    sessionStorage.setItem('dbtool-token', token);
    if (/^(dark|light|asc)$/.test(hash.get('theme') || '')) sessionStorage.setItem('dbtool-theme', hash.get('theme'));
    history.replaceState({ depth: 0 }, '', location.pathname + '#/players');
  }
  const theme = sessionStorage.getItem('dbtool-theme');
  if (theme) document.documentElement.dataset.theme = theme;

  // ---- DOM helpers ----
  const SVG = 'http://www.w3.org/2000/svg';
  const ICONS = {
    back: 'M19 12H5M12 19l-7-7 7-7', close: 'M18 6 6 18M6 6l12 12', search: 'M11 4a7 7 0 1 0 0 14 7 7 0 0 0 0-14zM21 21l-5-5',
    more: 'M12 5h.01M12 12h.01M12 19h.01', plus: 'M12 5v14M5 12h14', minus: 'M5 12h14', check: 'M20 6 9 17l-5-5',
    chevron: 'm9 6 6 6-6 6', players: 'M16 19v-1a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v1M9 10a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7zM22 19v-1a4 4 0 0 0-3-3.87M16 3.13a3.5 3.5 0 0 1 0 6.75',
    history: 'M3 12a9 9 0 1 0 3-6.7L3 8M3 3v5h5M12 7v5l3 2', archive: 'M3 4h18v4H3zM5 8v11h14V8M10 12h4',
    settings: 'M4 6h10M18 6h2M4 12h4M12 12h8M4 18h12M20 18h0M14 4v4M8 10v4M16 16v4', box: 'm21 8-9-5-9 5 9 5 9-5zM3 8v8l9 5 9-5V8M12 13v8',
    person: 'M20 21v-1a5 5 0 0 0-5-5H9a5 5 0 0 0-5 5v1M12 11a4 4 0 1 0 0-8 4 4 0 0 0 0 8z', sword: 'M14.5 17.5 3 6V3h3l11.5 11.5M13 19l6-6M16 16l4 4M19 21l2-2',
    mail: 'M3 6h18v12H3zM3 7l9 6 9-6', sparkle: 'M12 3l2 5.5L19.5 10 14 12l-2 6-2-6-5.5-2L10 8.5zM19 16l.8 2.2L22 19l-2.2.8L19 22l-.8-2.2L16 19l2.2-.8z',
    flag: 'M5 21V4M5 4h11l-2 4 2 4H5', id: 'M4 5h16v14H4zM8 10h.01M12 9h4M12 13h4M7 15h4', braces: 'M8 3H7a2 2 0 0 0-2 2v4a2 2 0 0 1-2 2 2 2 0 0 1 2 2v4a2 2 0 0 0 2 2h1M16 3h1a2 2 0 0 1 2 2v4a2 2 0 0 0 2 2 2 2 0 0 0-2 2v4a2 2 0 0 1-2 2h-1',
    trash: 'M4 7h16M10 11v6M14 11v6M6 7l1 13h10l1-13M9 7V4h6v3', undo: 'M9 14 4 9l5-5M4 9h11a5 5 0 0 1 0 10h-3',
    upload: 'M12 16V4M7 9l5-5 5 5M4 20h16', download: 'M12 4v12M7 11l5 5 5-5M4 20h16', save: 'M5 3h11l3 3v15H5zM8 3v5h8M8 21v-7h8v7',
    alert: 'M12 9v4M12 17h.01M10.3 3.9 2 18a2 2 0 0 0 1.7 3h16.6a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0z', star: 'm12 3 2.7 5.6 6.1.9-4.4 4.3 1 6.1L12 17l-5.4 2.9 1-6.1L3.2 9.5l6.1-.9z',
    database: 'M4 6c0-1.7 3.6-3 8-3s8 1.3 8 3-3.6 3-8 3-8-1.3-8-3zM4 6v12c0 1.7 3.6 3 8 3s8-1.3 8-3V6M4 12c0 1.7 3.6 3 8 3s8-1.3 8-3',
    cub: 'M12 4a8 8 0 1 0 0 16 8 8 0 0 0 0-16zM9 10h.01M15 10h.01M9 15c1.7 1.3 4.3 1.3 6 0M5 6 3 4M19 6l2-2', list: 'M9 6h11M9 12h11M9 18h11M4 6h.01M4 12h.01M4 18h.01',
    lock: 'M6 11h12v10H6zM8 11V7a4 4 0 0 1 8 0v4', unlock: 'M6 11h12v10H6zM8 11V7a4 4 0 0 1 7.6-1.7', filter: 'M3 5h18l-7 8v6l-4 2v-8z',
    circle: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z', checked: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18zM8 12.5l3 3 5-6.5',
    select: 'M9 11l3 3 9-9M20 12v7a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1h10',
    bolt: 'M13 2 4 14h7l-1 8 9-12h-7z', info: 'M12 8h.01M11 12h1v5h1M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18z', coin: 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18zM9 9h4.5a2 2 0 0 1 0 4H10.5a2 2 0 0 0 0 4H15M12 7v2M12 17v-2',
  };
  function icon(name) {
    const svg = document.createElementNS(SVG, 'svg');
    svg.setAttribute('viewBox', '0 0 24 24'); svg.setAttribute('class', 'icon'); svg.setAttribute('aria-hidden', 'true');
    const path = document.createElementNS(SVG, 'path');
    path.setAttribute('d', ICONS[name] || ICONS.info);
    svg.append(path);
    return svg;
  }
  function el(tag, attrs, ...children) {
    const node = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs || {})) {
      if (k.startsWith('on') && typeof v === 'function') node.addEventListener(k.slice(2), v);
      else if (k === 'class') node.className = v;
      else if (k === 'value') node.value = v;
      else if (k === 'checked') node.checked = !!v;
      else if (v === false || v == null) continue;
      else node.setAttribute(k, v === true ? '' : v);
    }
    for (const c of children.flat(Infinity)) {
      if (c == null || c === false || c === '') continue;
      node.append(c instanceof Node ? c : document.createTextNode(String(c)));
    }
    return node;
  }
  const $ = s => document.querySelector(s);

  let tooltip, tooltipTarget, tooltipTimer;
  function hideTooltip() {
    clearTimeout(tooltipTimer);
    tooltipTarget = null;
    if (tooltip) tooltip.hidden = true;
  }
  function hoverTooltip(target, text, { onlyWhenClipped = false } = {}) {
    if (!text) return target;
    const schedule = () => {
      hideTooltip();
      tooltipTarget = target;
      tooltipTimer = setTimeout(() => {
        const clipped = target.scrollWidth > target.clientWidth || target.scrollHeight > target.clientHeight;
        if (!target.isConnected || (onlyWhenClipped && !clipped)) {
          hideTooltip();
          return;
        }
        if (!tooltip) {
          tooltip = el('div', { class: 'hover-tooltip', role: 'tooltip' });
          document.body.append(tooltip);
        }
        tooltip.textContent = text;
        tooltip.hidden = false;
        const anchor = target.getBoundingClientRect();
        const { width, height } = tooltip.getBoundingClientRect();
        const { clientWidth, clientHeight } = document.documentElement;
        const left = anchor.left + (anchor.width - width) / 2;
        const top = anchor.bottom + 8 + height <= clientHeight - 12 ? anchor.bottom + 8 : anchor.top - height - 8;
        tooltip.style.left = `${Math.max(12, Math.min(left, clientWidth - width - 12))}px`;
        tooltip.style.top = `${Math.max(12, Math.min(top, clientHeight - height - 12))}px`;
      }, 500);
    };
    const dismiss = () => { if (tooltipTarget === target) hideTooltip(); };
    target.addEventListener('pointerenter', e => { if (e.pointerType !== 'touch') schedule(); });
    target.addEventListener('pointerleave', dismiss);
    target.addEventListener('focus', schedule);
    target.addEventListener('blur', dismiss);
    return target;
  }
  addEventListener('scroll', hideTooltip, true);
  addEventListener('resize', hideTooltip);
  addEventListener('pointerdown', hideTooltip, true);
  addEventListener('keydown', e => { if (e.key === 'Escape') hideTooltip(); });

  let openContextMenu;
  function closeContextMenu(restoreFocus = false) {
    if (!openContextMenu) return;
    const { node, trigger } = openContextMenu;
    openContextMenu = null;
    node.remove();
    if (restoreFocus) trigger?.focus({ preventScroll: true });
  }

  /** Opens ordered groups of actions, with separators between groups that have visible actions. */
  function contextMenu(event, groups, anchor = event.currentTarget) {
    closeContextMenu();
    const visible = (groups || []).map(group => group.filter(item => item && !item.hidden)).filter(group => group.length);
    if (!visible.length || event.defaultPrevented) return;
    event.preventDefault();
    const trigger = event.target.closest('button, a[href], [tabindex]') || anchor.querySelector('button');
    const node = el('div', { class: 'context-menu', role: 'menu', 'aria-label': t('moreActions') });
    const items = [];
    for (const group of visible) {
      if (items.length) node.append(el('div', { class: 'context-menu-divider', role: 'separator' }));
      for (const item of group) {
        const button = el('button', { type: 'button', role: 'menuitem', tabindex: -1,
          'aria-disabled': item.disabled ? 'true' : null, class: item.danger ? 'danger' : null,
          onclick: () => {
            if (item.disabled || openContextMenu?.node !== node) return;
            closeContextMenu(true);
            if (anchor.isConnected) item.run();
          },
        }, item.icon ? icon(item.icon) : null, item.label);
        items.push(button);
        node.append(button);
      }
    }
    node.addEventListener('contextmenu', e => e.preventDefault());
    node.addEventListener('keydown', e => {
      const index = items.indexOf(document.activeElement);
      if (e.key === 'Tab') { closeContextMenu(true); return; }
      if (e.key === 'Escape') {
        e.preventDefault();
        closeContextMenu(true);
        return;
      }
      const next = e.key === 'Home' ? 0 : e.key === 'End' ? items.length - 1
        : e.key === 'ArrowDown' ? (index + 1) % items.length
        : e.key === 'ArrowUp' ? (index + items.length - 1) % items.length : -1;
      if (next < 0) return;
      e.preventDefault();
      items[next].focus();
    });
    hideTooltip();
    document.body.append(node);
    openContextMenu = { node, trigger };
    const { width, height } = node.getBoundingClientRect();
    const { clientWidth, clientHeight } = document.documentElement;
    const keyboard = event.type === 'keydown';
    const rect = keyboard && (trigger || anchor).getBoundingClientRect();
    node.style.left = `${Math.max(8, Math.min(keyboard ? rect.left : event.clientX, clientWidth - width - 8))}px`;
    node.style.top = `${Math.max(8, Math.min(keyboard ? rect.bottom : event.clientY, clientHeight - height - 8))}px`;
    items[0].focus({ preventScroll: true });
  }
  addEventListener('pointerdown', e => { if (!openContextMenu?.node.contains(e.target)) closeContextMenu(); }, true);
  addEventListener('focusin', e => { if (!openContextMenu?.node.contains(e.target)) closeContextMenu(); });
  addEventListener('scroll', e => { if (e.target !== openContextMenu?.node) closeContextMenu(); }, true);
  addEventListener('resize', () => closeContextMenu());
  addEventListener('popstate', () => closeContextMenu());

  function dataTable(columns, rows, { onClick, onRightClick, contextActions, hideSort = false, sort, onSort, limit = rows.length } = {}) {
    const isControl = e => e.target.closest('button, a[href], input, select, textarea, label, summary, [contenteditable], [role="button"], [role="link"]');
    const entries = rows.map(row => ({ row }));
    const rowNode = ({ row }) => el('tr', {
      onclick: onClick && (e => {
        if (e.button === 0 && !e.defaultPrevented && !isControl(e)) onClick(row, e);
      }),
      oncontextmenu: contextActions ? (e => contextMenu(e, contextActions(row))) : onRightClick && (e => {
        if (e.defaultPrevented || isControl(e)) return;
        e.preventDefault();
        onRightClick(row, e);
      }),
      onkeydown: contextActions && (e => {
        if (e.key === 'ContextMenu' || (e.shiftKey && e.key === 'F10')) contextMenu(e, contextActions(row));
      }),
    }, columns.map(column => {
      const value = column.value?.(row);
      return el('td', {}, column.render ? column.render(row, value) : value);
    }));
    const body = el('tbody');
    let collator;
    const headers = columns.map((column, index) => {
      const header = el('th', { scope: 'col' }, column.label);
      if (!hideSort && column.sortable) {
        const arrow = el('span', { class: 'data-table-arrow', 'aria-hidden': 'true' }, '↕');
        header.replaceChildren(el('button', { type: 'button', onclick: () => {
          sort = { index, descending: sort?.index === index && !sort.descending };
          drawRows();
          onSort?.(sort);
        } }, column.label, arrow));
      }
      return header;
    });
    function drawRows() {
      closeContextMenu();
      hideTooltip();
      const column = !hideSort && columns[sort?.index];
      let visible = entries;
      if (column?.sortable) {
        collator ??= new Intl.Collator(T.locale, { sensitivity: 'base', numeric: true });
        const sorted = entries.map(entry => ({ entry, key: column.value(entry.row) }));
        sorted.sort(({ key: a }, { key: b }) => {
          if (a == null) return b == null ? 0 : 1;
          if (b == null) return -1;
          const aNumber = typeof a === 'number', bNumber = typeof b === 'number';
          const order = aNumber && bNumber ? a - b : aNumber !== bNumber
            ? (aNumber ? -1 : 1) * (column.textFirst ? -1 : 1) : collator.compare(a, b);
          return sort.descending ? -order : order;
        });
        visible = sorted.map(x => x.entry);
      }
      headers.forEach((header, index) => {
        const arrow = header.querySelector('.data-table-arrow');
        if (!arrow) return;
        if (sort?.index === index) {
          header.setAttribute('aria-sort', sort.descending ? 'descending' : 'ascending');
          arrow.textContent = sort.descending ? '↓' : '↑';
        } else {
          header.removeAttribute('aria-sort');
          arrow.textContent = '↕';
        }
      });
      body.replaceChildren(...visible.slice(0, limit).map(entry => entry.node ??= rowNode(entry)));
    }
    drawRows();
    return el('div', { class: 'data-table-scroll' },
      el('table', { class: 'data-table' }, el('thead', {}, el('tr', {}, headers)), body));
  }

  /** Earned stars out of three, drawn as icons (filled when earned). */
  function stars(n, label) {
    const box = document.createElement('span');
    box.className = 'stars'; box.setAttribute('role', 'img'); if (label) box.setAttribute('aria-label', label);
    for (let i = 0; i < 3; i++) { const s = icon('star'); if (i < n) s.classList.add('on'); box.append(s); }
    return box;
  }
  // replaceChildren that takes nested arrays and skips empty slots, as screens build their bodies.
  const kids = list => [].concat(list).flat(Infinity).filter(x => x != null && x !== false && x !== '').map(x => x instanceof Node ? x : document.createTextNode(String(x)));
  Element.prototype.fill = function (...list) { this.replaceChildren(...kids(list)); return this; };
  const fmt = n => n == null ? '—' : Number(n).toLocaleString(T.locale);
  const bytes = n => n < 1024 ? `${n} B` : n < 1048576 ? `${(n / 1024).toFixed(1)} KB` : `${(n / 1048576).toFixed(1)} MB`;
  // The page's two languages are written out by hand, as the browser writes them ("2026/12/24 09:04", "12/24/2026,
  // 09:04 AM"): the browser's own date formatting loads its locale data on first use, a noticeable pause when the page
  // opens on a phone. Other languages and odd years go through the browser, one formatter per language.
  const dateFormats = new Map();
  const two = n => (n < 10 ? '0' : '') + n;
  const dateTime = d => {
    if (!d) return '—';
    const x = new Date(d);
    const y = x.getFullYear(), mo = x.getMonth() + 1, day = x.getDate(), h = x.getHours(), mi = two(x.getMinutes());
    if (y >= 1000 && y <= 9999) {
      if (T.locale === 'ja-JP') return `${y}/${mo}/${day} ${two(h)}:${mi}`;
      if (T.locale === 'en-US') return `${mo}/${day}/${y}, ${two(h % 12 || 12)}:${mi} ${h < 12 ? 'AM' : 'PM'}`;
    }
    let f = dateFormats.get(T.locale);
    if (!f) dateFormats.set(T.locale, f = new Intl.DateTimeFormat(T.locale, { year: 'numeric', month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit' }));
    return f.format(x);
  };
  const unixTime = s => s ? dateTime(s * 1000) : '—';

  // ---- API ----
  // A refusal's detail in the page's language (notes.js), when the server sent its kind.
  const A_describe = d => (d && window.App && window.App.describeError ? window.App.describeError(d) : null);
  class ApiError extends Error { constructor(code, message) { super(message); this.code = code; } }
  let checkingLogin = false;
  async function api(method, path, body, raw) {
    const requestToken = token;
    let response;
    try {
      response = await fetch('api' + path, {
        method, headers: Object.assign({ Authorization: 'Bearer ' + requestToken }, body && !raw ? { 'Content-Type': 'application/json' } : {}),
        body: raw ? body : body ? JSON.stringify(body) : undefined,
      });
    } catch (e) {
      throw new ApiError('network', t('errors.network'));
    }
    if (response.status === 403) {
      if (!checkingLogin && requestToken === token) showLogin();
      throw new ApiError('forbidden', t('errors.forbidden'));
    }
    if ((path.startsWith('/export') || path.startsWith('/player/export')) && response.ok) return response;
    // A write the server journaled names its change group; the toast that reports it can offer to undo it.
    if (method !== 'GET') {
      const group = response.ok && !path.startsWith('/history/undo') ? response.headers.get('X-DbTool-Group') : null;
      lastWrite = group && /^[0-9a-f]{24}$/.test(group) ? { group, at: Date.now() } : null;
    }
    const data = await response.json().catch(() => ({ ok: false, error: response.status >= 500 ? 'server' : 'network' }));
    if (!data.ok) {
      // A refused or failed change to a player means the page's copy of them may be out of date (the game or another
      // tab changed them, or part of the change was written): it is read again on the next screen.
      if (method !== 'GET' && !raw && body && body.uid != null && window.App && window.App.forgetPlayer) window.App.forgetPlayer(String(body.uid));
      if (response.status >= 500 && (!data.error || data.error === 'network')) data.error = 'server';
      // 'missing' means both "nothing changed" and "'x' is required"; the second has its own wording.
      const required = data.error === 'missing' && /^'([^']+)' is required/.exec(data.message || '');
      if (required) throw new ApiError('missing', t('errors.required') + required[1]);
      // The game started, or an import is waiting for a restart: the banner says so at once, not at the next poll.
      if (data.error === 'game-online' || data.error === 'restart-required') refreshStatus().catch(() => {});
      const known = T.errors[data.error];
      const detail = A_describe(data.detail) || data.message || '';
      const message = known ? (known.endsWith(': ') || known.endsWith('：') ? known + detail : known) : (detail || data.error);
      throw new ApiError(data.error, message);
    }
    return data;
  }

  // A request the first screen will make, started together with the status check instead of after it.
  const early = new Map();
  const takeEarly = path => { const p = early.get(path); early.delete(path); return p; };

  // ---- feedback ----
  // The change group of the write that just finished, for the undo button on its toast.
  let lastWrite = null;
  const UNDO_WINDOW_MS = 6000;
  async function undoWrite(group) {
    try {
      await api('POST', '/history/undo', { group });
      if (window.App.forgetAllPlayers) window.App.forgetAllPlayers();
      toast(t('undone'));
      render();
    } catch (e) { fail(e); }
  }
  // A modal sheet sits in the top layer, so the toast stack moves into the topmost open sheet.
  function placeToasts() {
    const box = $('#toasts');
    const host = sheets.length ? sheets[sheets.length - 1].dialog : document.body;
    if (box.parentNode !== host) host.append(box);
    return box;
  }
  function toast(message, opts = {}) {
    const box = placeToasts();
    // A success toast right after a journaled write gets "Undo" for that write (once; the next toast does not).
    if (!opts.bad && !opts.action && opts.undo !== false && lastWrite && Date.now() - lastWrite.at < UNDO_WINDOW_MS) {
      const group = lastWrite.group;
      opts = Object.assign({}, opts, { long: true, action: { label: t('undo'), run: () => undoWrite(group) } });
    }
    lastWrite = null;
    const node = el('div', { class: 'toast' + (opts.bad ? ' bad' : ''), role: opts.bad ? 'alert' : 'status' },
      el('span', { class: 'msg' }, message),
      opts.action ? el('button', { type: 'button', onclick: () => { node.remove(); opts.action.run(); } }, opts.action.label) : null,
      el('button', { type: 'button', 'aria-label': t('close'), onclick: () => node.remove() }, icon('close')));
    box.replaceChildren(node);
    setTimeout(() => node.remove(), opts.bad ? 9000 : opts.long ? 7000 : 4000);
    return node;
  }
  const fail = e => toast(e && e.message ? e.message : String(e), { bad: true });
  // A tap whose loading failed and that had no handler of its own still says why, instead of doing nothing.
  addEventListener('unhandledrejection', e => {
    if (e.reason instanceof ApiError) { e.preventDefault(); if (e.reason.code !== 'forbidden') fail(e.reason); }
  });

  async function busy(button, work) {
    if (!button) return work();
    if (button.classList.contains('busy')) return undefined;
    button.classList.add('busy'); button.disabled = true;
    try { return await work(); } finally { button.classList.remove('busy'); button.disabled = false; }
  }

  // ---- sheets: a bottom sheet is one step in the history, so the phone's back closes it ----
  const sheets = [];
  const depth = () => (history.state && history.state.depth) || 0;
  function sheet({ title, sub, body, footer, full, onClose }) {
    const closeBtn = el('button', { class: 'iconbtn', type: 'button', 'aria-label': t('close') }, icon('close'));
    const dialog = el('dialog', { class: 'sheet' + (full ? ' full' : ''), 'aria-label': title },
      full ? null : el('div', { class: 'grip', 'aria-hidden': 'true' }),
      el('header', {}, el('h2', {}, title, sub ? el('span', { class: 'sub' }, sub) : null), closeBtn),
      el('div', { class: 'body' }, body),
      footer && footer.length ? el('footer', {}, footer) : null);
    const entry = { dialog, onClose, closing: null };
    const close = () => {
      if (!dialog.open) return Promise.resolve();
      // A closing sheet takes no more taps: a double tap on "remove" or "undo" must not act a second time.
      if (!entry.closing) { dialog.inert = true; entry.closing = new Promise(resolve => { entry.resolve = resolve; history.back(); }); }
      return entry.closing;
    };
    entry.close = close;
    closeBtn.addEventListener('click', close);
    dialog.addEventListener('cancel', e => { e.preventDefault(); close(); });
    dialog.addEventListener('click', e => { if (e.target === dialog) close(); });
    document.body.append(dialog);
    history.pushState({ sheet: true, depth: depth() + 1 }, '', location.href);
    sheets.push(entry);
    dialog.showModal();
    const first = dialog.querySelector('[autofocus]');
    if (first) setTimeout(() => first.focus(), 60);
    return { dialog, close, body: dialog.querySelector('.body') };
  }
  function dropTopSheet() {
    const entry = sheets.pop();
    if (!entry) return false;
    placeToasts();
    entry.dialog.close(); entry.dialog.remove();
    if (entry.onClose) entry.onClose();
    if (entry.resolve) entry.resolve();
    return true;
  }
  async function closeSheets() { while (sheets.length) await sheets[sheets.length - 1].close(); }

  function confirm({ title, body, ok, danger }) {
    return new Promise(resolve => {
      let answer = false;
      const yes = el('button', { class: 'btn ' + (danger ? 'danger solid' : 'primary'), type: 'button' }, ok || t('ok'));
      const no = el('button', { class: 'btn', type: 'button' }, t('cancel'));
      const s = sheet({ title, body: body ? el('p', {}, body) : null, footer: [no, yes], onClose: () => resolve(answer) });
      no.addEventListener('click', () => s.close());
      yes.addEventListener('click', () => { answer = true; s.close(); });
      setTimeout(() => yes.focus(), 60);
    });
  }

  // ---- building blocks ----
  function row({ lead, title, meta, end, onclick, chevron, cls, label, tag }) {
    const inner = [
      lead ? el('span', { class: 'lead' + (cls && cls.includes('danger') ? ' bad' : '') }, typeof lead === 'string' ? icon(lead) : lead) : null,
      el('span', { class: 'main' }, el('span', { class: 'title' }, title), meta ? el('span', { class: 'meta' }, meta) : null),
      end != null || chevron ? el('span', { class: 'end' }, end, chevron ? el('span', { class: 'chev' }, icon('chevron')) : null) : null,
    ];
    // A row whose action takes a while (a write, or loading a sheet) shows it is working and takes no second tap
    // until it is done, so a double tap neither writes twice nor opens two sheets.
    let node;
    const handler = onclick && (async ev => {
      if (node.dataset.running) return;
      const result = onclick(ev);
      if (!result || typeof result.then !== 'function') return;
      const slow = setTimeout(() => node.classList.add('busy'), 150);
      node.dataset.running = '1';
      try { await result; } finally { clearTimeout(slow); node.classList.remove('busy'); delete node.dataset.running; }
    });
    node = onclick
      ? el('button', { class: 'row' + (meta ? ' two' : '') + (cls ? ' ' + cls : ''), type: 'button', onclick: handler, 'aria-label': label || null }, inner)
      : el(tag || 'div', { class: 'row' + (meta ? ' two' : '') + (cls ? ' ' + cls : '') }, inner);
    return node;
  }
  const list = rows => el('ul', { class: 'list' }, rows.filter(Boolean).map(r => el('li', {}, r)));
  const section = (label, ...children) => el('section', { class: 'section' }, label ? el('h2', {}, label) : null, children);
  const empty = (title, text, action) => el('div', { class: 'empty' }, el('strong', {}, title), text ? el('span', {}, text) : null, action || null);
  const skeleton = (n = 6) => el('ul', { class: 'list skeleton', 'aria-busy': 'true' }, Array.from({ length: n }, () => el('li', {}, el('div', { class: 'row two' }, el('span', { class: 'main' })))));
  function searchField(placeholder, oninput, opts = {}) {
    const input = el('input', { type: 'search', placeholder, autocomplete: 'off', spellcheck: 'false', enterkeyhint: 'search', 'aria-label': placeholder, autofocus: opts.autofocus || null });
    let timer = 0;
    input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(() => oninput(input.value.trim()), opts.delay ?? 120); });
    return { node: el('div', { class: 'field-search' }, icon('search'), input), input };
  }
  function stepper(value, { min = 0, max: maxStart = 999999999, label, repeat = true }) {
    let max = maxStart;
    const input = el('input', { type: 'text', inputmode: 'numeric', pattern: '[0-9]*', value: String(value), 'aria-label': label, class: 'num' });
    const clamp = n => Math.min(max, Math.max(min, n));
    // An empty or non-numeric field never saves as the minimum (a count of 0 would remove the item): it means the
    // last valid number, and the field shows that number again when it loses focus.
    let last = clamp(Number(value) || 0);
    const parse = () => { const n = parseInt(String(input.value).replace(/[^0-9]/g, ''), 10); return Number.isFinite(n) ? clamp(n) : null; };
    const read = () => { const n = parse(); return n == null ? last : n; };
    const set = n => { input.value = String(clamp(n)); input.dispatchEvent(new Event('input')); };
    input.addEventListener('input', () => {
      const n = parse();
      if (n != null) last = n;
      if (n == null) input.setAttribute('aria-invalid', 'true'); else input.removeAttribute('aria-invalid');
    });
    input.addEventListener('blur', () => { if (parse() == null || String(parse()) !== input.value.trim()) { input.value = String(read()); input.removeAttribute('aria-invalid'); } });
    function stepButton(delta, name, glyph) {
      let pointer, timer, repeated = false;
      const button = el('button', { class: repeat ? 'iconbtn repeat-step' : 'iconbtn', type: 'button', 'aria-label': t(name), onclick: e => {
        if (!repeated || e.detail === 0) set(read() + delta);
      } }, icon(glyph));
      if (!repeat) return button;
      const stop = e => {
        if (e.pointerId !== pointer) return;
        clearTimeout(timer);
        pointer = undefined;
      };
      button.addEventListener('pointerdown', e => {
        if (!e.isPrimary || e.button !== 0 || pointer !== undefined) return;
        pointer = e.pointerId;
        repeated = false;
        button.setPointerCapture(pointer);
        const dialog = button.closest('dialog');
        const tick = () => {
          if (pointer === undefined || !button.isConnected || (dialog && !dialog.open)) return;
          repeated = true;
          const current = read();
          const next = clamp(current + delta);
          if (next === current) return;
          set(next);
          if (next !== min && next !== max) timer = setTimeout(tick, 100);
        };
        timer = setTimeout(tick, 400);
      });
      for (const type of ['pointerup', 'pointercancel', 'lostpointercapture']) button.addEventListener(type, stop);
      button.addEventListener('contextmenu', e => e.preventDefault());
      return button;
    }
    const node = el('div', { class: 'stepper' }, stepButton(-1, 'decrease', 'minus'), input, stepButton(1, 'increase', 'plus'));
    // The cap can follow another choice (a lower breakthrough lowers the level cap); the number follows it down.
    const setMax = n => { max = n; last = clamp(last); const now = parse(); if (now != null) input.value = String(now); };
    return { node, input, read, set, setMax };
  }

  /**
   * A breakthrough choice and a level stepper that stay consistent: picking a breakthrough moves the level cap (and its
   * "limit" text) to that step's cap and lowers the level if it is above. `caps[i]` is the cap at `steps[i]`.
   * Returns the level to send: only when the player changed it, or when the new cap forced it down.
   */
  function linkLevelCap(steps, caps, stepperObj, limitEl, initialLevel) {
    const capOf = bt => { const i = steps.indexOf(bt); return caps && i >= 0 && caps[i] ? caps[i] : null; };
    let forced = false;
    const onBreakthrough = bt => {
      const cap = capOf(bt);
      if (cap == null) return;
      stepperObj.setMax(cap);
      if (limitEl) limitEl.textContent = t('limitIs', fmt(cap));
      forced = stepperObj.read() > cap;
      if (forced) stepperObj.set(cap);
    };
    const levelToSend = () => (stepperObj.read() !== initialLevel || forced ? stepperObj.read() : undefined);
    return { onBreakthrough, levelToSend };
  }
  function segmented(options, current, onchange, label) {
    const node = el('div', { class: 'segmented', role: 'group', 'aria-label': label || null });
    const buttons = options.map(o => el('button', { type: 'button', 'aria-pressed': String(o.value === current), onclick: () => {
      buttons.forEach(b => b.setAttribute('aria-pressed', String(b === btnFor(o.value))));
      onchange(o.value);
    } }, o.label));
    const btnFor = v => buttons[options.findIndex(o => o.value === v)];
    node.append(...buttons);
    return node;
  }
  function chips(options, current, onchange, label) {
    const node = el('div', { class: 'chips', role: 'group', 'aria-label': label || null });
    let value = current;
    const buttons = options.map(o => el('button', { class: 'chip', type: 'button', 'aria-pressed': String(o.value === value), onclick: () => {
      value = o.value; buttons.forEach((b, i) => b.setAttribute('aria-pressed', String(options[i].value === value))); onchange(value);
    } }, o.label));
    node.append(...buttons);
    return { node, get: () => value };
  }
  // Runs one action once: a second tap while it is closing or running does nothing.
  function once(run) {
    let running = false;
    return async (...args) => { if (running) return undefined; running = true; try { return await run(...args); } finally { running = false; } };
  }
  function menu(items) {
    let chosen = false;
    const s = sheet({ title: t('moreActions'), body: list(items.map(i => row({ lead: i.icon, title: i.label, meta: i.meta, cls: i.danger ? 'danger' : '',
      onclick: async () => { if (chosen) return; chosen = true; await s.close(); await i.run(); } }))) });
  }

  // ---- screens and routes ----
  const routes = [];
  let renderSeq = 0;
  const current = { path: '', params: {} };
  function route(pattern, render) {
    const keys = [];
    const rx = new RegExp('^' + pattern.replace(/:(\w+)/g, (_, k) => { keys.push(k); return '([^/]+)'; }) + '$');
    routes.push({ rx, keys, render });
  }
  const pathNow = () => (location.hash.startsWith('#/') ? location.hash.slice(1) : '/players');
  // ---- unsaved changes: a screen with edits not yet saved registers a check, and leaving it asks first ----
  // check(dest) is true when going to dest would leave edits behind; dest is undefined when it is not known.
  let guardFn = null;
  let guardDrop = null;
  const dirty = dest => { try { return !!(guardFn && guardFn(dest)); } catch { return false; } };
  function guard(check, drop) { guardFn = check; guardDrop = drop || null; }
  async function askDiscard() {
    const yes = await confirm({ title: t('unsavedTitle'), body: t('unsavedBody'), ok: t('discard'), danger: true });
    if (yes) { const drop = guardDrop; guardFn = null; guardDrop = null; if (drop) drop(); }
    return yes;
  }
  async function leave(next, dest) {
    if (dirty(dest) && !await askDiscard()) return false;
    await next();
    return true;
  }
  addEventListener('beforeunload', e => { if (dirty()) { e.preventDefault(); e.returnValue = ''; } });

  // Players deleted in this visit: the back button must not open their screens again.
  const gone = new Set();
  const markGone = uid => gone.add(String(uid));
  async function render() {
    closeContextMenu();
    if (!token) { showLogin(); return; }
    const goneMatch = /^\/p\/([^/]+)/.exec(pathNow());
    if (goneMatch && gone.has(decodeURIComponent(goneMatch[1]))) { history.replaceState({ depth: depth() }, '', '#/players'); }
    const path = pathNow();
    const seq = ++renderSeq;
    const same = path === current.path;
    if (!same && !dirty(path)) { guardFn = null; guardDrop = null; }
    const y = window.scrollY;
    for (const r of routes) {
      const m = r.rx.exec(path);
      if (!m) continue;
      current.path = path;
      current.params = Object.fromEntries(r.keys.map((k, i) => [k, decodeURIComponent(m[i + 1])]));
      current.seq = seq;
      // Drawing the same screen again (after a save, or names arriving) keeps what is typed in its search fields,
      // the keyboard on the field being typed in, and the scroll position.
      const searches = same ? [...document.querySelectorAll('#screen .field-search input')].map(i => i.value) : [];
      const typing = same ? [...document.querySelectorAll('#screen .field-search input')].indexOf(document.activeElement) : -1;
      try {
        await r.render(current.params, seq);
        if (same && seq === renderSeq) {
          const inputs = [...document.querySelectorAll('#screen .field-search input')];
          searches.forEach((v, i) => { const input = inputs[i]; if (input && v && !input.value) { input.value = v; input.dispatchEvent(new Event('input')); } });
          if (typing >= 0 && inputs[typing]) { inputs[typing].focus({ preventScroll: true }); const n = inputs[typing].value.length; inputs[typing].setSelectionRange(n, n); }
          window.scrollTo(0, y);
          // the restored search filters after its short delay; keep the place once it has
          if (searches.some(Boolean)) setTimeout(() => window.scrollTo(0, y), 200);
        }
      } catch (e) {
        if (seq !== renderSeq) return;
        if (e.code === 'forbidden') return;
        screen(seq, { title: t('errorTitle'), back: true, body: empty(t('errorTitle'), e.message, el('button', { class: 'btn', onclick: () => render() }, t('retry'))) });
      }
      return;
    }
    go('/players', true);
  }
  function goNow(path, replace) {
    if (replace) history.replaceState({ depth: depth() }, '', '#' + path); else history.pushState({ depth: depth() + 1 }, '', '#' + path);
    window.scrollTo(0, 0);
    render();
  }
  const go = (path, replace) => leave(() => goNow(path, replace), path);
  function back(fallback) {
    // history.back() is checked in popstate, where the destination is known.
    if (depth() > 0) history.back(); else leave(() => goNow(fallback || '/players', true), fallback || '/players');
  }
  addEventListener('popstate', async () => {
    if (sheets.length) { dropTopSheet(); return; }
    // The phone's back button with unsaved edits: put the screen back, then ask.
    if (pathNow() !== current.path && dirty(pathNow())) {
      const leaving = current.path;
      history.pushState({ depth: depth() + 1 }, '', '#' + leaving);
      if (await askDiscard()) history.back();
      return;
    }
    render();
  });

  const NAV = [['players', 'players', '/players'], ['history', 'history', '/history'], ['backups', 'archive', '/backups'], ['settings', 'settings', '/settings']];
  function screen(seq, { title, subtitle, back: backTo, actions, menu: menuItems, nav, body, bar, keepScroll }) {
    if (seq !== undefined && seq !== renderSeq) return false;
    hideTooltip();
    const appbar = $('#appbar');
    const kids = [];
    if (backTo) kids.push(el('button', { class: 'iconbtn', type: 'button', 'aria-label': t('back'), onclick: () => back(typeof backTo === 'string' ? backTo : undefined) }, icon('back')));
    kids.push(el('div', { class: 'titles' }, el('h1', {}, title), subtitle ? el('div', { class: 'subtitle' }, subtitle) : null));
    for (const a of actions || []) kids.push(el('button', { class: 'iconbtn', type: 'button', 'aria-label': a.label, onclick: a.run }, icon(a.icon)));
    if (menuItems && menuItems.length) kids.push(el('button', { class: 'iconbtn', type: 'button', 'aria-label': t('moreActions'), onclick: () => menu(menuItems) }, icon('more')));
    appbar.replaceChildren(...kids);
    document.title = `${title} · Cradle`;
    const main = $('#screen');
    const y = window.scrollY;
    main.fill(body);
    if (keepScroll) window.scrollTo(0, y);
    document.body.classList.toggle('with-nav', !!nav);
    setBar(bar);
    const navEl = $('#nav');
    navEl.hidden = !nav;
    navEl.replaceChildren(...NAV.map(([key, ic, path]) => el('button', { type: 'button', 'aria-current': key === nav ? 'page' : null,
      onclick: () => { if (key !== nav || pathNow() !== path) go(path, NAV.some(n => n[2] === pathNow())); } }, el('span', { class: 'pill' }, icon(ic)), t('nav.' + key))));
    return true;
  }
  function setBar(bar) {
    const barEl = $('#actionbar');
    const has = bar && kids(bar).length;
    barEl.hidden = !has;
    barEl.fill(bar);
    document.body.classList.toggle('has-bar', !!has);
    document.body.classList.toggle('no-nav', !document.body.classList.contains('with-nav') && !has);
  }

  // ---- status: who is playing, and whether a restart is needed ----
  let status = null;
  // A game that was connected may have saved over what the page holds, so a change in connections (or a game still
  // connected) drops every player copy and draws the player screen again from the database.
  let lastSessions = null;
  async function refreshStatus() {
    status = await api('GET', '/status');
    const was = lastSessions;
    lastSessions = status.sessions;
    if (was !== null && (was > 0 || status.sessions !== was)) dataMayHaveChanged();
    const banner = $('#banner');
    const blocked = status.restartRequired || status.sessions > 0;
    banner.hidden = !blocked;
    banner.className = 'banner' + (status.restartRequired ? ' bad' : '');
    banner.replaceChildren(icon('alert'), el('span', {}, status.restartRequired ? t('restartNeeded') : t('gameOnline', status.sessions)));
    return status;
  }

  function dataMayHaveChanged() {
    if (!window.App || !window.App.forgetAllPlayers) return;
    window.App.forgetAllPlayers();
    // Not over an open sheet or unsaved edits: those keep what they show until the next save reloads it.
    const typing = document.activeElement && document.activeElement.matches && document.activeElement.matches('#screen textarea, #screen input:not([type=search]):not([type=checkbox])');
    if (!sheets.length && !dirty() && !typing && /^\/p\//.test(current.path) && pathNow() === current.path) render();
  }

  let triedLocalSession = false;
  async function openLocalSession() {
    if (triedLocalSession) return false;
    triedLocalSession = true;
    try {
      const response = await fetch('session', { method: 'POST', mode: 'same-origin', redirect: 'error', headers: { 'X-DbTool-Session': '1' } });
      if (!response.ok) return false;
      const result = await response.json();
      if (typeof result.token !== 'string' || !/^[0-9a-f]{64}$/.test(result.token)) return false;
      sessionStorage.setItem('dbtool-token', result.token);
      token = result.token;
      return true;
    } catch {
      return false;
    }
  }

  function showLogin() {
    // The status poll can land here again: keep the form (and what is typed in it) when it is already up.
    if ($('#screen form.login')) return;
    $('#nav').hidden = true; $('#actionbar').hidden = true; $('#banner').hidden = true;
    document.body.classList.remove('with-nav', 'has-bar');
    $('#appbar').replaceChildren(el('div', { class: 'titles' }, el('h1', {}, t('appTitle'))));
    const input = el('input', { type: 'text', autocomplete: 'off', spellcheck: 'false', 'aria-label': t('tokenLabel'), 'aria-describedby': 'login-error' });
    const error = el('p', { class: 'field-error', id: 'login-error', role: 'alert', hidden: true });
    $('#screen').replaceChildren(el('form', { class: 'login', onsubmit: e => {
      e.preventDefault();
      const typed = input.value.trim();
      if (!/^[0-9a-f]{64}$/i.test(typed)) { error.textContent = t('tokenInvalid'); error.hidden = false; input.setAttribute('aria-invalid', 'true'); input.focus(); return; }
      triedLocalSession = true;
      token = typed;
      sessionStorage.setItem('dbtool-token', token);
      $('#screen').replaceChildren();
      start();
    } }, el('h1', {}, t('needToken')), el('p', {}, t('tokenHelp')), el('label', { class: 'field' }, el('span', {}, t('tokenLabel')), input), error,
      el('button', { class: 'btn primary block' }, t('open'))));
  }

  // ---- shared caches ----
  const catalogs = {};
  function catalog(kind) {
    if (!catalogs[kind]) {
      const path = ['item', 'character', 'equip', 'fashion'].includes(kind) ? '/catalog?' : '/cosmetics/catalog?';
      catalogs[kind] = api('GET', path + new URLSearchParams({ kind })).then(r => {
        r.byId = new Map(r.items.map(x => [x.id, x]));
        return r;
      }).catch(e => { delete catalogs[kind]; throw e; });
    }
    return catalogs[kind];
  }
  const nameOf = x => x.detail ? `${x.name} · ${x.detail}` : x.name;
  const matches = (q, x) => !q || String(x.id) === q || nameOf(x).toLowerCase().includes(q.toLowerCase());

  window.App = {
    T, t, el, icon, $, fmt, bytes, dateTime, unixTime, api, takeEarly, toast, fail, busy, sheet, closeSheets, confirm, row, list, section, empty, skeleton,
    searchField, stepper, linkLevelCap, segmented, chips, menu, stars, route, go, back, render, screen, setBar, refreshStatus, status: () => status, catalog, nameOf, matches,
    current, guard, leave, dirty, once, markGone, dataTable, contextMenu, hoverTooltip,
  };

  async function start() {
    if (!token && !await openLocalSession()) { showLogin(); return; }
    if (pathNow() === '/players') {
      const players = api('GET', '/players');
      players.catch(() => {}); // a failure is shown by the status check, or by the screen when it takes this answer
      early.set('/players', players);
    }
    checkingLogin = true;
    try { await refreshStatus(); } catch (e) {
      early.clear();
      // Only a refused token asks for a new one; an unreachable or failing server keeps the token and offers a retry.
      if (e.code === 'forbidden') {
        token = '';
        sessionStorage.removeItem('dbtool-token');
        if (await openLocalSession()) {
          checkingLogin = false;
          return start();
        }
        showLogin();
      } else {
        $('#nav').hidden = true; $('#actionbar').hidden = true;
        $('#appbar').replaceChildren(el('div', { class: 'titles' }, el('h1', {}, t('appTitle'))));
        $('#screen').fill(empty(t('errorTitle'), e.message, el('button', { class: 'btn', type: 'button', onclick: () => start() }, t('retry'))));
      }
      return;
    } finally {
      checkingLogin = false;
    }
    if (!location.hash.startsWith('#/')) history.replaceState({ depth: 0 }, '', '#/players');
    render();
    // Whether the game is running: asked now and then while the page is shown, and at once when it is shown again
    // (the game is started from the launcher, with this page in the background). Writes are refused while it runs anyway.
    if (!start.polling) {
      start.polling = setInterval(() => { if (!document.hidden) refreshStatus().catch(() => {}); }, 30000);
      // Hidden means the game may have been played meanwhile (on a phone the launcher starts it over this page).
      let wasHidden = false;
      document.addEventListener('visibilitychange', () => {
        if (document.hidden) { wasHidden = true; return; }
        if (wasHidden) { wasHidden = false; dataMayHaveChanged(); }
        refreshStatus().catch(() => {});
      });
    }
  }
  // Wait for the screen scripts to register their routes.
  addEventListener('DOMContentLoaded', start);
})();
