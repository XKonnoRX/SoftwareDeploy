'use strict';

// ============================================================ утилиты

const $ = (s, r = document) => r.querySelector(s);
const $$ = (s, r = document) => Array.from(r.querySelectorAll(s));
const esc = v => v == null ? '' : String(v).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const view = () => $('#view');

function parseUtc(v) {
  if (!v) return null;
  const s = String(v);
  return new Date(/[zZ]|[+-]\d\d:\d\d$/.test(s) ? s : s + 'Z');
}
function fmt(v) {
  const d = parseUtc(v);
  return d ? d.toLocaleString('ru-RU', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit' }) : '';
}
function ago(v) {
  const d = parseUtc(v);
  if (!d) return '—';
  const s = Math.round((Date.now() - d) / 1000);
  if (s < 60) return 'только что';
  if (s < 3600) return Math.floor(s / 60) + ' мин назад';
  if (s < 86400) return Math.floor(s / 3600) + ' ч назад';
  return Math.floor(s / 86400) + ' дн назад';
}
function size(n) {
  if (n == null) return '';
  const u = ['Б', 'КБ', 'МБ', 'ГБ'];
  let i = 0;
  while (n >= 1024 && i < u.length - 1) { n /= 1024; i++; }
  return n.toFixed(i ? 1 : 0) + ' ' + u[i];
}

async function api(path, opts = {}) {
  const o = { method: opts.method || 'GET', headers: { 'X-Requested-With': 'SoftwareDeploy' }, credentials: 'same-origin' };
  if (opts.body !== undefined) { o.headers['Content-Type'] = 'application/json'; o.body = JSON.stringify(opts.body); }
  const r = await fetch('/api/admin' + path, o);
  if (!r.ok) {
    let msg = r.status + ' ' + r.statusText;
    try { const j = await r.json(); if (j.error) msg = j.error; else if (typeof j === 'string') msg = j; } catch { }
    if (r.status === 401 || r.status === 403) msg = 'Нет доступа (' + r.status + '). Нужна учётная запись из группы администраторов SoftwareDeploy.';
    throw new Error(msg);
  }
  const t = await r.text();
  return t ? JSON.parse(t) : null;
}

function toast(msg, err = false) {
  const el = document.createElement('div');
  el.className = 'toast' + (err ? ' err' : '');
  el.textContent = msg;
  $('#toasts').appendChild(el);
  setTimeout(() => el.remove(), err ? 8000 : 3500);
}
async function run(fn, okMsg) {
  try { const r = await fn(); if (okMsg) toast(okMsg); return r; }
  catch (e) { toast(e.message, true); throw e; }
}

const STATE = {
  Pending: ['Ожидание', 'b-gray'], Downloading: ['Загрузка', 'b-info'], Installing: ['Установка', 'b-info'],
  Installed: ['Установлено', 'b-ok'], Uninstalling: ['Удаление', 'b-info'], Removed: ['Удалено', 'b-ok'], Failed: ['Ошибка', 'b-bad'],
};
const stateBadge = s => { const [t, c] = STATE[s] || [s || '—', 'b-gray']; return `<span class="badge ${c}">${esc(t)}</span>`; };
const TARGET = { All: 'Все устройства', Device: 'Устройство', AdGroup: 'Группа AD', OrganizationalUnit: 'OU', Collection: 'Коллекция' };
const INTENT = { Install: ['Установить', 'b-info'], Uninstall: ['Удалить', 'b-warn'] };
const intentBadge = i => `<span class="badge ${INTENT[i][1]}">${INTENT[i][0]}</span>`;
const INV = { Installed: ['Установлено', 'b-ok'], Updated: ['Обновлено', 'b-info'], Removed: ['Удалено', 'b-warn'] };
const invBadge = k => `<span class="badge ${(INV[k] || ['', 'b-gray'])[1]}">${esc((INV[k] || [k])[0])}</span>`;

function filterRows(tableSel, text) {
  const q = (text || '').toLowerCase();
  $$(tableSel + ' tbody tr').forEach(tr => tr.classList.toggle('hidden', q && !tr.textContent.toLowerCase().includes(q)));
}

// ============================================================ модальные окна

function openModal(html) {
  $('#modal-box').innerHTML = html;
  $('#modal').classList.remove('hidden');
  const f = $('#modal-box input, #modal-box select, #modal-box textarea');
  if (f) f.focus();
}
function closeModal() { $('#modal').classList.add('hidden'); $('#modal-box').innerHTML = ''; }
$('#modal').addEventListener('mousedown', e => { if (e.target.id === 'modal') closeModal(); });
document.addEventListener('keydown', e => { if (e.key === 'Escape') closeModal(); });

function confirmBox(text, onYes, yesLabel = 'Удалить') {
  openModal(`<h3>Подтверждение</h3><p>${esc(text)}</p>
    <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="cf-yes">${esc(yesLabel)}</button></div>`);
  $('#cf-yes').onclick = async () => { await onYes(); closeModal(); };
}

// ============================================================ состояние и маршрутизация

const ui = { me: null, feed: [], deviceTab: 'deploy', logTab: 'deploy', filters: {}, cache: {} };

const routes = [
  [/^$/, renderDashboard],
  [/^devices$/, renderDevices],
  [/^devices\/(\d+)$/, renderDevice],
  [/^packages$/, renderPackages],
  [/^assignments$/, renderAssignments],
  [/^collections$/, renderCollections],
  [/^software$/, renderSoftware],
  [/^agents$/, renderAgents],
  [/^log$/, renderLog],
];

function currentPath() { return location.hash.replace(/^#\/?/, ''); }

async function route() {
  const path = currentPath();
  $$('#nav a').forEach(a => {
    const p = a.getAttribute('href').replace(/^#\/?/, '');
    a.classList.toggle('active', p === '' ? path === '' : path.startsWith(p));
  });
  for (const [rx, fn] of routes) {
    const m = path.match(rx);
    if (m) {
      try { await fn(...m.slice(1)); }
      catch (e) { view().innerHTML = `<div class="panel"><b>Ошибка:</b> ${esc(e.message)}</div>`; }
      return;
    }
  }
  view().innerHTML = '<div class="panel">Страница не найдена</div>';
}
window.addEventListener('hashchange', () => { if (!sessionStorage.getItem(SIGNED_OUT)) route(); });

let refreshTimer = null;
function scheduleRefresh() {
  clearTimeout(refreshTimer);
  refreshTimer = setTimeout(() => { if (!document.hidden) route(); }, 1200);
}

// ============================================================ события в реальном времени

function feedLine(type, e) {
  const t = `<span class="t">${esc(fmt(e.timeUtc))}</span>`;
  const dev = `<a href="#/devices/${e.deviceId}">${esc(e.deviceName)}</a>`;
  if (type === 'status')
    return `${t}${dev}: <b>${esc(e.packageName)}</b> ${esc(e.version || '')} ${stateBadge(e.state)} <span class="muted small">${esc(e.message || '')}</span>`;
  if (type === 'inventory')
    return `${t}${dev}: ${invBadge(e.kind)} ${esc(e.name)} <span class="muted small">${esc(e.oldVersion || '')}${e.oldVersion && e.newVersion ? ' → ' : ''}${esc(e.newVersion || '')}</span>`;
  if (type === 'agent-update')
    return `${t}${dev}: агент ${esc(e.version)} ${agentBadge(e.state)} <span class="muted small">${esc(e.message || '')}</span>`;
  if (type === 'device')
    return `${t}${dev} ${e.online ? '<span class="badge b-ok">в сети</span>' : '<span class="badge b-gray">не в сети</span>'}`;
  return '';
}

function connectEvents() {
  const es = new EventSource('/api/admin/events');
  es.onopen = () => $('#live').className = 'live on';
  es.onerror = () => $('#live').className = 'live off';
  for (const type of ['status', 'inventory', 'device', 'agent-update']) {
    es.addEventListener(type, ev => {
      const e = JSON.parse(ev.data);
      ui.feed.unshift({ type, e });
      ui.feed.length = Math.min(ui.feed.length, 300);
      const feed = $('#feed');
      if (feed) {
        const div = document.createElement('div');
        div.className = 'flash';
        div.innerHTML = feedLine(type, e);
        feed.prepend(div);
        $('#feed-empty')?.remove();
      }
      const p = currentPath();
      if (p === '' || p === 'devices' || p === 'packages' || (p === 'agents' && (type === 'device' || type === 'agent-update')) || p === `devices/${e.deviceId}` || (p === 'log' && (type === 'status' || type === 'inventory')))
        scheduleRefresh();
    });
  }
}

// ============================================================ обзор

async function renderDashboard() {
  const [s, logs] = await Promise.all([api('/summary'), api('/logs?take=15')]);
  const pct = s.deployments ? Math.round(s.compliant * 100 / s.deployments) : 100;
  view().innerHTML = `
    <h1>Обзор</h1>
    <div class="cards">
      <div class="card"><div class="n">${s.online} / ${s.devices}</div><div class="l">устройств в сети</div></div>
      <div class="card"><div class="n">${s.packages}</div><div class="l">пакетов</div></div>
      <div class="card"><div class="n">${s.assignments}</div><div class="l">назначений</div></div>
      <div class="card"><div class="n" style="color:var(--ok)">${pct}%</div><div class="l">соответствие (${s.compliant} из ${s.deployments})</div></div>
      <div class="card"><div class="n" style="color:var(--info)">${s.inProgress}</div><div class="l">выполняется сейчас</div></div>
      <div class="card"><div class="n">${s.pending}</div><div class="l">ожидают</div></div>
      <div class="card"><div class="n" style="color:var(--bad)">${s.failed}</div><div class="l">ошибок</div></div>
      <div class="card"><div class="n" style="color:var(--warn)">${s.rebootRequired}</div><div class="l">ждут перезагрузки</div></div>
    </div>
    <div class="row2">
      <div class="panel"><h2 style="margin-top:0">События в реальном времени</h2>
        <div class="feed" id="feed">${ui.feed.length ? ui.feed.map(f => `<div>${feedLine(f.type, f.e)}</div>`).join('')
          : '<div id="feed-empty" class="muted">Здесь появятся установки, обновления и подключения агентов по мере их происхождения.</div>'}</div></div>
      <div class="panel"><h2 style="margin-top:0">Последние действия развертывания</h2>
        <table><tbody>${logs.map(l => `<tr><td class="small muted">${esc(fmt(l.timeUtc))}</td>
          <td><a href="#/devices/${l.deviceId}">${esc(l.deviceName)}</a></td><td>${esc(l.packageName)} ${esc(l.version || '')}</td>
          <td>${stateBadge(l.state)}</td></tr>`).join('') || '<tr><td class="muted">Пока пусто</td></tr>'}</tbody></table></div>
    </div>`;
}

// ============================================================ устройства

async function renderDevices() {
  const list = await api('/devices');
  ui.cache.devices = list;
  const f = ui.filters.devices || '';
  view().innerHTML = `
    <h1>Устройства <span class="muted small">${list.filter(d => d.online).length} в сети из ${list.length}</span></h1>
    <div class="toolbar"><input type="search" id="flt" placeholder="Фильтр по имени, ОС, OU…" value="${esc(f)}" style="width:320px"></div>
    ${list.length ? '' : `<div class="panel">Устройств пока нет. Установите агент на компьютеры — они появятся здесь сами при первом подключении.</div>`}
    <table id="tbl"><thead><tr><th>Имя</th><th>Соответствие</th><th>ОС</th><th>Агент</th><th>OU</th><th>IP</th><th>Последняя связь</th><th>ПО</th></tr></thead>
    <tbody>${list.map(d => `<tr class="click" onclick="location.hash='#/devices/${d.id}'">
      <td><span class="dot ${d.online ? 'on' : ''}"></span><b>${esc(d.name)}</b>${d.rebootRequired ? ' <span class="badge b-warn">перезагрузка</span>' : ''}</td>
      <td>${d.assigned ? `${d.compliant}/${d.assigned}` : '<span class="muted">—</span>'} ${d.failed ? `<span class="badge b-bad">${d.failed} ошиб.</span>` : ''}</td>
      <td class="small">${esc(d.osVersion)}</td><td class="small">${esc(d.agentVersion)}</td>
      <td class="small muted">${esc(d.ou || '')}</td><td class="small">${esc(d.lastIp)}</td>
      <td class="small">${d.online ? '<span class="badge b-ok">в сети</span>' : esc(ago(d.lastSeenUtc))}</td><td>${d.software}</td></tr>`).join('')}</tbody></table>`;
  $('#flt').oninput = e => { ui.filters.devices = e.target.value; filterRows('#tbl', e.target.value); };
  filterRows('#tbl', f);
}

async function renderDevice(id) {
  const r = await api('/devices/' + id);
  const d = r.device;
  ui.cache.device = r;
  const tab = ui.deviceTab;
  const tabs = [['deploy', `Развертывания (${r.deployments.length})`], ['software', `Установленное ПО (${r.software.length})`],
    ['history', 'История ПО'], ['log', 'Журнал'], ['info', 'Сведения']];
  let body = '';
  if (tab === 'deploy') {
    body = `<table><thead><tr><th>Пакет</th><th>Действие</th><th>Целевая версия</th><th>Источник назначения</th><th>Состояние</th><th>Сообщение</th><th>Обновлено</th></tr></thead><tbody>
      ${r.deployments.map(x => `<tr><td><b>${esc(x.packageName)}</b></td><td>${intentBadge(x.intent)}</td><td>${esc(x.version)}</td>
        <td class="small">${esc(TARGET[x.targetType])}: ${esc(x.targetDisplay)}</td>
        <td>${stateBadge(x.state)}${x.rebootRequired ? ' <span class="badge b-warn">перезагрузка</span>' : ''}
          ${x.reportedVersion && x.reportedVersion !== x.version ? `<div class="small muted">отчёт по версии ${esc(x.reportedVersion)}</div>` : ''}</td>
        <td class="small">${esc(x.message || '')}${x.exitCode != null ? ` <span class="muted">(код ${x.exitCode})</span>` : ''}</td>
        <td class="small">${esc(fmt(x.updatedUtc))}</td></tr>`).join('') || '<tr><td colspan="7" class="muted">Нет назначенных пакетов</td></tr>'}</tbody></table>
      ${[...r.unassigned].length ? `<h2>Ранее развёрнутые, сейчас не назначены</h2><table><tbody>${r.unassigned.map(x =>
        `<tr><td>${esc(x.packageName)} ${esc(x.version || '')}</td><td>${stateBadge(x.state)}</td><td class="small">${esc(x.message || '')}</td><td class="small">${esc(fmt(x.updatedUtc))}</td></tr>`).join('')}</tbody></table>` : ''}`;
  } else if (tab === 'software') {
    body = `<div class="toolbar"><input type="search" id="sflt" placeholder="Фильтр" style="width:280px">
      <span class="muted small">Обновлено: ${esc(fmt(d.inventoryUpdatedUtc))}</span></div>
      <table id="stbl"><thead><tr><th>Название</th><th>Версия</th><th>Издатель</th><th>Дата установки</th><th>Область</th><th></th></tr></thead><tbody>
      ${r.software.map((s, i) => `<tr><td>${esc(s.name)}</td><td>${esc(s.version)}</td><td class="small">${esc(s.publisher)}</td><td class="small">${esc(s.installDate)}</td>
        <td class="small muted">${esc(s.scope.startsWith('user:') ? 'пользователь' : s.scope)}</td>
        <td><button class="link danger" onclick="App.swRemoveFromDevice(${i})">удалить</button></td></tr>`).join('')}</tbody></table>`;
  } else if (tab === 'history') {
    body = `<table><thead><tr><th>Время</th><th>Изменение</th><th>Программа</th><th>Было</th><th>Стало</th></tr></thead><tbody>
      ${r.inventoryEvents.map(e => `<tr><td class="small">${esc(fmt(e.timeUtc))}</td><td>${invBadge(e.kind)}</td><td>${esc(e.name)}</td>
        <td>${esc(e.oldVersion)}</td><td>${esc(e.newVersion)}</td></tr>`).join('') || '<tr><td colspan="5" class="muted">Изменений пока не было (первый снимок инвентаря — точка отсчёта)</td></tr>'}</tbody></table>`;
  } else if (tab === 'log') {
    body = `<table><thead><tr><th>Время</th><th>Пакет</th><th>Версия</th><th>Состояние</th><th>Сообщение</th></tr></thead><tbody>
      ${r.logs.map(l => `<tr><td class="small">${esc(fmt(l.timeUtc))}</td><td>${esc(l.packageName)}</td><td>${esc(l.version)}</td><td>${stateBadge(l.state)}</td>
        <td class="small">${esc(l.message || '')}${l.exitCode != null ? ` (код ${l.exitCode})` : ''}</td></tr>`).join('') || '<tr><td colspan="5" class="muted">Пусто</td></tr>'}</tbody></table>`;
  } else {
    body = `<div class="kv">
      <div>Имя</div><div>${esc(d.name)}</div><div>DNS</div><div>${esc(d.dnsName)}</div><div>Домен</div><div>${esc(d.domain)}</div>
      <div>DN</div><div class="mono">${esc(d.distinguishedName)}</div><div>SID</div><div class="mono">${esc(d.sid)}</div>
      <div>ОС</div><div>${esc(d.osVersion)}</div><div>Версия агента</div><div>${esc(d.agentVersion)}</div><div>IP</div><div>${esc(d.lastIp)}</div>
      <div>Впервые</div><div>${esc(fmt(d.firstSeenUtc))}</div><div>Последняя связь</div><div>${esc(fmt(d.lastSeenUtc))}</div>
      <div>Данные AD обновлены</div><div>${esc(fmt(d.directoryRefreshedUtc)) || '—'}</div>
      <div>Коллекции</div><div>${r.collections.map(c => esc(c.name)).join(', ') || '—'}</div>
      <div>Группы AD</div><div>${[...r.groups].map(g => `<div class="small">${esc(g.name)}</div>`).join('') || '—'}</div></div>`;
  }

  view().innerHTML = `
    <h1><a href="#/devices">Устройства</a> / ${esc(d.name)} ${d.online ? '<span class="badge b-ok">в сети</span>' : `<span class="badge b-gray">не в сети · ${esc(ago(d.lastSeenUtc))}</span>`}</h1>
    <div class="toolbar">
      <button onclick="App.reeval(${d.id}, false)" ${d.online ? '' : 'disabled'} title="Агент сразу перепроверит все назначения">Проверить сейчас</button>
      <button onclick="App.reeval(${d.id}, true)" ${d.online ? '' : 'disabled'} title="Сбросить счётчики неудачных попыток и повторить">Повторить ошибки</button>
      <button onclick="App.devInventory(${d.id})" ${d.online ? '' : 'disabled'}>Обновить инвентарь</button>
      <button onclick="App.devDirectory(${d.id})">Перечитать группы AD</button>
      <span class="grow"></span>
      <button class="danger" onclick="App.devDelete(${d.id}, '${esc(d.name)}')">Удалить из консоли</button>
    </div>
    <div class="tabs">${tabs.map(([k, t]) => `<button class="${k === tab ? 'active' : ''}" onclick="App.devTab('${k}')">${t}</button>`).join('')}</div>
    <div>${body}</div>`;
  const sf = $('#sflt');
  if (sf) { sf.value = ui.filters.software || ''; sf.oninput = e => { ui.filters.software = e.target.value; filterRows('#stbl', e.target.value); }; filterRows('#stbl', sf.value); }
}

// ============================================================ пакеты

async function renderPackages() {
  const list = await api('/packages');
  ui.cache.packages = list;
  view().innerHTML = `
    <h1>Пакеты <button class="primary" onclick="App.pkgNew()">+ Новый пакет</button>
      <button onclick="App.swRemove('')" title="Удалить программу по названию, даже если её ставили не через агент">+ Правило удаления</button></h1>
    ${list.length ? '' : '<div class="panel">Создайте пакет, затем загрузите в него версию установщика (MSI, EXE или ZIP). Каждая новая версия автоматически раздаётся всем, кому пакет назначен.</div>'}
    ${list.map(p => `
    <div class="panel pkg">
      <div class="pkg-head">
        <span class="name">${esc(p.name)}</span>
        ${p.removalOnly ? '<span class="badge b-warn">правило удаления</span>'
          : p.latestVersion ? `<span class="badge b-info">последняя: ${esc(p.latestVersion)}</span>` : '<span class="badge b-warn">нет версий</span>'}
        <span class="small muted">назначений: ${p.assignments} · соответствует ${p.compliant} из ${p.targeted}</span>
        ${p.failed ? `<span class="badge b-bad">${p.failed} ошибок</span>` : ''}
        <span class="grow" style="flex:1"></span>
        ${p.removalOnly ? '' : `<button class="primary" onclick="App.verUpload(${p.id})">Загрузить версию</button>`}
        <button onclick="App.asgNew(${p.id})">Назначить</button>
        <button onclick="App.pkgEdit(${p.id})">Изменить</button>
        <button class="danger" onclick="App.pkgDelete(${p.id})">Удалить</button>
      </div>
      ${p.description ? `<div class="muted" style="margin-bottom:8px">${esc(p.description)}</div>` : ''}
      ${p.versions.length ? `<table><thead><tr><th>Версия</th><th>Тип</th><th>Файл</th><th>Параметры</th><th>Обнаружение</th><th>Загружена</th><th></th></tr></thead><tbody>
        ${p.versions.map(v => `<tr>
          <td><b>${esc(v.version)}</b> ${v.isRetired ? '<span class="badge b-gray">выведена</span>' : v.id === p.latestVersionId ? '<span class="badge b-ok">актуальная</span>' : ''}</td>
          ${v.removalOnly ? `<td>—</td><td class="small muted">без файла</td>
          <td class="mono small">${v.uninstallCommand ? esc(v.uninstallCommand) : '<span class="muted">команда подбирается автоматически</span>'}</td>`
          : `<td>${esc(v.installerType)}</td>
          <td class="small">${esc(v.fileName)}<div class="muted">${size(v.size)} · <span class="mono" title="SHA-256">${esc(v.sha256.slice(0, 16))}…</span></div></td>
          <td class="mono">${esc(v.installArgs || '')}</td>`}
          <td class="small">${esc(detectText(v))}</td>
          <td class="small">${esc(fmt(v.createdUtc))}<div class="muted">${esc(v.createdBy || '')}</div></td>
          <td style="white-space:nowrap"><button class="link" onclick="App.verEdit(${p.id}, ${v.id})">изменить</button>
            <button class="link" onclick="App.verRetire(${v.id}, ${!v.isRetired})">${v.isRetired ? 'вернуть' : 'вывести'}</button>
            <button class="link danger" onclick="App.verDelete(${v.id})">удалить</button></td></tr>`).join('')}
      </tbody></table>` : ''}
    </div>`).join('')}`;
}

function detectText(v) {
  switch (v.detectionType) {
    case 'MsiProductCode': return 'MSI ' + (v.detectionProductCode || '');
    case 'Registry': return 'Реестр: «' + (v.detectionDisplayName || '') + '»' + (v.detectionCheckVersion ? ' ≥ версии' : '');
    case 'File': return 'Файл: ' + (v.detectionFilePath || '') + (v.detectionCheckVersion ? ' ≥ версии' : '');
    case 'Script': return 'PowerShell-скрипт';
  }
  return v.detectionType;
}

function pkgForm(p) {
  return `<label class="f"><span>Имя пакета</span><input type="text" id="p-name" value="${esc(p?.name || '')}" placeholder="Например, 7-Zip"></label>
    <label class="f"><span>Описание</span><input type="text" id="p-desc" value="${esc(p?.description || '')}"></label>`;
}

function versionForm(v, isUpload) {
  v = v || { installerType: 'Msi', detectionType: 'MsiProductCode', successExitCodes: '0,3010,1641', timeoutMinutes: 60, detectionCheckVersion: true };
  const sel = (id, opts, cur) => `<select id="${id}">${opts.map(([k, t]) => `<option value="${k}" ${k === cur ? 'selected' : ''}>${t}</option>`).join('')}</select>`;
  return `
    ${isUpload ? `<label class="f"><span>Файл установщика (.msi, .exe или .zip)</span><input type="file" id="v-file"></label>
      <div class="hint" style="margin:-6px 0 10px">Для MSI версия, ProductCode и имя продукта заполнятся автоматически, если оставить поля пустыми.</div>` : ''}
    <div class="row2">
      <label class="f"><span>Версия</span><input type="text" id="v-version" value="${esc(v.version || '')}" placeholder="${isUpload ? 'из MSI или вручную' : ''}"></label>
      <label class="f"><span>Тип установщика</span>${sel('v-type', [['Msi', 'MSI'], ['Exe', 'EXE'], ['Zip', 'ZIP + команда']], v.installerType)}</label>
    </div>
    <label class="f"><span id="v-args-l">Параметры установки</span><input type="text" id="v-args" value="${esc(v.installArgs || '')}">
      <div class="hint" id="v-args-h"></div></label>
    <label class="f"><span>Команда удаления (необязательно)</span><input type="text" id="v-un" value="${esc(v.uninstallCommand || '')}">
      <div class="hint">Пусто: для MSI — msiexec /x {ProductCode}, иначе QuietUninstallString из реестра.</div></label>
    <div class="row2">
      <label class="f"><span>Коды успешного завершения</span><input type="text" id="v-codes" value="${esc(v.successExitCodes)}"></label>
      <label class="f"><span>Таймаут, минут</span><input type="number" id="v-timeout" value="${v.timeoutMinutes}" min="1" max="1440"></label>
    </div>
    <h2>Как определить, что приложение установлено</h2>
    <label class="f">${sel('v-dt', [['MsiProductCode', 'MSI ProductCode'], ['Registry', 'DisplayName в «Программы и компоненты»'], ['File', 'Файл и его версия'], ['Script', 'PowerShell-скрипт']], v.detectionType)}</label>
    <label class="f" data-dt="MsiProductCode"><span>ProductCode</span><input type="text" id="v-pc" value="${esc(v.detectionProductCode || '')}" placeholder="{XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}"></label>
    <label class="f" data-dt="Registry"><span>DisplayName (маска, * — любые символы)</span><input type="text" id="v-dn" value="${esc(v.detectionDisplayName || '')}" placeholder="7-Zip*"></label>
    <label class="f" data-dt="File"><span>Путь к файлу (можно %ProgramFiles% и т.п.)</span><input type="text" id="v-fp" value="${esc(v.detectionFilePath || '')}" placeholder="%ProgramFiles%\\7-Zip\\7z.exe"></label>
    <label class="f" data-dt="Script"><span>Скрипт: exit 0 — установлено; первая строка вывода — версия</span><textarea id="v-sc">${esc(v.detectionScript || '')}</textarea></label>
    <label class="f" data-dt="MsiProductCode Registry File Script"><input type="checkbox" id="v-cv" ${v.detectionCheckVersion ? 'checked' : ''}>
      Сравнивать версию: если найдена более старая — обновить</label>
    <label class="f"><span>Заметки</span><input type="text" id="v-notes" value="${esc(v.notes || '')}"></label>`;
}

function wireVersionForm() {
  const upd = () => {
    const t = $('#v-type').value, dt = $('#v-dt').value;
    $$('[data-dt]').forEach(el => el.classList.toggle('hidden', !el.dataset.dt.split(' ').includes(dt)));
    $('#v-args-l').textContent = t === 'Zip' ? 'Команда установки (выполняется в папке распакованного архива)' : 'Параметры установки';
    $('#v-args-h').textContent = t === 'Msi' ? 'Добавляются к: msiexec /i "файл" /qn /norestart /l*v "журнал". Пример: ALLUSERS=1 ADDLOCAL=ALL'
      : t === 'Exe' ? 'Ключи тихой установки, например /S, /quiet /norestart, /VERYSILENT'
      : 'Пример: setup.exe /S  или  powershell -ExecutionPolicy Bypass -File install.ps1';
  };
  $('#v-type').onchange = upd;
  $('#v-dt').onchange = upd;
  const file = $('#v-file');
  if (file) file.onchange = () => {
    const n = (file.files[0]?.name || '').toLowerCase();
    const t = n.endsWith('.msi') ? 'Msi' : n.endsWith('.zip') ? 'Zip' : 'Exe';
    $('#v-type').value = t;
    $('#v-dt').value = t === 'Msi' ? 'MsiProductCode' : 'Registry';
    upd();
  };
  upd();
}

function readVersionForm() {
  return {
    version: $('#v-version').value, installerType: $('#v-type').value, installArgs: $('#v-args').value,
    uninstallCommand: $('#v-un').value, successExitCodes: $('#v-codes').value, timeoutMinutes: parseInt($('#v-timeout').value, 10) || 60,
    detectionType: $('#v-dt').value, detectionProductCode: $('#v-pc').value, detectionDisplayName: $('#v-dn').value,
    detectionFilePath: $('#v-fp').value, detectionScript: $('#v-sc').value, detectionCheckVersion: $('#v-cv').checked, notes: $('#v-notes').value,
  };
}

// ============================================================ назначения

async function renderAssignments() {
  const list = await api('/assignments');
  const f = ui.filters.asg || '';
  view().innerHTML = `
    <h1>Назначения <button class="primary" onclick="App.asgNew()">+ Новое назначение</button></h1>
    <div class="panel small">
      Каждое назначение говорит: «пакет X — установить (или удалить) — на такие-то устройства». Целью может быть конкретное устройство,
      коллекция, группа безопасности AD (учитывается вложенность), OU (вместе с вложенными) или все устройства.
      Если на устройство попадает несколько назначений одного пакета, побеждает более конкретное:
      <b>Устройство → Коллекция → Группа AD / OU → Все</b>; при равенстве — «Удалить».
      Без закреплённой версии назначение всегда указывает на последнюю — загрузка новой версии сразу обновляет ПО.
    </div>
    <div class="toolbar"><input type="search" id="flt" placeholder="Фильтр" value="${esc(f)}" style="width:320px"></div>
    <table id="tbl"><thead><tr><th>Пакет</th><th>Действие</th><th>Цель</th><th>Версия</th><th>Активно</th><th>Создано</th><th></th></tr></thead><tbody>
    ${list.map(a => `<tr class="${a.enabled ? '' : 'muted'}">
      <td><b>${esc(a.packageName)}</b></td><td>${intentBadge(a.intent)}</td>
      <td><span class="badge b-gray">${esc(TARGET[a.targetType])}</span> ${a.targetType === 'Device' ? `<a href="#/devices/${esc(a.targetValue)}">${esc(a.targetDisplay)}</a>` : esc(a.targetDisplay)}
        ${a.targetType === 'AdGroup' || a.targetType === 'OrganizationalUnit' ? `<div class="mono muted">${esc(a.targetValue)}</div>` : ''}</td>
      <td>${a.pinnedVersion ? `<span class="badge b-warn">закреплена ${esc(a.pinnedVersion)}</span>` : '<span class="muted">последняя</span>'}</td>
      <td><input type="checkbox" ${a.enabled ? 'checked' : ''} onchange="App.asgToggle(${a.id}, this.checked)"></td>
      <td class="small">${esc(fmt(a.createdUtc))}<div class="muted">${esc(a.createdBy || '')}</div></td>
      <td style="white-space:nowrap"><button class="link" onclick="App.asgEdit(${a.id})">изменить</button>
        <button class="link danger" onclick="App.asgDelete(${a.id})">удалить</button></td></tr>`).join('') || '<tr><td colspan="7" class="muted">Назначений пока нет</td></tr>'}
    </tbody></table>`;
  ui.cache.assignments = list;
  $('#flt').oninput = e => { ui.filters.asg = e.target.value; filterRows('#tbl', e.target.value); };
  filterRows('#tbl', f);
}

let pick = null;

async function asgNew(packageId) {
  const [packages, devices, collections] = await Promise.all([api('/packages'), api('/devices'), api('/collections')]);
  if (!packages.length) { toast('Сначала создайте пакет', true); return; }
  ui.cache.devices = devices; ui.cache.collections = collections; ui.cache.packages = packages;
  pick = null;
  openModal(`<h3>Новое назначение</h3>
    <label class="f"><span>Пакет</span><select id="a-pkg">${packages.map(p => `<option value="${p.id}" ${p.id === packageId ? 'selected' : ''}>${esc(p.name)}</option>`).join('')}</select></label>
    <div class="row2">
      <label class="f"><span>Действие</span><select id="a-intent"><option value="Install">Установить / обновлять</option><option value="Uninstall">Удалить</option></select></label>
      <label class="f"><span>Версия</span><select id="a-ver"></select></label>
    </div>
    <label class="f"><span>Цель</span><select id="a-tt">
      <option value="AdGroup">Группа AD</option><option value="OrganizationalUnit">OU (подразделение)</option>
      <option value="Collection">Коллекция</option><option value="Device">Устройство</option><option value="All">Все устройства</option></select></label>
    <div id="a-target"></div>
    <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="a-save">Создать</button></div>`);
  const fillVersions = () => {
    const p = packages.find(x => x.id === +$('#a-pkg').value);
    if (p.removalOnly) $('#a-intent').value = 'Uninstall';
    $('#a-intent').disabled = !!p.removalOnly;
    $('#a-ver').innerHTML = `<option value="">Всегда последняя (автообновление)</option>` +
      p.versions.map(v => `<option value="${v.id}">Закрепить ${esc(v.version)}</option>`).join('');
  };
  $('#a-pkg').onchange = fillVersions;
  fillVersions();
  $('#a-tt').onchange = () => targetPicker($('#a-tt').value);
  targetPicker('AdGroup');
  $('#a-save').onclick = () => run(async () => {
    const tt = $('#a-tt').value;
    if (tt !== 'All' && !pick) throw new Error('Выберите цель');
    await api('/assignments', { method: 'POST', body: {
      packageId: +$('#a-pkg').value, intent: $('#a-intent').value, targetType: tt,
      targetValue: pick?.value || '', targetDisplay: pick?.display || '',
      pinnedVersionId: $('#a-ver').value ? +$('#a-ver').value : null,
    } });
    closeModal();
    if (currentPath() === 'assignments') route(); else location.hash = '#/assignments';
  }, 'Назначение создано — устройства получат его сразу');
}

function targetPicker(tt) {
  pick = null;
  const box = $('#a-target');
  const ad = ui.me?.adEnabled;
  const pickList = (items, render) => {
    const pl = $('#pl');
    pl.innerHTML = items.map((x, i) => `<div data-i="${i}">${render(x)}</div>`).join('') || '<div class="muted">Ничего не найдено</div>';
    $$('#pl [data-i]').forEach(el => el.onclick = () => {
      $$('#pl .sel').forEach(s => s.classList.remove('sel'));
      el.classList.add('sel');
      const x = items[+el.dataset.i];
      pick = tt === 'Device' ? { value: String(x.id), display: x.name }
        : tt === 'Collection' ? { value: String(x.id), display: x.name }
        : { value: x.id, display: x.name };
      $('#picked').textContent = 'Выбрано: ' + pick.display;
    });
  };
  if (tt === 'All') { box.innerHTML = '<div class="hint">Пакет получат все устройства с агентом, включая новые.</div>'; return; }
  if (tt === 'Device' || tt === 'Collection') {
    const items = tt === 'Device' ? ui.cache.devices : ui.cache.collections;
    box.innerHTML = `<input type="search" id="ps" placeholder="Поиск" style="width:100%"><div class="picklist" id="pl"></div><div class="hint" id="picked"></div>`;
    const draw = () => {
      const q = $('#ps').value.toLowerCase();
      pickList(items.filter(x => x.name.toLowerCase().includes(q)), x => esc(x.name) + (tt === 'Device' ? ` <span class="muted small">${esc(x.ou || '')}</span>` : ` <span class="muted small">${[...x.members].length} устр.</span>`));
    };
    $('#ps').oninput = draw;
    draw();
    return;
  }
  // AdGroup / OU
  const isGroup = tt === 'AdGroup';
  box.innerHTML = (ad ? `<input type="search" id="ps" placeholder="${isGroup ? 'Поиск группы по имени' : 'Поиск OU по имени'}" style="width:100%">
      <div class="picklist" id="pl"><div class="muted">Начните вводить…</div></div><div class="hint" id="picked"></div>` :
      `<div class="hint">AD отключён в настройках сервера — укажите значение вручную.</div>`) +
    `<details ${ad ? '' : 'open'} style="margin-top:8px"><summary class="small">Ввести вручную</summary>
      <label class="f"><span>${isGroup ? 'SID группы' : 'distinguishedName OU'}</span><input type="text" id="pm" placeholder="${isGroup ? 'S-1-5-21-…' : 'OU=Workstations,DC=corp,DC=local'}"></label>
      <label class="f"><span>Отображаемое имя</span><input type="text" id="pmn"></label></details>`;
  const manual = () => { const v = $('#pm').value.trim(); pick = v ? { value: v, display: $('#pmn').value.trim() || v } : null; };
  $('#pm').oninput = manual; $('#pmn').oninput = manual;
  if (!ad) return;
  let t = null;
  const search = async () => {
    try {
      const items = await api((isGroup ? '/directory/groups?q=' : '/directory/ous?q=') + encodeURIComponent($('#ps').value));
      pickList(items, x => `${esc(x.name)} <div class="mono muted">${esc(x.path)}</div>`);
    } catch (e) { $('#pl').innerHTML = `<div class="muted">${esc(e.message)}</div>`; }
  };
  $('#ps').oninput = () => { clearTimeout(t); t = setTimeout(search, 300); };
  search();
}

async function asgEdit(id) {
  const a = ui.cache.assignments.find(x => x.id === id);
  const packages = await api('/packages');
  const p = packages.find(x => x.id === a.packageId);
  openModal(`<h3>${esc(a.packageName)} → ${esc(TARGET[a.targetType])}: ${esc(a.targetDisplay)}</h3>
    <label class="f"><span>Действие</span><select id="e-intent"><option value="Install">Установить / обновлять</option><option value="Uninstall">Удалить</option></select></label>
    <label class="f"><span>Версия</span><select id="e-ver"><option value="">Всегда последняя (автообновление)</option>
      ${p.versions.map(v => `<option value="${v.id}" ${v.id === a.pinnedVersionId ? 'selected' : ''}>Закрепить ${esc(v.version)}</option>`).join('')}</select></label>
    <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="e-save">Сохранить</button></div>`);
  $('#e-intent').value = a.intent;
  $('#e-intent').disabled = !!p.removalOnly;
  $('#e-save').onclick = () => run(async () => {
    const pv = $('#e-ver').value;
    await api('/assignments/' + id, { method: 'PUT', body: { intent: $('#e-intent').value, pinnedVersionId: pv ? +pv : null, clearPin: !pv } });
    closeModal(); route();
  }, 'Сохранено');
}

// ============================================================ коллекции

async function renderCollections() {
  const list = await api('/collections');
  ui.cache.collections = list;
  view().innerHTML = `
    <h1>Коллекции <button class="primary" onclick="App.colNew()">+ Новая коллекция</button></h1>
    <div class="panel small">Коллекция — собственная группа устройств консоли, на случай когда группы AD неудобны
      (пилотная группа, «тестовые ПК», «бухгалтерия-3 этаж»). Изменение состава применяется мгновенно.</div>
    ${list.map(c => `<div class="panel">
      <div class="pkg-head"><span class="name">${esc(c.name)}</span><span class="muted small">${[...c.members].length} устройств</span>
        <span style="flex:1"></span><button onclick="App.colAdd(${c.id})">Добавить устройства</button>
        <button onclick="App.colEdit(${c.id})">Изменить</button><button class="danger" onclick="App.colDelete(${c.id})">Удалить</button></div>
      ${c.description ? `<div class="muted">${esc(c.description)}</div>` : ''}
      <div style="margin-top:6px">${[...c.members].map(m => `<span class="badge b-gray" style="margin:2px">${esc(m.name)}
        <button class="link" title="Убрать" onclick="App.colRemove(${c.id}, ${m.id})">×</button></span>`).join('') || '<span class="muted">Пусто</span>'}</div>
    </div>`).join('') || '<div class="panel muted">Коллекций нет</div>'}`;
}

async function colAdd(id) {
  const devices = await api('/devices');
  const c = ui.cache.collections.find(x => x.id === id);
  const have = new Set([...c.members].map(m => m.id));
  openModal(`<h3>Добавить в «${esc(c.name)}»</h3>
    <input type="search" id="cs" placeholder="Фильтр" style="width:100%">
    <div class="picklist" id="cl" style="max-height:360px">${devices.filter(d => !have.has(d.id)).map(d =>
      `<label style="display:block;padding:4px 8px"><input type="checkbox" value="${d.id}"> ${esc(d.name)} <span class="muted small">${esc(d.ou || '')}</span></label>`).join('') || '<div class="muted">Все устройства уже в коллекции</div>'}</div>
    <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="c-save">Добавить</button></div>`);
  $('#cs').oninput = e => $$('#cl label').forEach(l => l.classList.toggle('hidden', !l.textContent.toLowerCase().includes(e.target.value.toLowerCase())));
  $('#c-save').onclick = () => run(async () => {
    const ids = $$('#cl input:checked').map(i => +i.value);
    if (!ids.length) throw new Error('Отметьте устройства');
    await api(`/collections/${id}/members`, { method: 'POST', body: { deviceIds: ids } });
    closeModal(); route();
  }, 'Добавлено');
}

// ============================================================ инвентарь

async function renderSoftware() {
  const q = ui.filters.sw || '';
  const list = await api('/software?q=' + encodeURIComponent(q));
  view().innerHTML = `
    <h1>Инвентарь ПО</h1>
    <div class="toolbar"><input type="search" id="q" placeholder="Название программы" value="${esc(q)}" style="width:360px">
      <span class="muted small">${list.length >= 1000 ? 'показаны первые 1000 строк — уточните запрос' : list.length + ' строк'}</span></div>
    <table><thead><tr><th>Программа</th><th>Версия</th><th>Издатель</th><th>Устройств</th></tr></thead><tbody>
    ${list.map((s, i) => `<tr class="click" onclick="App.swDevices(${i})"><td>${esc(s.name)}</td><td>${esc(s.version)}</td>
      <td class="small">${esc(s.publisher)}</td><td>${s.devices}</td></tr>`).join('') || '<tr><td colspan="4" class="muted">Ничего не найдено</td></tr>'}</tbody></table>`;
  ui.cache.software = list;
  let t = null;
  $('#q').oninput = e => { ui.filters.sw = e.target.value; clearTimeout(t); t = setTimeout(async () => { await renderSoftware(); const el = $('#q'); el.focus(); el.setSelectionRange(el.value.length, el.value.length); }, 400); };
}

async function swDevices(i) {
  const s = ui.cache.software[i];
  const qs = '?name=' + encodeURIComponent(s.name) + (s.version != null ? '&version=' + encodeURIComponent(s.version) : '');
  const list = await api('/software/devices' + qs);
  openModal(`<h3>${esc(s.name)} ${esc(s.version || '')}</h3>
    <div class="picklist" style="max-height:420px">${list.map(d => `<div onclick="closeModal();location.hash='#/devices/${d.id}'">
      <span class="dot ${d.online ? 'on' : ''}"></span>${esc(d.name)} <span class="muted small">${d.online ? '' : esc(ago(d.lastSeenUtc))}</span></div>`).join('')}</div>
    <div class="modal-actions"><button class="danger" id="sw-rm">Удалить с устройств…</button><button onclick="closeModal()">Закрыть</button></div>`);
  $('#sw-rm').onclick = () => swRemove(s.name);
}

// Удаление любой программы по названию. Создаёт правило удаления и назначение на выбранную цель.
async function swRemove(name, device) {
  const [devices, collections] = await Promise.all([api('/devices'), api('/collections')]);
  ui.cache.devices = devices; ui.cache.collections = collections;
  openModal(`<h3>Удалить программу</h3>
    <label class="f"><span>Название, как в «Программы и компоненты» (* — любые символы)</span>
      <input type="text" id="r-name" value="${esc(name)}" placeholder="Например, WinRAR*"></label>
    <label class="f"><span>Откуда удалить</span><select id="r-tt">
      ${device ? `<option value="this">С устройства ${esc(device.name)}</option>` : ''}
      <option value="All">Со всех устройств</option><option value="Collection">С коллекции</option>
      <option value="AdGroup">С группы AD</option><option value="OrganizationalUnit">С OU</option>
      <option value="Device">${device ? 'С другого устройства' : 'С устройства'}</option></select></label>
    <div id="a-target"></div>
    <details style="margin:8px 0"><summary class="small">Своя команда удаления</summary>
      <label class="f"><span>Команда (выполняется от имени SYSTEM, без окон)</span>
        <input type="text" id="r-cmd" placeholder='"C:\\Program Files\\App\\uninstall.exe" /S'></label>
      <div class="hint">Пусто — агент подберёт сам: MSI, тихая команда из реестра, Inno Setup, NSIS.</div></details>
    <div class="hint">Агент удалит все программы с подходящим названием и будет удалять их снова, если их установят опять.
      Чтобы снова разрешить программу, удалите назначение в разделе «Назначения».</div>
    <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="r-save">Удалить</button></div>`);
  const onTarget = () => {
    const v = $('#r-tt').value;
    if (v === 'this') { pick = { value: String(device.id), display: device.name }; $('#a-target').innerHTML = ''; return; }
    targetPicker(v);
    if (v === 'All') $('#a-target').innerHTML = '<div class="hint">Программа будет удалена со всех устройств с агентом, включая новые.</div>';
  };
  $('#r-tt').onchange = onTarget;
  onTarget();
  $('#r-save').onclick = () => run(async () => {
    const n = $('#r-name').value.trim();
    if (!n) throw new Error('Укажите название программы');
    const v = $('#r-tt').value;
    const targetType = v === 'this' ? 'Device' : v;
    if (targetType !== 'All' && !pick) throw new Error('Выберите, откуда удалить');
    const r = await api('/removals', { method: 'POST', body: {
      name: n, uninstallCommand: $('#r-cmd').value, targetType,
      targetValue: pick?.value || '', targetDisplay: pick?.display || '',
    } });
    closeModal();
    if (device && v === 'this') { ui.deviceTab = 'deploy'; route(); }
    else if (currentPath() === 'assignments') route(); else location.hash = '#/assignments';
    return r;
  }, 'Удаление назначено — агенты в сети начнут сразу');
}

// ============================================================ агенты

const AGENT_STATE = {
  Downloading: ['Загрузка', 'b-info'], Applying: ['Перезапуск', 'b-info'], Updated: ['Обновлён', 'b-ok'],
  RolledBack: ['Откат', 'b-bad'], Failed: ['Ошибка', 'b-bad'],
};
const agentBadge = s => { const [t, c] = AGENT_STATE[s] || [s, 'b-gray']; return `<span class="badge ${c}">${esc(t)}</span>`; };

function rolloutText(r) {
  if (r.rollout === 'All') return '<span class="badge b-ok">всем</span>';
  if (r.rollout === 'Collection') return `<span class="badge b-info">коллекции «${esc(r.collectionName || '?')}»</span>`;
  return '<span class="badge b-gray">не раздаётся</span>';
}

async function renderAgents() {
  const r = await api('/agent-releases');
  ui.cache.agentReleases = r.releases;
  const waiting = r.devices.filter(d => d.needsUpdate && !d.manual).length;
  const manual = r.devices.filter(d => d.manual).length;
  const f = ui.filters.agents || '';
  view().innerHTML = `
    <h1>Агенты <button class="primary" onclick="App.agUpload()">Загрузить версию агента</button></h1>
    <div class="panel small">
      Устройство получает самую новую из версий, которые раздаются ему: всем или его коллекции. Агент обновляется между установками пакетов.
      Если новая версия за 3 минуты не свяжется с сервером, он сам вернёт прежнюю и повторит через час, всего до 3 попыток.
      Чтобы вернуть всех на предыдущую версию, остановите раздачу новой.
    </div>
    ${manual ? `<div class="panel"><span class="badge b-warn">${manual} устр.</span> Агент старше ${esc(r.minVersion)} и обновляться сам не умеет.
      Переустановите его один раз через Install-Agent.ps1, дальше обновления пойдут автоматически.</div>` : ''}
    ${r.releases.length ? `<table><thead><tr><th>Версия</th><th>Раздаётся</th><th>Установлена</th><th>Размер</th><th>Загружена</th><th></th></tr></thead><tbody>
      ${r.releases.map(x => `<tr><td><b>${esc(x.version)}</b></td><td>${rolloutText(x)}</td><td>${x.devices} устр.</td>
        <td class="small">${size(x.size)}</td><td class="small">${esc(fmt(x.createdUtc))}<div class="muted">${esc(x.createdBy || '')}</div></td>
        <td><button class="link" onclick="App.agRollout(${x.id})">кому раздавать</button>
          <button class="link danger" onclick="App.agDelete(${x.id})">удалить</button></td></tr>`).join('')}</tbody></table>`
      : '<div class="panel">Версий пока нет. Соберите проект через build.ps1 и загрузите publish\\Agent\\SoftwareDeploy.Agent.exe.</div>'}
    <h2>Устройства ${waiting ? `<span class="badge b-info">ждут обновления: ${waiting}</span>` : ''}</h2>
    <div class="toolbar"><input type="search" id="flt" placeholder="Фильтр" value="${esc(f)}" style="width:320px"></div>
    <table id="tbl"><thead><tr><th>Устройство</th><th>Версия агента</th><th>Должна быть</th><th>Последнее обновление</th><th>Сообщение</th></tr></thead><tbody>
      ${r.devices.map(d => `<tr><td><span class="dot ${d.online ? 'on' : ''}"></span><a href="#/devices/${d.id}">${esc(d.name)}</a></td>
        <td>${esc(d.agentVersion || '—')}</td>
        <td>${esc(d.targetVersion || '—')} ${d.manual ? '<span class="badge b-warn">нужна переустановка</span>' : d.needsUpdate ? '<span class="badge b-info">ждёт</span>' : ''}</td>
        <td class="small">${d.updateState ? `${agentBadge(d.updateState)} ${esc(d.updateVersion)}<div class="muted">${esc(fmt(d.updateUtc))}</div>` : ''}</td>
        <td class="small">${esc(d.updateMessage || '')}</td></tr>`).join('') || '<tr><td colspan="5" class="muted">Устройств нет</td></tr>'}</tbody></table>`;
  $('#flt').oninput = e => { ui.filters.agents = e.target.value; filterRows('#tbl', e.target.value); };
  filterRows('#tbl', f);
}

function rolloutForm(collections, cur) {
  return `<label class="f"><span>Кому раздавать</span><select id="ar-r">
      <option value="All">Всем устройствам</option><option value="Collection">Только коллекции (пилот)</option><option value="Off">Пока никому</option></select></label>
    <label class="f" id="ar-cl"><span>Коллекция</span><select id="ar-c">${collections.map(c =>
      `<option value="${c.id}" ${c.id === cur?.collectionId ? 'selected' : ''}>${esc(c.name)} (${c.members.length} устр.)</option>`).join('')}</select></label>`;
}
function wireRolloutForm(cur) {
  $('#ar-r').value = cur?.rollout || 'All';
  const upd = () => $('#ar-cl').classList.toggle('hidden', $('#ar-r').value !== 'Collection');
  $('#ar-r').onchange = upd;
  upd();
}
function readRolloutForm() {
  const rollout = $('#ar-r').value;
  const collectionId = rollout === 'Collection' ? +$('#ar-c').value || null : null;
  if (rollout === 'Collection' && !collectionId) throw new Error('Сначала создайте коллекцию');
  return { rollout, collectionId };
}

async function agUpload() {
  const collections = await api('/collections');
  openModal(`<h3>Новая версия агента</h3>
    <label class="f"><span>Файл publish\\Agent\\SoftwareDeploy.Agent.exe</span><input type="file" id="ar-f" accept=".exe"></label>
    ${rolloutForm(collections)}
    <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="ar-save">Загрузить</button></div>`);
  wireRolloutForm();
  $('#ar-save').onclick = async () => {
    const btn = $('#ar-save');
    btn.disabled = true;
    try {
      const file = $('#ar-f').files[0];
      if (!file) throw new Error('Выберите файл');
      const t = readRolloutForm();
      const fd = new FormData();
      fd.append('file', file);
      fd.append('rollout', t.rollout);
      if (t.collectionId) fd.append('collectionId', t.collectionId);
      btn.textContent = 'Загружаю…';
      const res = await fetch('/api/admin/agent-releases', { method: 'POST', headers: { 'X-Requested-With': 'SoftwareDeploy' }, body: fd });
      const j = await res.json().catch(() => ({}));
      if (!res.ok) throw new Error(j.error || `${res.status} ${res.statusText}`);
      toast(`Агент ${j.version} загружен`);
      closeModal(); route();
    } catch (e) { toast(e.message, true); btn.disabled = false; btn.textContent = 'Загрузить'; }
  };
}

async function agRollout(id) {
  const cur = ui.cache.agentReleases.find(x => x.id === id);
  const collections = await api('/collections');
  openModal(`<h3>Агент ${esc(cur.version)}</h3>${rolloutForm(collections, cur)}
    <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="ar-save">Сохранить</button></div>`);
  wireRolloutForm(cur);
  $('#ar-save').onclick = () => run(async () => {
    await api('/agent-releases/' + id, { method: 'PUT', body: readRolloutForm() });
    closeModal(); route();
  }, 'Сохранено');
}

// ============================================================ журнал

async function renderLog() {
  const tab = ui.logTab;
  let body = '';
  if (tab === 'deploy') {
    const l = await api('/logs?take=500');
    body = `<table><thead><tr><th>Время</th><th>Устройство</th><th>Пакет</th><th>Версия</th><th>Состояние</th><th>Сообщение</th></tr></thead><tbody>
      ${l.map(x => `<tr><td class="small">${esc(fmt(x.timeUtc))}</td><td><a href="#/devices/${x.deviceId}">${esc(x.deviceName)}</a></td>
        <td>${esc(x.packageName)}</td><td>${esc(x.version)}</td><td>${stateBadge(x.state)}</td>
        <td class="small">${esc(x.message || '')}${x.exitCode != null ? ` (код ${x.exitCode})` : ''}</td></tr>`).join('') || '<tr><td colspan="6" class="muted">Пусто</td></tr>'}</tbody></table>`;
  } else if (tab === 'inventory') {
    const l = await api('/inventory-events?take=500');
    body = `<table><thead><tr><th>Время</th><th>Устройство</th><th>Изменение</th><th>Программа</th><th>Было</th><th>Стало</th></tr></thead><tbody>
      ${l.map(x => `<tr><td class="small">${esc(fmt(x.timeUtc))}</td><td><a href="#/devices/${x.deviceId}">${esc(x.deviceName)}</a></td>
        <td>${invBadge(x.kind)}</td><td>${esc(x.name)}</td><td>${esc(x.oldVersion)}</td><td>${esc(x.newVersion)}</td></tr>`).join('') || '<tr><td colspan="6" class="muted">Пусто</td></tr>'}</tbody></table>`;
  } else {
    const l = await api('/audit?take=500');
    body = `<table><thead><tr><th>Время</th><th>Пользователь</th><th>Действие</th><th>Подробности</th></tr></thead><tbody>
      ${l.map(x => `<tr><td class="small">${esc(fmt(x.timeUtc))}</td><td>${esc(x.user)}</td><td class="mono">${esc(x.action)}</td><td class="small">${esc(x.details)}</td></tr>`).join('') || '<tr><td colspan="4" class="muted">Пусто</td></tr>'}</tbody></table>`;
  }
  const tabs = [['deploy', 'Развертывание'], ['inventory', 'Изменения ПО на устройствах'], ['audit', 'Действия администраторов']];
  view().innerHTML = `<h1>Журнал</h1>
    <div class="tabs">${tabs.map(([k, t]) => `<button class="${k === tab ? 'active' : ''}" onclick="App.logTab('${k}')">${t}</button>`).join('')}</div>${body}`;
}

// ============================================================ действия

window.App = {
  devTab(k) { ui.deviceTab = k; route(); },
  logTab(k) { ui.logTab = k; route(); },
  reeval: (id, reset) => run(() => api(`/devices/${id}/reevaluate`, { method: 'POST', body: { resetFailures: reset } }), 'Команда отправлена агенту'),
  devInventory: id => run(() => api(`/devices/${id}/inventory`, { method: 'POST' }), 'Агент пришлёт инвентарь'),
  devDirectory: id => run(async () => { const r = await api(`/devices/${id}/refresh-directory`, { method: 'POST' }); route(); return r; }, 'Данные AD перечитаны'),
  devDelete(id, name) {
    confirmBox(`Удалить ${name} из консоли? История и статусы будут удалены. Если агент на устройстве работает, оно снова появится при подключении.`,
      () => run(async () => { await api('/devices/' + id, { method: 'DELETE' }); location.hash = '#/devices'; }, 'Удалено'));
  },

  pkgNew() {
    openModal(`<h3>Новый пакет</h3>${pkgForm()}<div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="p-save">Создать</button></div>`);
    $('#p-save').onclick = () => run(async () => {
      const r = await api('/packages', { method: 'POST', body: { name: $('#p-name').value, description: $('#p-desc').value } });
      closeModal(); await renderPackages(); App.verUpload(r.id);
    }, 'Пакет создан — загрузите версию');
  },
  pkgEdit(id) {
    const p = ui.cache.packages.find(x => x.id === id);
    openModal(`<h3>Пакет</h3>${pkgForm(p)}<div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="p-save">Сохранить</button></div>`);
    $('#p-save').onclick = () => run(async () => {
      await api('/packages/' + id, { method: 'PUT', body: { name: $('#p-name').value, description: $('#p-desc').value } });
      closeModal(); route();
    }, 'Сохранено');
  },
  pkgDelete(id) {
    const p = ui.cache.packages.find(x => x.id === id);
    confirmBox(`Удалить пакет «${p.name}», все его версии и назначения? Уже установленное ПО на компьютерах останется — чтобы удалить его, используйте назначение «Удалить».`,
      () => run(async () => { await api('/packages/' + id, { method: 'DELETE' }); route(); }, 'Пакет удалён'));
  },
  verUpload(pkgId) {
    const p = ui.cache.packages.find(x => x.id === pkgId);
    const prev = p?.versions?.[0];
    const base = prev ? { ...prev, version: '', detectionProductCode: prev.installerType === 'Msi' ? '' : prev.detectionProductCode } : null;
    openModal(`<h3>Новая версия: ${esc(p?.name || '')}</h3>${versionForm(base, true)}
      <div class="progress hidden" id="v-prog"><div></div></div>
      <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="v-save">Загрузить</button></div>`);
    if (prev) toast('Параметры скопированы из предыдущей версии');
    wireVersionForm();
    $('#v-save').onclick = () => {
      const file = $('#v-file').files[0];
      if (!file) { toast('Выберите файл', true); return; }
      const fd = new FormData();
      fd.append('file', file);
      const f = readVersionForm();
      for (const [k, v] of Object.entries(f)) fd.append(k, String(v ?? ''));
      const xhr = new XMLHttpRequest();
      xhr.open('POST', `/api/admin/packages/${pkgId}/versions`);
      xhr.setRequestHeader('X-Requested-With', 'SoftwareDeploy');
      $('#v-prog').classList.remove('hidden');
      $('#v-save').disabled = true;
      xhr.upload.onprogress = e => { if (e.lengthComputable) $('#v-prog > div').style.width = (e.loaded * 100 / e.total) + '%'; };
      xhr.onload = () => {
        $('#v-save').disabled = false;
        if (xhr.status >= 200 && xhr.status < 300) {
          const v = JSON.parse(xhr.responseText);
          toast(`Версия ${v.version} загружена и уже раздаётся назначенным устройствам`);
          closeModal(); route();
        } else {
          let m = xhr.status + ' ' + xhr.statusText;
          try { m = JSON.parse(xhr.responseText).error || m; } catch { }
          toast(m, true);
        }
      };
      xhr.onerror = () => { $('#v-save').disabled = false; toast('Ошибка сети при загрузке', true); };
      xhr.send(fd);
    };
  },
  verEdit(pkgId, id) {
    const v = ui.cache.packages.find(x => x.id === pkgId).versions.find(x => x.id === id);
    openModal(`<h3>Версия ${esc(v.version)} <span class="muted small">${esc(v.fileName)}</span></h3>${versionForm(v, false)}
      <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="v-save">Сохранить</button></div>`);
    wireVersionForm();
    $('#v-save').onclick = () => run(async () => {
      await api('/versions/' + id, { method: 'PUT', body: readVersionForm() });
      closeModal(); route();
    }, 'Сохранено');
  },
  verRetire: (id, retire) => run(async () => { await api('/versions/' + id, { method: 'PUT', body: { isRetired: retire } }); route(); },
    retire ? 'Версия выведена: «последней» станет предыдущая' : 'Версия возвращена'),
  verDelete(id) {
    confirmBox('Удалить версию и её файл с сервера?', () => run(async () => { await api('/versions/' + id, { method: 'DELETE' }); route(); }, 'Версия удалена'));
  },

  agUpload,
  agRollout,
  agDelete(id) {
    const r = ui.cache.agentReleases.find(x => x.id === id);
    confirmBox(`Удалить версию агента ${r.version}? Устройства перейдут на самую новую из оставшихся версий, которые им раздаются.`,
      () => run(async () => { await api('/agent-releases/' + id, { method: 'DELETE' }); route(); }, 'Версия удалена'));
  },

  asgNew,
  asgEdit,
  asgToggle: (id, en) => run(async () => { await api('/assignments/' + id, { method: 'PUT', body: { enabled: en } }); route(); }, en ? 'Назначение включено' : 'Назначение отключено'),
  asgDelete(id) {
    confirmBox('Удалить назначение? Уже установленное ПО не удаляется — для этого создайте назначение «Удалить».',
      () => run(async () => { await api('/assignments/' + id, { method: 'DELETE' }); route(); }, 'Назначение удалено'));
  },

  colNew() {
    openModal(`<h3>Новая коллекция</h3><label class="f"><span>Имя</span><input type="text" id="c-name"></label>
      <label class="f"><span>Описание</span><input type="text" id="c-desc"></label>
      <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="c-save">Создать</button></div>`);
    $('#c-save').onclick = () => run(async () => {
      await api('/collections', { method: 'POST', body: { name: $('#c-name').value, description: $('#c-desc').value } });
      closeModal(); route();
    }, 'Коллекция создана');
  },
  colEdit(id) {
    const c = ui.cache.collections.find(x => x.id === id);
    openModal(`<h3>Коллекция</h3><label class="f"><span>Имя</span><input type="text" id="c-name" value="${esc(c.name)}"></label>
      <label class="f"><span>Описание</span><input type="text" id="c-desc" value="${esc(c.description || '')}"></label>
      <div class="modal-actions"><button onclick="closeModal()">Отмена</button><button class="primary" id="c-save">Сохранить</button></div>`);
    $('#c-save').onclick = () => run(async () => {
      await api('/collections/' + id, { method: 'PUT', body: { name: $('#c-name').value, description: $('#c-desc').value } });
      closeModal(); route();
    }, 'Сохранено');
  },
  colDelete(id) {
    confirmBox('Удалить коллекцию и все назначения на неё?', () => run(async () => { await api('/collections/' + id, { method: 'DELETE' }); route(); }, 'Удалено'));
  },
  colAdd,
  colRemove: (id, deviceId) => run(async () => { await api(`/collections/${id}/members/${deviceId}`, { method: 'DELETE' }); route(); }, 'Убрано из коллекции'),
  swDevices,
  swRemove,
  swRemoveFromDevice(i) {
    const r = ui.cache.device;
    swRemove(r.software[i].name, r.device);
  },
};

// ============================================================ старт

// Вход в консоль — это вход в Windows (Kerberos/NTLM), отозвать его сайт не может.
// «Выйти» прячет консоль в этой вкладке и не обращается к серверу, пока не нажмут «Войти снова».
const SIGNED_OUT = 'sd-signed-out';

function renderSignedOut() {
  $('#nav').classList.add('hidden');
  $('.who').classList.add('hidden');
  $('#devbanner').classList.add('hidden');
  view().innerHTML = `<div class="panel signed-out">
    <h2 style="margin-top:0">Вы вышли из консоли</h2>
    <p>Консоль открывается под вашей учётной записью Windows, поэтому «Войти снова» не спросит пароль.</p>
    <p class="small muted">Чтобы никто не открыл консоль за вашим компьютером, заблокируйте его (Win+L).
      Чтобы войти другим пользователем, запустите браузер от его имени.</p>
    <button class="primary" id="signin">Войти снова</button></div>`;
  $('#signin').onclick = () => { sessionStorage.removeItem(SIGNED_OUT); location.replace('/'); };
}

(async () => {
  if (sessionStorage.getItem(SIGNED_OUT)) { renderSignedOut(); return; }
  $('#logout').onclick = () => { sessionStorage.setItem(SIGNED_OUT, '1'); location.replace('/'); };
  try {
    ui.me = await api('/me');
    $('#user').textContent = ui.me.user;
    $('#logout').classList.remove('hidden');
    if (ui.me.devMode) $('#devbanner').classList.remove('hidden');
  } catch (e) {
    view().innerHTML = `<div class="panel"><b>Не удалось войти:</b> ${esc(e.message)}</div>`;
    return;
  }
  connectEvents();
  route();
  setInterval(() => { if (!document.hidden && ['', 'devices'].includes(currentPath())) route(); }, 60000);
})();
