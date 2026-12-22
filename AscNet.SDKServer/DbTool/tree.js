'use strict';
// "All data": every document the server keeps for a player, opened one level at a time (a phone cannot show a deep tree),
// including fields not stored yet. Values travel as canonical Extended JSON, so an Int64 stays an Int64 and a large
// number never passes through a JavaScript number. Changes collect until Save, which makes one history entry.
(() => {
  const A = window.App;
  const { t, el, icon, api, row, list, section, empty, skeleton, fmt, busy, sheet, confirm, toast, fail } = A;
  const PAGE = 60;
  const MAX_RESULTS = 200;

  // ---- canonical Extended JSON values ----
  const WRAPPERS = { $numberInt: 'int32', $numberLong: 'int64', $numberDouble: 'double', $numberDecimal: 'decimal', $date: 'date', $oid: 'objectid',
    $binary: 'binary', $timestamp: 'timestamp', $regularExpression: 'regex', $minKey: 'minkey', $maxKey: 'maxkey', $symbol: 'symbol', $code: 'code' };
  function kindOf(v) {
    if (v === undefined) return 'absent';
    if (v === null) return 'null';
    if (Array.isArray(v)) return 'array';
    if (typeof v === 'string') return 'string';
    if (typeof v === 'boolean') return 'bool';
    if (typeof v === 'object') {
      const keys = Object.keys(v);
      if (keys.length === 1 && WRAPPERS[keys[0]]) return WRAPPERS[keys[0]];
      return 'object';
    }
    return 'other';
  }
  const isNumberKind = k => k === 'int32' || k === 'int64' || k === 'double' || k === 'decimal';
  const isComplex = k => k === 'object' || k === 'array';
  function textOf(v) {
    switch (kindOf(v)) {
      case 'int32': return v.$numberInt;
      case 'int64': return v.$numberLong;
      case 'double': return v.$numberDouble;
      case 'decimal': return v.$numberDecimal;
      case 'date': {
        const ms = typeof v.$date === 'object' ? Number(v.$date.$numberLong) : Date.parse(v.$date);
        const d = new Date(ms);
        return isNaN(d.getTime()) ? JSON.stringify(v.$date) : d.toISOString();
      }
      case 'objectid': return v.$oid;
      case 'string': return v;
      case 'bool': return String(v);
      case 'null': return 'null';
      default: return JSON.stringify(v);
    }
  }
  function make(kind, text) {
    const v = String(text).trim();
    switch (kind) {
      case 'int32': case 'int64':
        if (!/^-?\d+$/.test(v)) throw new Error(t('tree.badNumber'));
        return kind === 'int32' ? { $numberInt: String(BigInt(v)) } : { $numberLong: String(BigInt(v)) };
      case 'double': {
        const n = Number(v);
        if (v === '' || isNaN(n)) throw new Error(t('tree.badDecimal'));
        const text = String(n);
        return { $numberDouble: Number.isInteger(n) && !/e/i.test(text) ? text + '.0' : text };
      }
      case 'decimal':
        if (v === '' || isNaN(Number(v))) throw new Error(t('tree.badDecimal'));
        return { $numberDecimal: v };
      case 'date': {
        const ms = Date.parse(v);
        if (isNaN(ms)) throw new Error(t('tree.badDate'));
        return { $date: { $numberLong: String(ms) } };
      }
      case 'objectid':
        if (!/^[0-9a-fA-F]{24}$/.test(v)) throw new Error(t('tree.badOid'));
        return { $oid: v.toLowerCase() };
      case 'bool': return v === 'true';
      default: return String(text);
    }
  }
  function newObjectId() {
    const hex = n => Array.from(crypto.getRandomValues(new Uint8Array(n)), b => b.toString(16).padStart(2, '0')).join('');
    return { $oid: Math.floor(Date.now() / 1000).toString(16).padStart(8, '0') + hex(8) };
  }
  // Relaxed JSON for the raw editor: numbers are written from their text, so nothing is rounded on the way.
  function relaxed(v, indent) {
    const pad = n => '\n' + '  '.repeat(n);
    const out = (x, d) => {
      const k = kindOf(x);
      switch (k) {
        case 'int32': case 'int64': return textOf(x);
        case 'double': {
          const s = x.$numberDouble;
          if (!isFinite(Number(s))) return JSON.stringify(x);
          return /[.eE]/.test(s) ? s : s + '.0';
        }
        case 'date': return JSON.stringify({ $date: textOf(x) });
        case 'array':
          if (!x.length) return '[]';
          return '[' + x.map(i => (indent ? pad(d + 1) : '') + out(i, d + 1)).join(',') + (indent ? pad(d) : '') + ']';
        case 'object': {
          const keys = Object.keys(x);
          if (!keys.length) return '{}';
          return '{' + keys.map(key => (indent ? pad(d + 1) : '') + JSON.stringify(key) + ': ' + out(x[key], d + 1)).join(',') + (indent ? pad(d) : '') + '}';
        }
        default: return JSON.stringify(x);
      }
    };
    return out(v, 0);
  }

  // ---- the schema ----
  const typeOf = node => node && node.kind === 'object' && node.type ? cur.schema.types[node.type] : null;
  const pairNode = node => ({ kind: 'pair', key: node.key, value: node.value });
  function childNode(node, segment) {
    if (!node) return null;
    switch (node.kind) {
      case 'object': {
        const type = typeOf(node);
        const field = type && type.fields.find(f => f.name === segment);
        return field ? field.node : null;
      }
      case 'map': return node.rep === 'document' ? node.value : pairNode(node);
      case 'array': return node.item;
      case 'pair': return segment === 'k' ? node.key : segment === 'v' ? node.value : null;
      default: return null;
    }
  }
  function fieldOf(node, name) {
    const type = typeOf(node);
    return type ? type.fields.find(f => f.name === name) : null;
  }
  function defaultFor(node, field) {
    // A model default of null says "nothing yet"; setting the field means giving it a value, so start from an empty one.
    if (field && field.default != null && field.default !== 'null') return JSON.parse(field.default);
    switch (node && node.kind) {
      case 'int32': return { $numberInt: '0' };
      case 'int64': return { $numberLong: '0' };
      case 'double': return { $numberDouble: '0.0' };
      case 'decimal': return { $numberDecimal: '0' };
      case 'bool': return false;
      case 'string': return '';
      case 'date': return { $date: { $numberLong: '0' } };
      case 'objectid': return newObjectId();
      case 'enum': {
        const first = node.values && node.values[0];
        if (!first) return { $numberInt: '0' };
        return node.stored === 'string' ? first.name : node.stored === 'int64' ? { $numberLong: String(first.value) } : { $numberInt: String(first.value) };
      }
      case 'object': return {};
      case 'array': return [];
      case 'map': return node.rep === 'document' ? {} : [];
      case 'pair': return { k: defaultFor(node.key), v: defaultFor(node.value) };
      default: return null;
    }
  }
  const editKind = (node, value) => {
    const k = kindOf(value);
    if (node && node.kind === 'enum') return 'enum';
    if (k !== 'absent' && k !== 'null') return k;
    return node ? node.kind : 'string';
  };

  // ---- the open document and its pending changes ----
  let cur = null; // { uid, c, id, version, doc, hidden, schema, ops }
  // Every opened document keeps its own pending changes, so opening another one never drops them.
  const opened = new Map(); // docKey -> state
  const pendingDocs = uid => [...opened.values()].filter(d => String(d.uid) === String(uid) && d.ops.length);
  // Leaving "All data" for another screen with changes still pending asks first; discarding drops them all.
  function guardData(uid) {
    A.guard(dest => pendingDocs(uid).length > 0 && !(dest && dest.startsWith(`/p/${uid}/data`)),
      () => { for (const d of pendingDocs(uid)) opened.delete(docKey(d.c, d.id)); if (cur && !opened.has(docKey(cur.c, cur.id))) cur = null; });
  }
  const schemas = {};
  const names = { item: new Map(), character: new Map(), equip: new Map(), fashion: new Map(), stage: new Map() };
  const docKey = (c, id) => JSON.stringify([c, id]);
  const encodePath = path => encodeURIComponent(JSON.stringify(path));
  const pathText = path => path.map(s => typeof s === 'number' ? `[${s}]` : s).join('.');
  const collectionName = c => (A.T.tree.collections || {})[c] || c;

  async function schemaOf(c) {
    if (!schemas[c]) schemas[c] = api('GET', '/tree/schema?' + new URLSearchParams({ c })).then(r => r.schema).catch(e => { delete schemas[c]; throw e; });
    return schemas[c];
  }
  async function openDoc(uid, c, id, force) {
    const key = docKey(c, id);
    const known = opened.get(key);
    if (!force && known && String(known.uid) === String(uid)) { cur = known; return cur; }
    const [schema, doc] = await Promise.all([schemaOf(c), api('GET', '/tree/doc?' + new URLSearchParams({ c, id }))]);
    cur = { uid, c, id, schema, version: doc.version, doc: JSON.parse(doc.json), hidden: doc.hidden || [], ops: [], shown: known ? known.shown : new Map() };
    opened.set(key, cur);
    return cur;
  }
  // After an undo, import or restore elsewhere: documents without pending changes are read again when next opened.
  A.forgetTree = uid => { for (const [k, d] of opened) if ((uid == null || String(d.uid) === String(uid)) && !d.ops.length) opened.delete(k); if (cur && !opened.has(docKey(cur.c, cur.id))) cur = null; };
  A.onForget(uid => A.forgetTree(uid));
  function at(path) {
    let v = cur.doc;
    for (const s of path) { if (v == null) return undefined; v = v[s]; }
    return v;
  }
  function applyLocal(op) {
    const parent = at(op.path.slice(0, -1));
    const last = op.path[op.path.length - 1];
    switch (op.op) {
      case 'set': parent[last] = op.local; break;
      case 'unset': if (Array.isArray(parent)) parent.splice(last, 1); else delete parent[last]; break;
      case 'insert': parent.splice(last, 0, op.local); break;
      case 'move': { const [x] = parent.splice(last, 1); parent.splice(op.to, 0, x); break; }
    }
  }
  function change(op) {
    if (op.local !== undefined) op.value = JSON.stringify(op.local);
    cur.ops.push(op);
    applyLocal(op);
    A.render();
  }
  async function save(extra, button) {
    const ops = cur.ops.concat(extra || []);
    if (!ops.length) return true;
    return busy(button, async () => {
      try {
        const r = await api('POST', '/tree/apply', { c: cur.c, id: cur.id, version: cur.version, ops: ops.map(o => ({ op: o.op, path: o.path, value: o.value, to: o.to })) });
        Object.assign(cur, { doc: JSON.parse(r.json), version: r.version, hidden: r.hidden || [], ops: [] });
        // the player's other screens reload; this document is already the saved one
        const keep = cur;
        A.forgetPlayer(cur.uid);
        opened.set(docKey(keep.c, keep.id), keep); cur = keep;
        toast(t('tree.saved'));
        A.render();
        return true;
      } catch (e) {
        if (e.code === 'changed-since') {
          toast(t('tree.reloadNeeded'), { bad: true, action: { label: t('tree.reload'), run: () => reopen() } });
        } else fail(e);
        return false;
      }
    });
  }
  async function reopen() { if (cur) { await openDoc(cur.uid, cur.c, cur.id, true); A.render(); } }
  async function discard() {
    if (!cur || !cur.ops.length) return;
    if (!await confirm({ title: t('tree.discardTitle', cur.ops.length), body: t('tree.discardText'), ok: t('tree.discard'), danger: true })) return;
    await reopen();
  }
  function pendingBar() {
    if (!cur || !cur.ops.length) return null;
    const saveBtn = el('button', { class: 'btn primary fit', type: 'button' }, icon('save'), t('save'));
    saveBtn.addEventListener('click', () => save(null, saveBtn));
    return [el('div', { class: 'info' }, el('strong', {}, t('tree.pending', cur.ops.length))),
      el('button', { class: 'btn fit', type: 'button', onclick: discard }, t('tree.discard')), saveBtn];
  }

  // ---- names next to ids ----
  const asking = new Set();
  function idName(node, value) {
    if (!node || !node.label || !isNumberKind(kindOf(value))) return null;
    const id = textOf(value);
    const known = names[node.label].get(id);
    if (known !== undefined) return known || null;
    asking.add(node.label + ':' + id);
    clearTimeout(idName.timer);
    idName.timer = setTimeout(askNames, 80);
    return null;
  }
  async function askNames() {
    const byKind = {};
    for (const k of asking) { const [kind, id] = k.split(':'); (byKind[kind] = byKind[kind] || []).push(id); }
    asking.clear();
    let found = false;
    for (const [kind, ids] of Object.entries(byKind)) {
      try {
        const r = (await api('GET', '/tree/names?' + new URLSearchParams({ kind, ids: ids.slice(0, 400).join(',') }))).names;
        ids.forEach(id => names[kind].set(id, r[id] || ''));
        found = true;
      } catch (e) { /* names are only a help */ }
    }
    if (found) A.render();
  }

  // ---- one level: the fields of an object, or the entries of a list or map ----
  function nodeAt(path) {
    let node = { kind: 'object', type: cur.schema.root };
    let field = null;
    let v = cur.doc;
    for (const s of path) {
      if (node && node.kind === 'object') { field = fieldOf(node, s); node = field ? field.node : childNode(node, s); }
      else if (node && node.kind === 'array') { field = null; node = node.item; }
      else if (node && node.kind === 'map') { field = null; node = node.rep === 'document' ? node.value : pairNode(node); }
      else if (node && node.kind === 'pair') { field = null; node = s === 'k' ? node.key : s === 'v' ? node.value : null; }
      else { field = null; node = null; }
      v = v == null ? undefined : v[s];
    }
    return { node, field, value: v };
  }
  function preview(value, node) {
    const k = kindOf(value);
    if (k === 'absent') return null;
    if (k === 'array') return t('tree.entries', value.length);
    if (k === 'object') return t('tree.fields', Object.keys(value).length);
    if (k === 'null') return 'null';
    const text = textOf(value);
    return text.length > 80 ? text.slice(0, 80) + '…' : text;
  }
  const isPair = (node, value) => node && node.kind === 'pair' && value && typeof value === 'object' && 'v' in value;

  /** The rows of the level at `path`. */
  function entries(path, value, node) {
    const out = [];
    if (Array.isArray(value)) {
      const item = node && (node.kind === 'array' ? node.item : node.kind === 'map' ? pairNode(node) : null);
      value.forEach((v, i) => out.push({ path: path.concat(i), name: isPair(item, v) ? textOf(v.k) : `[${i}]`, value: v, node: item, field: null, index: i }));
      return out;
    }
    const type = typeOf(node);
    for (const name of Object.keys(value || {})) {
      const f = type ? type.fields.find(x => x.name === name) : null;
      out.push({ path: path.concat(name), name, value: value[name], node: f ? f.node : childNode(node, name), field: f });
    }
    if (type) for (const f of type.fields) if (!(f.name in (value || {})) && !f.secret) out.push({ path: path.concat(f.name), name: f.name, value: undefined, node: f.node, field: f });
    return out;
  }

  function entryRow(uid, e, container) {
    const k = kindOf(e.value);
    // A { k, v } entry: name it by its key and open or edit its value.
    const target = isPair(e.node, e.value) ? { path: e.path.concat('v'), value: e.value.v, node: e.node.value, field: null, name: e.name, own: e } : e;
    const tk = kindOf(target.value);
    const complex = isComplex(tk);
    const named = !complex ? idName(target.node, target.value) : null;
    const kindLabel = target.node && target.node.kind !== 'any' ? (target.node.kind === 'map' ? 'map' : target.node.kind) : tk;
    if (k === 'absent') {
      return row({ title: el('span', { class: 'key' }, e.name), cls: 'absent',
        meta: t('tree.notStored') + (e.field && e.field.default != null && e.field.default.length < 40 ? ' · ' + textOf(JSON.parse(e.field.default)) : ''),
        end: el('span', { class: 'kind' }, kindLabel), onclick: () => createSheet(e) });
    }
    return row({
      title: el('span', { class: 'key' }, e.name),
      meta: [named, complex ? preview(target.value, target.node) : el('span', { class: 'mono' }, preview(target.value, target.node))].filter(Boolean).map((x, i) => i ? [' · ', x] : x),
      end: [el('span', { class: 'kind' }, kindLabel), complex ? el('span', { class: 'chev' }, icon('chevron')) : null],
      onclick: complex ? () => A.go(`/p/${uid}/data/${encodeURIComponent(docKey(cur.c, cur.id))}/${encodePath(target.path)}`)
        : tk === 'null' && target.node && (isComplex(target.node.kind) || target.node.kind === 'map') ? () => createSheet(target)
          : () => valueSheet(target, e, container),
    });
  }

  // ---- sheets that change one value ----
  // A sheet acts once: a second tap while it closes must not apply the change again (e.g. remove the next entry).
  const latch = () => { let used = false; return fn => async (...a) => { if (used) return; used = true; await fn(...a); }; };
  function createSheet(e) {
    const ok = el('button', { class: 'btn primary', type: 'button' }, t('tree.create'));
    const s = sheet({ title: pathText(e.path), sub: t('tree.notStoredSheet'),
      body: el('p', {}, e.field && e.field.default != null && e.field.default !== 'null' ? t('tree.createWithDefault', textOf(JSON.parse(e.field.default))) : t('tree.createEmpty')),
      footer: [ok] });
    const one = latch();
    ok.addEventListener('click', one(async () => { await s.close(); change({ op: 'set', path: e.path, local: defaultFor(e.node, e.field) }); }));
  }

  function valueSheet(target, own, container) {
    const kind = editKind(target.node, target.value);
    const isId = target.path.length === 1 && target.path[0] === '_id';
    let input;
    let read;
    if (kind === 'enum') {
      const current = kindOf(target.value) === 'string' ? target.value : target.value == null ? null : textOf(target.value);
      input = el('select', {}, (target.node.values || []).map(v => el('option', { value: v.name, selected: current === v.name || current === String(v.value) }, `${v.name} (${v.value})`)));
      read = () => { const v = target.node.values.find(x => x.name === input.value); const st = target.node.stored;
        return st === 'string' ? v.name : st === 'int64' ? { $numberLong: String(v.value) } : { $numberInt: String(v.value) }; };
    } else if (kind === 'bool') {
      input = el('input', { type: 'checkbox', class: 'switch', checked: target.value === true, 'aria-label': pathText(target.path) });
      read = () => input.checked;
      input = el('label', { class: 'switchrow' }, el('span', { class: 'main' }, t('tree.boolLabel')), input);
      const box = input.querySelector('input');
      read = () => box.checked;
    } else if (['int32', 'int64', 'double', 'decimal', 'string', 'date', 'objectid'].includes(kind)) {
      const numeric = isNumberKind(kind);
      input = kind === 'string' && String(target.value || '').length > 60
        ? el('textarea', { rows: 4, spellcheck: 'false' })
        : el('input', { type: 'text', inputmode: numeric ? (kind === 'double' || kind === 'decimal' ? 'decimal' : 'numeric') : null, spellcheck: 'false', autocomplete: 'off', class: numeric ? 'num' : null });
      input.value = target.value == null ? '' : textOf(target.value);
      const box = input;
      read = () => make(kind, box.value);
      // phone number pads have no minus key, so the sign gets its own button
      if (numeric) input = el('div', { class: 'inputrow' }, box, el('button', { class: 'btn fit', type: 'button', 'aria-label': t('tree.flipSign'),
        onclick: () => { box.value = box.value.startsWith('-') ? box.value.slice(1) : '-' + box.value; } }, '±'));
    } else {
      input = el('div', { class: 'mono' }, textOf(target.value));
      read = null;
    }
    const error = el('div', { class: 'error-text', role: 'alert' });
    const apply = el('button', { class: 'btn primary', type: 'button', disabled: isId || !read }, t('tree.apply'));
    const owner = own && own !== target ? own : target;
    const inArray = Array.isArray(container) && typeof owner.path[owner.path.length - 1] === 'number';
    const i = inArray ? owner.path[owner.path.length - 1] : -1;
    const one = latch();
    const acts = isId ? [] : [
      el('button', { class: 'btn text', type: 'button', onclick: one(async () => { await s.close(); rawSheet(owner.path, at(owner.path)); }) }, icon('braces'), t('tree.asJson')),
      inArray && i > 0 ? el('button', { class: 'btn text', type: 'button', onclick: one(async () => { await s.close(); change({ op: 'move', path: owner.path, to: i - 1 }); }) }, t('tree.up')) : null,
      inArray && i < container.length - 1 ? el('button', { class: 'btn text', type: 'button', onclick: one(async () => { await s.close(); change({ op: 'move', path: owner.path, to: i + 1 }); }) }, t('tree.down')) : null,
      el('button', { class: 'btn text danger', type: 'button', onclick: one(async () => { await s.close(); change({ op: 'unset', path: owner.path }); }) }, icon('trash'), inArray ? t('tree.removeEntry') : t('tree.removeField')),
    ];
    const named = idName(target.node, target.value);
    const s = sheet({
      title: pathText(target.path), sub: [editKind(target.node, target.value), named].filter(Boolean).join(' · '),
      body: el('div', { class: 'form' }, isId ? el('p', { class: 'meta' }, t('tree.idField')) : null,
        el('div', { class: 'field' }, el('span', {}, t('tree.value')), input), error,
        acts.length ? el('div', { class: 'chips' }, acts) : null),
      footer: [apply],
    });
    apply.addEventListener('click', async () => {
      let local;
      try { local = read(); } catch (e) { error.textContent = e.message; return; }
      await one(async () => { await s.close(); change({ op: 'set', path: target.path, local }); })();
    });
  }

  function rawSheet(path, value) {
    const text = el('textarea', { class: 'code', spellcheck: 'false' });
    text.value = relaxed(value, true);
    const error = el('div', { class: 'error-text', role: 'alert' });
    const ok = el('button', { class: 'btn primary', type: 'button' }, t('tree.rawSave'));
    const s = sheet({ title: t('tree.rawTitle'), sub: pathText(path) || collectionName(cur.c), full: true,
      body: el('div', { class: 'form' }, el('p', { class: 'meta' }, t('tree.rawHelp')), text, error), footer: [ok] });
    ok.addEventListener('click', async () => {
      error.textContent = '';
      if (await save([{ op: 'set', path, value: text.value }], ok)) s.close();
    });
  }

  function addEntry(path, value, node) {
    if (Array.isArray(value) && (!node || node.kind === 'array' || node.kind === 'any')) {
      const item = node && node.kind === 'array' ? node.item : null;
      change({ op: 'insert', path: path.concat(value.length), local: defaultFor(item) });
      return;
    }
    if (node && node.kind === 'map') {
      const key = el('input', { type: 'text', autocomplete: 'off', spellcheck: 'false', autofocus: true,
        inputmode: node.key && isNumberKind(node.key.kind) ? 'numeric' : null });
      const error = el('div', { class: 'error-text', role: 'alert' });
      const ok = el('button', { class: 'btn primary', type: 'button' }, t('tree.addKey'));
      let added = false;
      const s = sheet({ title: t('tree.addKey'), sub: pathText(path), body: el('div', { class: 'form' }, el('label', { class: 'field' }, el('span', {}, t('tree.keyAsk')), key), error), footer: [ok] });
      ok.addEventListener('click', async () => {
        const text = key.value.trim();
        if (!text) { error.textContent = t('tree.keyAsk'); return; }
        if (added) return;
        try {
          if (node.rep === 'document') {
            if (value && Object.prototype.hasOwnProperty.call(value, text)) throw new Error(t('tree.duplicateKey'));
            if (node.key && isNumberKind(node.key.kind) && !/^-?\d+$/.test(text)) throw new Error(t('tree.badNumber'));
            added = true;
            await s.close();
            change({ op: 'set', path: path.concat(text), local: defaultFor(node.value) });
          } else {
            const k = make(node.key ? node.key.kind : 'string', text);
            if ((value || []).some(e => e && textOf(e.k) === textOf(k))) throw new Error(t('tree.duplicateKey'));
            added = true;
            await s.close();
            change({ op: 'insert', path: path.concat((value || []).length), local: { k, v: defaultFor(node.value) } });
          }
        } catch (e) { error.textContent = e.message; }
      });
    }
  }
  const canAdd = (value, node) => (Array.isArray(value) && (!node || node.kind === 'array' || node.kind === 'any')) || (node && node.kind === 'map');

  // ---- search across the whole document ----
  function search(q) {
    const found = [];
    let more = false;
    const walk = (path, value, node, field) => {
      if (found.length >= MAX_RESULTS) { more = true; return; }
      if (path.length && pathText(path).toLowerCase().includes(q)) found.push({ path, value, node, field, name: pathText(path) });
      const kind = kindOf(value);
      if (kind === 'array') {
        const item = node && (node.kind === 'array' ? node.item : node.kind === 'map' ? pairNode(node) : null);
        value.forEach((v, i) => walk(path.concat(i), v, item, null));
      } else if (kind === 'object') {
        const type = typeOf(node);
        for (const key of Object.keys(value)) {
          const f = type ? type.fields.find(x => x.name === key) : null;
          walk(path.concat(key), value[key], f ? f.node : childNode(node, key), f);
        }
        if (type) for (const f of type.fields) if (!(f.name in value) && !f.secret) walk(path.concat(f.name), undefined, f.node, f);
      }
    };
    walk([], cur.doc, { kind: 'object', type: cur.schema.root }, null);
    return { found, more };
  }

  // ---- screens ----
  A.route('/p/:uid/data', async ({ uid }, seq) => {
    A.screen(seq, { title: t('allData'), back: `/p/${uid}`, body: skeleton(6) });
    const [p, docs] = await Promise.all([A.player(uid), api('GET', '/tree/documents?' + new URLSearchParams({ uid })).then(r => r.items)]);
    A.screen(seq, {
      title: t('allData'), subtitle: p.profile.name, back: `/p/${uid}`,
      body: docs.length ? [el('p', { class: 'note' }, t('tree.help')), section(null, list(docs.map(d => row({
        lead: 'braces', title: collectionName(d.collection), meta: d.summary, chevron: true,
        end: (opened.get(docKey(d.collection, d.id)) || { ops: [] }).ops.length ? el('span', { class: 'tag warn' }, t('tree.unsaved')) : null,
        onclick: () => A.go(`/p/${uid}/data/${encodeURIComponent(docKey(d.collection, d.id))}/${encodePath([])}`),
      }))))] : empty(t('tree.noDocsTitle'), t('tree.noDocs')),
      bar: cur && String(cur.uid) === String(uid) ? pendingBar() : null,
    });
    guardData(uid);
  });

  A.route('/p/:uid/data/:doc/:path', async ({ uid, doc, path: rawPath }, seq) => {
    const [c, id] = JSON.parse(doc);
    const path = JSON.parse(rawPath);
    if (!cur || cur.c !== c || cur.id !== id) A.screen(seq, { title: collectionName(c), back: `/p/${uid}/data`, body: skeleton(10) });
    await openDoc(uid, c, id);
    const { node, value } = nodeAt(path);
    const parentPath = path.length ? (() => { let pp = path.slice(0, -1); if (pp.length && pp[pp.length - 1] === 'v' && isPair(nodeAt(pp.slice(0, -1)).node, at(pp.slice(0, -1)))) pp = pp.slice(0, -1); return pp; })() : null;
    const back = parentPath ? `/p/${uid}/data/${encodeURIComponent(doc)}/${encodePath(parentPath)}` : `/p/${uid}/data`;
    if (value === undefined || !isComplex(kindOf(value))) { A.go(back, true); return; }
    const key = JSON.stringify(path);
    const limit = cur.shown.get(key) || PAGE;
    const filterField = A.searchField(path.length ? t('tree.filterHere') : t('tree.filter'), q => draw(q));
    const holder = el('div');
    const container = value;
    function draw(q) {
      if (q && !path.length) {
        const { found, more } = search(q.toLowerCase());
        holder.fill(found.length ? [el('h2', { class: 'label' }, t('tree.results', found.length, more)), list(found.map(e => entryRow(uid, e, at(e.path.slice(0, -1)))))]
          : empty(t('noMatch'), t('tree.noResults')));
        return;
      }
      const all = entries(path, value, node).filter(e => !q || e.name.toLowerCase().includes(q.toLowerCase()));
      const stored = all.filter(e => e.value !== undefined);
      const absent = all.filter(e => e.value === undefined);
      holder.fill(
        stored.length ? list(stored.slice(0, limit).map(e => entryRow(uid, e, container))) : empty(t('tree.emptyLevel'), null),
        stored.length > limit ? el('button', { class: 'more', type: 'button', onclick: () => { cur.shown.set(key, limit + 200); A.render(); } }, t('showMore', fmt(stored.length - limit))) : null,
        canAdd(value, node) ? el('div', { class: 'form' }, el('button', { class: 'btn', type: 'button', onclick: () => addEntry(path, value, node) }, icon('plus'),
          node && node.kind === 'map' ? t('tree.addKey') : t('tree.addEntry'))) : null,
        absent.length ? section(t('tree.notStoredSection', absent.length), list(absent.map(e => entryRow(uid, e, container)))) : null,
        !path.length && cur.hidden.length ? el('p', { class: 'note' }, t('tree.hidden', cur.hidden.join(', '))) : null);
    }
    draw('');
    const crumbs = path.length ? el('div', { class: 'crumbs' }, el('button', { type: 'button', onclick: () => A.go(`/p/${uid}/data/${encodeURIComponent(doc)}/${encodePath([])}`) }, collectionName(c)),
      path.map((s, i) => [' › ', i === path.length - 1 ? el('span', {}, typeof s === 'number' ? `[${s}]` : s)
        : el('button', { type: 'button', onclick: () => A.go(`/p/${uid}/data/${encodeURIComponent(doc)}/${encodePath(path.slice(0, i + 1))}`) }, typeof s === 'number' ? `[${s}]` : s)])) : null;
    const ownPath = path.length && path[path.length - 1] === 'v' && isPair(nodeAt(path.slice(0, -1)).node, at(path.slice(0, -1))) ? path.slice(0, -1) : path;
    const parentValue = ownPath.length ? at(ownPath.slice(0, -1)) : null;
    const index = Array.isArray(parentValue) ? ownPath[ownPath.length - 1] : -1;
    A.screen(seq, {
      title: path.length ? String(path[path.length - 1] === 'v' && ownPath !== path ? textOf(at(ownPath).k) : typeof path[path.length - 1] === 'number' ? `[${path[path.length - 1]}]` : path[path.length - 1]) : collectionName(c),
      subtitle: path.length ? collectionName(c) : `${cur.id}`, back,
      menu: [
        { icon: 'braces', label: t('tree.asJson'), meta: t('tree.asJsonMeta'), run: () => rawSheet(ownPath, at(ownPath)) },
        ownPath.length && index > 0 ? { icon: 'back', label: t('tree.up'), run: () => { change({ op: 'move', path: ownPath, to: index - 1 }); A.go(back, true); } } : null,
        ownPath.length ? { icon: 'trash', label: Array.isArray(parentValue) ? t('tree.removeEntry') : t('tree.removeField'), danger: true,
          run: async () => { if (await confirm({ title: t('tree.removeTitle', pathText(ownPath)), body: t('tree.removeText'), ok: t('tree.remove'), danger: true })) { change({ op: 'unset', path: ownPath }); A.go(back, true); } } } : null,
        { icon: 'undo', label: t('tree.reload'), meta: t('tree.reloadMeta'), run: () => cur.ops.length ? discard() : reopen() },
      ].filter(Boolean),
      body: [crumbs, el('div', { class: 'searchbar' }, filterField.node), holder],
      bar: pendingBar(),
    });
    guardData(uid);
  });
})();
