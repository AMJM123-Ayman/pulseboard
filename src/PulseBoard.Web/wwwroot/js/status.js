import { $, esc, fmtPct, fmtDuration } from './lib.js';

const slug = decodeURIComponent(location.pathname.split('/').filter(Boolean)[1] || '');
const labels = {
  operational: ['Up', 'All systems operational'],
  partial_outage: ['Down', 'Some systems are down'],
  major_outage: ['Down', 'Major outage'],
};

function barClass(u) {
  if (u == null) return 'none';
  if (u >= 99.9) return 'ok';
  if (u >= 98) return 'warn';
  return 'bad';
}

async function load() {
  const res = await fetch(`/api/status/${encodeURIComponent(slug)}`);
  if (res.status === 404) {
    $('#title').textContent = 'Status page not found';
    $('#banner').innerHTML = '<span class="dot"></span><b>No status page lives at this address.</b>';
    return;
  }
  const s = await res.json();
  document.title = `${s.title} — Status`;
  $('#title').textContent = s.title;
  $('#updated').textContent = `Updated ${new Date(s.generatedAt).toLocaleTimeString()}`;
  const [tone, text] = labels[s.overall] ?? labels.operational;
  const banner = $('#banner');
  banner.className = `banner ${tone}`;
  banner.innerHTML = `<span class="dot ${tone}"></span><b>${text}</b>`;

  $('#list').innerHTML = s.monitors.map(m => `
    <article class="sp-item">
      <div class="sp-row"><b>${esc(m.name)}</b><span class="badge ${m.status}">${m.status === 'Up' ? 'Operational' : m.status}</span></div>
      <div class="days" role="img" aria-label="Daily uptime for the last 30 days">
        ${m.days.map((d, i) => `<i class="${barClass(d.uptime)}" style="--i:${i}" title="${new Date(d.day + 'T00:00:00Z').toLocaleDateString(undefined, { month: 'short', day: 'numeric' })} · ${d.uptime == null ? 'no data' : fmtPct(d.uptime)}"></i>`).join('')}
      </div>
      <div class="sp-row subtle mono" style="font-size:12px"><span>30 days ago</span><span>${fmtPct(m.uptime30d)} uptime</span><span>Today</span></div>
    </article>`).join('') || '<p class="muted">No public services yet.</p>';

  $('#incidents').innerHTML = s.incidents.map(i => {
    const secs = Math.round(((i.resolvedAt ? new Date(i.resolvedAt) : new Date()) - new Date(i.startedAt)) / 1000);
    return `<li><span class="dot ${i.resolvedAt ? 'Up' : 'Down'}"></span>
      <div><b>${esc(i.monitor)}</b> — ${esc(i.cause)}<br><small>${new Date(i.startedAt).toLocaleString()}</small></div>
      <small>${i.resolvedAt ? 'Resolved after ' + fmtDuration(secs) : 'Ongoing'}</small></li>`;
  }).join('') || '<li class="muted" style="grid-template-columns:1fr">No incidents in the last 14 days.</li>';
}

load();
setInterval(load, 30_000);
