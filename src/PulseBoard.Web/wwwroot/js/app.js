import { api, ApiError, $, $$, esc, fmtPct, fmtMs, fmtAgo, fmtDuration, host, barsHtml, latencyChart, toast } from './lib.js';

const state = { monitors: new Map(), openId: null, editingId: null };

/* ---------------- Rendering ---------------- */
function rowHtml(m) {
  return `
    <div class="mon" data-id="${m.id}" tabindex="0" role="button" aria-label="${esc(m.name)}, ${m.status}">
      <div class="mon-name"><span class="dot ${m.status}"></span><div><b>${esc(m.name)}</b><small>${esc(host(m.url))} · every ${m.intervalSeconds}s</small></div></div>
      <div class="bars">${barsHtml(m.recent)}</div>
      <div class="num">${fmtPct(m.uptime24h)}<small>${m.recent.length} recent</small></div>
      <div class="num">${fmtMs(m.lastLatencyMs)}<small>${fmtAgo(m.lastCheckedAt)}</small></div>
      <div><span class="badge ${m.status}">${m.status === 'Pending' ? 'Pending' : m.status}</span></div>
    </div>`;
}

function renderList() {
  const list = $('#list');
  const items = [...state.monitors.values()];
  if (!items.length) {
    list.innerHTML = `<div class="empty-state"><h3>No monitors yet</h3><p class="muted">Add a URL and PulseBoard will start checking it within seconds.</p><button class="btn btn-primary" data-action="add">New monitor</button></div>`;
  } else {
    list.innerHTML = items.map(rowHtml).join('');
  }
  renderKpis();
}

function replaceRow(m, flash = false) {
  const old = $(`.mon[data-id="${m.id}"]`);
  if (!old) return renderList();
  const tmp = document.createElement('div');
  tmp.innerHTML = rowHtml(m).trim();
  const row = tmp.firstElementChild;
  // only animate the newest bar
  $$('.bars i', row).forEach((b, i, all) => { if (i < all.length - 1) b.style.animation = 'none'; });
  if (flash) row.classList.add('flash');
  old.replaceWith(row);
  renderKpis();
}

function renderKpis() {
  const items = [...state.monitors.values()];
  const up = items.filter(m => m.status === 'Up').length;
  const down = items.filter(m => m.status === 'Down').length;
  const ups = items.map(m => m.uptime24h).filter(v => v != null);
  $('#k-total').textContent = items.length;
  $('#k-up').textContent = up;
  const kd = $('#k-down'); kd.textContent = down; kd.className = down ? 'down' : '';
  $('#k-uptime').textContent = ups.length ? fmtPct(ups.reduce((a, b) => a + b, 0) / ups.length) : '—';
}

/* ---------------- Data ---------------- */
async function load() {
  const [me, monitors] = await Promise.all([api('/api/me'), api('/api/monitors')]);
  $('#me-line').textContent = `${me.email} · ${me.monitorCount} of ${me.monitorLimit} monitors`;
  $('#status-link').href = `/status/${me.statusSlug}`;
  state.monitors = new Map(monitors.map(m => [m.id, m]));
  renderList();
}

/* ---------------- Real-time ---------------- */
function connect() {
  const live = $('#live');
  const set = (cls, text) => { live.className = `live ${cls}`; live.lastElementChild.textContent = text; };
  if (!window.signalR) { set('off', 'offline'); return; }
  const conn = new signalR.HubConnectionBuilder()
    .withUrl('/hubs/monitors')
    .withAutomaticReconnect()
    .build();

  conn.on('monitor', u => {
    const m = state.monitors.get(u.monitorId);
    if (!m) return;
    m.status = u.status;
    m.lastLatencyMs = u.latencyMs;
    m.lastCheckedAt = u.checkedAt;
    m.recent = [...m.recent, { at: u.checkedAt, ok: u.success, ms: u.latencyMs }].slice(-40);
    replaceRow(m, true);
    if (u.event === 'incident.opened') toast(`${m.name} is down`, u.error || 'Check failed', 'down');
    if (u.event === 'incident.resolved') toast(`${m.name} is back up`, `Responded in ${u.latencyMs} ms`, 'up');
    if (state.openId === m.id) refreshDrawer();
  });
  conn.onreconnecting(() => set('', 'reconnecting'));
  conn.onreconnected(() => { set('on', 'live'); load(); });
  conn.onclose(() => set('off', 'offline'));
  conn.start().then(() => set('on', 'live')).catch(() => set('off', 'offline'));
}

/* ---------------- Drawer ---------------- */
let drawerTimer = null;
async function openDrawer(id) {
  state.openId = id;
  const m = state.monitors.get(id);
  $('#d-name').textContent = m.name;
  $('#d-dot').className = `dot ${m.status}`;
  const url = $('#d-url'); url.textContent = m.url; url.href = m.url;
  $('#d-body').innerHTML = `<div class="skel" style="height:72px"></div><div class="skel" style="height:180px"></div><div class="skel" style="height:120px"></div>`;
  $('#drawer').classList.add('open'); $('#drawer').setAttribute('aria-hidden', 'false');
  $('#scrim').classList.add('open');
  $('#d-close').focus();
  await refreshDrawer();
}

async function refreshDrawer() {
  clearTimeout(drawerTimer);
  const id = state.openId;
  if (!id) return;
  drawerTimer = setTimeout(async () => {
    const d = await api(`/api/monitors/${id}`);
    if (state.openId !== id) return;
    const m = d.monitor;
    $('#d-dot').className = `dot ${m.status}`;
    const paused = m.status === 'Paused';
    $('#d-body').innerHTML = `
      <div class="drawer-actions">
        <button class="btn btn-secondary btn-sm" data-act="check" ${paused ? 'disabled' : ''}>Check now</button>
        <button class="btn btn-secondary btn-sm" data-act="${paused ? 'resume' : 'pause'}">${paused ? 'Resume' : 'Pause'}</button>
        <button class="btn btn-secondary btn-sm" data-act="edit">Edit</button>
        <button class="btn btn-danger btn-sm" data-act="delete" style="margin-left:auto">Delete</button>
      </div>
      <div class="stat-row">
        <div class="stat"><span>Uptime 24h</span><b>${fmtPct(m.uptime24h)}</b></div>
        <div class="stat"><span>Uptime 7d</span><b>${fmtPct(d.uptime7d)}</b></div>
        <div class="stat"><span>Uptime 30d</span><b>${fmtPct(d.uptime30d)}</b></div>
        <div class="stat"><span>Avg latency</span><b>${fmtMs(m.avgLatency24h)}</b></div>
      </div>
      <div class="panel">
        <h3><span>Response time · 24h</span><span class="legend"><span><i style="background:var(--accent-text)"></i>avg</span><span><i style="background:var(--text-subtle)"></i>p95</span></span></h3>
        <div class="chart" id="d-chart"></div>
      </div>
      <div class="panel">
        <h3><span>Incidents</span><span>${d.incidents.filter(i => !i.resolvedAt).length ? '<span style="color:var(--down)">ongoing</span>' : ''}</span></h3>
        ${d.incidents.length ? `<ul class="incidents">${d.incidents.map(i => `
          <li><span class="dot ${i.resolvedAt ? 'Up' : 'Down'}"></span>
            <div>${esc(i.cause)}<br><small>${new Date(i.startedAt).toLocaleString()}</small></div>
            <small>${i.resolvedAt ? fmtDuration(i.durationSeconds) : 'ongoing · ' + fmtDuration(i.durationSeconds)}</small></li>`).join('')}</ul>`
          : '<p class="muted">No incidents. Nice.</p>'}
      </div>
      <p class="subtle mono" style="font-size:12px">${m.method} · every ${m.intervalSeconds}s · timeout ${m.timeoutSeconds}s · expects ${m.expectedStatus ?? '2xx/3xx'} · ${m.isPublic ? 'public' : 'private'}</p>`;
    latencyChart($('#d-chart'), d.latency24h);
  }, 150);
}

function closeDrawer() {
  state.openId = null;
  $('#drawer').classList.remove('open'); $('#drawer').setAttribute('aria-hidden', 'true');
  $('#scrim').classList.remove('open');
}

async function drawerAction(act) {
  const id = state.openId;
  const m = state.monitors.get(id);
  try {
    if (act === 'edit') return openForm(m);
    if (act === 'delete') {
      if (!confirm(`Delete "${m.name}" and its history?`)) return;
      await api(`/api/monitors/${id}`, { method: 'DELETE' });
      state.monitors.delete(id); closeDrawer(); renderList();
      return toast('Monitor deleted', m.name);
    }
    const updated = await api(`/api/monitors/${id}/${act}`, { method: 'POST' });
    Object.assign(m, { status: updated.status });
    replaceRow(m);
    if (act === 'check') toast('Check queued', `${m.name} will be probed within a few seconds`);
    refreshDrawer();
  } catch (e) { toast('Something went wrong', e.message, 'down'); }
}

/* ---------------- Create / edit form ---------------- */
function openForm(m = null) {
  state.editingId = m?.id ?? null;
  const f = $('#form');
  f.reset();
  $$('.field', f).forEach(x => { x.classList.remove('invalid'); const e = $('.err', x); if (e) e.textContent = ''; });
  $('#form-error').textContent = '';
  $('#form-title').textContent = m ? 'Edit monitor' : 'New monitor';
  $('#form-submit').textContent = m ? 'Save changes' : 'Create monitor';
  if (m) {
    f.name.value = m.name; f.url.value = m.url; f.method.value = m.method;
    f.timeoutSeconds.value = m.timeoutSeconds; f.expectedStatus.value = m.expectedStatus ?? '';
    f.isPublic.checked = m.isPublic;
    if (![...f.intervalSeconds.options].some(o => +o.value === m.intervalSeconds)) f.intervalSeconds.add(new Option(`${m.intervalSeconds} seconds`, m.intervalSeconds));
    f.intervalSeconds.value = m.intervalSeconds;
  }
  $('#modal').showModal();
  f.name.focus();
}

async function submitForm(e) {
  e.preventDefault();
  const f = e.currentTarget;
  const body = {
    name: f.name.value.trim(),
    url: f.url.value.trim(),
    method: f.method.value === 'HEAD' ? 'Head' : 'Get',
    intervalSeconds: +f.intervalSeconds.value,
    timeoutSeconds: +f.timeoutSeconds.value,
    expectedStatus: f.expectedStatus.value ? +f.expectedStatus.value : null,
    isPublic: f.isPublic.checked,
  };
  const btn = $('#form-submit');
  btn.disabled = true;
  try {
    const id = state.editingId;
    const saved = await api(id ? `/api/monitors/${id}` : '/api/monitors', { method: id ? 'PUT' : 'POST', body });
    $('#modal').close();
    toast(id ? 'Monitor updated' : 'Monitor created', id ? saved.name : `First check for ${saved.name} is on its way`);
    await load();
    if (id && state.openId === id) refreshDrawer();
  } catch (err) {
    if (err instanceof ApiError && err.problem?.errors) {
      for (const [key, msgs] of Object.entries(err.problem.errors)) {
        const input = f.elements[key.charAt(0).toLowerCase() + key.slice(1)];
        const field = input?.closest('.field');
        if (field) { field.classList.add('invalid'); $('.err', field).textContent = msgs[0]; }
        else $('#form-error').textContent = msgs[0];
      }
    } else $('#form-error').textContent = err.message;
  } finally { btn.disabled = false; }
}

/* ---------------- Alert settings ---------------- */
const deliveryNotes = {
  Pickup: 'Local development: emails are saved as .eml files in src/PulseBoard.Web/mail-outbox instead of being sent.',
  Disabled: 'Email delivery is not configured on this server yet — alerts are queued and will go out once SMTP is set up.',
  Smtp: '',
};

async function openAlerts() {
  const f = $('#alerts-form');
  $('#a-error').textContent = '';
  const s = await api('/api/me/notifications');
  f.emailEnabled.checked = s.emailEnabled;
  f.email.value = s.email ?? s.accountEmail;
  f.email.placeholder = s.accountEmail;
  $('#a-note').textContent = deliveryNotes[s.deliveryMode] ?? '';
  syncAlertsForm();
  $('#alerts').showModal();
}

function syncAlertsForm() {
  const f = $('#alerts-form');
  f.email.closest('.field').classList.toggle('disabled', !f.emailEnabled.checked);
  $('#a-test').disabled = !f.emailEnabled.checked;
}

async function saveAlerts(e) {
  e?.preventDefault();
  const f = $('#alerts-form');
  const field = f.email.closest('.field');
  field.classList.remove('invalid'); $('.err', field).textContent = '';
  try {
    await api('/api/me/notifications', { method: 'PUT', body: { emailEnabled: f.emailEnabled.checked, email: f.email.value.trim() || null } });
    return true;
  } catch (err) {
    const msg = err.problem?.errors?.Email?.[0];
    if (msg) { field.classList.add('invalid'); $('.err', field).textContent = msg; }
    else $('#a-error').textContent = err.message;
    return false;
  }
}

/* ---------------- Wiring ---------------- */
document.addEventListener('click', e => {
  const row = e.target.closest('.mon[data-id]');
  if (row) return openDrawer(row.dataset.id);
  if (e.target.closest('[data-action="add"]')) return openForm();
  const act = e.target.closest('[data-act]');
  if (act) drawerAction(act.dataset.act);
});
document.addEventListener('keydown', e => {
  if (e.key === 'Escape' && state.openId && !$('#modal').open) closeDrawer();
  if (e.key === 'Enter' && e.target.matches('.mon[data-id]')) openDrawer(e.target.dataset.id);
  if (e.key.toLowerCase() === 'n' && !e.target.closest('input,select,textarea,dialog') && !e.ctrlKey && !e.metaKey) { e.preventDefault(); openForm(); }
});
$('#add-btn').addEventListener('click', () => openForm());
$('#alerts-btn').addEventListener('click', () => openAlerts().catch(err => toast('Could not load alert settings', err.message, 'down')));
$('#a-enabled').addEventListener('change', syncAlertsForm);
$('#a-cancel').addEventListener('click', () => $('#alerts').close());
$('#alerts-form').addEventListener('submit', async e => {
  if (await saveAlerts(e)) { $('#alerts').close(); toast('Alert settings saved', $('#a-enabled').checked ? `Alerts go to ${$('#a-email').value}` : 'Email alerts are off'); }
});
$('#a-test').addEventListener('click', async () => {
  if (!(await saveAlerts())) return;
  try {
    await api('/api/me/notifications/test', { method: 'POST' });
    toast('Test email queued', `On its way to ${$('#a-email').value}`, 'up');
  } catch (err) {
    $('#a-error').textContent = err.status === 429 ? 'You can send 3 test emails every 10 minutes.' : err.message;
  }
});
$('#d-close').addEventListener('click', closeDrawer);
$('#scrim').addEventListener('click', closeDrawer);
$('#form').addEventListener('submit', submitForm);
$('#form-cancel').addEventListener('click', () => $('#modal').close());
$('#logout').addEventListener('click', async () => { await api('/api/auth/logout', { method: 'POST' }); location.href = '/'; });

// Keep "12s ago" labels fresh without refetching.
setInterval(() => $$('.mon[data-id]').forEach(row => {
  const m = state.monitors.get(row.dataset.id);
  const small = row.querySelectorAll('.num small')[1];
  if (m && small) small.textContent = fmtAgo(m.lastCheckedAt);
}), 5000);

load().then(connect).catch(err => { if (err.status !== 401) toast('Could not load monitors', err.message, 'down'); });
