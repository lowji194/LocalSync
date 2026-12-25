const MODE_LABELS = {
  two_way: 'Đồng bộ hai chiều',
  upload: 'Chỉ gửi lên đám mây',
  download: 'Chỉ tải về máy tính',
  copy_up: 'Sao chép lên đám mây',
  copy_down: 'Sao chép về máy tính',
};

const PAGE_TITLES = {
  jobs: 'Thư mục đồng bộ',
  accounts: 'Tài khoản đám mây',
  settings: 'Cài đặt',
  history: 'Lịch sử đồng bộ',
};

const PROVIDER_LABELS = {
  drive: 'Google Drive',
  onedrive: 'OneDrive',
};

const DEFAULT_EXCLUDES = [
  'node_modules/**',
  '.git/**',
  'target/**',
  'dist/**',
  'build/**',
  '.next/**',
  '.cache/**',
  '__pycache__/**',
  '*.tmp',
  '*.temp',
  '*.log',
  '~$*',
  'Thumbs.db',
  'desktop.ini',
  '.tmp.driveupload/**',
  '.tmp.drivedownload/**',
];

let reqSeq = 0;
const pending = new Map();

function invoke(method, params = {}) {
  return new Promise((resolve, reject) => {
    const id = `r${++reqSeq}`;
    pending.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, method, params });
    setTimeout(() => {
      if (pending.has(id)) {
        pending.delete(id);
        reject(new Error('Yêu cầu phản hồi quá chậm. Vui lòng thử lại.'));
      }
    }, 180000);
  });
}

window.chrome.webview.addEventListener('message', (evt) => {
  const msg = evt.data;
  if (!msg) return;
  if (msg.type === 'response' && msg.id && pending.has(msg.id)) {
    const { resolve, reject } = pending.get(msg.id);
    pending.delete(msg.id);
    if (msg.ok) resolve(msg.data);
    else reject(new Error(msg.error || 'Không thể thực hiện yêu cầu.'));
    return;
  }
  if (msg.type === 'event' && msg.event === 'stateChanged') {
    refreshStatus(false);
    return;
  }
  if (msg.type === 'event' && msg.event === 'openSettings') {
    openSettingsFromAnywhere();
  }
});

window.addEventListener('error', (e) => {
  try { invoke('qa.error', { message: `JS_ERROR: ${e.message}` }); } catch {}
});
window.addEventListener('unhandledrejection', (e) => {
  try { invoke('qa.error', { message: `JS_REJECTION: ${e.reason?.message || e.reason}` }); } catch {}
});

let state = {
  engineReady: true,
  engine: { ready: true, version: '', isPortable: false },
  accounts: [],
  config: {
    schedule: { enabled: false, intervalMinutes: 15, runWhenClosed: false },
    globalExcludes: DEFAULT_EXCLUDES,
    bandwidthLimitMBs: 0,
    paused: false,
    watchLocalChanges: true,
    jobs: [],
  },
  scheduleStatus: { registered: false, nextRun: '' },
  autoStart: false,
  paused: false,
  watchLocalChanges: true,
  hasError: false,
  trayState: 'idle',
  nextInAppRunAt: null,
  suggestedFolder: '',
  loginPending: false,
  loginAccountName: '',
  loginProvider: '',
  hasDefaultGoogleClient: false,
  activeRun: null,
};

let toastTimer = null;
let cloudState = { remoteName: '', currentPath: '', targetInputId: 'jobRemotePath' };
let isRefreshing = false;
let setupPathDirty = false;
let loginBusy = false;
let setupSubmitting = false;
let settingsDuringSetup = false;

function $(id) { return document.getElementById(id); }

function escapeHtml(str) {
  return String(str ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
    .replaceAll("'", '&#39;');
}

function providerLabel(type) {
  return PROVIDER_LABELS[String(type || '').toLowerCase()] || 'Đám mây';
}

function getAccountType(remoteName) {
  const found = (state.accounts || []).find(a => a.name.toLowerCase() === String(remoteName || '').toLowerCase());
  if (found) return found.type;
  return String(remoteName || '').toLowerCase().includes('onedrive') ? 'onedrive' : 'drive';
}

const GDRIVE_LOGO = '<svg class="platform-logo" viewBox="0 0 87.3 78" aria-hidden="true"><path d="M6.6 66.85l3.85 6.65c.8 1.4 1.95 2.5 3.3 3.3l13.75-23.8H0c0 1.55.4 3.1 1.2 4.5l5.4 9.35z" fill="#0066DA"/><path d="M43.65 25L29.9 1.2C28.55 2 27.4 3.1 26.6 4.5L1.2 48.5C.4 49.9 0 51.45 0 53h27.5L43.65 25z" fill="#00AC47"/><path d="M73.55 76.8c1.35-.8 2.5-1.9 3.3-3.3l1.6-2.75 7.65-13.25c.8-1.4 1.2-2.95 1.2-4.5H59.8l5.85 11.5 7.9 12.3z" fill="#EA4335"/><path d="M43.65 25L57.4 1.2C56.05.4 54.5 0 52.9 0H34.4c-1.6 0-3.15.45-4.5 1.2L43.65 25z" fill="#00832D"/><path d="M59.8 53H27.5L13.75 76.8c1.35.8 2.9 1.2 4.5 1.2h50.8c1.6 0 3.15-.45 4.5-1.2L59.8 53z" fill="#2684FC"/><path d="M73.4 26.5l-12.7-22c-.8-1.4-1.95-2.5-3.3-3.3L43.65 25 59.8 53h27.45c0-1.55-.4-3.1-1.2-4.5L73.4 26.5z" fill="#FFBA00"/></svg>';
const ONEDRIVE_LOGO = '<svg class="platform-logo" viewBox="0 0 64 40" aria-hidden="true"><path d="M16.2 38h33.4C56.9 38 62.8 32.1 62.8 24.8c0-6.5-4.7-12-11-13-2.6-6.2-8.7-10.6-15.8-10.6-8.4 0-15.4 6.1-16.8 14.1C11 16 4.6 22.8 4.6 31.1 4.6 34.9 9.8 38 16.2 38z" fill="#0364B8"/><path d="M27.4 16.6C24.2 12.1 19 9.1 13.1 9.1 6.2 9.1.8 14.6.8 21.4c0 9.1 7.4 16.6 16.6 16.6h21.8L27.4 16.6z" fill="#0078D4"/><path d="M36 22.8L27.4 16.6 17.4 38h32.2c5.4 0 10.1-3.3 12.1-8l-25.7-7.2z" fill="#1490DF"/><path d="M17.4 38h32.2c7.3 0 13.2-5.9 13.2-13.2 0-1.2-.2-2.4-.5-3.5L17.4 38z" fill="#28A8EA"/></svg>';

function platformLogo(type, small = false) {
  const raw = String(type || '').toLowerCase() === 'onedrive' ? ONEDRIVE_LOGO : GDRIVE_LOGO;
  return small ? raw.replace('class="platform-logo"', 'class="platform-logo-sm"') : raw;
}

function getAccount(remoteName) {
  return (state.accounts || []).find(a => a.name.toLowerCase() === String(remoteName || '').toLowerCase()) || null;
}

function formatAccountHeading(acc) {
  if (!acc) return '';
  if (acc.displayName && acc.email) return `${acc.displayName}`;
  if (acc.email) return acc.email;
  if (acc.displayName) return acc.displayName;
  return acc.name;
}

function formatAccountSub(acc) {
  if (!acc) return '';
  const parts = [];
  if (acc.displayName && acc.email) parts.push(acc.email);
  parts.push(providerLabel(acc.type));
  if (acc.hasCustomClientId) parts.push('Client ID riêng');
  return parts.join(' · ');
}

function formatBytes(bytes) {
  const b = Number(bytes) || 0;
  if (b <= 0) return '0 GB';
  const tb = b / (1024 ** 4);
  if (tb >= 1) return `${tb.toFixed(tb >= 10 ? 0 : 1).replace('.', ',')} TB`;
  const gb = b / (1024 ** 3);
  if (gb >= 1) return `${gb.toFixed(gb >= 10 ? 1 : 2).replace('.', ',')} GB`;
  const mb = b / (1024 ** 2);
  return `${mb.toFixed(1).replace('.', ',')} MB`;
}

function accountOptionText(a) {
  const primary = a.email || a.displayName || a.name;
  return `${primary} (${providerLabel(a.type)})`;
}

function formatShortDuration(sec) {
  const s = Math.max(0, Math.round(Number(sec) || 0));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  const r = s % 60;
  return r > 0 ? `${m}p${String(r).padStart(2, '0')}s` : `${m}p`;
}

function compactSummary(raw) {
  if (!raw) return '';
  const m = String(raw).match(/^(Hoàn tất|Chạy thử xong):\s*(\d+)\s*tệp cập nhật\s*\(([\d.,]+)\s*MB\),\s*(\d+)\s*tệp xóa,\s*trong\s*(\d+)\s*giây\.?$/i);
  if (!m) return raw;
  const isDry = m[1].toLowerCase().includes('chạy thử');
  const transfers = Number(m[2]) || 0;
  const mbText = m[3];
  const mbVal = parseFloat(mbText.replace(',', '.')) || 0;
  const deletes = Number(m[4]) || 0;
  const dur = formatShortDuration(m[5]);
  const parts = [];
  if (transfers > 0) parts.push(mbVal >= 0.1 ? `${transfers} tệp (${mbText} MB)` : `${transfers} tệp`);
  if (deletes > 0) parts.push(`xóa ${deletes}`);
  const prefix = isDry ? 'Chạy thử: ' : '';
  return parts.length === 0 ? `${prefix}Đã đồng bộ · ${dur}` : `${prefix}${parts.join(', ')} · ${dur}`;
}

function formatShortTime(iso) {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  return d.toLocaleTimeString('vi-VN', { hour: '2-digit', minute: '2-digit' });
}

function showToast(msg, isError = false) {
  const el = $('toast');
  el.textContent = msg;
  el.classList.toggle('error', Boolean(isError));
  el.classList.remove('hidden');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => el.classList.add('hidden'), 3600);
}

// Light / Dark theme toggle (matching ClearDesk)
function applyTheme(theme) {
  const t = theme === 'dark' ? 'dark' : 'light';
  document.documentElement.dataset.theme = t;
  document.querySelectorAll('[data-theme-btn]').forEach(btn => {
    btn.setAttribute('aria-pressed', String(btn.dataset.themeBtn === t));
  });
  try { localStorage.setItem('localsync-theme', t); } catch {}
}

document.querySelectorAll('[data-theme-btn]').forEach(btn => {
  btn.addEventListener('click', () => applyTheme(btn.dataset.themeBtn));
});

try {
  const savedTheme = localStorage.getItem('localsync-theme');
  applyTheme(savedTheme || 'light');
} catch {
  applyTheme('light');
}

function switchTab(tabName) {
  const appRoot = document.querySelector('.desktop-app');
  if (appRoot) appRoot.dataset.page = tabName;
  const topTitle = $('topbarTitle');
  if (topTitle) topTitle.textContent = PAGE_TITLES[tabName] || 'LocalSync';

  document.querySelectorAll('.nav-item').forEach(btn => {
    const active = btn.dataset.tab === tabName;
    if (active) btn.setAttribute('aria-current', 'page');
    else btn.removeAttribute('aria-current');
    btn.setAttribute('aria-selected', String(active));
  });
  ['jobs', 'accounts', 'settings', 'history'].forEach(name => {
    $(`tab-${name}`).classList.toggle('hidden', name !== tabName);
  });
  if (tabName === 'history') loadHistory();
}

function openSettingsFromAnywhere() {
  const jobs = state.config.jobs || [];
  if (jobs.length === 0) {
    settingsDuringSetup = true;
    renderStatus();
  } else {
    switchTab('settings');
  }
}

function renderStatus() {
  const accounts = state.accounts || [];
  const jobs = state.config.jobs || [];
  const needsSetup = jobs.length === 0;
  if (!needsSetup) settingsDuringSetup = false;

  const showSetup = needsSetup && !settingsDuringSetup;
  $('setupView').classList.toggle('hidden', !showSetup);
  $('workspaceView').classList.toggle('hidden', showSetup);
  $('btnAddJob').classList.toggle('hidden', needsSetup);
  $('btnBackToSetup').classList.toggle('hidden', !settingsDuringSetup);

  const sideStatus = $('sidebarStatusText');
  if (sideStatus) {
    sideStatus.textContent = (state.activeRun || state.externalSyncActive)
      ? 'Đang đồng bộ'
      : state.paused
        ? 'Tạm dừng'
        : state.hasError
          ? 'Cần chú ý'
          : 'Sẵn sàng';
  }
  const sideAcc = $('sidebarAccountCount');
  if (sideAcc) sideAcc.textContent = String(accounts.length);
  const sideSched = $('sidebarScheduleText');
  if (sideSched) {
    const sc = state.config.schedule || {};
    sideSched.textContent = sc.enabled ? `${sc.intervalMinutes} phút` : 'Tắt';
  }

  $('chkWatchLocal').checked = Boolean(state.watchLocalChanges);
  $('chkAutoStart').checked = Boolean(state.autoStart);
  $('defaultClientStatusText').textContent = state.hasDefaultGoogleClient
    ? 'Đã lưu Client ID riêng (đã mã hóa bảo vệ trên Windows). Tự động dùng khi đăng nhập Google Drive.'
    : 'Đang dùng mặc định. Lưu Client ID & Client Secret riêng giúp tốc độ đồng bộ ổn định hơn.';
  $('btnClearDefClient').classList.toggle('hidden', !state.hasDefaultGoogleClient);

  const eng = state.engine || { ready: state.engineReady, version: '', isPortable: false };
  const engEl = $('engineStatusText');
  if (engEl) {
    if (!eng.ready) engEl.textContent = 'Chưa cài đặt trên máy';
    else {
      const ver = eng.version ? ` (${eng.version})` : '';
      engEl.textContent = eng.isPortable ? `Bản độc lập ngay trong ứng dụng${ver}` : `Đang dùng bản sẵn có trên máy${ver}`;
    }
  }

  renderSchedule();

  if (showSetup) {
    renderSetupView();
    return;
  }

  if (settingsDuringSetup) {
    switchTab('settings');
    document.querySelectorAll('.nav-item').forEach(btn => {
      btn.disabled = btn.dataset.tab !== 'settings';
    });
    $('missingAccountBanner').classList.add('hidden');
    $('activeBanner').classList.add('hidden');
    $('pausedBanner').classList.add('hidden');
    return;
  }
  document.querySelectorAll('.nav-item').forEach(btn => { btn.disabled = false; });

  const missingRefs = Array.from(new Set(
    jobs
      .map(j => j.remoteName)
      .filter(name => name && !accounts.some(a => a.name.toLowerCase() === name.toLowerCase()))
  ));
  const missingBanner = $('missingAccountBanner');
  missingBanner.classList.toggle('hidden', missingRefs.length === 0);
  if (missingRefs.length > 0) {
    $('missingAccountText').textContent = state.loginPending
      ? `Đang chờ đăng nhập ${providerLabel(state.loginProvider)} trên trình duyệt...`
      : `Tài khoản ${missingRefs.join(', ')} chưa có phiên đăng nhập. Hãy đăng nhập lại để tiếp tục đồng bộ.`;
  }

  $('engineWarning').classList.toggle('hidden', Boolean(state.engineReady));

  const summaryEl = $('summaryLine');
  if (state.paused) summaryEl.textContent = 'Đồng bộ tự động đang tạm dừng.';
  else if (state.activeRun) summaryEl.textContent = 'Đang đồng bộ dữ liệu hai chiều.';
  else if (state.externalSyncActive) summaryEl.textContent = 'Đang chạy đồng bộ nền tự động...';
  else if (state.watchLocalChanges) summaryEl.textContent = 'Sẵn sàng. Tự động đồng bộ hai chiều khi tệp thay đổi.';
  else summaryEl.textContent = 'Sẵn sàng. Chế độ theo dõi tệp thay đổi đang tắt.';

  const banner = $('activeBanner');
  if (state.activeRun) {
    const r = state.activeRun;
    const kind = r.dryRun ? 'Đang chạy thử' : 'Đang đồng bộ';
    const queue = r.queueTotal > 1 ? ` (${r.queueIndex}/${r.queueTotal})` : '';
    $('activeText').textContent = `${kind}${queue}: ${r.jobName}`;
    const mb = ((r.bytes || 0) / (1024 * 1024)).toFixed(1);
    const spd = r.speedMBs > 0.05 ? ` · ${r.speedMBs.toFixed(1)} MB/giây` : '';
    const fileNote = r.currentFile ? ` · ${r.currentFile}` : '';
    $('activeDetail').textContent = `${r.transfers || 0} tệp (${mb} MB)${spd}${fileNote}`;
    $('btnStopRun').classList.remove('hidden');
    banner.classList.remove('hidden');
  } else if (state.externalSyncActive) {
    $('activeText').textContent = 'Đang đồng bộ nền tự động';
    $('activeDetail').textContent = 'Lượt đồng bộ theo lịch đang chạy trên máy tính. Kết quả sẽ cập nhật ngay khi hoàn tất.';
    $('btnStopRun').classList.add('hidden');
    banner.classList.remove('hidden');
  } else {
    banner.classList.add('hidden');
  }

  $('pausedBanner').classList.toggle('hidden', !state.paused);
  $('btnPauseToggle').innerHTML = state.paused
    ? `${BTN_ICONS.play}<span>Tiếp tục</span>`
    : `${BTN_ICONS.pause}<span>Tạm dừng</span>`;
  $('btnSyncAll').disabled = Boolean(state.activeRun) || Boolean(state.externalSyncActive) || !jobs.some(j => j.enabled);

  $('accountLoginWaiting').classList.toggle('hidden', !state.loginPending);
  if (state.loginPending) {
    $('accountWaitingText').textContent = `Đang chờ bạn hoàn tất đăng nhập ${providerLabel(state.loginProvider)} trên trình duyệt...`;
  }
  ['btnQuickAddAccount', 'btnQuickAddOneDrive', 'btnReconnectGoogle', 'btnReconnectOneDrive', 'btnReconnectCustomGoogle']
    .forEach(id => { const el = $(id); if (el) el.disabled = Boolean(state.loginPending) || loginBusy; });

  renderJobs();
  renderAccounts();
}

function renderSetupView() {
  const accounts = state.accounts || [];
  const hasAccount = accounts.length > 0;

  $('setupEngineWarn').classList.toggle('hidden', Boolean(state.engineReady));
  $('setupStep1').classList.toggle('hidden', hasAccount);
  $('setupStep2').classList.toggle('hidden', !hasAccount);

  $('stepNav1').classList.toggle('active', !hasAccount);
  $('stepNav1').classList.toggle('done', hasAccount);
  $('stepNav2').classList.toggle('active', hasAccount);

  if (!hasAccount) {
    $('setupLoginIdle').classList.toggle('hidden', Boolean(state.loginPending));
    $('setupLoginWaiting').classList.toggle('hidden', !state.loginPending);
    if (state.loginPending) {
      $('setupWaitingText').textContent = `Đang chờ bạn hoàn tất đăng nhập ${providerLabel(state.loginProvider)} trên trình duyệt...`;
    }
    ['btnSetupLogin', 'btnSetupLoginOneDrive', 'btnSetupCustomGoogle']
      .forEach(id => { const el = $(id); if (el) el.disabled = !state.engineReady || loginBusy || Boolean(state.loginPending); });
  } else {
    const sel = $('setupRemoteName');
    const prev = sel.value;
    sel.innerHTML = accounts.map(a => `<option value="${escapeHtml(a.name)}">${escapeHtml(accountOptionText(a))}</option>`).join('');
    if (accounts.some(a => a.name === prev)) sel.value = prev;
    $('setupAccountWrap').classList.toggle('hidden', accounts.length === 1);
    if (!setupPathDirty && !$('setupLocalPath').value && state.suggestedFolder) {
      $('setupLocalPath').value = state.suggestedFolder;
    }
  }
}

const FOLDER_SVG = '<svg viewBox="0 0 24 24" width="21" height="21" fill="none" aria-hidden="true"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7Z" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round"/></svg>';
const CLOUD_SVG = '<svg viewBox="0 0 24 24" width="21" height="21" fill="none" aria-hidden="true"><path d="M7 18a4 4 0 0 1-.8-7.92A5.5 5.5 0 0 1 17 8.5a3.5 3.5 0 0 1 .5 6.96H7Z" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round"/></svg>';

const BTN_ICONS = {
  open: '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" aria-hidden="true"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v1H3V7Z" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round"/><path d="M3 10h18l-1.5 8a2 2 0 0 1-2 1.6H6.5a2 2 0 0 1-2-1.6L3 10Z" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round"/></svg>',
  dry: '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" aria-hidden="true"><path d="M2 12s3.8-6.5 10-6.5S22 12 22 12s-3.8 6.5-10 6.5S2 12 2 12Z" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round"/><circle cx="12" cy="12" r="2.6" stroke="currentColor" stroke-width="1.9"/></svg>',
  sync: '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" aria-hidden="true"><path d="M5 10a7 7 0 0 1 12.1-4.8L19 7M19 3v4h-4M19 14a7 7 0 0 1-12.1 4.8L5 17M5 21v-4h4" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round"/></svg>',
  edit: '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" aria-hidden="true"><path d="M12 20h9M16.5 3.5a2.1 2.1 0 0 1 3 3L8 18l-4 1 1-4L16.5 3.5Z" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>',
  trash: '<svg viewBox="0 0 24 24" width="14" height="14" fill="none" aria-hidden="true"><path d="M4 7h16M10 11v6M14 11v6M6 7l1 12a2 2 0 0 0 2 2h6a2 2 0 0 0 2-2l1-12M9 7V4h6v3" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"/></svg>',
  pause: '<svg viewBox="0 0 24 24" width="15" height="15" fill="none" aria-hidden="true"><path d="M9 6v12M15 6v12" stroke="currentColor" stroke-width="2.3" stroke-linecap="round"/></svg>',
  play: '<svg viewBox="0 0 24 24" width="15" height="15" fill="none" aria-hidden="true"><path d="M8 5l11 7-11 7V5Z" stroke="currentColor" stroke-width="2" stroke-linejoin="round"/></svg>',
};

function renderJobs() {
  const container = $('jobsList');
  const jobs = state.config.jobs || [];
  if (!jobs.length) {
    container.innerHTML = `
      <div class="ui-card empty-state">
        <p class="empty-title">Chưa có thư mục đồng bộ</p>
        <p class="empty-desc">Bấm Thêm thư mục để bắt đầu đồng bộ với đám mây.</p>
      </div>`;
    return;
  }

  const busy = Boolean(state.activeRun);
  container.innerHTML = jobs.map(j => {
    const isThisRunning = state.activeRun && state.activeRun.jobId === j.id;
    const modeLabel = MODE_LABELS[j.mode] || 'Đồng bộ hai chiều';
    const acc = getAccount(j.remoteName);
    const rType = getAccountType(j.remoteName);
    const remoteLabel = acc ? (acc.email || acc.displayName || j.remoteName) : j.remoteName;
    const remoteDesc = j.remotePath ? `${remoteLabel}/${j.remotePath}` : remoteLabel;
    const dotClass = isThisRunning ? 'syncing' : j.lastStatus === 'ok' ? 'ok' : j.lastStatus === 'error' ? 'error' : '';
    const metaClass = j.lastStatus === 'ok' ? 'ok' : j.lastStatus === 'error' ? 'error' : '';
    const timeStr = formatShortTime(j.lastRunAt);
    const statusText = j.lastSummary
      ? (timeStr ? `${compactSummary(j.lastSummary)} (${timeStr})` : compactSummary(j.lastSummary))
      : j.enabled ? 'Chưa đồng bộ lần đầu' : 'Đã tạm tắt tự động';
    return `
      <div class="job-row">
        <div class="row-lead">
          <div class="row-icon-tile">${platformLogo(rType)}</div>
          <div class="job-main">
            <div class="row-title">
              <span class="state-dot ${dotClass}" aria-hidden="true"></span>
              <span>${escapeHtml(j.name)}</span>
              <span class="row-mode">· ${escapeHtml(modeLabel)}</span>
            </div>
            <div class="row-path">${escapeHtml(j.localPath)} ⇄ ${escapeHtml(remoteDesc)}</div>
            <div class="row-meta ${metaClass}">${escapeHtml(statusText)}</div>
          </div>
        </div>
        <div class="row-actions">
          <button type="button" class="desk-button btn-sm" data-variant="soft" data-tone="blue" data-action="open" data-id="${escapeHtml(j.id)}">${BTN_ICONS.open}<span>Mở</span></button>
          <button type="button" class="desk-button btn-sm" data-variant="soft" data-tone="cyan" data-action="dry" data-id="${escapeHtml(j.id)}" ${busy ? 'disabled' : ''}>${BTN_ICONS.dry}<span>Chạy thử</span></button>
          <button type="button" class="desk-button btn-sm" data-variant="primary" data-tone="emerald" data-action="run" data-id="${escapeHtml(j.id)}" ${busy ? 'disabled' : ''}>${BTN_ICONS.sync}<span>Đồng bộ</span></button>
          <button type="button" class="desk-button btn-sm" data-variant="soft" data-tone="indigo" data-action="edit" data-id="${escapeHtml(j.id)}">${BTN_ICONS.edit}<span>Sửa</span></button>
          <button type="button" class="desk-button btn-sm" data-variant="soft" data-tone="rose" data-action="delete" data-id="${escapeHtml(j.id)}" ${busy ? 'disabled' : ''}>${BTN_ICONS.trash}<span>Xóa</span></button>
        </div>
      </div>`;
  }).join('');
}

function renderAccounts() {
  const container = $('accountsList');
  const accounts = state.accounts || [];
  if (!accounts.length) {
    container.innerHTML = `
      <div class="ui-card empty-state">
        <p class="empty-title">Chưa có tài khoản nào được kết nối</p>
        <p class="empty-desc">Bấm Thêm Google Drive hoặc Thêm OneDrive để đăng nhập.</p>
      </div>`;
  } else {
    container.innerHTML = accounts.map(a => {
      const heading = formatAccountHeading(a);
      const sub = formatAccountSub(a);
      const hasQuota = a.totalBytes > 0;
      const pct = hasQuota ? Math.min(100, Math.max(2, Math.round((a.usedBytes / a.totalBytes) * 100))) : 0;
      const quotaHtml = hasQuota
        ? `<div class="quota-wrap">
             <div class="quota-bar"><div class="quota-fill ${a.type === 'onedrive' ? 'is-onedrive' : ''}" style="width:${pct}%"></div></div>
             <span class="quota-text">${formatBytes(a.usedBytes)} / ${formatBytes(a.totalBytes)}</span>
           </div>`
        : '';
      return `
        <div class="account-row">
          <div class="row-lead">
            <div class="row-icon-tile">${platformLogo(a.type)}</div>
            <div class="account-main">
              <div class="row-title">
                <span class="state-dot ok" aria-hidden="true"></span>
                <span>${escapeHtml(heading)}</span>
              </div>
              <div class="row-path">${escapeHtml(sub)}</div>
              ${quotaHtml}
            </div>
          </div>
          <div class="row-actions">
            <button type="button" class="desk-button btn-sm" data-variant="soft" data-tone="rose" data-remove-account="${escapeHtml(a.name)}">${BTN_ICONS.trash}<span>Gỡ kết nối</span></button>
          </div>
        </div>`;
    }).join('');
  }

  const select = $('jobRemoteName');
  const current = select.value;
  if (!accounts.length) select.innerHTML = '<option value="">Chưa có tài khoản</option>';
  else {
    select.innerHTML = accounts.map(a => `<option value="${escapeHtml(a.name)}">${escapeHtml(accountOptionText(a))}</option>`).join('');
    if (accounts.some(a => a.name === current)) select.value = current;
  }
}

function renderSchedule() {
  const sched = state.config.schedule || { enabled: false, intervalMinutes: 15 };
  const activeInterval = sched.enabled ? String(sched.intervalMinutes) : '0';
  document.querySelectorAll('.seg-btn').forEach(btn => {
    btn.classList.toggle('active', btn.dataset.interval === activeInterval);
  });
  if (state.paused) {
    $('scheduleSummary').textContent = 'Đồng bộ tự động đang tạm dừng (chỉnh trong Cài đặt).';
    $('settingsScheduleNote').textContent = 'Đang tạm dừng theo yêu cầu';
  } else if (sched.enabled) {
    if (state.activeRun) {
      const text = `Đang đồng bộ — sẽ đếm lại ${sched.intervalMinutes} phút sau khi xong`;
      $('scheduleSummary').textContent = `Kiểm tra đám mây: ${text}.`;
      $('settingsScheduleNote').textContent = text;
    } else {
      const next = state.nextInAppRunAt ? `, lần kế tiếp lúc ${formatShortTime(state.nextInAppRunAt)}` : '';
      const text = `Mỗi ${sched.intervalMinutes} phút sau khi lượt trước xong${next}`;
      $('scheduleSummary').textContent = `Kiểm tra đám mây: ${text}.`;
      $('settingsScheduleNote').textContent = text;
    }
  } else {
    const text = state.watchLocalChanges
      ? 'Đang tắt lịch định kỳ (vẫn tự đồng bộ khi lưu tệp trên máy)'
      : 'Đang tắt (chỉ đồng bộ khi bấm tay)';
    $('scheduleSummary').textContent = text;
    $('settingsScheduleNote').textContent = text;
  }
}

function renderSettingsInputs() {
  $('globalExcludes').value = (state.config.globalExcludes || []).join('\n');
  $('bandwidthLimit').value = String(state.config.bandwidthLimitMBs || 0);
}

async function loadHistory() {
  try {
    const { items } = await invoke('logs.get');
    const container = $('historyList');
    if (!items || !items.length) {
      container.innerHTML = `
        <div class="empty-state">
          <p class="empty-title">Chưa có lượt đồng bộ nào</p>
          <p class="empty-desc">Kết quả sau mỗi lần đồng bộ sẽ hiển thị tại đây.</p>
        </div>`;
      return;
    }
    container.innerHTML = items.map(item => {
      const cls = item.ok ? 'ok' : item.canceled ? '' : 'error';
      const label = item.dryRun ? 'Chạy thử' : (MODE_LABELS[item.mode] || 'Đồng bộ');
      const countNote = (item.actions && item.actions.length) ? ` · ${item.actions.length} tệp` : '';
      const actionsHtml = (item.actions && item.actions.length)
        ? `<ul class="history-actions-list hidden">${item.actions.map(a => `<li><strong>${escapeHtml(a.action)}:</strong> ${escapeHtml(a.file)}</li>`).join('')}</ul>`
        : '';
      return `
        <div class="history-row" data-expandable="${actionsHtml ? '1' : '0'}">
          <div class="history-main">
            <div class="row-title">
              <span class="state-dot ${item.ok ? 'ok' : item.canceled ? '' : 'error'}" aria-hidden="true"></span>
              <span>${escapeHtml(item.jobName)}</span>
              <span class="row-mode">· ${escapeHtml(label)}${escapeHtml(countNote)}</span>
            </div>
            <div class="row-meta ${cls}">${escapeHtml(compactSummary(item.summary))}</div>
            <div class="row-path">${escapeHtml(formatShortTime(item.at))}</div>
          </div>
          ${actionsHtml}
        </div>`;
    }).join('');
  } catch (err) {
    showToast(err.message, true);
  }
}

async function refreshStatus(syncForm = false) {
  if (isRefreshing) return;
  isRefreshing = true;
  try {
    const wasRunning = Boolean(state.activeRun);
    const data = await invoke('status.get');
    state = data;
    renderStatus();
    if (syncForm) renderSettingsInputs();
    if (wasRunning && !state.activeRun && !$('tab-history').classList.contains('hidden')) {
      loadHistory();
    }
  } catch (err) {
    showToast(err.message, true);
  } finally {
    isRefreshing = false;
  }
}

function openJobModal(job = null) {
  if (!state.accounts.length) {
    switchTab('accounts');
    showToast('Hãy đăng nhập tài khoản đám mây trước.');
    return;
  }
  $('modalTitle').textContent = job ? 'Chỉnh sửa thư mục đồng bộ' : 'Thêm thư mục đồng bộ';
  $('jobId').value = job?.id || '';
  $('jobName').value = job?.name || '';
  $('jobLocalPath').value = job?.localPath || '';
  $('jobRemoteName').value = job?.remoteName || state.accounts[0]?.name || '';
  $('jobRemotePath').value = job?.remotePath || '';
  $('jobMode').value = job?.mode || 'two_way';
  $('jobExcludes').value = (job?.excludes || []).join('\n');
  $('jobEnabled').checked = job ? job.enabled !== false : true;
  $('jobModal').classList.remove('hidden');
}

function closeJobModal() { $('jobModal').classList.add('hidden'); }

async function openCloudBrowser(remoteName, targetInputId) {
  if (!remoteName) { showToast('Vui lòng chọn tài khoản đám mây trước.', true); return; }
  cloudState.remoteName = remoteName;
  cloudState.targetInputId = targetInputId;
  cloudState.currentPath = ($(targetInputId).value || '').trim().replace(/^\/+|\/+$/g, '');
  $('cloudModal').classList.remove('hidden');
  await loadCloudFolders(cloudState.currentPath);
}

async function loadCloudFolders(path) {
  $('cloudBreadcrumb').textContent = path ? `/${path}` : '/ (Thư mục gốc)';
  $('btnCloudUp').disabled = !path;
  $('cloudFolderList').innerHTML = '<div class="empty-state small">Đang tải danh sách thư mục...</div>';
  try {
    const res = await invoke('cloud.listFolders', { remoteName: cloudState.remoteName, path });
    cloudState.currentPath = res.path || '';
    $('cloudBreadcrumb').textContent = cloudState.currentPath ? `/${cloudState.currentPath}` : '/ (Thư mục gốc)';
    $('btnCloudUp').disabled = !cloudState.currentPath;
    const folders = res.folders || [];
    if (!folders.length) {
      $('cloudFolderList').innerHTML = '<div class="empty-state small">Không có thư mục con ở vị trí này. Bạn có thể bấm Chọn thư mục này.</div>';
      return;
    }
    const fSvg = '<svg class="cloud-folder-icon" viewBox="0 0 24 24" fill="none" aria-hidden="true"><path d="M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7Z" stroke="currentColor" stroke-width="1.8" stroke-linejoin="round"/></svg>';
    $('cloudFolderList').innerHTML = folders.map(f => `<button type="button" class="cloud-item" data-path="${escapeHtml(f.path)}">${fSvg}<span>${escapeHtml(f.name)}</span></button>`).join('');
  } catch (err) {
    $('cloudFolderList').innerHTML = `<div class="empty-state small">${escapeHtml(err.message)}</div>`;
  }
}

function closeCloudBrowser() { $('cloudModal').classList.add('hidden'); }

async function startQuickLogin(provider = 'drive', customName = '', clientId = '', clientSecret = '') {
  if (loginBusy || state.loginPending) return false;
  loginBusy = true;
  ['btnSetupLogin', 'btnSetupLoginOneDrive', 'btnSetupCustomGoogle', 'btnQuickAddAccount', 'btnQuickAddOneDrive', 'btnReconnectGoogle', 'btnReconnectOneDrive', 'btnReconnectCustomGoogle']
    .forEach(id => { const el = $(id); if (el) el.disabled = true; });
  try {
    const res = await invoke('accounts.add', { name: customName, provider, clientId, clientSecret });
    await refreshStatus();
    showToast(res.message || 'Đã mở trình duyệt để đăng nhập.', res.alreadyPending);
    return true;
  } catch (err) {
    showToast(err.message, true);
    return false;
  } finally {
    loginBusy = false;
    renderStatus();
  }
}

function toggleSecretVisibility(inputId, btnId) {
  const input = $(inputId);
  const btn = $(btnId);
  if (!input || !btn) return;
  const showing = input.type === 'text';
  input.type = showing ? 'password' : 'text';
  btn.textContent = showing ? 'Hiện' : 'Ẩn';
}

function openCustomGoogleModal() {
  $('cgAccountName').value = '';
  $('cgClientId').value = '';
  $('cgClientSecret').value = '';
  $('cgClientSecret').type = 'password';
  $('btnToggleCgSecret').textContent = 'Hiện';
  $('customGoogleModal').classList.remove('hidden');
}
function closeCustomGoogleModal() {
  $('cgClientId').value = '';
  $('cgClientSecret').value = '';
  $('customGoogleModal').classList.add('hidden');
}

document.querySelectorAll('[data-win-action]').forEach(btn => {
  btn.addEventListener('click', () => invoke('window.action', { action: btn.dataset.winAction }).catch(() => {}));
});

document.querySelectorAll('[data-drag-region]').forEach(el => {
  el.addEventListener('mousedown', (e) => {
    if (e.button === 0 && e.detail === 1) {
      invoke('window.drag').catch(() => {});
    }
  });
  el.addEventListener('dblclick', () => {
    invoke('window.action', { action: 'maximize' }).catch(() => {});
  });
});

// Event bindings
$('btnBrandHome').addEventListener('click', () => { if (!settingsDuringSetup) switchTab('jobs'); });
$('btnSetupLogin').addEventListener('click', () => startQuickLogin('drive', ''));
$('btnSetupLoginOneDrive').addEventListener('click', () => startQuickLogin('onedrive', ''));
$('btnSetupCustomGoogle').addEventListener('click', openCustomGoogleModal);
$('btnSetupCheckLogin').addEventListener('click', () => refreshStatus());
$('btnSetupCancelLogin').addEventListener('click', () => invoke('accounts.cancelLogin').then(() => refreshStatus()).catch(() => {}));
$('btnReconnectGoogle').addEventListener('click', () => startQuickLogin('drive', ''));
$('btnReconnectOneDrive').addEventListener('click', () => startQuickLogin('onedrive', ''));
$('btnReconnectCustomGoogle').addEventListener('click', openCustomGoogleModal);
$('btnCloseCustomGoogle').addEventListener('click', closeCustomGoogleModal);
$('btnCancelCustomGoogle').addEventListener('click', closeCustomGoogleModal);
$('customGoogleModal').addEventListener('click', (e) => { if (e.target === $('customGoogleModal')) closeCustomGoogleModal(); });
$('btnToggleCgSecret').addEventListener('click', () => toggleSecretVisibility('cgClientSecret', 'btnToggleCgSecret'));
$('btnToggleAdvSecret').addEventListener('click', () => toggleSecretVisibility('advClientSecret', 'btnToggleAdvSecret'));
$('btnToggleDefSecret').addEventListener('click', () => toggleSecretVisibility('defClientSecret', 'btnToggleDefSecret'));
$('btnSetupSettingsTop').addEventListener('click', openSettingsFromAnywhere);
$('btnBackToSetup').addEventListener('click', () => { settingsDuringSetup = false; renderStatus(); });

$('formCustomGoogle').addEventListener('submit', async (e) => {
  e.preventDefault();
  const ok = await startQuickLogin('drive', $('cgAccountName').value.trim(), $('cgClientId').value.trim(), $('cgClientSecret').value.trim());
  if (ok) closeCustomGoogleModal();
});

$('formDefaultGoogleClient').addEventListener('submit', async (e) => {
  e.preventDefault();
  try {
    await invoke('oauth.saveDefault', { clientId: $('defClientId').value.trim(), clientSecret: $('defClientSecret').value.trim() });
    $('defClientId').value = '';
    $('defClientSecret').value = '';
    $('defClientSecret').type = 'password';
    $('btnToggleDefSecret').textContent = 'Hiện';
    await refreshStatus();
    showToast('Đã lưu Client ID riêng (đã mã hóa bảo vệ trên Windows).');
  } catch (err) { showToast(err.message, true); }
});

$('btnClearDefClient').addEventListener('click', async () => {
  if (!confirm('Xóa Client ID & Client Secret mặc định đã lưu trên máy?')) return;
  try {
    await invoke('oauth.clearDefault');
    await refreshStatus();
    showToast('Đã xóa Client ID đã lưu.');
  } catch (err) { showToast(err.message, true); }
});

$('setupLocalPath').addEventListener('input', () => { setupPathDirty = true; });
$('btnSetupBrowseLocal').addEventListener('click', async () => {
  const btn = $('btnSetupBrowseLocal');
  btn.disabled = true;
  try {
    const res = await invoke('folder.pickLocal');
    if (res.path) { $('setupLocalPath').value = res.path; setupPathDirty = true; }
  } catch (err) { showToast(err.message, true); } finally { btn.disabled = false; }
});

$('btnToggleCloudOpt').addEventListener('click', () => $('setupCloudInputRow').classList.toggle('hidden'));
$('btnSetupBrowseCloud').addEventListener('click', () => openCloudBrowser($('setupRemoteName').value, 'setupRemotePath'));

$('formQuickSetup').addEventListener('submit', async (e) => {
  e.preventDefault();
  if (setupSubmitting) return;
  setupSubmitting = true;
  const btn = $('btnSetupFinish');
  btn.disabled = true;
  btn.textContent = 'Đang thiết lập...';
  try {
    await invoke('setup.complete', { localPath: $('setupLocalPath').value.trim(), remoteName: $('setupRemoteName').value, remotePath: $('setupRemotePath').value.trim() });
    await refreshStatus(true);
    showToast('Đã bật đồng bộ hai chiều tự động.');
  } catch (err) { showToast(err.message, true); } finally {
    setupSubmitting = false;
    btn.disabled = false;
    btn.textContent = 'Bắt đầu đồng bộ hai chiều';
  }
});

document.querySelectorAll('.nav-item').forEach(btn => {
  btn.addEventListener('click', () => {
    if (settingsDuringSetup && btn.dataset.tab !== 'settings') return;
    switchTab(btn.dataset.tab);
  });
});

$('btnAddJob').addEventListener('click', () => openJobModal(null));
$('btnCloseModal').addEventListener('click', closeJobModal);
$('btnCancelModal').addEventListener('click', closeJobModal);
$('jobModal').addEventListener('click', (e) => { if (e.target === $('jobModal')) closeJobModal(); });

$('btnBrowseLocal').addEventListener('click', async () => {
  const btn = $('btnBrowseLocal');
  btn.disabled = true;
  try {
    const res = await invoke('folder.pickLocal');
    if (res.path) $('jobLocalPath').value = res.path;
  } catch (err) { showToast(err.message, true); } finally { btn.disabled = false; }
});

$('btnBrowseCloud').addEventListener('click', () => openCloudBrowser($('jobRemoteName').value, 'jobRemotePath'));
$('btnCloseCloudModal').addEventListener('click', closeCloudBrowser);
$('btnCancelCloudModal').addEventListener('click', closeCloudBrowser);
$('cloudModal').addEventListener('click', (e) => { if (e.target === $('cloudModal')) closeCloudBrowser(); });
$('btnCloudUp').addEventListener('click', () => {
  const parts = cloudState.currentPath.split('/').filter(Boolean);
  parts.pop();
  loadCloudFolders(parts.join('/'));
});
$('cloudFolderList').addEventListener('click', (e) => {
  const btn = e.target.closest('button[data-path]');
  if (btn) loadCloudFolders(btn.dataset.path);
});
$('btnSelectCloudPath').addEventListener('click', () => {
  $(cloudState.targetInputId).value = cloudState.currentPath;
  closeCloudBrowser();
});

$('formJob').addEventListener('submit', async (e) => {
  e.preventDefault();
  try {
    await invoke('jobs.save', {
      id: $('jobId').value || undefined,
      name: $('jobName').value.trim(),
      localPath: $('jobLocalPath').value.trim(),
      remoteName: $('jobRemoteName').value,
      remotePath: $('jobRemotePath').value.trim(),
      mode: $('jobMode').value,
      excludes: $('jobExcludes').value.split(/\r?\n/).map(s => s.trim()).filter(Boolean),
      enabled: $('jobEnabled').checked,
    });
    closeJobModal();
    await refreshStatus();
    showToast('Đã lưu thư mục đồng bộ.');
  } catch (err) { showToast(err.message, true); }
});

$('jobsList').addEventListener('click', async (e) => {
  const btn = e.target.closest('button[data-action]');
  if (!btn) return;
  const { action, id } = btn.dataset;
  const job = state.config.jobs.find(j => j.id === id);
  if (!job) return;
  if (action === 'open') {
    invoke('folder.openLocal', { path: job.localPath }).catch(err => showToast(err.message, true));
    return;
  }
  if (action === 'edit') { openJobModal(job); return; }
  if (action === 'delete') {
    if (!confirm(`Gỡ "${job.name}" khỏi danh sách đồng bộ? Tệp gốc trên máy và đám mây vẫn được giữ nguyên.`)) return;
    try { await invoke('jobs.delete', { id }); await refreshStatus(); showToast('Đã gỡ thư mục đồng bộ.'); }
    catch (err) { showToast(err.message, true); }
    return;
  }
  if (action === 'run' || action === 'dry') {
    try { await invoke('jobs.run', { id, dryRun: action === 'dry' }); await refreshStatus(); showToast(action === 'dry' ? 'Bắt đầu chạy thử...' : 'Bắt đầu đồng bộ...'); }
    catch (err) { showToast(err.message, true); }
  }
});

$('btnSyncAll').addEventListener('click', async () => {
  try { await invoke('jobs.runAll'); await refreshStatus(); showToast('Bắt đầu đồng bộ tất cả...'); }
  catch (err) { showToast(err.message, true); }
});

async function togglePause(paused) {
  try { await invoke('pause.set', { paused }); await refreshStatus(); showToast(paused ? 'Đã tạm dừng đồng bộ tự động.' : 'Đã tiếp tục đồng bộ tự động.'); }
  catch (err) { showToast(err.message, true); }
}
$('btnPauseToggle').addEventListener('click', () => togglePause(!state.paused));
$('btnResumeTop').addEventListener('click', () => togglePause(false));
$('btnStopRun').addEventListener('click', () => invoke('jobs.stop').then(() => showToast('Đang dừng tác vụ...')).catch(err => showToast(err.message, true)));

$('btnQuickAddAccount').addEventListener('click', () => startQuickLogin('drive', ''));
$('btnQuickAddOneDrive').addEventListener('click', () => startQuickLogin('onedrive', ''));
$('btnCancelAccountLogin').addEventListener('click', () => invoke('accounts.cancelLogin').then(() => refreshStatus()).catch(() => {}));
$('accountProvider').addEventListener('change', (e) => $('advClientIdFields').classList.toggle('hidden', e.target.value !== 'drive'));

$('formAddAccount').addEventListener('submit', async (e) => {
  e.preventDefault();
  const provider = $('accountProvider').value || 'drive';
  const ok = await startQuickLogin(provider, $('accountName').value.trim(), provider === 'drive' ? $('advClientId').value.trim() : '', provider === 'drive' ? $('advClientSecret').value.trim() : '');
  if (ok) { $('accountName').value = ''; $('advClientId').value = ''; $('advClientSecret').value = ''; }
});

$('btnRefreshAccounts').addEventListener('click', async () => {
  const btn = $('btnRefreshAccounts');
  btn.disabled = true;
  try {
    await invoke('accounts.refreshProfiles');
    await refreshStatus();
    showToast('Đã cập nhật thông tin tài khoản và dung lượng.');
  } catch (err) {
    showToast(err.message, true);
  } finally {
    btn.disabled = false;
  }
});
$('accountsList').addEventListener('click', async (e) => {
  const btn = e.target.closest('button[data-remove-account]');
  if (!btn) return;
  const name = btn.dataset.removeAccount;
  if (!confirm(`Gỡ kết nối tài khoản "${name}"? Tệp trên máy và đám mây không bị xóa.`)) return;
  try { await invoke('accounts.remove', { name }); await refreshStatus(); showToast('Đã gỡ kết nối tài khoản.'); }
  catch (err) { showToast(err.message, true); }
});

document.querySelectorAll('.seg-btn').forEach(btn => {
  btn.addEventListener('click', async () => {
    const mins = Number(btn.dataset.interval);
    try {
      await invoke('schedule.apply', { enabled: mins > 0, intervalMinutes: mins > 0 ? mins : 15, runWhenClosed: false });
      await refreshStatus();
      showToast(mins > 0 ? `Đã đặt kiểm tra đám mây mỗi ${mins} phút.` : 'Đã tắt lịch kiểm tra định kỳ.');
    } catch (err) { showToast(err.message, true); }
  });
});

$('chkWatchLocal').addEventListener('change', async (e) => {
  try { await invoke('watch.set', { enabled: e.target.checked }); await refreshStatus(); showToast(e.target.checked ? 'Đã bật tự động đồng bộ khi tệp thay đổi.' : 'Đã tắt theo dõi thay đổi cục bộ.'); }
  catch (err) { e.target.checked = !e.target.checked; showToast(err.message, true); }
});
$('chkAutoStart').addEventListener('change', async (e) => {
  try { await invoke('autostart.set', { enabled: e.target.checked }); showToast(e.target.checked ? 'Đã bật tự khởi động cùng Windows.' : 'Đã tắt tự khởi động cùng Windows.'); }
  catch (err) { e.target.checked = !e.target.checked; showToast(err.message, true); }
});

$('formSettings').addEventListener('submit', async (e) => {
  e.preventDefault();
  try {
    await invoke('config.save', {
      globalExcludes: $('globalExcludes').value.split(/\r?\n/).map(s => s.trim()).filter(Boolean),
      bandwidthLimitMBs: Math.max(0, Number($('bandwidthLimit').value) || 0),
    });
    await refreshStatus(true);
    showToast('Đã lưu bộ lọc và giới hạn tốc độ.');
  } catch (err) { showToast(err.message, true); }
});
$('btnResetExcludes').addEventListener('click', () => { $('globalExcludes').value = DEFAULT_EXCLUDES.join('\n'); });

$('historyList').addEventListener('click', (e) => {
  const row = e.target.closest('.history-row[data-expandable="1"]');
  if (row) row.querySelector('.history-actions-list')?.classList.toggle('hidden');
});
$('btnClearHistory').addEventListener('click', async () => {
  if (!confirm('Xóa toàn bộ lịch sử đồng bộ?')) return;
  try { await invoke('logs.clear'); await loadHistory(); showToast('Đã xóa lịch sử.'); }
  catch (err) { showToast(err.message, true); }
});

async function handleInstallEngine(triggerBtn) {
  const prev = triggerBtn.textContent;
  triggerBtn.disabled = true;
  triggerBtn.textContent = 'Đang tải và cài đặt...';
  try { await invoke('engine.install'); await refreshStatus(); showToast('Đã cài đặt xong bản độc lập.'); }
  catch (err) { showToast(err.message, true); }
  finally { triggerBtn.disabled = false; triggerBtn.textContent = prev; }
}
$('btnInstallEngine').addEventListener('click', (e) => handleInstallEngine(e.currentTarget));
$('btnQuickInstallEngine').addEventListener('click', (e) => handleInstallEngine(e.currentTarget));
$('btnSetupInstallEngine').addEventListener('click', (e) => handleInstallEngine(e.currentTarget));

// Async optional webfont after first paint
setTimeout(() => {
  try {
    const link = document.createElement('link');
    link.rel = 'stylesheet';
    link.href = 'https://fonts.googleapis.com/css2?family=Be+Vietnam+Pro:wght@400;500;600;700&display=swap';
    document.head.appendChild(link);
  } catch {}
}, 400);

// Init
const initTab = new URLSearchParams(window.location.search).get('tab');
refreshStatus(true).then(() => {
  if (initTab === 'settings') openSettingsFromAnywhere();
  else if (initTab === 'accounts' && (state.config.jobs || []).length > 0) switchTab('accounts');
  else if (initTab === 'history' && (state.config.jobs || []).length > 0) switchTab('history');
});
