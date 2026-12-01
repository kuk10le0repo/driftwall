'use strict';

const host = window.chrome && window.chrome.webview;
const $ = (id) => document.getElementById(id);

let state = null;
let target = 'all';
let gridSignature = '';

// ---------- messaging ----------

function send(cmd, data = {}) {
  if (host) host.postMessage({ cmd, ...data });
  else mockHost(cmd, data);
}

function sendWithFiles(cmd, data, files, uriList) {
  if (host && host.postMessageWithAdditionalObjects) host.postMessageWithAdditionalObjects({ cmd, ...data }, files);
  else if (host && host.postPaths) {
    // Linux: file drops come as file:// URIs (the host also records them on its side).
    const paths = (uriList || '').split(/\r?\n/).map(s => s.trim())
      .filter(s => s && !s.startsWith('#') && s.startsWith('file://'))
      .map(s => decodeURIComponent(new URL(s).pathname));
    host.postPaths({ cmd, ...data }, paths);
  }
  else if (host) toast('Drag and drop needs a newer WebView2 runtime. Use the Add buttons instead.', true);
  else toast(`(preview) ${cmd}`);
}

function onMessage(msg) {
  switch (msg.type) {
    case 'state':
      state = msg.state;
      if (state.platform === 'linux') {
        document.documentElement.dataset.platform = 'linux';
        $('startLabel').textContent = 'Start when I log in';
      }
      render();
      break;
    case 'toast': toast(msg.message, msg.error); break;
    case 'openEditor': openEditor(msg); break;
    case 'layersAdded': layersAdded(msg); break;
    case 'sceneSaved': sceneSaved(msg); break;
  }
}

if (host) host.addEventListener('message', (e) => onMessage(e.data));

// ---------- helpers ----------

const TYPE_LABEL = { video: 'Video', gif: 'GIF', image: 'Image', web: 'HTML', url: 'Web', layered: 'Layered' };

function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (k === 'class') node.className = v;
    else if (k.startsWith('on')) { if (v) node.addEventListener(k.slice(2), v); }
    else if (k === 'value') node.value = v;
    else if (v !== undefined && v !== null && v !== false) node.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat()) {
    if (c === null || c === undefined || c === false) continue;
    node.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
  return node;
}

function icon(path) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('fill', 'none');
  svg.setAttribute('stroke', 'currentColor');
  svg.setAttribute('stroke-width', '2');
  svg.setAttribute('stroke-linecap', 'round');
  svg.setAttribute('stroke-linejoin', 'round');
  svg.innerHTML = path;
  return svg;
}
const ICON = {
  edit: '<path d="M12 20h9"/><path d="M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4Z"/>',
  trash: '<path d="M3 6h18"/><path d="M8 6V4h8v2"/><path d="M19 6l-1 14H6L5 6"/>',
  layers: '<path d="m12 2 10 5-10 5L2 7Z"/><path d="m2 17 10 5 10-5"/><path d="m2 12 10 5 10-5"/>',
  eye: '<path d="M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7S2 12 2 12Z"/><circle cx="12" cy="12" r="3"/>',
  eyeOff: '<path d="m3 3 18 18"/><path d="M10.6 5.1A10 10 0 0 1 12 5c6.4 0 10 7 10 7a17 17 0 0 1-3.2 4"/><path d="M6.6 6.6A17 17 0 0 0 2 12s3.6 7 10 7a9.7 9.7 0 0 0 5.4-1.6"/>',
  up: '<path d="m18 15-6-6-6 6"/>',
  down: '<path d="m6 9 6 6 6-6"/>',
};

const itemById = (id) => state?.items.find((i) => i.id === id);
const displayLabel = (id) => state?.displays.find((d) => d.id === id)?.label || 'Display';
const fmtSeconds = (v) => (Number(v) === 0 ? 'Off' : `${Number(v).toFixed(1).replace(/\.0$/, '')} s`);

// ---------- rendering ----------

function render() {
  if (!state) return;
  const multi = state.displays.length > 1;
  if (target !== 'all' && !state.displays.some((d) => d.id === target)) target = 'all';

  renderStatus();
  renderTargets(multi);
  renderGrid(multi);
  renderSettings();
}

function renderStatus() {
  const box = $('status');
  $('statusText').textContent = state.status;
  box.classList.toggle('paused', /paus/i.test(state.status));
  box.classList.toggle('off', /no wallpaper/i.test(state.status));
  $('pauseBtn').textContent = state.paused ? 'Resume' : 'Pause';
  const scheduled = Object.values(state.schedules || {}).some((s) => s.enabled && s.slots.length);
  $('scheduleBtn').textContent = scheduled ? 'Schedule · on' : 'Schedule';
}

function renderTargets(multi) {
  const bar = $('targets');
  bar.replaceChildren();

  const options = [{ id: 'all', label: multi ? 'All displays' : 'Desktop' }];
  if (multi) for (const d of state.displays) options.push({ id: d.id, label: d.label, detail: d.detail });

  for (const o of options) {
    bar.append(el('button', {
      class: o.id === target ? 'on' : '',
      title: o.detail || '',
      onclick: () => { target = o.id; render(); },
    }, o.label, o.detail ? el('small', {}, o.detail) : null));
  }

  const current = itemIdFor(target);
  $('clearBtn').hidden = !current;
  $('clearBtn').textContent = target === 'all'
    ? (multi ? 'Turn off on all displays' : 'Turn off wallpaper')
    : 'Turn off on this display';
}

/** The wallpaper id showing on a target ('all' or a display id) right now, or null. */
function itemIdFor(t) {
  const cur = state.current || {};
  if (t !== 'all') return cur[t] || null;
  const ids = state.displays.map((d) => cur[d.id] || null);
  return ids.length && ids.every((id) => id && id === ids[0]) ? ids[0] : null;
}

function activeSchedules() {
  return Object.entries(state.schedules || {}).filter(([, s]) => s.enabled && s.slots.length);
}

function whereShown(id, multi) {
  const cur = state.current || {};
  const on = state.displays.filter((d) => cur[d.id] === id).map((d) => d.label);
  let text = '';
  if (on.length) {
    if (!multi) text = 'Current wallpaper';
    else text = on.length === state.displays.length ? 'On all displays' : 'On ' + on.join(', ');
  }
  const times = [];
  for (const [, s] of activeSchedules()) for (const slot of s.slots) if (slot.itemId === id) times.push(slot.time);
  const sched = times.length ? `Scheduled ${[...new Set(times)].sort().join(', ')}` : '';
  return { text, sched };
}

function renderGrid(multi) {
  const grid = $('grid');
  $('empty').hidden = state.items.length > 0;
  grid.hidden = state.items.length === 0;

  // Rebuild cards only when the list itself changes, so previews don't reload on every update.
  const sig = state.items.map((i) => i.id + ':' + i.title + ':' + (i.thumb || '')).join('|');
  if (sig !== gridSignature) {
    gridSignature = sig;
    grid.replaceChildren(...state.items.map(card));
  }

  const selected = itemIdFor(target);
  for (const node of grid.children) {
    const id = node.dataset.id;
    node.classList.toggle('active', id === selected);
    const { text, sched } = whereShown(id, multi);
    const where = node.querySelector('.where');
    where.replaceChildren(text, text && sched ? ' · ' : '', sched ? el('span', { class: 'sched' }, sched) : '');
  }
}

function hoverFrame(thumb, src) {
  let frame = null;
  return {
    enter: () => {
      if (frame) return;
      frame = el('iframe', { src, tabindex: '-1', sandbox: 'allow-scripts allow-same-origin' });
      thumb.append(frame);
    },
    leave: () => { frame?.remove(); frame = null; },
  };
}

function card(item) {
  const thumb = el('div', { class: 'thumb' }, el('span', { class: 'badge' }, TYPE_LABEL[item.type] || item.type));
  let onEnter = null, onLeave = null;

  if (item.type === 'video') {
    const v = el('video', { src: item.url + '#t=0.5', muted: true, loop: true, playsinline: true, preload: 'metadata' });
    v.muted = true;
    thumb.append(v);
    onEnter = () => v.play().catch(() => {});
    onLeave = () => v.pause();
  } else if (item.type === 'gif' || item.type === 'image') {
    thumb.append(el('img', { src: item.url, loading: 'lazy', alt: '' }));
  } else if (item.type === 'web' || item.type === 'layered') {
    if (item.thumb) thumb.append(el('img', { src: item.thumb, loading: 'lazy', alt: '' }));
    else thumb.append(el('div', { class: 'placeholder web' }, el('div', {}, item.title, el('small', {}, 'Hover to preview'))));
    ({ enter: onEnter, leave: onLeave } = hoverFrame(thumb, item.url));
  } else {
    let hostName = item.source;
    try { hostName = new URL(item.source).host; } catch { /* keep raw */ }
    thumb.append(el('div', { class: 'placeholder url' }, el('div', {}, hostName, el('small', {}, 'Web page'))));
  }

  const tools = el('div', { class: 'card-tools' },
    item.type === 'layered' ? el('button', {
      class: 'icon-btn', title: 'Edit layers',
      onclick: (e) => { e.stopPropagation(); send('editLayered', { id: item.id }); },
    }, icon(ICON.layers)) : null,
    el('button', {
      class: 'icon-btn', title: 'Rename',
      onclick: (e) => { e.stopPropagation(); rename(item); },
    }, icon(ICON.edit)),
    el('button', {
      class: 'icon-btn danger', title: 'Remove from library',
      onclick: (e) => { e.stopPropagation(); send('remove', { id: item.id }); },
    }, icon(ICON.trash)));

  return el('article', {
    class: 'card',
    'data-id': item.id,
    title: 'Click to set as wallpaper',
    onclick: () => send('apply', { id: item.id, target }),
    onmouseenter: onEnter,
    onmouseleave: onLeave,
  }, thumb, tools, el('div', { class: 'meta' }, el('div', { class: 'title' }, item.title), el('div', { class: 'where' })));
}

function renderSettings() {
  const s = state.settings;
  for (const input of document.querySelectorAll('[data-setting]')) input.checked = !!s[input.dataset.setting];
  const vol = $('volume');
  if (document.activeElement !== vol) vol.value = s.volume;
  $('volumeOut').textContent = s.volume;
  vol.disabled = s.muted;
  for (const b of $('fit').children) b.classList.toggle('on', b.dataset.fit === s.fit);
  const tr = $('transition');
  if (document.activeElement !== tr) tr.value = s.transitionSeconds;
  $('transitionOut').textContent = fmtSeconds(s.transitionSeconds);
}

// ---------- library actions ----------

const addMenu = $('addMenu');
$('addBtn').onclick = (e) => { e.stopPropagation(); addMenu.hidden = !addMenu.hidden; };
addEventListener('click', () => { addMenu.hidden = true; });
addEventListener('keydown', (e) => { if (e.key === 'Escape') addMenu.hidden = true; });

$('addFileItem').onclick = $('emptyAddBtn').onclick = () => send('addFiles');
$('addLayeredItem').onclick = async () => {
  const title = await ask({ title: 'New layered wallpaper', text: 'Give it a name. You add the layers next.', value: 'My layered wallpaper', ok: 'Create' });
  if (title !== null) send('createLayered', { title: title.trim() });
};
$('addUrlItem').onclick = async () => {
  const url = await ask({
    title: 'Add a web page',
    text: 'Any website or online wallpaper page. It runs behind your icons like any other wallpaper.',
    placeholder: 'https://',
    ok: 'Add',
  });
  if (url) send('addUrl', { url });
};
$('pauseBtn').onclick = () => send('togglePause');
$('clearBtn').onclick = () => send('clear', { target });
$('openFolderBtn').onclick = () => send('openFolder');
$('scheduleBtn').onclick = () => openSchedule();

async function rename(item) {
  const title = await ask({ title: 'Rename wallpaper', text: '', value: item.title, ok: 'Save' });
  if (title && title.trim()) send('rename', { id: item.id, title: title.trim() });
}

for (const input of document.querySelectorAll('[data-setting]')) {
  input.addEventListener('change', () => send('setting', { key: input.dataset.setting, value: input.checked }));
}
$('volume').addEventListener('input', (e) => { $('volumeOut').textContent = e.target.value; });
$('volume').addEventListener('change', (e) => send('setting', { key: 'volume', value: Number(e.target.value) }));
$('transition').addEventListener('input', (e) => { $('transitionOut').textContent = fmtSeconds(e.target.value); });
$('transition').addEventListener('change', (e) => send('setting', { key: 'transitionSeconds', value: Number(e.target.value) }));
for (const b of $('fit').children) b.addEventListener('click', () => send('setting', { key: 'fit', value: b.dataset.fit }));

function ask({ title, text, placeholder = '', value = '', ok, input = true }) {
  const dialog = $('dialog');
  $('dialogTitle').textContent = title;
  $('dialogText').textContent = text;
  $('dialogText').hidden = !text;
  $('dialogOk').textContent = ok;
  const field = $('dialogInput');
  field.hidden = !input;
  field.placeholder = placeholder;
  field.value = value;
  dialog.returnValue = '';
  dialog.showModal();
  if (input) { field.focus(); field.select(); }
  return new Promise((resolve) => {
    dialog.addEventListener('close', () => resolve(dialog.returnValue === 'ok' ? field.value : null), { once: true });
  });
}

$('dialogInput').addEventListener('keydown', (e) => {
  if (e.key === 'Enter') { e.preventDefault(); $('dialog').close('ok'); }
});

function toast(message, error = false) {
  const t = el('div', { class: 'toast' + (error ? ' error' : '') }, message);
  $('toasts').append(t);
  setTimeout(() => t.remove(), error ? 6000 : 3000);
}

// ---------- schedule ----------

let schedDraft = null;
const SEG_COLORS = ['#5b47c9', '#1f8f87', '#b3577c', '#c58a2e', '#3c6fd0', '#7a4bb0', '#2f9c5b', '#a5483f'];

function openSchedule() {
  if (!state) return;
  const multi = state.displays.length > 1;
  const existing = (state.schedules || {})[target];
  schedDraft = {
    target,
    enabled: existing ? existing.enabled : true,
    slots: existing ? existing.slots.map((s) => ({ ...s })) : [],
  };
  $('scheduleTarget').textContent = !multi ? 'For your desktop.'
    : target === 'all' ? 'For all displays. Pick a single display above the grid to give it its own schedule.'
    : `For ${displayLabel(target)} only.`;
  $('scheduleEnabled').checked = schedDraft.enabled;
  renderSchedule();
  $('scheduleDialog').returnValue = '';
  $('scheduleDialog').showModal();
}

function toMinutes(t) {
  const m = /^(\d{1,2}):(\d{2})$/.exec(t || '');
  return m ? Number(m[1]) * 60 + Number(m[2]) : -1;
}

function renderSchedule() {
  const list = $('slots');
  list.replaceChildren();
  if (!schedDraft.slots.length) list.append(el('div', { class: 'slots-empty' }, 'No times yet. Add one, or use the morning, day, evening and night preset.'));

  schedDraft.slots.forEach((slot, i) => {
    const select = el('select', { onchange: (e) => { slot.itemId = e.target.value; renderTimeline(); } },
      state.items.map((it) => el('option', { value: it.id }, it.title)));
    select.value = slot.itemId;
    list.append(el('div', { class: 'slot' },
      el('input', { type: 'time', value: slot.time, onchange: (e) => { slot.time = e.target.value; renderTimeline(); } }),
      select,
      el('button', { type: 'button', class: 'mini danger', title: 'Remove', onclick: () => { schedDraft.slots.splice(i, 1); renderSchedule(); } }, icon(ICON.trash))));
  });
  renderTimeline();
}

function renderTimeline() {
  const bar = $('timeline');
  bar.replaceChildren();
  const slots = schedDraft.slots
    .map((s) => ({ ...s, m: toMinutes(s.time) }))
    .filter((s) => s.m >= 0 && itemById(s.itemId))
    .sort((a, b) => a.m - b.m);
  const colorFor = new Map();
  let ci = 0;
  for (const s of slots) if (!colorFor.has(s.itemId)) colorFor.set(s.itemId, SEG_COLORS[ci++ % SEG_COLORS.length]);

  if (slots.length) {
    // Before the first slot of the day, the last slot from the evening before is still showing.
    const segs = [];
    if (slots[0].m > 0) segs.push({ from: 0, to: slots[0].m, s: slots[slots.length - 1] });
    slots.forEach((s, i) => segs.push({ from: s.m, to: i + 1 < slots.length ? slots[i + 1].m : 1440, s }));
    for (const g of segs) {
      if (g.to <= g.from) continue;
      bar.append(el('div', {
        class: 'seg',
        style: `left:${(g.from / 1440) * 100}%;width:${((g.to - g.from) / 1440) * 100}%;background:${colorFor.get(g.s.itemId)}`,
        title: `${itemById(g.s.itemId).title}`,
      }, itemById(g.s.itemId).title));
    }
  }
  const now = new Date();
  bar.append(el('div', { class: 'now', style: `left:${((now.getHours() * 60 + now.getMinutes()) / 1440) * 100}%`, title: 'Now' }));

  let labels = bar.nextElementSibling;
  if (!labels || !labels.classList.contains('timeline-labels')) {
    labels = el('div', { class: 'timeline-labels' }, ['00:00', '06:00', '12:00', '18:00', '24:00'].map((t) => el('span', {}, t)));
    bar.after(labels);
  }
}

$('addSlot').onclick = () => {
  const last = schedDraft.slots[schedDraft.slots.length - 1];
  const next = last ? Math.min(23 * 60 + 59, toMinutes(last.time) + 180) : 8 * 60;
  const hh = String(Math.floor(next / 60)).padStart(2, '0'), mm = String(next % 60).padStart(2, '0');
  schedDraft.slots.push({ time: `${hh}:${mm}`, itemId: itemIdFor(schedDraft.target) || state.items[0]?.id || '' });
  renderSchedule();
};

$('presetSlots').onclick = () => {
  const ids = state.items.map((i) => i.id);
  const pick = (n) => ids[n % Math.max(1, ids.length)] || '';
  schedDraft.slots = [
    { time: '06:00', itemId: pick(0) },
    { time: '12:00', itemId: pick(1) },
    { time: '18:00', itemId: pick(2) },
    { time: '21:00', itemId: pick(3) },
  ];
  renderSchedule();
  toast('Pick a wallpaper for each time, then save');
};

$('scheduleEnabled').onchange = (e) => { schedDraft.enabled = e.target.checked; };

$('scheduleDialog').addEventListener('close', () => {
  if ($('scheduleDialog').returnValue !== 'ok' || !schedDraft) return;
  const slots = schedDraft.slots.filter((s) => toMinutes(s.time) >= 0 && s.itemId);
  send('setSchedule', { target: schedDraft.target, enabled: schedDraft.enabled, slots });
  toast(schedDraft.enabled && slots.length ? 'Schedule saved' : 'Schedule saved (off)');
});

// ---------- layer editor ----------

let ed = null; // { id, title, base, scene, selected, dirty }
const preview = $('preview');
let previewQueued = false;

function openEditor(msg) {
  ed = { id: msg.id, title: msg.title, base: msg.base, scene: structuredClone(msg.scene), selected: null, dirty: false };
  if (!Array.isArray(ed.scene.layers)) ed.scene.layers = [];
  ed.selected = ed.scene.layers.length ? ed.scene.layers[ed.scene.layers.length - 1].id : null;
  $('editorTitle').value = ed.title;
  $('editor').hidden = false;
  preview.onload = () => pushPreview(true);
  preview.src = '../player/scene.html?preview=1&base=' + encodeURIComponent(ed.base);
  renderEditor();
}

function pushPreview(now = false) {
  if (!ed) return;
  const post = () => {
    previewQueued = false;
    preview.contentWindow?.postMessage({ type: 'scene', base: ed.base, scene: ed.scene }, '*');
  };
  if (now) return post();
  if (!previewQueued) { previewQueued = true; requestAnimationFrame(post); }
}

function markDirty() {
  ed.dirty = true;
  $('editorDirty').hidden = false;
  pushPreview();
}

function renderEditor() {
  if (!ed) return;
  $('editorDirty').hidden = !ed.dirty;
  const par = $('parallax');
  if (document.activeElement !== par) par.value = ed.scene.parallax ?? 0.5;
  $('parallaxOut').textContent = Math.round((ed.scene.parallax ?? 0.5) * 100) + '%';
  renderLayerList();
  renderProps();
}

function renderLayerList() {
  const list = $('layerList');
  const layers = ed.scene.layers;
  $('layerEmpty').hidden = layers.length > 0;
  list.replaceChildren(...layers.map((L, i) => i).reverse().map((i) => {
    const L = layers[i];
    return el('div', {
      class: 'layer-row' + (L.id === ed.selected ? ' sel' : '') + (L.visible === false ? ' hidden-layer' : ''),
      onclick: () => { ed.selected = L.id; renderEditor(); },
    },
      el('button', {
        class: 'mini', title: L.visible === false ? 'Show layer' : 'Hide layer',
        onclick: (e) => { e.stopPropagation(); L.visible = L.visible === false; markDirty(); renderEditor(); },
      }, icon(L.visible === false ? ICON.eyeOff : ICON.eye)),
      el('span', { class: 'lname' }, L.name),
      el('span', { class: 'lkind' }, L.kind === 'web' ? 'HTML' : L.kind),
      el('button', { class: 'mini', title: 'Move up', disabled: i === layers.length - 1, onclick: (e) => { e.stopPropagation(); moveLayer(i, 1); } }, icon(ICON.up)),
      el('button', { class: 'mini', title: 'Move down', disabled: i === 0, onclick: (e) => { e.stopPropagation(); moveLayer(i, -1); } }, icon(ICON.down)),
      el('button', { class: 'mini danger', title: 'Remove layer', onclick: (e) => { e.stopPropagation(); removeLayer(i); } }, icon(ICON.trash)));
  }));
}

function moveLayer(i, dir) {
  const layers = ed.scene.layers, j = i + dir;
  if (j < 0 || j >= layers.length) return;
  [layers[i], layers[j]] = [layers[j], layers[i]];
  markDirty();
  renderEditor();
}

function removeLayer(i) {
  const [gone] = ed.scene.layers.splice(i, 1);
  if (gone && gone.id === ed.selected) ed.selected = ed.scene.layers[Math.min(i, ed.scene.layers.length - 1)]?.id || null;
  markDirty();
  renderEditor();
}

const BLENDS = [
  ['normal', 'Normal'], ['screen', 'Screen (lighten, good for glows)'], ['multiply', 'Multiply (darken, good for shadows)'],
  ['overlay', 'Overlay'], ['soft-light', 'Soft light'], ['hard-light', 'Hard light'], ['lighten', 'Lighten'], ['darken', 'Darken'],
  ['color-dodge', 'Color dodge'], ['color-burn', 'Color burn'], ['difference', 'Difference'], ['exclusion', 'Exclusion'],
  ['plus-lighter', 'Add'],
];

function slider(label, hint, key, min, max, step, fmt, L) {
  const out = el('output', {}, fmt(L[key]));
  const input = el('input', {
    type: 'range', min, max, step, value: L[key],
    oninput: (e) => { L[key] = Number(e.target.value); out.textContent = fmt(L[key]); markDirty(); },
  });
  return el('label', { class: 'prop' }, el('span', {}, label, hint ? el('small', { style: 'display:block;opacity:.75' }, hint) : null),
    el('div', { class: 'slider-line' }, input, out));
}

function renderProps() {
  const box = $('props');
  const L = ed.scene.layers.find((l) => l.id === ed.selected);
  box.hidden = !L;
  if (!L) { box.replaceChildren(); return; }
  const pct = (v) => Math.round(v * 100) + '%';

  const blend = el('select', { onchange: (e) => { L.blend = e.target.value; markDirty(); } },
    BLENDS.map(([v, t]) => el('option', { value: v }, t)));
  blend.value = L.blend || 'normal';

  const fit = el('select', { onchange: (e) => { L.fit = e.target.value; markDirty(); } },
    el('option', { value: 'cover' }, 'Fill the screen'), el('option', { value: 'contain' }, 'Fit inside the screen'));
  fit.value = L.fit || 'cover';

  box.replaceChildren(
    el('label', { class: 'prop' }, el('span', {}, 'Layer name'),
      el('input', { type: 'text', value: L.name, oninput: (e) => { L.name = e.target.value; markDirty(); renderLayerList(); } })),
    slider('Parallax depth', 'Near layers move more with the mouse', 'depth', 0, 1, 0.01, pct, L),
    slider('Idle motion', 'Drifts gently on its own', 'drift', 0, 1, 0.01, pct, L),
    slider('Opacity', '', 'opacity', 0, 1, 0.01, pct, L),
    el('label', { class: 'prop' }, el('span', {}, 'Blend mode'), blend),
    L.kind !== 'web' ? el('label', { class: 'prop' }, el('span', {}, 'Sizing'), fit) : null,
    slider('Size', '', 'scale', 0.2, 3, 0.01, pct, L),
    el('div', { class: 'row2' },
      slider('Move left / right', '', 'x', -50, 50, 0.5, (v) => `${v}%`, L),
      slider('Move up / down', '', 'y', -50, 50, 0.5, (v) => `${v}%`, L)),
    el('button', {
      class: 'btn link reset',
      onclick: () => { Object.assign(L, { scale: 1, x: 0, y: 0 }); markDirty(); renderProps(); },
    }, 'Reset size and position'));
}

$('parallax').addEventListener('input', (e) => {
  if (!ed) return;
  ed.scene.parallax = Number(e.target.value);
  $('parallaxOut').textContent = Math.round(ed.scene.parallax * 100) + '%';
  markDirty();
});
$('editorTitle').addEventListener('input', () => { if (ed) { ed.dirty = true; $('editorDirty').hidden = false; } });
$('editorAdd').onclick = () => ed && send('addLayers', { id: ed.id });
$('editorSave').onclick = () => saveEditor(false);
$('editorApply').onclick = () => saveEditor(true);
$('editorBack').onclick = async () => {
  if (ed?.dirty) {
    const ok = await ask({ title: 'Leave without saving?', text: 'Your changes to this wallpaper will be lost.', ok: 'Leave', input: false });
    if (ok === null) return;
  }
  closeEditor();
};

function saveEditor(apply) {
  if (!ed) return;
  send('saveScene', { id: ed.id, title: $('editorTitle').value.trim(), scene: ed.scene, apply, target });
}

function sceneSaved(msg) {
  if (!ed || msg.id !== ed.id) return;
  ed.scene = structuredClone(msg.scene);
  if (!ed.scene.layers.some((l) => l.id === ed.selected)) ed.selected = ed.scene.layers[ed.scene.layers.length - 1]?.id || null;
  ed.dirty = false;
  renderEditor();
  pushPreview();
}

function layersAdded(msg) {
  if (!ed || msg.id !== ed.id) return;
  for (const L of msg.layers) {
    // New layers go on top. Give them a little depth so parallax works straight away.
    const depth = Math.min(1, 0.2 + ed.scene.layers.length * 0.15);
    ed.scene.layers.push({ visible: true, opacity: 1, blend: 'normal', drift: 0, scale: 1, x: 0, y: 0, fit: 'cover', ...L, depth });
    ed.selected = L.id;
  }
  markDirty();
  renderEditor();
}

function closeEditor() {
  if (!ed) return;
  send('editorClosed', { id: ed.id });
  ed = null;
  preview.onload = null;
  preview.src = 'about:blank';
  $('editor').hidden = true;
}

// ---------- drag and drop ----------

let dragDepth = 0;
const hasFiles = (e) => [...(e.dataTransfer?.types || [])].includes('Files');
addEventListener('dragenter', (e) => {
  if (!hasFiles(e)) return;
  e.preventDefault();
  dragDepth++;
  $('dropText').textContent = ed ? 'Drop files to add them as layers' : 'Drop videos, GIFs, images or HTML files';
  $('drop').hidden = false;
});
addEventListener('dragleave', (e) => { if (!hasFiles(e)) return; if (--dragDepth <= 0) { dragDepth = 0; $('drop').hidden = true; } });
addEventListener('dragover', (e) => { e.preventDefault(); });
addEventListener('drop', (e) => {
  e.preventDefault();
  dragDepth = 0;
  $('drop').hidden = true;
  const files = e.dataTransfer?.files;
  if (!files || !files.length) return;
  let uris = '';
  try { uris = e.dataTransfer.getData('text/uri-list'); } catch { /* not exposed */ }
  if (ed) sendWithFiles('addLayersDropped', { id: ed.id }, files, uris);
  else sendWithFiles('addDropped', {}, files, uris);
});

// ---------- preview mode (opened in a normal browser, without the app) ----------

function mockHost(cmd, data) {
  const peaksBase = '../samples/peaks/';
  const m = window.__mock || (window.__mock = {
    items: [
      { id: 'sample-aurora', title: 'Aurora', type: 'web', builtIn: true, source: 'index.html', url: '../samples/aurora/index.html' },
      { id: 'sample-fireflies', title: 'Fireflies', type: 'web', builtIn: true, source: 'index.html', url: '../samples/fireflies/index.html' },
      { id: 'sample-peaks', title: 'Peaks', type: 'layered', builtIn: true, source: 'scene.json', url: '../player/scene.html?base=' + encodeURIComponent(peaksBase), thumb: peaksBase + 'layers/sky.jpg' },
      { id: 'sample-tides', title: 'Tides', type: 'web', builtIn: true, source: 'index.html', url: '../samples/tides/index.html' },
      { id: 'u1', title: 'shadertoy.com', type: 'url', source: 'https://www.shadertoy.com/', url: 'https://www.shadertoy.com/' },
    ],
    displays: [
      { id: 'D1', label: 'Display 1', detail: '2560×1440', primary: true },
      { id: 'D2', label: 'Display 2', detail: '1920×1080', primary: false },
    ],
    sameOnAll: true, allId: 'sample-peaks', assignments: {}, schedules: {},
    settings: { pauseOnFullscreen: true, pauseOnMaximized: false, pauseOnBattery: true, pauseOnLock: true,
      muted: true, volume: 50, fit: 'cover', startWithWindows: false, transitionSeconds: 2.5 },
    paused: false, status: 'Playing',
  });
  m.current = Object.fromEntries(m.displays.map((d) => [d.id, m.sameOnAll ? m.allId : (m.assignments[d.id] || null)]));
  if (cmd === 'apply' || cmd === 'clear') {
    const id = cmd === 'apply' ? data.id : null;
    if (data.target === 'all') { m.sameOnAll = true; m.allId = id; }
    else {
      if (m.sameOnAll) { m.displays.forEach((d) => { if (m.allId) m.assignments[d.id] = m.allId; }); m.sameOnAll = false; }
      if (id) m.assignments[data.target] = id; else delete m.assignments[data.target];
    }
  } else if (cmd === 'setting') m.settings[data.key] = data.value;
  else if (cmd === 'togglePause') { m.paused = !m.paused; m.status = m.paused ? 'Paused' : 'Playing'; }
  else if (cmd === 'remove') m.items = m.items.filter((i) => i.id !== data.id);
  else if (cmd === 'rename') m.items.find((i) => i.id === data.id).title = data.title;
  else if (cmd === 'setSchedule') m.schedules[data.target] = { enabled: data.enabled, slots: data.slots };
  else if (cmd === 'editLayered' || cmd === 'createLayered') {
    fetch(peaksBase + 'scene.json').then((r) => r.json()).then((scene) => onMessage({
      type: 'openEditor', id: 'sample-peaks', title: data.title || 'Peaks', base: peaksBase,
      scene: cmd === 'createLayered' ? { parallax: 0.5, layers: [] } : scene,
    }));
    return;
  } else if (cmd === 'saveScene') { setTimeout(() => onMessage({ type: 'sceneSaved', id: data.id, scene: data.scene }), 0); toast('Saved'); }
  else if (cmd !== 'ready' && cmd !== 'editorClosed') toast(`(preview) ${cmd}`);
  m.current = Object.fromEntries(m.displays.map((d) => [d.id, m.sameOnAll ? m.allId : (m.assignments[d.id] || null)]));
  setTimeout(() => onMessage({ type: 'state', state: JSON.parse(JSON.stringify(m)) }), 0);
}

send('ready');
