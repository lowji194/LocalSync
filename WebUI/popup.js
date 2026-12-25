let seq = 0;
const pending = new Map();
let state = null;

function invoke(method, params = {}) {
  return new Promise((resolve, reject) => {
    const id = `p${++seq}`;
    pending.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, method, params });
  });
}

window.chrome.webview.addEventListener('message', (evt) => {
  const msg = evt.data;
  if (!msg) return;
  if (msg.type === 'response' && msg.id && pending.has(msg.id)) {
    const { resolve, reject } = pending.get(msg.id);
    pending.delete(msg.id);
    if (msg.ok) resolve(msg.data);
    else reject(new Error(msg.error || 'Lỗi thao tác.'));
    return;
  }
  if (msg.type === 'event' && msg.event === 'stateChanged') {
    syncTheme();
    loadStatus();
  }
});

function $(id) { return document.getElementById(id); }

function syncTheme() {
  try {
    const t = localStorage.getItem('localsync-theme') || 'light';
    document.documentElement.dataset.theme = t === 'dark' ? 'dark' : 'light';
  } catch {}
}
syncTheme();

function escapeHtml(s) {
  return String(s ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

function shortTime(iso) {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  return d.toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit' });
}

function compactSummary(raw) {
  if (!raw) return '';
  const m = String(raw).match(/^(Hoàn tất|Chạy thử xong):\s*(\d+)\s*tệp cập nhật\s*\(([\d.,]+)\s*MB\),\s*(\d+)\s*tệp xóa,\s*trong\s*(\d+)\s*giây\.?$/i);
  if (!m) return raw;
  const transfers = Number(m[2]) || 0;
  const mbText = m[3];
  const mbVal = parseFloat(mbText.replace(',', '.')) || 0;
  const deletes = Number(m[4]) || 0;
  const s = Math.max(0, Number(m[5]) || 0);
  const dur = s < 60 ? `${s}s` : (s % 60 > 0 ? `${Math.floor(s / 60)}p${String(s % 60).padStart(2, '0')}s` : `${Math.floor(s / 60)}p`);
  const parts = [];
  if (transfers > 0) parts.push(mbVal >= 0.1 ? `${transfers} tệp (${mbText} MB)` : `${transfers} tệp`);
  if (deletes > 0) parts.push(`xóa ${deletes}`);
  return parts.length === 0 ? `Đã đồng bộ · ${dur}` : `${parts.join(', ')} · ${dur}`;
}

const GDRIVE_SM = '<svg width="18" height="16" viewBox="0 0 87.3 78" aria-hidden="true"><path d="M6.6 66.85l3.85 6.65c.8 1.4 1.95 2.5 3.3 3.3l13.75-23.8H0c0 1.55.4 3.1 1.2 4.5l5.4 9.35z" fill="#0066DA"/><path d="M43.65 25L29.9 1.2C28.55 2 27.4 3.1 26.6 4.5L1.2 48.5C.4 49.9 0 51.45 0 53h27.5L43.65 25z" fill="#00AC47"/><path d="M73.55 76.8c1.35-.8 2.5-1.9 3.3-3.3l1.6-2.75 7.65-13.25c.8-1.4 1.2-2.95 1.2-4.5H59.8l5.85 11.5 7.9 12.3z" fill="#EA4335"/><path d="M43.65 25L57.4 1.2C56.05.4 54.5 0 52.9 0H34.4c-1.6 0-3.15.45-4.5 1.2L43.65 25z" fill="#00832D"/><path d="M59.8 53H27.5L13.75 76.8c1.35.8 2.9 1.2 4.5 1.2h50.8c1.6 0 3.15-.45 4.5-1.2L59.8 53z" fill="#2684FC"/><path d="M73.4 26.5l-12.7-22c-.8-1.4-1.95-2.5-3.3-3.3L43.65 25 59.8 53h27.45c0-1.55-.4-3.1-1.2-4.5L73.4 26.5z" fill="#FFBA00"/></svg>';
const ONEDRIVE_SM = '<svg width="19" height="12" viewBox="0 0 64 40" aria-hidden="true"><path d="M16.2 38h33.4C56.9 38 62.8 32.1 62.8 24.8c0-6.5-4.7-12-11-13-2.6-6.2-8.7-10.6-15.8-10.6-8.4 0-15.4 6.1-16.8 14.1C11 16 4.6 22.8 4.6 31.1 4.6 34.9 9.8 38 16.2 38z" fill="#0364B8"/><path d="M27.4 16.6C24.2 12.1 19 9.1 13.1 9.1 6.2 9.1.8 14.6.8 21.4c0 9.1 7.4 16.6 16.6 16.6h21.8L27.4 16.6z" fill="#0078D4"/><path d="M36 22.8L27.4 16.6 17.4 38h32.2c5.4 0 10.1-3.3 12.1-8l-25.7-7.2z" fill="#1490DF"/><path d="M17.4 38h32.2c7.3 0 13.2-5.9 13.2-13.2 0-1.2-.2-2.4-.5-3.5L17.4 38z" fill="#28A8EA"/></svg>';
const ICON_OPEN = '<svg viewBox="0 0 24 24" width="12" height="12" fill="none" aria-hidden="true"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v1H3V7Z" stroke="currentColor" stroke-width="2" stroke-linejoin="round"/><path d="M3 10h18l-1.5 8a2 2 0 0 1-2 1.6H6.5a2 2 0 0 1-2-1.6L3 10Z" stroke="currentColor" stroke-width="2" stroke-linejoin="round"/></svg>';
const ICON_SYNC = '<svg viewBox="0 0 24 24" width="12" height="12" fill="none" aria-hidden="true"><path d="M5 10a7 7 0 0 1 12.1-4.8L19 7M19 3v4h-4M19 14a7 7 0 0 1-12.1 4.8L5 17M5 21v-4h4" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"/></svg>';

function fitHeight() {
  requestAnimationFrame(() => {
    const el = $('flyoutRoot');
    if (!el) return;
    const h = Math.ceil(el.getBoundingClientRect().height);
    if (h > 80) invoke('popup.resize', { height: h }).catch(() => {});
  });
}

function render() {
  if (!state) return;
  const accounts = state.accounts || [];
  const jobs = state.config?.jobs || [];
  const needsSetup = jobs.length === 0;
  const isBusy = Boolean(state.activeRun) || Boolean(state.externalSyncActive);

  const st = $('popupStatusText');
  st.className = `brand-sub ${needsSetup ? 'idle' : isBusy ? 'syncing' : (state.trayState || 'idle')}`;
  st.textContent = needsSetup
    ? 'Chưa hoàn tất thiết lập'
    : state.activeRun
      ? 'Đang đồng bộ...'
      : state.externalSyncActive
        ? 'Đang đồng bộ nền...'
        : state.trayState === 'paused'
          ? 'Đã tạm dừng'
          : state.trayState === 'error'
            ? 'Cần chú ý'
            : 'Đã sẵn sàng';

  const act = $('popupActive');
  if (state.activeRun) {
    const r = state.activeRun;
    $('popupActiveTitle').textContent = `${r.dryRun ? 'Chạy thử' : 'Đồng bộ'}: ${r.jobName}`;
    const mb = ((r.bytes || 0) / (1024 * 1024)).toFixed(1);
    $('popupActiveMeta').textContent = `${r.transfers || 0} tệp (${mb} MB)`;
    $('btnPopupStop').classList.remove('hidden');
    act.classList.remove('hidden');
  } else if (state.externalSyncActive) {
    $('popupActiveTitle').textContent = 'Đang đồng bộ nền tự động';
    $('popupActiveMeta').textContent = 'Theo lịch Windows đang chạy...';
    $('btnPopupStop').classList.add('hidden');
    act.classList.remove('hidden');
  } else {
    act.classList.add('hidden');
  }

  const primaryBtn = $('btnPopupPrimary');
  const primaryLabel = $('btnPopupPrimaryLabel');
  const pauseBtn = $('btnPopupPause');
  const pauseLabel = $('btnPopupPauseLabel');

  if (needsSetup) {
    primaryBtn.className = 'foot-btn blue';
    primaryLabel.textContent = accounts.length === 0 ? 'Đăng nhập' : 'Chọn thư mục';
    primaryBtn.disabled = false;
    pauseBtn.classList.add('hidden');
  } else {
    primaryBtn.className = 'foot-btn emerald';
    primaryLabel.textContent = 'Đồng bộ ngay';
    primaryBtn.disabled = isBusy || !jobs.some(j => j.enabled);
    pauseBtn.classList.remove('hidden');
    pauseLabel.textContent = state.paused ? 'Tiếp tục' : 'Tạm dừng';
  }

  const container = $('popupJobs');
  if (needsSetup) {
    container.innerHTML = accounts.length === 0
      ? '<div class="empty">Đăng nhập Google Drive hoặc OneDrive để bắt đầu đồng bộ.</div>'
      : '<div class="empty">Bấm <strong>Chọn thư mục</strong> để hoàn tất thiết lập.</div>';
    fitHeight();
    return;
  }

  container.innerHTML = jobs.map(j => {
    const running = state.activeRun && state.activeRun.jobId === j.id;
    const acc = accounts.find(a => a.name.toLowerCase() === String(j.remoteName || '').toLowerCase());
    const isOne = acc?.type === 'onedrive' || String(j.remoteName || '').toLowerCase().includes('onedrive');
    const logo = isOne ? ONEDRIVE_SM : GDRIVE_SM;
    const subCls = j.lastStatus === 'error' ? 'error' : j.lastStatus === 'ok' ? 'ok' : '';
    const sub = running
      ? 'Đang đồng bộ...'
      : j.lastRunAt && j.lastSummary
        ? `${shortTime(j.lastRunAt)} · ${compactSummary(j.lastSummary)}`
        : (acc?.email || 'Chưa đồng bộ lần đầu');
    return `
      <div class="job-item">
        <div class="job-lead">
          <div class="job-logo-box">${logo}</div>
          <div class="job-info">
            <div class="job-title">${escapeHtml(j.name)}</div>
            <div class="job-sub ${subCls}">${escapeHtml(sub)}</div>
          </div>
        </div>
        <div class="job-btns">
          <button type="button" class="pill-btn blue" data-open="${escapeHtml(j.localPath)}" title="Mở thư mục">${ICON_OPEN}<span>Mở</span></button>
          <button type="button" class="pill-btn emerald" data-run="${escapeHtml(j.id)}" ${isBusy ? 'disabled' : ''} title="Đồng bộ ngay">${ICON_SYNC}<span>Chạy</span></button>
        </div>
      </div>`;
  }).join('');
  fitHeight();
}

async function loadStatus() {
  try {
    state = await invoke('status.get');
    render();
  } catch {}
}

$('btnOpenMain').addEventListener('click', () => invoke('app.openSettings'));
$('btnOpenWorkspace').addEventListener('click', () => invoke('app.openMain'));
$('btnPopupStop').addEventListener('click', () => invoke('jobs.stop'));
$('btnPopupExit').addEventListener('click', () => invoke('app.exit'));
$('btnPopupPrimary').addEventListener('click', () => {
  const needsSetup = !state || (state.config?.jobs || []).length === 0;
  if (needsSetup) { invoke('app.openMain'); return; }
  invoke('jobs.runAll').then(loadStatus).catch(() => {});
});
$('btnPopupPause').addEventListener('click', () => invoke('pause.set', { paused: !state?.paused }).then(loadStatus).catch(() => {}));

$('popupJobs').addEventListener('click', (e) => {
  const openBtn = e.target.closest('button[data-open]');
  if (openBtn) { invoke('folder.openLocal', { path: openBtn.dataset.open }).catch(() => {}); return; }
  const runBtn = e.target.closest('button[data-run]');
  if (runBtn) { invoke('jobs.run', { id: runBtn.dataset.run, dryRun: false }).then(loadStatus).catch(() => {}); }
});

loadStatus();
